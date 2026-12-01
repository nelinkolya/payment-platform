using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Payment.Application.Abstractions;
using Payment.Application.Mandates;
using Payment.Application.Messaging;
using Payment.Application.Persistence;
using Payment.Domain.Mandates;
using Payment.TestInfrastructure;

namespace Payment.IntegrationTests.Mandates;

/// <summary>Direct-debit mandates (ADR 0015): registration and revocation through the outbox.</summary>
[Collection(SqlServerTestGroup.Name)]
public sealed class MandateTests(SqlServerFixture sqlServer) : ApiTestBase(sqlServer)
{
    // The worker must not pick up messages the tests dispatch by hand.
    protected override IReadOnlyDictionary<string, string?> Settings =>
        new Dictionary<string, string?>
        {
            ["Outbox:PollInterval"] = "01:00:00",
            // The second dispatch of a message is its last: lets a test reach "about to give up" quickly.
            ["Outbox:MaxAttempts"] = "2",
        };

    [Fact]
    public async Task A_mandate_is_registered_with_the_provider_and_becomes_active()
    {
        var obligationId = await CreateObligationAsync(1000m);

        using var response = await PostMandateAsync(obligationId, "6789");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal($"/api/obligations/{obligationId}/mandate", response.Headers.Location?.OriginalString);
        var mandate = await ReadAsync(response);
        Assert.Equal(MandateStatus.Active, mandate.Status);
        Assert.Equal(FakePaymentProvider.ProviderMandateIdFor(mandate.Id), mandate.ProviderMandateId);
        Assert.Equal(("6789", "alice"), (mandate.AccountLast4, mandate.CreatedBy));
        Assert.Contains((mandate.Id, "6789"), Provider.MandateRegistrations);

        using var client = ClientFor();
        var read = await client.GetFromJsonAsync<MandateDetails>($"/api/obligations/{obligationId}/mandate", Json, Ct);
        Assert.Equal(mandate.Id, read!.Id);
    }

    [Fact]
    public async Task A_repeat_with_the_same_key_replays_without_a_second_registration()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var key = Guid.NewGuid().ToString();

        using var first = await PostMandateAsync(obligationId, "6789", key);
        using var repeat = await PostMandateAsync(obligationId, "6789", key);
        using var different = await PostMandateAsync(obligationId, "1111", key);

        var mandate = await ReadAsync(first);
        Assert.Equal(mandate.Id, (await ReadAsync(repeat)).Id);
        Assert.True(repeat.Headers.Contains("Idempotent-Replayed"));
        Assert.Equal(HttpStatusCode.Conflict, different.StatusCode);
        Assert.Equal("idempotency_key_reused", await ProblemCodeAsync(different));
        Assert.Single(Provider.MandateRegistrations, r => r.MandateId == mandate.Id);
    }

    [Fact]
    public async Task One_live_mandate_per_obligation_and_a_new_one_after_revoking()
    {
        var obligationId = await CreateObligationAsync(1000m);
        using (var first = await PostMandateAsync(obligationId, "6789"))
        {
            Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        }

        using var second = await PostMandateAsync(obligationId, "1111");
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Equal("mandate_already_exists", await ProblemCodeAsync(second));

        using (var revoked = await RevokeAsync(obligationId))
        {
            Assert.Equal(HttpStatusCode.OK, revoked.StatusCode);
        }

        using var replacement = await PostMandateAsync(obligationId, "1111");
        Assert.Equal(HttpStatusCode.Created, replacement.StatusCode);
        Assert.Equal("1111", (await ReadAsync(replacement)).AccountLast4);
    }

    [Theory]
    [InlineData("123")]
    [InlineData("12a4")]
    [InlineData("")]
    public async Task Account_digits_are_validated_before_anything_is_written(string accountLast4)
    {
        var obligationId = await CreateObligationAsync(1000m);

        using var response = await PostMandateAsync(obligationId, accountLast4);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_account", await ProblemCodeAsync(response));
        Assert.Equal(0, await MandateCountAsync(obligationId));
    }

    [Fact]
    public async Task A_refused_registration_fails_the_mandate_and_frees_the_obligation_for_another()
    {
        var obligationId = await CreateObligationAsync(1000m);
        Provider.MandateBehaviour = _ => new ProviderSubmission.Rejected("provider_rejected_400");

        using var response = await PostMandateAsync(obligationId, "0013");

        var mandate = await ReadAsync(response);
        Assert.Equal((MandateStatus.Failed, "provider_rejected_400"), (mandate.Status, mandate.FailureReason));

        Provider.MandateBehaviour = id => new ProviderSubmission.Accepted(FakePaymentProvider.ProviderMandateIdFor(id));
        using var next = await PostMandateAsync(obligationId, "6789");
        Assert.Equal(MandateStatus.Active, (await ReadAsync(next)).Status);
    }

    [Fact]
    public async Task Without_an_answer_the_mandate_stays_pending_and_the_outbox_registers_it_later()
    {
        var obligationId = await CreateObligationAsync(1000m);
        Provider.MandateBehaviour = _ => throw new ProviderUnavailableException("Simulated timeout.");

        using var response = await PostMandateAsync(obligationId, "6789");

        var mandate = await ReadAsync(response);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(MandateStatus.Pending, mandate.Status);
        using (var revokePending = await RevokeAsync(obligationId))
        {
            Assert.Equal(HttpStatusCode.Conflict, revokePending.StatusCode);
            Assert.Equal("mandate_pending", await ProblemCodeAsync(revokePending));
        }

        // The provider is back; the retry carries the same key (our mandate id).
        Provider.MandateBehaviour = id => new ProviderSubmission.Accepted(FakePaymentProvider.ProviderMandateIdFor(id));
        await DispatchAsync(await MessageIdAsync(mandate.Id, OutboxMessage.RegisterMandate));

        Assert.Equal(MandateStatus.Active, await StatusOfAsync(mandate.Id));
        Assert.Equal(2, Provider.MandateRegistrations.Count(r => r.MandateId == mandate.Id));
    }

    [Theory]
    [InlineData(false, MandateStatus.Failed)]
    [InlineData(true, MandateStatus.Active)]
    public async Task A_refusal_after_an_ambiguous_attempt_is_settled_by_looking_the_mandate_up(
        bool providerHasIt,
        MandateStatus expected
    )
    {
        var obligationId = await CreateObligationAsync(1000m);
        Provider.MandateBehaviour = _ => throw new ProviderUnavailableException("Simulated timeout.");
        var mandate = await ReadAsync(await PostMandateAsync(obligationId, "0013"));
        Assert.Equal(MandateStatus.Pending, mandate.Status);

        // The retry is refused. Alone that proves nothing (the first attempt may have registered it), so the
        // dispatcher asks the provider instead of retrying a definite "no" until it gives up.
        Provider.MandateBehaviour = _ => new ProviderSubmission.Rejected("provider_rejected_400");
        if (providerHasIt)
        {
            Provider.MandateRecords[mandate.Id] = [FakePaymentProvider.ProviderMandateIdFor(mandate.Id)];
        }

        await DispatchAsync(await MessageIdAsync(mandate.Id, OutboxMessage.RegisterMandate));

        Assert.Equal(expected, await StatusOfAsync(mandate.Id));
        using var next = await PostMandateAsync(obligationId, "6789");
        Assert.Equal(providerHasIt ? HttpStatusCode.Conflict : HttpStatusCode.Created, next.StatusCode); // a failed mandate frees the obligation
    }

    [Fact]
    public async Task On_its_last_attempt_without_an_answer_a_registration_is_looked_up_before_giving_up()
    {
        var obligationId = await CreateObligationAsync(1000m);
        Provider.MandateBehaviour = _ => throw new ProviderUnavailableException("Simulated timeout.");
        var mandate = await ReadAsync(await PostMandateAsync(obligationId, "6789")); // attempt 1: no answer

        // An earlier attempt did get through; the answers were lost.
        Provider.MandateRecords[mandate.Id] = [FakePaymentProvider.ProviderMandateIdFor(mandate.Id)];
        await DispatchAsync(await MessageIdAsync(mandate.Id, OutboxMessage.RegisterMandate)); // the last attempt

        Assert.Equal(MandateStatus.Active, await StatusOfAsync(mandate.Id));
    }

    [Fact]
    public async Task A_failed_mandate_cannot_be_revoked()
    {
        var obligationId = await CreateObligationAsync(1000m);
        Provider.MandateBehaviour = _ => new ProviderSubmission.Rejected("provider_rejected_400");
        using (await PostMandateAsync(obligationId, "0013")) { }

        using var response = await RevokeAsync(obligationId);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("mandate_not_active", await ProblemCodeAsync(response));
    }

    [Fact]
    public async Task A_revocation_of_a_mandate_the_provider_does_not_know_is_done()
    {
        var obligationId = await CreateObligationAsync(1000m);
        using (await PostMandateAsync(obligationId, "6789")) { }
        Provider.RevocationNotFound = true;

        var result = await ReadAsync(await RevokeAsync(obligationId));

        Assert.Equal(MandateStatus.Revoked, result.Status);
        Assert.NotNull(result.ProviderRevokedAt); // nothing left at the provider to debit with
    }

    [Fact]
    public async Task The_live_mandate_is_shown_and_revoked_even_if_a_failed_one_is_newer()
    {
        // A request that waited on the obligation's lock commits its live mandate with an earlier CreatedAt
        // than a failed one that went first.
        var obligationId = await CreateObligationAsync(1000m);
        await using (var scope = Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
            var failed = Mandate.Create(AcmePartnerId, obligationId, "0013", 1, DateTimeOffset.UtcNow.AddMinutes(5));
            db.Mandates.Add(failed);
            await db.SaveChangesAsync(Ct);
            await MandateStatusChanges.FailAsync(db, failed.Id, "provider_rejected_400", DateTimeOffset.UtcNow);
        }

        var live = await ReadAsync(await PostMandateAsync(obligationId, "6789"));

        using var client = ClientFor();
        var shown = await client.GetFromJsonAsync<MandateDetails>($"/api/obligations/{obligationId}/mandate", Json, Ct);
        using var revoked = await RevokeAsync(obligationId);

        Assert.Equal(live.Id, shown!.Id);
        Assert.Equal(HttpStatusCode.OK, revoked.StatusCode);
        Assert.Equal(MandateStatus.Revoked, await StatusOfAsync(live.Id));
    }

    [Fact]
    public async Task A_late_answer_never_reactivates_a_mandate_that_was_revoked_meanwhile()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var mandate = await ReadAsync(await PostMandateAsync(obligationId, "6789"));
        using (await RevokeAsync(obligationId)) { }

        // A stale dispatcher (lease expired, provider answered late) applies "accepted".
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        var changed = await MandateStatusChanges.ActivateAsync(db, mandate.Id, "late", DateTimeOffset.UtcNow);

        Assert.Equal(0, changed);
        Assert.Equal(MandateStatus.Revoked, await StatusOfAsync(mandate.Id));
    }

    [Fact]
    public async Task Revoking_takes_effect_at_once_tells_the_provider_and_is_idempotent()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var mandate = await ReadAsync(await PostMandateAsync(obligationId, "6789"));
        using var bob = ClientFor(@operator: "bob");

        using var revoked = await RevokeAsync(obligationId, bob);
        using var again = await RevokeAsync(obligationId);

        Assert.Equal(HttpStatusCode.OK, revoked.StatusCode);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        var result = await ReadAsync(again);
        Assert.Equal((MandateStatus.Revoked, "bob"), (result.Status, result.RevokedBy));
        Assert.NotNull(result.ProviderRevokedAt);
        Assert.Single(Provider.MandateRevocations, id => id == mandate.ProviderMandateId);
        Assert.Equal(1, await MessageCountAsync(mandate.Id, OutboxMessage.RevokeMandate));
    }

    [Fact]
    public async Task A_revocation_the_provider_did_not_hear_about_is_retried_by_the_outbox()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var mandate = await ReadAsync(await PostMandateAsync(obligationId, "6789"));
        Provider.RevocationUnavailable = true;

        var result = await ReadAsync(await RevokeAsync(obligationId));

        Assert.Equal(MandateStatus.Revoked, result.Status); // effective here regardless
        Assert.Null(result.ProviderRevokedAt);

        Provider.RevocationUnavailable = false;
        await DispatchAsync(await MessageIdAsync(mandate.Id, OutboxMessage.RevokeMandate));

        using var client = ClientFor();
        var read = await client.GetFromJsonAsync<MandateDetails>($"/api/obligations/{obligationId}/mandate", Json, Ct);
        Assert.NotNull(read!.ProviderRevokedAt);
        Assert.Single(Provider.MandateRevocations, id => id == mandate.ProviderMandateId);
    }

    [Fact]
    public async Task Revoking_from_a_stale_screen_never_revokes_a_newer_mandate()
    {
        // Operator A still shows mandate X. Operator B revoked X and created Y meanwhile.
        var obligationId = await CreateObligationAsync(1000m);
        var x = await ReadAsync(await PostMandateAsync(obligationId, "6789"));
        using (await RevokeAsync(obligationId, mandateId: x.Id)) { }
        var y = await ReadAsync(await PostMandateAsync(obligationId, "1111"));

        using var stale = await RevokeAsync(obligationId, mandateId: x.Id);

        Assert.Equal(HttpStatusCode.OK, stale.StatusCode); // X is revoked: answered as it is
        Assert.Equal(MandateStatus.Active, await StatusOfAsync(y.Id));
    }

    [Fact]
    public async Task A_revocation_the_provider_never_confirmed_is_sent_again_even_after_cleanup()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var mandate = await ReadAsync(await PostMandateAsync(obligationId, "6789"));
        Provider.RevocationUnavailable = true;
        using (await RevokeAsync(obligationId, mandateId: mandate.Id)) { }

        // Its outbox message gave up (provider down for too long), and cleanup has since deleted it.
        await using (var scope = Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
            await db
                .OutboxMessages.Where(m => m.MandateId == mandate.Id && m.Type == OutboxMessage.RevokeMandate)
                .ExecuteDeleteAsync(Ct);
        }

        Provider.RevocationUnavailable = false;
        var result = await ReadAsync(await RevokeAsync(obligationId, mandateId: mandate.Id));

        // Decided by the mandate (revoked, never confirmed, nothing queued), not by message history.
        Assert.NotNull(result.ProviderRevokedAt);
        Assert.Equal(1, await MessageCountAsync(mandate.Id, OutboxMessage.RevokeMandate));
        Assert.Single(Provider.MandateRevocations, id => id == mandate.ProviderMandateId);
    }

    [Fact]
    public async Task Revoking_a_mandate_of_another_obligation_is_not_found()
    {
        var first = await CreateObligationAsync(1000m);
        var second = await CreateObligationAsync(1000m);
        var mandate = await ReadAsync(await PostMandateAsync(first, "6789"));

        using var response = await RevokeAsync(second, mandateId: mandate.Id);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(MandateStatus.Active, await StatusOfAsync(mandate.Id));
    }

    [Fact]
    public async Task Another_partner_sees_nothing_and_writes_need_an_operator()
    {
        var obligationId = await CreateObligationAsync(1000m);
        await ReadAsync(await PostMandateAsync(obligationId, "6789"));
        using var globex = ClientFor("globex", "carol");
        using var anonymous = ClientFor(@operator: null);

        using var read = await globex.GetAsync($"/api/obligations/{obligationId}/mandate", Ct);
        using var create = await PostMandateAsync(obligationId, "1111", client: globex);
        using var revoke = await RevokeAsync(obligationId, globex);
        using var noOperator = await RevokeAsync(obligationId, anonymous);

        Assert.All([read, create, revoke], r => Assert.Equal(HttpStatusCode.NotFound, r.StatusCode));
        Assert.Equal(HttpStatusCode.Unauthorized, noOperator.StatusCode);
    }

    [Fact]
    public async Task An_obligation_without_a_mandate_answers_404_and_a_paid_off_one_gets_none()
    {
        var obligationId = await CreateObligationAsync(100m);
        using var client = ClientFor();
        using (var read = await client.GetAsync($"/api/obligations/{obligationId}/mandate", Ct))
        using (var revoke = await RevokeAsync(obligationId, mandateId: Guid.NewGuid()))
        {
            Assert.Equal(HttpStatusCode.NotFound, read.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, revoke.StatusCode);
        }

        await CreateSucceededPaymentAsync(obligationId, 100m);
        using var response = await PostMandateAsync(obligationId, "6789");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("obligation_not_active", await ProblemCodeAsync(response));
    }

    private async Task DispatchAsync(long messageId)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<OutboxDispatcher>().DispatchAsync(messageId, Ct);
    }

    private async Task<long> MessageIdAsync(Guid mandateId, string type)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        return await db
            .OutboxMessages.Where(m => m.MandateId == mandateId && m.Type == type)
            .Select(m => m.Id)
            .SingleAsync(Ct);
    }

    private async Task<int> MessageCountAsync(Guid mandateId, string type)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        return await db.OutboxMessages.CountAsync(m => m.MandateId == mandateId && m.Type == type, Ct);
    }

    private async Task<MandateStatus> StatusOfAsync(Guid mandateId)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        return await db.Mandates.Where(m => m.Id == mandateId).Select(m => m.Status).SingleAsync(Ct);
    }

    private async Task<int> MandateCountAsync(int obligationId)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        return await db.Mandates.CountAsync(m => m.ObligationId == obligationId, Ct);
    }

    private static async Task<MandateDetails> ReadAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<MandateDetails>(Json, Ct))!;
}
