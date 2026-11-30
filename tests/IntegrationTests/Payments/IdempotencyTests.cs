using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Payment.Application.Abstractions;
using Payment.Application.Payments;
using Payment.Domain;
using Payment.Domain.Payments;
using Payment.Infrastructure.Persistence;
using Payment.TestInfrastructure;

namespace Payment.IntegrationTests.Payments;

/// <summary>docs/api-contracts/idempotency.md, rule by rule.</summary>
[Collection(SqlServerTestGroup.Name)]
public sealed class IdempotencyTests(SqlServerFixture sqlServer) : ApiTestBase(sqlServer)
{
    private const string Replayed = "Idempotent-Replayed";

    [Fact]
    public async Task Missing_key_is_400_and_nothing_is_reserved()
    {
        var obligationId = await CreateObligationAsync(1000m);
        using var client = ClientFor();

        using var response = await PostPaymentWithKeyAsync(client, null, obligationId, 300m);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("idempotency_key_required", await ProblemCodeAsync(response));
        Assert.Equal(Money.Zero, (await ReadObligationAsync(obligationId)).ReservedAmount);
    }

    [Theory]
    [InlineData("has space")]
    [InlineData("ключ")]
    [InlineData("x/y")]
    [InlineData("12345678901234567890123456789012345678901234567890123456789012345")] // 65 chars
    public async Task Malformed_key_is_400(string key)
    {
        var obligationId = await CreateObligationAsync(1000m);
        using var client = ClientFor();

        using var response = await PostPaymentWithKeyAsync(client, key, obligationId, 300m);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("idempotency_key_invalid", await ProblemCodeAsync(response));
    }

    [Fact]
    public async Task Repeat_with_the_same_key_replays_the_first_response_and_creates_nothing()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var key = NewKey();
        using var client = ClientFor();

        using var first = await PostPaymentWithKeyAsync(client, key, obligationId, 300m);
        using var second = await PostPaymentWithKeyAsync(client, key, obligationId, 300m);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.False(first.Headers.Contains(Replayed));
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        Assert.Equal("true", Assert.Single(second.Headers.GetValues(Replayed)));
        Assert.Equal(first.Headers.Location, second.Headers.Location);
        Assert.Equal(await first.Content.ReadAsStringAsync(Ct), await second.Content.ReadAsStringAsync(Ct));
        Assert.Single(Provider.Submissions);
        Assert.Equal(Money.FromDecimal(300m), (await ReadObligationAsync(obligationId)).ReservedAmount);
        Assert.Equal(1, await CountPaymentsAsync(obligationId));
    }

    [Fact]
    public async Task Replay_is_the_stored_snapshot_not_the_current_state()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var key = NewKey();
        using var client = ClientFor();
        using var first = await PostPaymentWithKeyAsync(client, key, obligationId, 300m);
        var created = (await first.Content.ReadFromJsonAsync<PaymentDetails>(Json, Ct))!;
        using (var webhook = await SendWebhookAsync(created.Id, "succeeded"))
        {
            Assert.Equal(HttpStatusCode.NoContent, webhook.StatusCode);
        }

        using var replay = await PostPaymentWithKeyAsync(client, key, obligationId, 300m);
        var current = await client.GetFromJsonAsync<PaymentDetails>($"/api/payments/{created.Id}", Json, Ct);

        Assert.Equal(
            PaymentStatus.Processing,
            (await replay.Content.ReadFromJsonAsync<PaymentDetails>(Json, Ct))!.Status
        );
        Assert.Equal(PaymentStatus.Succeeded, current!.Status);
    }

    [Fact]
    public async Task Same_key_with_a_different_request_is_409_and_changes_nothing()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var key = NewKey();
        using var client = ClientFor();
        using var first = await PostPaymentWithKeyAsync(client, key, obligationId, 300m);

        using var different = await PostPaymentWithKeyAsync(client, key, obligationId, 400m);

        Assert.Equal(HttpStatusCode.Conflict, different.StatusCode);
        Assert.Equal("idempotency_key_reused", await ProblemCodeAsync(different));
        Assert.Equal(Money.FromDecimal(300m), (await ReadObligationAsync(obligationId)).ReservedAmount);
        Assert.Equal(1, await CountPaymentsAsync(obligationId));
    }

    [Fact]
    public async Task Semantically_equal_amounts_are_the_same_request()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var key = NewKey();
        using var client = ClientFor();

        using var first = await PostPaymentWithKeyAsync(client, key, obligationId, 300m);
        using var second = await PostPaymentWithKeyAsync(client, key, obligationId, 300.00m);

        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        Assert.True(second.Headers.Contains(Replayed));
        Assert.Equal(1, await CountPaymentsAsync(obligationId));
    }

    [Fact]
    public async Task Keys_are_scoped_to_the_partner()
    {
        var acmeObligation = await CreateObligationAsync(1000m);
        var globexObligation = await CreateObligationAsync(1000m, partnerId: 2, customerId: 4);
        var key = NewKey();
        using var acme = ClientFor("acme", "alice");
        using var globex = ClientFor("globex", "carol");

        using var fromAcme = await PostPaymentWithKeyAsync(acme, key, acmeObligation, 300m);
        using var fromGlobex = await PostPaymentWithKeyAsync(globex, key, globexObligation, 300m);

        Assert.Equal(HttpStatusCode.Created, fromAcme.StatusCode);
        Assert.Equal(HttpStatusCode.Created, fromGlobex.StatusCode);
        Assert.False(fromGlobex.Headers.Contains(Replayed));
    }

    [Fact]
    public async Task Keys_are_case_sensitive()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var key = "Case-" + Guid.NewGuid().ToString("N");
        using var client = ClientFor();

        using var lower = await PostPaymentWithKeyAsync(client, key.ToLowerInvariant(), obligationId, 300m);
        using var upper = await PostPaymentWithKeyAsync(client, key.ToUpperInvariant(), obligationId, 300m);

        Assert.Equal(HttpStatusCode.Created, lower.StatusCode);
        Assert.Equal(HttpStatusCode.Created, upper.StatusCode);
        Assert.False(upper.Headers.Contains(Replayed));
        Assert.Equal(2, await CountPaymentsAsync(obligationId));
    }

    [Fact]
    public async Task Repeat_while_the_first_request_is_in_progress_is_202_with_the_payment()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var key = NewKey();
        var held = Provider.HoldNextSubmission();
        using var client = ClientFor();
        var first = PostPaymentWithKeyAsync(client, key, obligationId, 300m);
        var paymentId = await held.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        using var whileInProgress = await PostPaymentWithKeyAsync(client, key, obligationId, 300m);

        Assert.Equal(HttpStatusCode.Accepted, whileInProgress.StatusCode);
        Assert.Equal($"/api/payments/{paymentId}", whileInProgress.Headers.Location!.OriginalString);
        Assert.Equal("1", whileInProgress.Headers.RetryAfter!.ToString());
        Assert.True(whileInProgress.Headers.Contains(Replayed));
        var body = (await whileInProgress.Content.ReadFromJsonAsync<PaymentDetails>(Json, Ct))!;
        Assert.Equal(paymentId, body.Id);
        Assert.Equal(PaymentStatus.Reserved, body.Status);

        held.Answer.SetResult(new ProviderSubmission.Accepted(FakePaymentProvider.ProviderIdFor(paymentId)));
        using var firstResponse = await first;
        using var afterwards = await PostPaymentWithKeyAsync(client, key, obligationId, 300m);

        Assert.Equal(HttpStatusCode.Created, firstResponse.StatusCode);
        Assert.Equal(HttpStatusCode.Created, afterwards.StatusCode);
        Assert.True(afterwards.Headers.Contains(Replayed));
        Assert.Equal(1, await CountPaymentsAsync(obligationId));
    }

    [Fact]
    public async Task Invalid_request_does_not_consume_the_key()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var key = NewKey();
        using var client = ClientFor();

        using var invalid = await PostPaymentWithKeyAsync(client, key, obligationId, 10.005m);
        using var valid = await PostPaymentWithKeyAsync(client, key, obligationId, 10m);

        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal(HttpStatusCode.Created, valid.StatusCode);
        Assert.False(valid.Headers.Contains(Replayed));
    }

    [Fact]
    public async Task Refused_request_does_not_consume_the_key()
    {
        var obligationId = await CreateObligationAsync(100m);
        var key = NewKey();
        using var client = ClientFor();

        using var refused = await PostPaymentWithKeyAsync(client, key, obligationId, 300m);
        using var accepted = await PostPaymentWithKeyAsync(client, key, obligationId, 100m);

        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("insufficient_available_amount", await ProblemCodeAsync(refused));
        Assert.Equal(HttpStatusCode.Created, accepted.StatusCode);
        Assert.Equal(Money.FromDecimal(100m), (await ReadObligationAsync(obligationId)).ReservedAmount);
    }

    [Fact]
    public async Task Expired_key_is_treated_as_new()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var key = NewKey();
        using var client = ClientFor();
        using var first = await PostPaymentWithKeyAsync(client, key, obligationId, 300m);

        await using (var scope = Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
            await db.Database.ExecuteSqlAsync(
                $"UPDATE dbo.IdempotencyRecords SET ExpiresAt = DATEADD(HOUR, -1, SYSUTCDATETIME()) WHERE [Key] = {key}",
                Ct
            );
        }

        using var afterExpiry = await PostPaymentWithKeyAsync(client, key, obligationId, 300m);

        Assert.Equal(HttpStatusCode.Created, afterExpiry.StatusCode);
        Assert.False(afterExpiry.Headers.Contains(Replayed));
        Assert.Equal(2, await CountPaymentsAsync(obligationId));
    }

    [Fact]
    public async Task An_unfinished_operation_never_expires_its_key()
    {
        // Simulates a crash after commit: the record stays InProgress and its payment Reserved.
        var obligationId = await CreateObligationAsync(1000m);
        var key = NewKey();
        var held = Provider.HoldNextSubmission();
        using var client = ClientFor();
        var first = PostPaymentWithKeyAsync(client, key, obligationId, 300m);
        await held.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        await ExecuteSqlAsync(
            $"UPDATE dbo.IdempotencyRecords SET ExpiresAt = DATEADD(DAY, -2, SYSUTCDATETIME()) WHERE [Key] = {key}"
        );

        using var muchLater = await PostPaymentWithKeyAsync(client, key, obligationId, 300m);

        Assert.Equal(HttpStatusCode.Accepted, muchLater.StatusCode);
        Assert.Equal(1, await CountPaymentsAsync(obligationId));
        held.Answer.SetException(new ProviderUnavailableException("Simulated timeout."));
        using var _ = await first;
    }

    [Fact]
    public async Task Invalid_content_under_a_used_key_is_a_key_reuse()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var key = NewKey();
        using var client = ClientFor();
        using var first = await PostPaymentWithKeyAsync(client, key, obligationId, 300m);

        using var invalid = await PostPaymentWithKeyAsync(client, key, obligationId, 300.001m);

        Assert.Equal(HttpStatusCode.Conflict, invalid.StatusCode);
        Assert.Equal("idempotency_key_reused", await ProblemCodeAsync(invalid));
    }

    private async Task ExecuteSqlAsync(FormattableString sql)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<PaymentsDbContext>().Database.ExecuteSqlAsync(sql, Ct);
    }

    private static string NewKey() => Guid.NewGuid().ToString();

    private async Task<int> CountPaymentsAsync(int obligationId)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IApplicationDbContext>();
        return await db.Payments.CountAsync(p => p.ObligationId == obligationId, Ct);
    }
}
