using System.Collections.Concurrent;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Payment.TestInfrastructure;

/// <summary>
/// Stops one DbContext right before a chosen SQL command, so a test can run something else in exactly that
/// gap (e.g. between two reads of one transaction) and then let it continue; or makes that command fail, as a
/// crash would at that point (the open transaction rolls back, like on a dropped connection), or fail a commit.
/// Deterministic: no delays. Registered on every <see cref="PaymentApiFactory"/>; with nothing armed it does
/// nothing.
/// </summary>
public sealed class CommandGate : DbCommandInterceptor, IDbTransactionInterceptor
{
    private readonly ConcurrentDictionary<DbContext, Hold> _holds = new(ReferenceEqualityComparer.Instance);
    private readonly ConcurrentDictionary<DbContext, bool> _dead = new(ReferenceEqualityComparer.Instance);
    private Crash? _crash;
    private Crash? _commitCrash;
    private Hold? _anyContextHold;

    /// <summary>The text of every command EF reports as cancelled (its CancellationToken fired).</summary>
    public ConcurrentQueue<string> Canceled { get; } = new();

    /// <summary>
    /// The next command that <paramref name="matches"/> (on <paramref name="context"/>, or on any context if
    /// null) throws <see cref="SimulatedCrashException"/> instead of running. Fires once. With a
    /// <paramref name="context"/>, that context is dead from then on: every later command on it throws too, so
    /// no error handler of the "dead process" can write anything (a retry, a release of its lease).
    /// </summary>
    public Crash CrashBefore(Func<DbCommand, bool> matches, DbContext? context = null) =>
        _crash = new Crash(matches, context);

    /// <summary>
    /// The next transaction commit (on <paramref name="context"/>, or on any context if null) throws instead of
    /// committing: everything the transaction wrote is lost, and anything committed separately survives.
    /// </summary>
    public Crash CrashAtCommit(DbContext? context = null) => _commitCrash = new Crash(null, context);

    /// <summary>
    /// Holds <paramref name="context"/> (or any context, if null: e.g. a request's, which a test cannot reach)
    /// before the <paramref name="occurrence"/>-th command that <paramref name="matches"/>. Fires once. The held
    /// command continues when the test releases it, or as soon as the command's own CancellationToken fires: it
    /// then runs with a cancelled token, exactly as a query cancelled by its caller.
    /// </summary>
    public Hold HoldBefore(DbContext? context, Func<DbCommand, bool> matches, int occurrence = 1)
    {
        var hold = new Hold(matches, occurrence);
        if (context is null)
        {
            _anyContextHold = hold;
        }
        else
        {
            _holds[context] = hold;
        }

        return hold;
    }

    public override Task CommandCanceledAsync(
        DbCommand command,
        CommandEndEventData eventData,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(command);
        Canceled.Enqueue(command.CommandText);
        return Task.CompletedTask;
    }

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default
    )
    {
        await WaitIfHeldAsync(command, eventData, cancellationToken);
        return result;
    }

    public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default
    )
    {
        await WaitIfHeldAsync(command, eventData, cancellationToken);
        return result;
    }

    public ValueTask<InterceptionResult> TransactionCommittingAsync(
        DbTransaction transaction,
        TransactionEventData eventData,
        InterceptionResult result,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(eventData);
        ThrowIfDead(eventData.Context);
        if (
            _commitCrash is { } crash
            && (crash.Context is null || ReferenceEquals(crash.Context, eventData.Context))
            && Interlocked.CompareExchange(ref _commitCrash, null, crash) == crash
        )
        {
            crash.Happened.TrySetResult();
            throw new SimulatedCrashException();
        }

        return ValueTask.FromResult(result);
    }

    private void ThrowIfDead(DbContext? context)
    {
        if (context is not null && _dead.ContainsKey(context))
        {
            throw new SimulatedCrashException("The process of this context has crashed.");
        }
    }

    private async Task WaitIfHeldAsync(
        DbCommand command,
        CommandEventData eventData,
        CancellationToken cancellationToken
    )
    {
        ThrowIfDead(eventData.Context);
        if (
            _crash is { } crash
            && (crash.Context is null || ReferenceEquals(crash.Context, eventData.Context))
            && crash.Matches!(command)
            && Interlocked.CompareExchange(ref _crash, null, crash) == crash
        )
        {
            if (crash.Context is not null)
            {
                _dead[crash.Context] = true;
            }

            crash.Happened.TrySetResult();
            throw new SimulatedCrashException();
        }

        if (_anyContextHold is { } any && any.IsDue(command))
        {
            Interlocked.CompareExchange(ref _anyContextHold, null, any);
            await WaitAsync(any, cancellationToken);
            return;
        }

        if (eventData.Context is not { } context || !_holds.TryGetValue(context, out var hold))
        {
            return;
        }

        if (hold.IsDue(command))
        {
            _holds.TryRemove(context, out _);
            await WaitAsync(hold, cancellationToken);
        }
    }

    private static async Task WaitAsync(Hold hold, CancellationToken cancellationToken)
    {
        hold.Reached.TrySetResult();
        try
        {
            await hold.Release.Task.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Let the command run with its cancelled token: the provider cancels it as it would a real one.
        }
    }

    public sealed class Crash(Func<DbCommand, bool>? matches, DbContext? context)
    {
        internal Func<DbCommand, bool>? Matches { get; } = matches;

        internal DbContext? Context { get; } = context;

        /// <summary>Completed when the crash fired.</summary>
        public TaskCompletionSource Happened { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public sealed class Hold(Func<DbCommand, bool> matches, int occurrence)
    {
        private int _remaining = occurrence;

        /// <summary>Completed when the context is stopped before the command.</summary>
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Complete it to let the command run.</summary>
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal bool IsDue(DbCommand command) => matches(command) && Interlocked.Decrement(ref _remaining) == 0;
    }
}

/// <summary>Thrown by <see cref="CommandGate"/> in place of a command: the process "died" right there.</summary>
public sealed class SimulatedCrashException : Exception
{
    public SimulatedCrashException()
        : base("Simulated crash before a database command.") { }

    public SimulatedCrashException(string message)
        : base(message) { }

    public SimulatedCrashException(string message, Exception innerException)
        : base(message, innerException) { }
}
