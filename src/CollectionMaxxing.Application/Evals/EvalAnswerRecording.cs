using System.Collections.Concurrent;
using System.Globalization;

namespace CollectionMaxxing.Application.Evals;

/// <summary>How a recording came to be used by one scoring.</summary>
public enum EvalRecordingOrigin
{
    /// <summary>The phone run's own first scoring: nothing was held, every answer is kept as it is asked.</summary>
    PhoneRun,

    /// <summary>A re-score of a run whose recording was kept: held answers are served, a search it does not hold is asked and added.</summary>
    Replay,

    /// <summary>A re-score of a run that has no recording (it is from before recordings): it records as it goes, so the next re-score replays.</summary>
    Missing,
}

/// <summary>What one scoring did with a recording, for the report and the <c>latest-replay.json</c> beside the result files.</summary>
public sealed record EvalReplayStats(
    EvalRecordingOrigin Origin,
    int Held,
    int Replayed,
    int NotInRecording,
    int AskedLive,
    int Unanswered = 0)
{
    /// <summary>The line the report carries. Counts only: no title, no key.</summary>
    public string Describe() => Detail() + (Unanswered == 0
        ? string.Empty
        : string.Create(
            CultureInfo.InvariantCulture,
            $" {Unanswered} asks got no answer (a failure, a spent quota or a timeout), so they are not in the recording and are asked again on every re-score."));

    private string Detail() => Origin switch
    {
        EvalRecordingOrigin.PhoneRun => string.Create(
            CultureInfo.InvariantCulture,
            $"Provider answers: {NotInRecording} kept in this run's recording ({AskedLive} asked live, the rest from the provider cache), so a re-score replays them."),
        EvalRecordingOrigin.Missing => string.Create(
            CultureInfo.InvariantCulture,
            $"Provider answers: this run had no recording, so this re-score recorded as it went: {NotInRecording} searches not in a recording ({AskedLive} asked live, the rest from the provider cache). The next re-score replays them."),
        _ => NotInRecording == 0
            ? string.Create(CultureInfo.InvariantCulture, $"Provider answers: replayed from the run's recording ({Held} held); 0 searches asked live.")
            : string.Create(
                CultureInfo.InvariantCulture,
                $"Provider answers: replayed from the run's recording ({Held} held); {NotInRecording} searches were not in it ({AskedLive} asked live, the rest from the provider cache) and are now kept."),
    };
}

/// <summary>
/// The provider answers one phone run's groundings used, kept so a re-score measures the code and not what the providers, their 30-day cache or the owner's
/// library did since. While <see cref="Begin"/>'s scope is open on a flow, every provider fetch of that flow (<c>HttpCatalogProvider</c>) first asks the recording:
/// a held answer is served (no cache, no network), and an answer it does not hold is fetched as always, then kept and counted. The catalogue search of that
/// flow ignores releases created after <see cref="ReadAt"/> (<c>Release.CreatedAt</c> after <see cref="ReadAt"/>). With no scope open nothing here is read or written, so the live
/// scanning path never meets it.
/// </summary>
/// <remarks>
/// It holds the cache key (a provider name and a hash or id) and the provider's public answer body, and nothing else: no request, header, key or photo.
/// Safe to use from the many tasks one grounding runs.
/// </remarks>
public sealed class EvalAnswerRecording
{
    private static readonly AsyncLocal<EvalAnswerRecording?> Ambient = new();

    private readonly ConcurrentDictionary<(string Provider, string Key), string?> _answers = new();
    private int _held;
    private int _replayed;
    private int _notInRecording;
    private int _askedLive;
    private int _unanswered;

    public EvalAnswerRecording(string runId, DateTimeOffset readAt, EvalRecordingOrigin origin, IEnumerable<EvalRecordedAnswer>? held = null)
    {
        RunId = runId;
        ReadAt = readAt;
        Origin = origin;
        foreach (var answer in held ?? [])
        {
            _answers[(answer.Provider, answer.Key)] = answer.Payload;
        }

        _held = _answers.Count;
    }

    /// <summary>The recording a flow is using, or null when none is open (the live scanning path, always).</summary>
    public static EvalAnswerRecording? Current => Ambient.Value;

    /// <summary>The phone run this recording belongs to (the run whose readings are re-scored), not the re-scored run's own id.</summary>
    public string RunId { get; }

    /// <summary>
    /// When the phone read the run: the catalogue cutoff. A release created after it is not a candidate. The groundings the run did were of the catalogue as it
    /// stood then; a release made by a scan since must not change them.
    /// </summary>
    public DateTimeOffset ReadAt { get; }

    public EvalRecordingOrigin Origin { get; }


    /// <summary>True when the recording holds something that is not in its file yet.</summary>
    public bool Changed => Volatile.Read(ref _notInRecording) > 0;

    public int Count => _answers.Count;

    /// <summary>What this scoring did with the recording so far.</summary>
    public EvalReplayStats Stats => new(Origin, Volatile.Read(ref _held), Volatile.Read(ref _replayed), Volatile.Read(ref _notInRecording), Volatile.Read(ref _askedLive), Volatile.Read(ref _unanswered));

    /// <summary>Every answer, in a fixed order, so the same recording is always written as the same bytes.</summary>
    public IReadOnlyList<EvalRecordedAnswer> Answers() =>
        [.. _answers.Select(a => new EvalRecordedAnswer(a.Key.Provider, a.Key.Key, a.Value))
            .OrderBy(a => a.Provider, StringComparer.Ordinal).ThenBy(a => a.Key, StringComparer.Ordinal)];

    /// <summary>Opens this recording for the flow that calls it (and the tasks it starts) until the returned scope is disposed.</summary>
    public IDisposable Begin()
    {
        var previous = Ambient.Value;
        Ambient.Value = this;
        return new Scope(previous);
    }

    /// <summary>The held answer for a provider's request: true with the body (null: the provider did not know it) when held, and the hit is counted.</summary>
    public bool TryGet(string provider, string key, out string? payload)
    {
        if (_answers.TryGetValue((provider, key), out payload))
        {
            Interlocked.Increment(ref _replayed);
            return true;
        }

        return false;
    }

    /// <summary>An ask no one answered (failed, denied by a spent quota, timed out): nothing is kept for it, so it is asked again next time, and it is counted so the report says so.</summary>
    public void NoteUnanswered() => Interlocked.Increment(ref _unanswered);

    /// <summary>Keeps what the provider answered (null: it did not know) unless it is held already. <paramref name="live"/> is true when it came over the network and not out of the cache.</summary>
    public void Record(string provider, string key, string? payload, bool live)
    {
        if (_answers.TryAdd((provider, key), payload))
        {
            Interlocked.Increment(ref _notInRecording);
            if (live)
            {
                Interlocked.Increment(ref _askedLive);
            }
        }
    }

    private sealed class Scope(EvalAnswerRecording? previous) : IDisposable
    {
        public void Dispose() => Ambient.Value = previous;
    }
}

/// <summary>One kept provider answer: who, under which cache key, and the body (null: the provider did not know it).</summary>
public sealed record EvalRecordedAnswer(string Provider, string Key, string? Payload);

/// <summary>Where recordings are kept: beside the run's other files in the results folder. Reads never throw for a missing or unreadable file.</summary>
public interface IEvalAnswerRecordings
{
    /// <summary>True when <c>Evals:ResultsPath</c> is set and the evals are on.</summary>
    bool IsConfigured { get; }

    /// <summary>The kept recording of that phone run, or null when there is none (or it belongs to another run, or cannot be read).</summary>
    EvalAnswerRecording? Load(string runId);

    /// <summary>
    /// Keeps the recording (when it holds something new) as <c>latest-answers.json.gz</c> and under the run's dated name, and the last scoring's counts as
    /// <c>latest-replay.json</c>. Throws <see cref="IOException"/> or <see cref="UnauthorizedAccessException"/> when the folder cannot be written.
    /// </summary>
    Task SaveAsync(EvalAnswerRecording recording, CancellationToken cancellationToken);
}
