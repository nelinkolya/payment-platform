using System.Globalization;
using System.Text;
using Payment.Domain;
using Payment.TestInfrastructure;

namespace Payment.ConcurrencyTests.Investigation;

/// <summary>
/// Phase 2 investigation: the same race against every approach, measured side by side.
/// Writes a markdown report (docs/scenarios/lost-update.md is built from it).
/// </summary>
/// <remarks>
/// Explicit: takes minutes and is not a pass/fail regression test. Run with
/// <c>dotnet test --project tests/ConcurrencyTests -- --explicit only</c>.
/// Set <c>INVESTIGATION_ROUNDS</c> / <c>INVESTIGATION_CONCURRENCY</c> to change the load.
/// </remarks>
[Collection(SqlServerTestGroup.Name)]
public sealed class LostUpdateInvestigation(SqlServerFixture sqlServer)
{
    private const decimal Principal = 1000m;
    private const decimal PaymentAmount = 300m;
    private const int ExpectedAccepted = 3;

    /// <summary>Approaches expected to keep every invariant in every round.</summary>
    private static readonly HashSet<string> MustBeCorrect =
    [
        "rowversion-retry",
        "atomic-update",
        "updlock",
        "semaphore-1",
    ];

    [Fact(Explicit = true)]
    [Trait("Category", "Investigation")]
    public async Task Compare_all_approaches()
    {
        var rounds = EnvInt("INVESTIGATION_ROUNDS", 20);
        var concurrency = EnvInt("INVESTIGATION_CONCURRENCY", 10);
        var ct = TestContext.Current.CancellationToken;
        var amount = Money.FromDecimal(PaymentAmount);
        var rows = new List<Summary>();

        foreach (var approach in ReservationApproaches.All)
        {
            var database = await ScenarioDatabase.CreateAsync(sqlServer, approach.Key, approach.Database, ct);
            var roundResults = new List<RoundResult>();

            // Warm-up round: connection pools and query plans, not measured.
            await RunRoundAsync(database, approach, amount, concurrency, ct);
            for (var round = 0; round < rounds; round++)
            {
                roundResults.Add(await RunRoundAsync(database, approach, amount, concurrency, ct));
            }

            rows.Add(Summary.From(approach, roundResults));
        }

        var report = Render(rows, rounds, concurrency);
        var path = Path.Combine(AppContext.BaseDirectory, "lost-update-investigation.md");
        await File.WriteAllTextAsync(path, report, ct);
        TestContext.Current.TestOutputHelper?.WriteLine(report);
        TestContext.Current.TestOutputHelper?.WriteLine($"Report: {path}");

        foreach (var row in rows.Where(r => MustBeCorrect.Contains(r.Approach.Key)))
        {
            Assert.True(
                row.InconsistentRounds == 0 && row.WrongCountRounds == 0 && row.FailureRounds == 0,
                $"{row.Approach.Key} was expected to be correct: {row}"
            );
        }
    }

    private static async Task<RoundResult> RunRoundAsync(
        ScenarioDatabase database,
        Approach approach,
        Money amount,
        int concurrency,
        CancellationToken ct
    )
    {
        var obligationId = await database.CreateObligationAsync(Principal, ct);
        var wall = System.Diagnostics.Stopwatch.StartNew();
        var attempts = await Concurrently.RunAsync(concurrency, i =>
            approach.Reserve(database.ConnectionString, obligationId, amount, i)
        );
        wall.Stop();

        await using var db = database.NewPaymentsContext();
        var balance = await BalanceSnapshot.ReadAsync(db, obligationId, ct);
        return new RoundResult(attempts, balance, wall.Elapsed);
    }

    private static string Render(IReadOnlyList<Summary> rows, int rounds, int concurrency)
    {
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.AppendLine(
            inv,
            $"{rounds} rounds × {concurrency} concurrent reservations of {PaymentAmount:0} against {Principal:0} (correct: exactly {ExpectedAccepted} accepted)."
        );
        sb.AppendLine();
        sb.AppendLine(
            "| Approach | Rounds with lost update (balance ≠ payments) | Rounds with wrong accept count | Rounds with failed requests | Accepted per round (avg / max) | Gave up (conflict / deadlock / 3960 / CHECK / error) | Retries | Latency p50 / p95 ms | Round ms (avg) |"
        );
        sb.AppendLine("|---|---|---|---|---|---|---|---|---|");
        foreach (var r in rows)
        {
            sb.AppendLine(
                inv,
                $"| {r.Approach.Name} | {r.InconsistentRounds}/{rounds} | {r.WrongCountRounds}/{rounds} | {r.FailureRounds}/{rounds} | {r.AvgAccepted:0.0} / {r.MaxAccepted} | {r.Conflicts} / {r.Deadlocks} / {r.UpdateConflicts} / {r.CheckViolations} / {r.Errors} | {r.Retries} | {r.P50:0} / {r.P95:0} | {r.AvgRoundMs:0} |"
            );
        }

        var errors = rows.SelectMany(r => r.SampleErrors.Select(e => $"- `{r.Approach.Key}`: {e}")).ToList();
        if (errors.Count > 0)
        {
            sb.AppendLine().AppendLine("Unexpected errors:").AppendLine(string.Join(Environment.NewLine, errors));
        }

        return sb.ToString();
    }

    private static int EnvInt(string name, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out var value) && value > 0 ? value : fallback;

    private sealed record RoundResult(AttemptResult[] Attempts, BalanceSnapshot Balance, TimeSpan Wall)
    {
        public int Accepted => Attempts.Count(a => a.Outcome == Outcome.Accepted);

        /// <summary>Balance does not match the payments (lost update / double reservation).</summary>
        public bool Inconsistent => !Balance.IsConsistent;

        /// <summary>Not exactly as many payments accepted as fit: over-acceptance or a needless refusal.</summary>
        public bool WrongCount => Balance.PaymentCount != ExpectedAccepted;

        /// <summary>Some request ended neither accepted nor correctly refused (it would be a 409/500 to a client).</summary>
        public bool HadFailures => Attempts.Any(a => a.Outcome is not (Outcome.Accepted or Outcome.Rejected));
    }

    private sealed record Summary(
        Approach Approach,
        int InconsistentRounds,
        int WrongCountRounds,
        int FailureRounds,
        int BrokenRounds,
        double AvgAccepted,
        int MaxAccepted,
        int Conflicts,
        int Deadlocks,
        int UpdateConflicts,
        int CheckViolations,
        int Errors,
        int Retries,
        double P50,
        double P95,
        double AvgRoundMs,
        IReadOnlyList<string> SampleErrors
    )
    {
        public static Summary From(Approach approach, List<RoundResult> rounds)
        {
            var attempts = rounds.SelectMany(r => r.Attempts).ToList();
            var latencies = attempts.Select(a => a.Elapsed.TotalMilliseconds).Order().ToArray();
            int Count(Outcome o) => attempts.Count(a => a.Outcome == o);

            return new Summary(
                approach,
                rounds.Count(r => r.Inconsistent),
                rounds.Count(r => r.WrongCount),
                rounds.Count(r => r.HadFailures),
                rounds.Count(r => r.Inconsistent || r.WrongCount),
                rounds.Average(r => r.Balance.PaymentCount),
                rounds.Max(r => r.Balance.PaymentCount),
                Count(Outcome.Conflict),
                Count(Outcome.Deadlock),
                Count(Outcome.UpdateConflict),
                Count(Outcome.CheckViolation),
                Count(Outcome.Error),
                attempts.Sum(a => a.Retries),
                Percentile(latencies, 0.50),
                Percentile(latencies, 0.95),
                rounds.Average(r => r.Wall.TotalMilliseconds),
                attempts.Where(a => a.Error is not null).Select(a => a.Error!).Distinct().Take(3).ToList()
            );
        }

        private static double Percentile(double[] sorted, double p) =>
            sorted.Length == 0 ? 0 : sorted[(int)Math.Min(sorted.Length - 1, Math.Ceiling(p * sorted.Length) - 1)];
    }
}
