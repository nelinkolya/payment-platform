using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Payment.Application.Schedules;
using Payment.Domain.Schedules;
using Payment.TestInfrastructure;

namespace Payment.IntegrationTests.Schedules;

/// <summary>
/// Optimistic concurrency on instalments (phase 7, ADR 0017): every change names the version it is based on
/// (If-Match); a change based on an old version is 412, never a silent overwrite.
/// </summary>
[Collection(SqlServerTestGroup.Name)]
public sealed class OptimisticConcurrencyTests(SqlServerFixture sqlServer) : ApiTestBase(sqlServer)
{
    private static readonly DateOnly FirstDate = new(2027, 1, 15);

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 1, 15, 0, 0, TimeSpan.Zero));

    protected override TimeProvider Time => _clock;

    protected override IReadOnlyDictionary<string, string?> Settings =>
        new Dictionary<string, string?> { ["Outbox:PollInterval"] = "01:00:00" };

    /// <summary>The lost edit of phase 6: both operators opened the instalment at the same version.</summary>
    [Fact]
    public async Task The_second_of_two_operators_editing_from_the_same_version_gets_412_not_a_silent_overwrite()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var instalment = (await CreateScheduleAsync(obligationId, 4, FirstDate)).Instalments[1];
        using var alice = ClientFor(@operator: "alice");
        using var bob = ClientFor(@operator: "bob");

        using var first = await PutInstalmentAsync(
            obligationId,
            instalment.Id,
            instalment.DueDate,
            200m,
            alice,
            instalment.Version
        );
        using var second = await PutInstalmentAsync(
            obligationId,
            instalment.Id,
            instalment.DueDate,
            150m,
            bob,
            instalment.Version
        );

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.PreconditionFailed, second.StatusCode);
        Assert.Equal("version_mismatch", await ProblemCodeAsync(second));
        var stored = (await ReadScheduleAsync(obligationId)).Instalments.Single(i => i.Id == instalment.Id);
        Assert.Equal((200m, 1), (stored.Amount.Amount, stored.UpdatedByOperatorId)); // alice's change stands
    }

    [Fact]
    public async Task The_answer_carries_the_new_version_and_a_change_based_on_it_goes_through()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var instalment = (await CreateScheduleAsync(obligationId, 4, FirstDate)).Instalments[1];

        using var first = await PutInstalmentAsync(
            obligationId,
            instalment.Id,
            instalment.DueDate,
            200m,
            ifMatch: instalment.Version
        );
        var newVersion = (await ReadScheduleResponseAsync(first))
            .Instalments.Single(i => i.Id == instalment.Id)
            .Version;
        using var second = await PutInstalmentAsync(
            obligationId,
            instalment.Id,
            instalment.DueDate,
            150m,
            ifMatch: newVersion
        );

        Assert.NotEqual(instalment.Version, newVersion);
        Assert.Null(first.Headers.ETag); // the body is the whole schedule: its versions are inside it
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
    }

    [Fact]
    public async Task A_list_of_tags_matches_if_one_of_them_is_current()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var instalment = (await CreateScheduleAsync(obligationId, 4, FirstDate)).Instalments[1];

        using var response = await PutInstalmentAsync(
            obligationId,
            instalment.Id,
            instalment.DueDate,
            200m,
            ifMatch: $"\"AAAAAAAAAAE=\", {instalment.Version}"
        );

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData("weak")]
    [InlineData("unquoted")]
    public async Task Only_a_quoted_strong_tag_matches(string form)
    {
        var obligationId = await CreateObligationAsync(1000m);
        var instalment = (await CreateScheduleAsync(obligationId, 4, FirstDate)).Instalments[1];
        var tag = form == "weak" ? "W/" + instalment.Version : instalment.Version.Trim('"');

        using var response = await PutInstalmentAsync(
            obligationId,
            instalment.Id,
            instalment.DueDate,
            200m,
            ifMatch: tag
        );

        Assert.Equal(HttpStatusCode.PreconditionFailed, response.StatusCode);
    }

    [Fact]
    public async Task A_scheduled_debit_that_started_makes_an_open_edit_or_cancel_stale()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var first = (await CreateScheduleAsync(obligationId, 4, FirstDate)).Instalments[0];
        using (var mandate = await PostMandateAsync(obligationId, "6789"))
        {
            Assert.True(mandate.IsSuccessStatusCode);
        }

        _clock.SetUtcNow(new DateTimeOffset(2027, 1, 15, 15, 0, 0, TimeSpan.Zero));
        await using (var scope = Factory.Services.CreateAsyncScope())
        {
            var debits = scope.ServiceProvider.GetRequiredService<ScheduledDebits>();
            var due = Assert.Single(await debits.FindDueAsync(Ct), d => d.ObligationId == obligationId);
            Assert.Equal(CollectionOutcome.Charged, await debits.CollectAsync(due, Ct));
        }

        using var edit = await PutInstalmentAsync(
            obligationId,
            first.Id,
            new DateOnly(2027, 2, 1),
            250m,
            ifMatch: first.Version
        );
        using var cancel = await CancelInstalmentAsync(obligationId, first.Id, ifMatch: first.Version);

        // Stale (412), not "not planned" (409): the operator is told they are looking at an old version.
        Assert.Equal(HttpStatusCode.PreconditionFailed, edit.StatusCode);
        Assert.Equal(HttpStatusCode.PreconditionFailed, cancel.StatusCode);
        var stored = (await ReadScheduleAsync(obligationId)).Instalments.Single(i => i.Id == first.Id);
        Assert.Equal(InstalmentStatus.Charging, stored.Status);
        Assert.Equal(250m, (await ReadObligationAsync(obligationId)).ReservedAmount.Amount);
    }

    [Fact]
    public async Task A_payment_that_trims_the_instalment_while_it_is_being_edited_makes_the_edit_stale()
    {
        // "A webhook changes the status during editing": the operator opened the last instalment, then a
        // successful payment trimmed it (rowversion changed), then the operator saved.
        var obligationId = await CreateObligationAsync(1000m);
        var last = (await CreateScheduleAsync(obligationId, 4, FirstDate)).Instalments[3];
        await CreateSucceededPaymentAsync(obligationId, 100m); // 250 → 150

        using var stale = await PutInstalmentAsync(obligationId, last.Id, last.DueDate, 250m, ifMatch: last.Version);

        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        var stored = (await ReadScheduleAsync(obligationId)).Instalments.Single(i => i.Id == last.Id);
        Assert.Equal(150m, stored.Amount.Amount);
    }

    [Fact]
    public async Task Cancelling_from_an_old_version_is_refused_too()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var instalment = (await CreateScheduleAsync(obligationId, 4, FirstDate)).Instalments[0];
        using (await PutInstalmentAsync(obligationId, instalment.Id, instalment.DueDate, 200m)) { }

        using var stale = await CancelInstalmentAsync(obligationId, instalment.Id, ifMatch: instalment.Version);

        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        Assert.Equal(
            InstalmentStatus.Planned,
            (await ReadScheduleAsync(obligationId)).Instalments.Single(i => i.Id == instalment.Id).Status
        );
    }

    [Theory]
    [InlineData(null, false, HttpStatusCode.PreconditionRequired, "if_match_required")]
    [InlineData("*", true, HttpStatusCode.PreconditionRequired, "if_match_required")] // names no version
    [InlineData("\"not-base64!\"", true, HttpStatusCode.PreconditionFailed, "version_mismatch")]
    [InlineData("\"AAAAAAAAAAE=\"", true, HttpStatusCode.PreconditionFailed, "version_mismatch")]
    public async Task A_change_without_a_valid_current_version_is_refused(
        string? ifMatch,
        bool send,
        HttpStatusCode status,
        string code
    )
    {
        var obligationId = await CreateObligationAsync(1000m);
        var instalment = (await CreateScheduleAsync(obligationId, 4, FirstDate)).Instalments[0];

        using var response = await PutInstalmentAsync(
            obligationId,
            instalment.Id,
            instalment.DueDate,
            200m,
            ifMatch: ifMatch,
            sendIfMatch: send
        );

        Assert.Equal(status, response.StatusCode);
        Assert.Equal(code, await ProblemCodeAsync(response));
    }

    [Fact]
    public async Task Another_partner_gets_404_even_without_if_match()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var instalment = (await CreateScheduleAsync(obligationId, 4, FirstDate)).Instalments[0];
        using var globex = ClientFor("globex", "carol");

        using var response = await PutInstalmentAsync(
            obligationId,
            instalment.Id,
            instalment.DueDate,
            200m,
            globex,
            sendIfMatch: false
        );

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}
