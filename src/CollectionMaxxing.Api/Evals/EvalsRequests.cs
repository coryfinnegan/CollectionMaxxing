using System.Text.Json;
using System.Text.Json.Serialization;
using CollectionMaxxing.Api.Scanning;
using CollectionMaxxing.Application.Evals;
using CollectionMaxxing.Domain.Catalog;
using CollectionMaxxing.Domain.Common;
using CollectionMaxxing.Domain.Items;
using CollectionMaxxing.Domain.Scanning;

namespace CollectionMaxxing.Api.Evals;

/// <summary>The phone that ran the evals.</summary>
public sealed record EvalDeviceRequest(string? Model = null, string? OsVersion = null, string? AppVersion = null, string? BuildNumber = null);

/// <summary>
/// One item the phone read in a golden photo: the fields of an <c>/identify</c> item (every one a claim to check, never a verdict),
/// plus <c>ResolvedBy</c>, the step that settled it (model, vision_text, artwork or fix_it). When it is left out, the engine's own step is assumed.
/// <c>Tier</c> is the commit tier the pipeline assigned (T0, T1, T2); <c>Provisional</c> with <c>IsGuess</c> marks a kept guess (docs/16 §17).
/// <c>ProductCode</c> is the code the phone found printed on a game (as in <c>/identify</c>, ADR-031), grounded the same way.
/// <c>Box</c> is where the read sat in the photo (as in <c>/identify</c>): the same release read in two places is two items.
/// <c>Unconfirmed</c> (as in <c>/identify</c>) marks a shelf read only the picture model made, where Vision found nothing: the PC keeps the mark
/// with the grounded run and scores such a read as review (T2), never as an auto-add, whatever tier the phone claimed.
/// <c>Lines</c> (as in <c>/identify</c>, optional) are the lines of the Vision read's piece; a run from before the phone sent them gets them from
/// <c>OcrLines</c> and <c>OcrPieces</c> when those line up with the reads.
/// </summary>
public sealed record EvalReadItem(
    string? LocalId = null,
    string? Text = null,
    string? Title = null,
    string? Creator = null,
    string? Edition = null,
    ItemCompleteness? Completeness = null,
    WorkKind? Kind = null,
    ReleaseFormat? Format = null,
    int? Year = null,
    string? Platform = null,
    ResolvedStep? ResolvedBy = null,
    ScanTier? Tier = null,
    bool? Provisional = null,
    bool? IsGuess = null,
    string? SegmentId = null,
    string? ProductCode = null,
    ItemBox? Box = null,
    bool? Unconfirmed = null,
    IReadOnlyList<string>? Lines = null,
    IReadOnlyList<string>? ProductCodes = null);

/// <summary>
/// Reads an engine as its API name only (<c>apple_model</c>, <c>fm_text</c> or <c>vision_pipeline</c>). The stock enum converter would also take a number
/// (7 would become an engine nobody has) or a C# member name; a result file's engine key must be one of the three real engines. The run endpoint puts it first in its reader's converters.
/// </summary>
public sealed class StrictScanEngineConverter : JsonConverter<ScanEngine>
{
    public override ScanEngine Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            var text = reader.GetString();
            foreach (var engine in Enum.GetValues<ScanEngine>())
            {
                if (string.Equals(EnumText.ToText(engine), text, StringComparison.Ordinal))
                {
                    return engine;
                }
            }
        }

        throw new JsonException("The engine must be apple_model, fm_text or vision_pipeline.");
    }

    public override void Write(Utf8JsonWriter writer, ScanEngine value, JsonSerializerOptions options) =>
        writer.WriteStringValue(EnumText.ToText(value));
}

/// <summary>What a duplicate re-scan of the photo's shelf showed: owned hits, how many answered on-card, unsolicited new items.</summary>
public sealed record EvalDuplicateRescan(int OwnedHits = 0, int AnsweredOnCard = 0, int UnsolicitedAdds = 0);

/// <summary>One cleaned OCR line the Vision engine split: its text (up to 200 characters) and its box, each value 0 to 1 with the origin at the top left.</summary>
public sealed record EvalOcrLine(string? Text = null, double? X = null, double? Y = null, double? Width = null, double? Height = null);

/// <summary>One raw line an OCR probe read: its text (up to 200 characters), its confidence, the rotation of the pass that read it (0, 90, 180 or 270) and its box, each value 0 to 1 with the origin at the top left.</summary>
public sealed record EvalOcrProbeLine(string? Text = null, double? Confidence = null, int? Pass = null, double? X = null, double? Y = null, double? Width = null, double? Height = null);

/// <summary>One extra read of a shelf picture, sent to try an OCR setting later (another recognition level, language correction, tiles): its name, how long it took in milliseconds (0 to an hour) and the raw lines it read (at most 1500).</summary>
public sealed record EvalOcrProbe(string? Name = null, long? Ms = null, IReadOnlyList<EvalOcrProbeLine>? Lines = null);

/// <summary>
/// One golden photo run through one engine on the phone. <c>CapturedCount</c> is how many segments the phone captured (reads plus
/// unreadable must reconcile to it); <c>CapturedAt</c> stamps the capture for the wall-clock metrics; <c>DuplicateRescan</c> carries
/// a duplicate re-scan's evidence, when the photo was one (docs/16 §17). <c>OcrLines</c> (at most 1000) and <c>OcrPieces</c> (for each
/// piece the Vision engine made, the indexes of its lines) come from the <c>vision_pipeline</c> photo only, so a later fix can use the
/// real lines; the PC keeps them with the grounded run and ignores them on any other engine's photo. <c>OcrProbes</c> (at most 4, each at most 1500 lines)
/// are extra reads of the same shelf picture (another recognition level, language correction, tiles) that a later replay of an OCR setting can use; the same
/// photo only, kept with the grounded run and never scored.
/// <c>CoverCue</c> is a short line (at most 300 characters; a longer one is cut, not refused) about what the cover cue saw on a single picture:
/// the rectangles found and why each was left out, the format, kind and product code it gave, and whether it came in time. The eval report
/// shows it beside the picture's miss; the scanner never reads it.
/// <c>TimedOut</c> is true on an <c>ok</c> <c>apple_model</c> or <c>fm_text</c> row whose model ran out of time and kept the items it had finished; the row is
/// scored as a timeout for the rates and the latency, and still scores its items. Absent from an older build, whose row scores as it did. Any other row sending it is refused.
/// </summary>
public sealed record EvalPhotoResult(
    string? PhotoId = null,
    ScanEngine? Engine = null,
    EvalOutcome? Outcome = null,
    FallbackReason? FellBackFrom = null,
    IReadOnlyList<EvalReadItem>? Items = null,
    int? UnreadableCount = null,
    long? LatencyMs = null,
    long? FirstItemMs = null,
    ThermalState? ThermalState = null,
    int? CapturedCount = null,
    DateTimeOffset? CapturedAt = null,
    EvalDuplicateRescan? DuplicateRescan = null,
    IReadOnlyList<EvalOcrLine>? OcrLines = null,
    IReadOnlyList<IReadOnlyList<int>>? OcrPieces = null,
    string? CoverCue = null,
    CollectionMaxxing.Domain.Catalog.WorkKind? PrintKind = null,
    IReadOnlyList<EvalOcrProbe>? OcrProbes = null,
    bool? TimedOut = null);

/// <summary>Body of <c>POST /api/admin/evals/runs/open</c>: the device and config version the run uses, and an optional note on a deliberate threshold move.</summary>
public sealed record EvalOpenRunRequest(EvalDeviceRequest? Device = null, string? ConfigVersion = null, string? BaselineNote = null);

/// <summary>Body of <c>PUT /api/admin/evals/runs/open/photos/{photoId}</c>: the results of every engine for that one photo (a result may leave its <c>PhotoId</c> out, but not name another photo).</summary>
public sealed record EvalPhotoRequest(IReadOnlyList<EvalPhotoResult>? Results = null);

/// <summary>Body of <c>POST /api/admin/evals/runs/open/finish</c>: <c>Partial</c> is true when the phone stops early to score what it has. The body may be left out.</summary>
public sealed record EvalFinishRequest(bool? Partial = null);

/// <summary>Body of <c>POST /api/admin/evals/runs</c>: at most 2 MB. Nothing in it is an image. <c>Partial</c> is true when the phone cancelled the run part way. <c>BaselineNote</c> explains a deliberate threshold move (docs/16 §17).</summary>
public sealed record EvalRunRequest(
    EvalDeviceRequest? Device = null,
    string? ConfigVersion = null,
    IReadOnlyList<EvalPhotoResult>? Results = null,
    bool? Partial = null,
    string? BaselineNote = null);
