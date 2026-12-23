using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CollectionMaxxing.Application.ShelfReading;

/// <summary><c>ShelfReader</c>: when the reader counts as stuck and for how long.</summary>
public sealed class ShelfReaderStuckOptions
{
    /// <summary>
    /// An answer slower than this marks the reader stuck. The PC's card reads at 60 to 77 tokens a second; with other programs on it, 2.5 to 19 were seen. 25 is
    /// well under half the usual speed and above the best seen while busy.
    /// </summary>
    public double SlowTokensPerSecond { get; set; } = 25;

    /// <summary>The first wait before a trial read; each failed trial doubles it.</summary>
    public int StuckSeconds { get; set; } = 30;

    /// <summary>The longest wait between trials.</summary>
    public int StuckMaxSeconds { get; set; } = 300;
}

/// <summary>
/// Whether the PC's reader is stuck (a busy graphics card: reads that time out or crawl, and a cancelled one that still holds llama-server's only slot). While it
/// is, nothing is asked of it until a wait has passed; then one trial read at a time, and one that answers at normal speed ends the state. In memory only: a
/// restart clears it. A singleton. Logs carry a speed and a time, never what was read.
/// </summary>
public sealed partial class ShelfReaderState(IOptions<ShelfReaderStuckOptions> options, TimeProvider time, ILogger<ShelfReaderState> log)
{
    /// <summary>Tokens a second below which an answer counts as stuck.</summary>
    public double SlowTokensPerSecond => options.Value.SlowTokensPerSecond;

    /// <summary>What a caller is told to wait while a trial is being made: its answer is not known yet.</summary>
    public static readonly TimeSpan TrialWait = TimeSpan.FromSeconds(10);

    private readonly Lock _lock = new();
    private bool _stuck;
    private bool _trying;
    private int _failures;
    private DateTimeOffset _since;
    private DateTimeOffset _until;

    /// <summary>True from the first bad read until a trial answers normally, the wait between trials included.</summary>
    public bool IsStuck
    {
        get
        {
            lock (_lock)
            {
                return _stuck;
            }
        }
    }

    /// <summary>How long until a read may be asked again, or null when one may be now (not stuck, or a trial is due).</summary>
    public TimeSpan? RetryAfter
    {
        get
        {
            lock (_lock)
            {
                if (!_stuck)
                {
                    return null;
                }

                var left = _until - time.GetUtcNow();
                return left > TimeSpan.Zero ? left : _trying ? TrialWait : null;
            }
        }
    }

    /// <summary>
    /// A place for one read, or null when the reader is not to be asked now. The read says how it went (<see cref="Attempt.TimedOut"/>,
    /// <see cref="Attempt.Answered"/>) or says nothing (the server could not be reached, the caller gave up) and is only disposed.
    /// </summary>
    public Attempt? TryBegin()
    {
        lock (_lock)
        {
            if (!_stuck)
            {
                return new Attempt(this, trial: false);
            }

            if (_trying || time.GetUtcNow() < _until)
            {
                return null;
            }

            _trying = true;
            return new Attempt(this, trial: true);
        }
    }

    private void Bad(bool trial, double? speed)
    {
        lock (_lock)
        {
            // A read that was already running when the state began says nothing new: only the first bad read and the trials set the wait.
            if (_stuck && !trial)
            {
                return;
            }

            var now = time.GetUtcNow();
            var starting = !_stuck;
            if (starting)
            {
                _stuck = true;
                _since = now;
                _failures = 0;
            }

            _failures++;
            var settings = options.Value;
            var seconds = Math.Min(
                Math.Max(1, settings.StuckSeconds) * Math.Pow(2, Math.Min(_failures - 1, 20)),
                Math.Max(Math.Max(1, settings.StuckSeconds), settings.StuckMaxSeconds));
            _until = now + TimeSpan.FromSeconds(seconds);
            var measured = speed is { } s ? s.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " tokens a second" : "no answer in time";
            if (starting)
            {
                LogStuck(measured, (int)seconds);
            }
            else
            {
                LogStillStuck(measured, (int)seconds);
            }
        }
    }

    private void Good(bool trial, double? speed)
    {
        lock (_lock)
        {
            if (!_stuck || !trial)
            {
                return;
            }

            _stuck = false;
            var measured = speed is { } s ? s.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " tokens a second" : "answered in time";
            var lasted = (int)(time.GetUtcNow() - _since).TotalSeconds;
            LogEnded(measured, lasted);
        }
    }

    private void Release(bool trial)
    {
        if (!trial)
        {
            return;
        }

        lock (_lock)
        {
            _trying = false;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The shelf reader is stuck ({Measured}); it is not asked again for {Seconds} s.")]
    private partial void LogStuck(string measured, int seconds);

    [LoggerMessage(Level = LogLevel.Debug, Message = "The shelf reader is still stuck ({Measured}); it is not asked again for {Seconds} s.")]
    private partial void LogStillStuck(string measured, int seconds);

    [LoggerMessage(Level = LogLevel.Information, Message = "The shelf reader answers normally again ({Measured}), {Seconds} s after it got stuck.")]
    private partial void LogEnded(string measured, int seconds);

    /// <summary>One read's place (<see cref="TryBegin"/>).</summary>
    public sealed class Attempt(ShelfReaderState owner, bool trial) : IDisposable
    {
        private bool _released;

        /// <summary>The read got no answer within its limit.</summary>
        public void TimedOut()
        {
            owner.Bad(trial, null);
            Dispose();
        }

        /// <summary>The read answered; <paramref name="tokensPerSecond"/> is null when the answer is too short to judge.</summary>
        public void Answered(double? tokensPerSecond)
        {
            if (tokensPerSecond < owner.SlowTokensPerSecond)
            {
                owner.Bad(trial, tokensPerSecond);
            }
            else
            {
                owner.Good(trial, tokensPerSecond);
            }

            Dispose();
        }

        public void Dispose()
        {
            if (!_released)
            {
                _released = true;
                owner.Release(trial);
            }
        }
    }
}
