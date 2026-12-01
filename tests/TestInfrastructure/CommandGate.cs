using System.Collections.Concurrent;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Payment.TestInfrastructure;

/// <summary>
/// Stops one DbContext right before a chosen SQL command, so a test can run something else in exactly that
/// gap (e.g. between two reads of one transaction) and then let it continue. Deterministic: no delays.
/// Registered on every <see cref="PaymentApiFactory"/>; without a hold it does nothing.
/// </summary>
public sealed class CommandGate : DbCommandInterceptor
{
    private readonly ConcurrentDictionary<DbContext, Hold> _holds = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// Holds <paramref name="context"/> before the <paramref name="occurrence"/>-th command that
    /// <paramref name="matches"/>. One hold per context; it fires once.
    /// </summary>
    public Hold HoldBefore(DbContext context, Func<DbCommand, bool> matches, int occurrence = 1)
    {
        var hold = new Hold(matches, occurrence);
        _holds[context] = hold;
        return hold;
    }

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default
    )
    {
        await WaitIfHeldAsync(command, eventData);
        return result;
    }

    public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default
    )
    {
        await WaitIfHeldAsync(command, eventData);
        return result;
    }

    private async Task WaitIfHeldAsync(DbCommand command, CommandEventData eventData)
    {
        if (eventData.Context is not { } context || !_holds.TryGetValue(context, out var hold))
        {
            return;
        }

        if (hold.IsDue(command))
        {
            _holds.TryRemove(context, out _);
            hold.Reached.TrySetResult();
            await hold.Release.Task;
        }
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
