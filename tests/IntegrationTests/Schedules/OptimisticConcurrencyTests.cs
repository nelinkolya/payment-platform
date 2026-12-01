using System.Net;
using Microsoft.Extensions.Time.Testing;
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

    protected override TimeProvider Time { get; } =
        new FakeTimeProvider(new DateTimeOffset(2026, 12, 1, 15, 0, 0, TimeSpan.Zero));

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
        var etag = first.Headers.ETag?.ToString();
        var body = (await ReadScheduleResponseAsync(first)).Instalments.Single(i => i.Id == instalment.Id);
        using var second = await PutInstalmentAsync(
            obligationId,
            instalment.Id,
            instalment.DueDate,
            150m,
            ifMatch: etag
        );

        Assert.NotEqual(instalment.Version, etag);
        Assert.Equal(body.Version, etag);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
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
