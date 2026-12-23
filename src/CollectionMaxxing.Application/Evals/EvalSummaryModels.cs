#pragma warning disable CA1720 // "Single" is the set's name in the result file, not the System.Single type.
using System.Text.Json.Serialization;
using CollectionMaxxing.Application.ShelfReading;

namespace CollectionMaxxing.Application.Evals;

/// <summary>Top-1 and top-3 for one item kind. Percentages are 0 to 100 (a "point" in the regression rule is one of these).</summary>
public sealed record KindMetrics(int Items, int Top1Hits, int Top3Hits, double? Top1Pct, double? Top3Pct);

/// <summary>
/// The numbers for one engine on one set (shelf or single). No title, no file name and no path: aggregates and ids only, so the
/// result file can be committed. A percentage is null when there was nothing to divide by.
/// <c>TitleHits</c>, <c>PlatformChecks</c> and <c>CompletenessChecks</c> are what <c>TypeAccuracyPct</c>, <c>PlatformAccuracyPct</c> and
/// <c>CompletenessAccuracyPct</c> divide by, kept so the regression check can tell how much chance moves each of them.
/// <c>TimeToFirstResultsP50Ms</c> and <c>TimeToFirstResultsP95Ms</c> are the median and the 95th percentile, over the slice's photos that gave a correct
/// item, of each photo's own capture to its results (the scanner's speed); <c>TotalTimeToTrustworthyMs</c> is the run's: the first capture to the last result.
/// <c>SetAside</c> is how many shelf rows were set aside because they name an item the truth lists as also in the frame (null, and absent from the result file, when none were); it is not a compared metric.
/// </summary>
public sealed record SliceMetrics(
    int Photos,
    int TruthItems,
    int PredictedItems,
    int CorrectItems,
    int Top1Hits,
    int Top3Hits,
    double? RecallPct,
    double? PrecisionPct,
    double? Top1Pct,
    double? Top3Pct,
    double? TitleAccuracyPct,
    double? PlatformAccuracyPct,
    double? TypeAccuracyPct,
    double? CompletenessAccuracyPct,
    int InventedTitles,
    double? InventedPct,
    int Refusals,
    double? RefusalPct,
    int Failures,
    int Timeouts,
    double? TimeoutPct,
    int Fallbacks,
    long? LatencyP50Ms,
    long? LatencyP95Ms,
    long? FirstItemP50Ms,
    long? FirstItemP95Ms,
    IReadOnlyDictionary<string, KindMetrics> ByKind,
    IReadOnlyDictionary<string, int> ResolvedBy,
    IReadOnlyDictionary<string, KindMetrics> ByShotKind,
    int T0Auto = 0,
    int T1Auto = 0,
    int T2Review = 0,
    int ProvisionalItems = 0,
    int AutoAdds = 0,
    int CorrectAutoAdds = 0,
    double? ReviewRatePct = null,
    double? AutoAddPrecisionPct = null,
    bool? DuplicateClean = null,
    long? TimeToFirstResultsP50Ms = null,
    long? TimeToFirstResultsP95Ms = null,
    long? TotalTimeToTrustworthyMs = null,
    int UnreconciledPhotos = 0,
    int ExcessUnreadable = 0,
    int TitleHits = 0,
    int PlatformChecks = 0,
    int CompletenessChecks = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? SetAside = null);

public sealed record EngineSummary(
    SliceMetrics? Shelf,
    SliceMetrics? Single,
    string? ThermalAtEnd,
    long? LateSingleLatencyP50Ms);

public sealed record SkippedPhoto(string PhotoId, string Reason);

/// <summary>One line of the M3 gate table (docs/02): the measure, the bar, what the run measured, and pass / fail / no_data (or info, for a measure that is shown but not part of the verdict).</summary>
public sealed record GateMeasure(string Name, string Bar, string? Actual, string Status);

/// <summary>The Apple model engine on its own against the Vision text engine, on the pooled golden photos. Information only (ADR-032): it is not part of the verdict.</summary>
public sealed record VisionComparison(double? AppleTop1Pct, double? VisionTop1Pct, double? DeltaPoints, bool? AppleBeatsVision, long? AppleSingleP50Ms, long? VisionSingleP50Ms);

/// <summary>
/// The M3 verdict: <c>pass</c> (every measure met), <c>fail</c> (some measure missed) or <c>incomplete</c> (nothing missed, but something has no data yet).
/// <c>Engine</c> is the row the gate measured: <c>apple_vision</c>, the combined row, which is what the app shows (ADR-032). Result files from before that
/// gate name <c>apple_model</c> there, so a reader can tell which kind of gate a result file holds.
/// </summary>
public sealed record GateTable(string Engine, string Verdict, IReadOnlyList<GateMeasure> Measures, VisionComparison Comparison);

/// <summary>
/// One metric that moved the wrong way by more than it was allowed to. <c>Points</c> is how far it moved (percentage points for a rate,
/// seconds for a time) and <c>Allowed</c> is how far it could have moved without being flagged. A result file written before the
/// allowance was recorded reads as the old rule, 2 points.
/// </summary>
public sealed record RegressionItem(string Metric, double Baseline, double Actual, double Points, double Allowed = EvalRegression.AllowedPoints);

/// <summary>
/// The regression check against <c>evals/baseline.json</c>: <c>ok</c>, <c>regressed</c> (a metric moved the wrong way by more than it was allowed to, see <see cref="EvalRegression"/>),
/// <c>no_baseline</c>, <c>no_overlap</c> (the baseline shares no judged metric with the run, so nothing was compared) or <c>partial_run</c> (the run was cancelled part way, so it is not compared).
/// <c>Compared</c> counts the metrics that were judged; the raw counts are not. <c>Skipped</c> lists the baseline metrics that were not compared because
/// their definition changed since the baseline was taken (null in a result file from before it was recorded, and none when the baseline is current).
/// </summary>
public sealed record RegressionCheck(string Status, int Compared, IReadOnlyList<RegressionItem> Regressions, IReadOnlyList<RegressionSkip>? Skipped = null);

/// <summary>A baseline metric the check did not compare, and why: its definition changed, so the baseline's number and this run's are not the same measure.</summary>
public sealed record RegressionSkip(string Metric, string Reason);

/// <summary>
/// Marks a run the PC made by itself from the phone readings of an earlier run: that run's id and when the phone read it. A run with this was
/// grounded and scored again with the server version in <c>BuildSha</c>; no phone took part in it.
/// </summary>
public sealed record EvalRegroundedFrom(string RunId, DateTimeOffset ReadAt);

/// <summary>
/// The golden photos the server's own reader did not read in this run (its read timed out, failed or was unavailable): they are left out of both server rows
/// (<see cref="ServerEngines"/>), which are partial for that reason, and the regression check and the gate do not judge the server rows on them. A read that ended
/// with no items is a real answer, not listed here. Ids and counts only, so the result file can be committed. <c>ByRow</c> is how many photos each server row lacks.
/// <c>Failed</c> counts every one that did not time out, those never asked included.
/// </summary>
public sealed record ServerNotRead(IReadOnlyList<string> PhotoIds, int TimedOut, int Failed, IReadOnlyDictionary<string, int> ByRow)
{
    /// <summary>
    /// How many of <c>Failed</c> were never asked about because the reader was stuck (a busy graphics card). For the report, which is written with the
    /// summary; not part of the result file or the API.
    /// </summary>
    [JsonIgnore]
    public int NotAsked { get; init; }

    /// <summary>The reason in words, for the report and the log: "14 photos not read: the reader timed out on 12 and failed on 2".</summary>
    public string Describe() => PhotoIds.Count + (PhotoIds.Count == 1 ? " photo" : " photos") + " not read: the reader "
        + string.Join(" and ", new[]
        {
            TimedOut > 0 ? "timed out on " + TimedOut : null,
            Failed > NotAsked ? "failed on " + (Failed - NotAsked) : null,
            NotAsked > 0 ? "was not asked about " + NotAsked + " (the PC's graphics card is busy)" : null,
        }.OfType<string>());
}

/// <summary>Why a server read counts as "not read" (<see cref="GroundedPhoto.NotRead"/>).</summary>
public static class ServerNotReadReasons
{
    public const string TimedOut = "timed_out";
    public const string Failed = "failed";

    /// <summary>The reader was stuck, so the photo was not asked about.</summary>
    public const string Busy = "busy";

    /// <summary>The reason a reading ended as it did, or null when the reading is an answer (<c>Ok</c>, or <c>CutShort</c> with the items it had).</summary>
    public static string? Of(ShelfReadStatus status) => status switch
    {
        ShelfReadStatus.Ok or ShelfReadStatus.CutShort => null,
        ShelfReadStatus.TimedOut => TimedOut,
        ShelfReadStatus.Busy => Busy,
        _ => Failed,
    };
}

/// <summary>
/// The summary of one run. This is what the result file and <c>GET /api/admin/evals/runs/latest</c> hold. <c>Partial</c> marks a run the phone
/// cancelled: <c>PhotosRun</c> of <c>PhotosInSet</c> golden photos (0 when not known) were run, the gate says incomplete and the regression check is skipped.
/// <c>RegroundedFrom</c> is set only when the PC scored an earlier run's phone readings again with a newer server version; null for a phone run.
/// <c>ServerNotRead</c> is set only when the server's reader did not read some photos (<see cref="ServerNotRead"/>); absent from the result file otherwise.
/// </summary>
public sealed record EvalSummary(
    string RunId,
    string Date,
    string BuildSha,
    string ConfigVersion,
    EvalDevice Device,
    int ScoredPhotos,
    IReadOnlyList<SkippedPhoto> Skipped,
    IReadOnlyDictionary<string, EngineSummary> Engines,
    GateTable Gate,
    RegressionCheck Regression,
    IReadOnlyDictionary<string, double> Metrics,
    bool Partial = false,
    int PhotosRun = 0,
    int PhotosInSet = 0,
    string? ThresholdHash = null,
    string? BaselineNote = null,
    EvalRegroundedFrom? RegroundedFrom = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ServerNotRead? ServerNotRead = null);

/// <summary>
/// The baseline the regression check compares to: the metrics, and the threshold fingerprint they were measured under
/// (null for baselines written before §17; those skip the threshold check).
/// </summary>
public sealed record EvalBaselineDoc(IReadOnlyDictionary<string, double> Metrics, string? ThresholdHash);

/// <summary>The response to <c>POST /api/admin/evals/runs</c>.</summary>
public sealed record EvalRunResult(string RunId, EvalSummary Summary);
