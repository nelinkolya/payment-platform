namespace Payment.TestInfrastructure;

/// <summary>
/// Starts N operations at the same moment: every operation is parked on one gate and the gate opens only
/// after all of them are parked. This guarantees they start together, not where they interleave, so a
/// race test still runs several rounds; the fixed code must be correct in every one.
/// </summary>
public static class Concurrently
{
    public static async Task<T[]> RunAsync<T>(int count, Func<int, Task<T>> operation)
    {
        ArgumentNullException.ThrowIfNull(operation);

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var parked = new CountdownEvent(count);

        var tasks = Enumerable
            .Range(0, count)
            .Select(i =>
                Task.Run(async () =>
                {
                    parked.Signal();
                    await gate.Task;
                    return await operation(i);
                })
            )
            .ToArray();

        if (!parked.Wait(TimeSpan.FromSeconds(30)))
        {
            gate.SetException(new TimeoutException("Not every operation reached the start gate."));
            throw new TimeoutException(
                $"Only {count - parked.CurrentCount} of {count} operations reached the start gate."
            );
        }

        gate.SetResult();
        return await Task.WhenAll(tasks);
    }
}
