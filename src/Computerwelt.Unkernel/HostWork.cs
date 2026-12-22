namespace Computerwelt.Unkernel;

/// <summary>
/// The host code running for one kernel's guest: command handlers, 9p connections (a mounted file
/// system's calls), file server handshakes. Counted so that <see cref="Kernel.DisposeAsync"/> can
/// wait for it to end: a host frees what its handlers and file systems use after that.
/// </summary>
internal sealed class HostWork
{
    /// <summary>One piece of work: <see cref="Done"/> once it ended, or waits for the others itself.</summary>
    sealed class Item
    {
        public readonly TaskCompletionSource Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    // The work the caller is part of, if any: flows into what a handler awaits.
    readonly AsyncLocal<Item?> _current = new();
    readonly HashSet<Item> _running = [];
    bool _closed;

    /// <summary>
    /// Runs <paramref name="body"/> as counted work, on the caller's thread up to its first await.
    /// False, with nothing run, once the kernel is being disposed.
    /// </summary>
    public bool TryRun(Func<Task> body, out Task done)
    {
        var item = new Item();
        lock (_running)
        {
            if (_closed)
            {
                done = Task.CompletedTask;
                return false;
            }
            _running.Add(item);
        }
        done = RunAsync(item, body);
        return true;
    }

    async Task RunAsync(Item item, Func<Task> body)
    {
        _current.Value = item; // undone for the caller when this method returns to it
        try
        {
            await body().ConfigureAwait(false);
        }
        finally
        {
            lock (_running) _running.Remove(item);
            item.Done.TrySetResult();
        }
    }

    /// <summary>
    /// Takes no more work, and waits until what runs has ended, for <paramref name="limit"/> at most:
    /// how much is left then. Work that calls this is not waited for, by itself or by anyone: a
    /// handler may dispose the machine it runs for, and two of them may at once.
    /// </summary>
    public async Task<int> CloseAsync(TimeSpan limit)
    {
        Item[] others;
        lock (_running)
        {
            _closed = true;
            others = [.. _running];
        }
        _current.Value?.Done.TrySetResult();
        Task all = Task.WhenAll(others.Select(i => i.Done.Task));
        try
        {
            await all.WaitAsync(limit).ConfigureAwait(false);
            return 0;
        }
        catch (TimeoutException)
        {
            return others.Count(i => !i.Done.Task.IsCompleted);
        }
    }
}
