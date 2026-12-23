using System.Text.Json.Serialization;
using CollectionMaxxing.Application.Scanning.Identify;
using CollectionMaxxing.Domain.Catalog;
using CollectionMaxxing.Domain.Catalog.Matching;
using CollectionMaxxing.Domain.Scanning;

namespace CollectionMaxxing.Application.Evals;

/// <summary>How a photo went on the phone.</summary>
public enum EvalOutcome
{
    /// <summary>The engine answered (possibly with no items).</summary>
    Ok,

    /// <summary>The engine declined the picture (a guardrail refusal).</summary>
    Refused,

    /// <summary>The engine failed or was unavailable.</summary>
    Error,

    /// <summary>The model did not answer within its time budget. It counts in the latency percentiles (the slowest reads) and has its own rate.</summary>
    Timeout,
}

/// <summary>The phone's thermal state at the end of the photo (iOS <c>ProcessInfo.ThermalState</c>).</summary>
public enum ThermalState
{
    Nominal,
    Fair,
    Serious,
    Critical,
}

/// <summary>Which step settled an item (docs/09: model, Vision text, artwork comparison, Fix it).</summary>
public enum ResolvedStep
{
    Model,
    VisionText,
    Artwork,
    FixIt,
}

/// <summary>The phone that read a run. <paramref name="BuildNumber"/> is the TestFlight build, when the phone reported a valid one (<see cref="EvalBuildNumber"/>).</summary>
public sealed record EvalDevice(
    string Model,
    string OsVersion,
    string AppVersion,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? BuildNumber = null);

// ---- What the phone uploads (the API maps its request to these) -----------------------------------------------------------

public sealed record EvalDeviceInput(string? Model, string? OsVersion, string? AppVersion, string? BuildNumber = null);

/// <summary>One item as the phone read it (the same fields as an <c>/identify</c> item) and the step that settled it.</summary>
public sealed record EvalReadItemInput(
    Scanning.Identify.IdentifyItemInput Read,
    ResolvedStep? ResolvedBy,
    ScanTier? Tier = null,
    bool Provisional = false,
    bool? IsGuess = null);

/// <summary>
/// What a duplicate re-scan of the photo's shelf showed (docs/16 §17): how many owned items it hit, how many of those
/// were answered on the card, and how many new items appeared without an explicit Add-copy.
/// </summary>
public sealed record DuplicateRescanInput(int OwnedHits, int AnsweredOnCard, int UnsolicitedAdds);

/// <summary>One cleaned OCR line the Vision engine split: its text and its box (normalised 0 to 1, origin top left).</summary>
public sealed record EvalOcrLineInput(string? Text, double? X, double? Y, double? Width, double? Height);

/// <summary>One line an OCR probe read: its text, confidence, the rotation of the pass that read it (0, 90, 180 or 270) and its box (normalised 0 to 1, origin top left).</summary>
public sealed record EvalOcrProbeLineInput(string? Text, double? Confidence, int? Pass, double? X, double? Y, double? Width, double? Height);

/// <summary>One extra read of a shelf picture, sent to try an OCR setting later (another recognition level, language correction, tiles): its name, how long it took, and the raw lines it read.</summary>
public sealed record EvalOcrProbeInput(string? Name, long? Ms, IReadOnlyList<EvalOcrProbeLineInput>? Lines);

/// <param name="OcrLines">Only the <c>vision_pipeline</c> photo carries these: the lines the engine split. Ignored for the other engines.</param>
/// <param name="OcrPieces">Only the <c>vision_pipeline</c> photo: for each piece the engine made, the indexes of its lines in <paramref name="OcrLines"/>.</param>
/// <param name="CoverCue">What the phone's cover cue saw on a single picture, as one short line. Cleaned and cut to <see cref="EvalCoverCue.MaxLength"/> when kept; never a reason to refuse a run.</param>
/// <param name="PrintKind">The kind the shelf's own print said it is a shelf of (the phone's <c>shelfKind.ts</c>). The phone names it only when at least two spines print it. It speaks only when no read of the photo names that kind, the one rule <c>/identify</c> applies; null on an older run or a shelf whose print said nothing.</param>
/// <param name="OcrProbes">Only the <c>vision_pipeline</c> photo of a shelf: extra reads of the same picture, for a replay of an OCR setting. Kept with the grounded run and never scored. Ignored (and dropped) for the other engines.</param>
/// <param name="TimedOut">Only an <c>ok</c> <c>apple_model</c> or <c>fm_text</c> row: the model ran out of time and these are the items it had finished. Scored as a timeout, items kept. Refused on any other row; null from an older build.</param>
public sealed record EvalPhotoInput(
    string? PhotoId,
    ScanEngine? Engine,
    EvalOutcome? Outcome,
    FallbackReason? FellBackFrom,
    IReadOnlyList<EvalReadItemInput>? Items,
    int? UnreadableCount,
    long? LatencyMs,
    long? FirstItemMs,
    ThermalState? Thermal,
    int? CapturedCount = null,
    DateTimeOffset? CapturedAt = null,
    DuplicateRescanInput? DuplicateRescan = null,
    IReadOnlyList<EvalOcrLineInput>? OcrLines = null,
    IReadOnlyList<IReadOnlyList<int>>? OcrPieces = null,
    string? CoverCue = null,
    WorkKind? PrintKind = null,
    IReadOnlyList<EvalOcrProbeInput>? OcrProbes = null,
    bool? TimedOut = null);

/// <param name="Partial">The phone cancelled the run part way. It is kept and shown, but never counts as a pass or a baseline.</param>
/// <param name="BaselineNote">Why this run's thresholds may differ from the baseline's (docs/16 §17). Null most runs.</param>
public sealed record EvalRunInput(
    EvalDeviceInput? Device,
    string? ConfigVersion,
    IReadOnlyList<EvalPhotoInput>? Results,
    bool Partial = false,
    string? BaselineNote = null);

// ---- What the server keeps of a run, after grounding ----------------------------------------------------------------------

/// <summary>
/// A release the server found for a read: the title and the fields that are compared with the truth, its creators, and the
/// terms that made its score (why a right release fell short of Matched). Older runs have neither.
/// </summary>
public sealed record GroundedCandidate(
    string Title,
    string? Kind,
    string? Format,
    string? Platform,
    int? Year,
    double Score,
    IReadOnlyList<string>? Creators = null,
    IReadOnlyList<ScoreTerm>? Terms = null);

/// <summary>
/// The read the server scored, after cleaning: what besides the title the phone claimed, and the scoring profile chosen
/// for it. <c>CreatorAsRead</c> is the author before cleaning, so a run shows what the cleaning dropped. Kept on the PC
/// only, with the run.
/// </summary>
public sealed record GroundedRead(
    string? Creator,
    string? Kind,
    string? Format,
    int? Year,
    string? Platform,
    string? Edition,
    string Profile,
    string? CreatorAsRead = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Lines = null);

/// <summary>
/// One read item after grounding: what the phone read, the verdict the live scorer gave and the top three releases (best first).
/// Kept on the PC only: it has titles. <c>Tier</c> is the commit tier the pipeline assigned (<c>T0</c>, <c>T1</c> or <c>T2</c>),
/// null when the run predates tiers; <c>Provisional</c> marks a kept guess, which must carry <c>IsGuess</c> (docs/16 §17).
/// <c>Box</c> is where the read sat in the photo (normalised 0 to 1, origin top left), null when the phone sent none or the run
/// predates boxes; the combined engine uses it to tell one spine read by both engines from two spines that read alike.
/// <c>Unconfirmed</c> marks a shelf read only the picture model made, at a place Vision found nothing. The scanner keeps such a read for
/// review (T2 at most), so the scorer counts it as review, never an auto-add, whatever <c>Tier</c> the phone claimed.
/// <c>Skipped</c> marks a read <c>/identify</c> skips rather than shows (a fragment, or a shelf spine the catalogue found nothing
/// for): it is kept on <see cref="GroundedPhoto.SkippedItems"/>, never in <see cref="GroundedPhoto.Items"/>, and nothing scores it.
/// <c>FoundByLine</c> marks a read whose answer another line of its spine found (<see cref="SpineLines"/>): it is offered for review and changes no other read, so
/// it contends for its place as a read that found nothing and confirms no other engine's read of it. Written only when true.
/// </summary>
public sealed record GroundedItem(
    string? ReadTitle,
    string? ReadCompleteness,
    string ResolvedBy,
    string Verdict,
    IReadOnlyList<GroundedCandidate> Candidates,
    string? Tier = null,
    bool Provisional = false,
    bool? IsGuess = null,
    string? SegmentId = null,
    GroundedRead? Read = null,
    ReadBox? Box = null,
    bool Unconfirmed = false,
    bool Skipped = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool FoundByLine = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool FromCode = false)
{
    /// <summary>The best release, or null when there is none.</summary>
    [JsonIgnore]
    public GroundedCandidate? Best => Candidates.Count > 0 ? Candidates[0] : null;
}

/// <summary>
/// What a duplicate re-scan of the photo's shelf showed: how many owned items it hit, how many of those were answered
/// on the card, and how many new items appeared without an explicit Add-copy. Null when the photo was not a re-scan.
/// </summary>
public sealed record DuplicateRescan(int OwnedHits, int AnsweredOnCard, int UnsolicitedAdds);

/// <summary>One cleaned OCR line the Vision engine split, with its box (normalised 0 to 1, origin top left). Kept on the PC only: it has titles.</summary>
public sealed record GroundedOcrLine(string Text, double X, double Y, double Width, double Height);

/// <summary>One raw line an OCR probe read: its text, confidence, the rotation of the pass that read it (0, 90, 180 or 270) and its box (normalised 0 to 1, origin top left). Kept on the PC only: it has titles.</summary>
public sealed record GroundedOcrProbeLine(string Text, double Confidence, int Pass, double X, double Y, double Width, double Height);

/// <summary>One extra read of a shelf picture (another recognition level, language correction, tiles): its name, how long it took in milliseconds, and the lines it read. Never scored.</summary>
public sealed record GroundedOcrProbe(string Name, long Ms, IReadOnlyList<GroundedOcrProbeLine> Lines);

/// <param name="OcrLines">The cleaned lines the Vision engine split. Only the <c>vision_pipeline</c> photo has them, and only runs from a phone that sends them.</param>
/// <param name="OcrPieces">For each piece the Vision engine made, the indexes of its lines in <paramref name="OcrLines"/>.</param>
/// <param name="CoverCue">What the phone's cover cue saw on a single picture (rectangles found and why each was left out, the format, kind and product code it gave, whether it came in time). Shown beside the picture's miss in the report; null when the phone sent none.</param>
/// <param name="PrintKind">The shelf's own print, only on the <c>vision_pipeline</c> photo (<see cref="EvalPhotoInput.PrintKind"/>, spelled the one way every other kind in a run file is): what <see cref="EvalCombination"/> checks before it lends a model read's kind onto a Vision read that named none, so it never lends one the print denies.</param>
/// <param name="ItemsLentPrint">
/// Only on the <c>apple_model</c> photo of a shelf whose <c>vision_pipeline</c> photo named a printed kind: the same read items,
/// grounded again with that kind lent, the way <c>/identify</c> grounds the model's and Vision's reads of one snap together. Null
/// otherwise. <see cref="EvalCombination"/> takes the model-only places it shows from here instead of <see cref="Items"/>, so the
/// apple_model row's own <see cref="Items"/> is left exactly as the phone's upload grounded it, no second grounding added. The
/// phone never sends a print on the apple_model photo itself, so in every run today that row measures the model alone.
/// </param>
/// <param name="OcrProbes">Only the <c>vision_pipeline</c> photo of a shelf, and only from a phone that sends them: extra reads of the same picture, kept for a replay of an OCR setting. Nothing scores them.</param>
/// <param name="TimedOut">An <c>ok</c> model row (<c>apple_model</c> or <c>fm_text</c>) that ran out of time and kept the items it had finished. <see cref="EvalScorer"/> counts it as a timeout and still scores the items. Null on a row from an older build and on every combined row.</param>
/// <param name="SkippedSegments">How many captured segments of this row lost every read to a skip rule (<see cref="FragmentReads"/> or <see cref="UnfoundSpines"/>). The scorer counts them as accounted for, so a row whose only reads were skipped reports no invented gap. Null when none. The old name of this field was <c>fragmentSegments</c>.</param>
/// <param name="SkippedItems">The reads of this row that <c>/identify</c> skips (<see cref="GroundedItem.Skipped"/>). Nothing scores them; <see cref="EvalCombination"/> settles its places over them and drops them afterwards, as <c>/identify</c> does. Null when none.</param>
/// <param name="SkippedItemsLentPrint">As <see cref="SkippedItems"/>, for the grounding with the shelf's printed kind lent (<see cref="ItemsLentPrint"/>).</param>
/// <param name="SkippedSegmentsLentPrint">As <see cref="SkippedSegments"/>, for the grounding with the shelf's printed kind lent: the combined row uses it whenever it uses <see cref="ItemsLentPrint"/>.</param>
/// <param name="NotRead">Only the <c>server_model</c> photo, and only when the reader's read did not end <c>Ok</c> or <c>CutShort</c> (<see cref="ServerNotReadReasons"/>): the photo was not read, which is not the same as the reader finding nothing. <see cref="EvalScorer"/> leaves it out of both server rows and the summary names it (<see cref="ServerNotRead"/>). Null on every other row.</param>
/// <param name="ReaderBoxes">Only the <c>server_model</c> photo, and only when the reader's boxes turn gave boxes: how well they placed the items against the phone's pieces. Information only; nothing scores or compares it (<see cref="ReaderBoxMeasure"/>).</param>
public sealed record GroundedPhoto(
    string PhotoId,
    string Engine,
    string? FellBackFrom,
    string Outcome,
    IReadOnlyList<GroundedItem> Items,
    int UnreadableCount,
    long LatencyMs,
    long? FirstItemMs,
    string ThermalState,
    int CapturedCount = 0,
    DateTimeOffset? CapturedAt = null,
    DuplicateRescan? DuplicateRescan = null,
    IReadOnlyList<GroundedOcrLine>? OcrLines = null,
    IReadOnlyList<IReadOnlyList<int>>? OcrPieces = null,
    string? CoverCue = null,
    string? PrintKind = null,
    IReadOnlyList<GroundedItem>? ItemsLentPrint = null,
    IReadOnlyList<GroundedOcrProbe>? OcrProbes = null,
    bool? TimedOut = null,
    int? SkippedSegments = null,
    IReadOnlyList<GroundedItem>? SkippedItems = null,
    IReadOnlyList<GroundedItem>? SkippedItemsLentPrint = null,
    int? SkippedSegmentsLentPrint = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ReaderBoxMeasure? ReaderBoxes = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? NotRead = null);

/// <summary>A whole run after grounding. Kept on the PC (it has titles): re-scoring it needs no phone and no provider.</summary>
public sealed record GroundedRun(
    string RunId,
    DateTimeOffset At,
    EvalDevice Device,
    string ConfigVersion,
    IReadOnlyList<GroundedPhoto> Photos,
    bool Partial = false,
    string? BaselineNote = null);

/// <summary>
/// The line the phone sends about what a single cover's cue saw. It is for the eval record only, so a bad one is cleaned and cut, never a reason
/// to refuse a run: control characters (line breaks included) become spaces so the report keeps one line, backticks become apostrophes so the
/// report's code span holds, and the text is trimmed and cut to <see cref="MaxLength"/>. Blank is none.
/// </summary>
public static class EvalCoverCue
{
    /// <summary>The longest cue kept. The phone's own lines are under 200.</summary>
    public const int MaxLength = 300;

    public static string? Clean(string? sent)
    {
        if (string.IsNullOrWhiteSpace(sent))
        {
            return null;
        }

        var text = new string([.. sent.Select(c => char.IsControl(c) ? ' ' : c == '`' ? '\'' : c)]).Trim();
        if (text.Length > MaxLength)
        {
            // A pair of surrogates is one character: never leave half of one at the cut.
            var length = char.IsHighSurrogate(text[MaxLength - 1]) ? MaxLength - 1 : MaxLength;
            text = text[..length].TrimEnd();
        }

        return text.Length == 0 ? null : text;
    }
}

public static class ResolvedByText
{
    public const string Model = "model";
    public const string VisionText = "vision_text";
    public const string Artwork = "artwork";
    public const string FixIt = "fix_it";

    /// <summary>What settled an item when the phone did not say: the engine that read it (only the Vision text engine settles without the model).</summary>
    public static string For(ScanEngine engine, ResolvedStep? said) => said switch
    {
        ResolvedStep.Model => Model,
        ResolvedStep.VisionText => VisionText,
        ResolvedStep.Artwork => Artwork,
        ResolvedStep.FixIt => FixIt,
        _ => engine == ScanEngine.VisionPipeline ? VisionText : Model,
    };
}
