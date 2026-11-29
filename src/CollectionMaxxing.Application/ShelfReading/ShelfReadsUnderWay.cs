using System.Collections.Concurrent;

namespace CollectionMaxxing.Application.ShelfReading;

/// <summary>
/// The snaps whose shelf read is under way right now. A read outlives the request that began it (#873), so a phone that asks again for the
/// same snap meets the first read still running: it waits for that read and is answered with the rows it stored, never a second read.
/// A singleton; it holds only snap ids, never a picture or a title.
/// </summary>
public sealed class ShelfReadsUnderWay
{
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource> _running = new();

    /// <summary>True when this caller now owns the read of the snap; otherwise <paramref name="other"/> completes when the read already under way ends (read or failed).</summary>
    public bool TryBegin(Guid snapId, out Task other)
    {
        var mine = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_running.TryAdd(snapId, mine))
        {
            other = Task.CompletedTask;
            return true;
        }

        other = _running.TryGetValue(snapId, out var running) ? running.Task : Task.CompletedTask;
        return false;
    }

    /// <summary>The owner is done, whatever came of it: whoever waited looks at the snap again.</summary>
    public void End(Guid snapId)
    {
        if (_running.TryRemove(snapId, out var finished))
        {
            finished.TrySetResult();
        }
    }
}
