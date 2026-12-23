namespace CollectionMaxxing.Application.ShelfReading;

/// <summary>Whether a shelf reader is set up on this host (an endpoint is configured and its settings are valid). The phone uploads a shelf snap only when it is.</summary>
public interface IShelfReaderSetup
{
    bool IsSetUp { get; }
}

/// <summary><c>ShelfReader:QueueWaitSeconds</c> and <c>ShelfReader:QueueMaxWaiting</c>: how the requests that want the one graphics card queue.</summary>
public sealed class ShelfReadQueueOptions
{
    /// <summary>The longest a request waits for its turn before it is told the reader is busy.</summary>
    public int QueueWaitSeconds { get; set; } = 45;

    /// <summary>The most requests that may wait; the next one is told the reader is busy at once.</summary>
    public int QueueMaxWaiting { get; set; } = 3;

    /// <summary>
    /// The longest a boxes turn waits for its turn at an idle reader before it is dropped and the rows keep no boxes. Three queued reads take about a
    /// minute each, so five minutes lets the boxes of a busy spell land while a person is still looking at the scan, and never holds a picture
    /// in memory for long.
    /// </summary>
    public int BoxesWaitSeconds { get; set; } = 300;
}

/// <summary>
/// One shelf read at a time: the card behind the reader does one picture at a time, so a second request waits its turn. At most
/// <see cref="ShelfReadQueueOptions.QueueMaxWaiting"/> wait, each for at most <see cref="ShelfReadQueueOptions.QueueWaitSeconds"/>.
/// A request that stops waiting (it is dropped) leaves the queue. A singleton, in front of <see cref="IShelfReader"/>.
/// </summary>
public sealed class ShelfReadGate(Microsoft.Extensions.Options.IOptions<ShelfReadQueueOptions> options) : IDisposable
{
    private readonly SemaphoreSlim _turn = new(1, 1);
    private int _waiting;
    private int _others;

    /// <summary>
    /// Waits for the reader's turn. Null when the queue is full or the wait ran out (the reader is busy); otherwise the turn, to be
    /// disposed when the read is over. Throws <see cref="OperationCanceledException"/> when <paramref name="cancellationToken"/> is cancelled, in the queue or not.
    /// </summary>
    public async Task<IDisposable?> EnterAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_turn.Wait(0, CancellationToken.None))
        {
            return new Turn(_turn);
        }

        var settings = options.Value;
        if (Interlocked.Increment(ref _waiting) > Math.Max(0, settings.QueueMaxWaiting))
        {
            Interlocked.Decrement(ref _waiting);
            return null;
        }

        try
        {
            return await _turn.WaitAsync(TimeSpan.FromSeconds(Math.Max(0, settings.QueueWaitSeconds)), cancellationToken)
                ? new Turn(_turn)
                : null;
        }
        finally
        {
            Interlocked.Decrement(ref _waiting);
        }
    }

    /// <summary>
    /// Waits for the reader's turn for as long as it takes, outside the queue's limits: the eval's re-ground reads its photos through here,
    /// one turn per photo. A person's read always goes first: this takes the reader only when nobody has it and no request is waiting,
    /// so a person waits at most for the photo already being read. It takes no place in the queue, so it never makes a person's request be told
    /// the reader is busy. Throws <see cref="OperationCanceledException"/> when cancelled.
    /// </summary>
    public async Task<IDisposable> WaitTurnAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _others);
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Volatile.Read(ref _waiting) == 0 && _turn.Wait(0, CancellationToken.None))
                {
                    return new Turn(_turn);
                }

                await Task.Delay(IdlePoll, cancellationToken);
            }
        }
        finally
        {
            Interlocked.Decrement(ref _others);
        }
    }

    /// <summary>How long a boxes turn may wait for an idle reader before it is dropped (<see cref="ShelfReadQueueOptions.BoxesWaitSeconds"/>).</summary>
    public TimeSpan BoxesWait => TimeSpan.FromSeconds(Math.Max(1, options.Value.BoxesWaitSeconds));

    /// <summary>How often a request that only wants an idle reader looks again.</summary>
    private static readonly TimeSpan IdlePoll = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// The turn for work that must never hold up a read (the boxes turn after a read): it takes the reader only at a moment when nobody has it and no
    /// request is waiting for it, so a read that arrives while this waits is served first. It takes no place in the queue and waits for as long as
    /// <paramref name="cancellationToken"/> allows; the caller puts a limit on it. Throws <see cref="OperationCanceledException"/> when cancelled.
    /// </summary>
    public async Task<IDisposable> WaitWhenIdleAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Volatile.Read(ref _waiting) == 0 && Volatile.Read(ref _others) == 0 && _turn.Wait(0, CancellationToken.None))
            {
                return new Turn(_turn);
            }

            await Task.Delay(IdlePoll, cancellationToken);
        }
    }

    public void Dispose() => _turn.Dispose();

    private sealed class Turn(SemaphoreSlim turn) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                turn.Release();
            }
        }
    }
}
