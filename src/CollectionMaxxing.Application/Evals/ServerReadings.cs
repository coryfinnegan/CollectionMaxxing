using CollectionMaxxing.Application.Scanning.Identify;
using CollectionMaxxing.Application.ShelfReading;
using CollectionMaxxing.Domain.Catalog;
using CollectionMaxxing.Domain.Catalog.Matching;
using CollectionMaxxing.Domain.Items;
using CollectionMaxxing.Domain.Scanning;

namespace CollectionMaxxing.Application.Evals;

/// <summary>
/// The two engine rows the server makes by itself (ADR-033), outside the gate. <see cref="Model"/> is what the server's own shelf reader read in a golden
/// photo, grounded as the phone's model items are; <see cref="Vision"/> is <see cref="EvalCombination"/>'s rule applied to that row and the
/// <c>vision_pipeline</c> row. Neither is counted in the scored photos or used for a draft truth file. The regression check judges <see cref="Vision"/> (the
/// row the app shows on a shelf) and not <see cref="Model"/> (a diagnosis row), and the M3 gate measures <see cref="Vision"/>'s shelf slice when it covers every shelf photo (<see cref="M3Gate"/>).
/// </summary>
public static class ServerEngines
{
    public const string Model = "server_model";
    public const string Vision = "server_vision";

    /// <summary>True for a row the server read itself.</summary>
    public static bool Is(string engine) => engine is Model or Vision;
}

/// <summary>Whether grounding a photo also asks for the server's own reading of it.</summary>
public enum ServerReadMode
{
    /// <summary>No server row (the one-shot upload, which runs inside a request).</summary>
    None,

    /// <summary>A reading already kept for this photo and these settings, else no row; the reader and the still maker are never called (a live phone run).</summary>
    CachedOnly,

    /// <summary>A kept reading, else a read (the re-ground).</summary>
    Read,
}

/// <summary>
/// One reading of a golden photo: what the reader said and how long it took (the reader's own time; a cached reading keeps the time it took).
/// <see cref="Cover"/> is true when it was a cover read (<see cref="IShelfReader.ReadCoverAsync"/>), which is grounded as one.
/// </summary>
public sealed record ServerReading(ShelfReadResult Result, long LatencyMs, bool Cover = false);

/// <summary>Which golden photos are a picture of one item: the app reads those on the PC with the cover read.</summary>
public static class EvalShots
{
    /// <summary>The single set, and a shelf-set photo whose truth labels it a single cover or a loose item.</summary>
    public static bool IsOneItem(string set, string? shotKind) => set == GoldenSets.Single || shotKind is "single_cover" or "loose_item";

    /// <summary><see cref="IsOneItem(string, string?)"/> of a golden photo, by its set and the shot its truth file labels; false for a photo the folder does not hold.</summary>
    public static bool IsOneItem(IGoldenSet golden, string photoId) =>
        golden.SetOf(photoId) is { } set
        && IsOneItem(set, golden.ReadTruth(photoId) is { } text ? TruthFiles.Parse(photoId, set, text)?.ShotKind : null);
}

/// <summary>
/// The server reading a golden photo with its own shelf reader. Reads happen one at a time, and a photo already read with the same reader settings is
/// answered from disk. Failing to read is a status, never an exception; only cancellation by the caller propagates.
/// </summary>
public interface IServerReadings
{
    /// <summary>True when the evals are on and a reader is set up. When false no server row is made.</summary>
    bool IsConfigured { get; }

    /// <summary>The model and the prompt's hash the reader is set to, for the report.</summary>
    string ReaderLabel { get; }

    /// <summary>
    /// The reading of the golden photo, or null when there is nothing to read (no reader, the photo cannot be opened, or <paramref name="cachedOnly"/> and none is kept).
    /// With <paramref name="cachedOnly"/> the reader and the still maker are never called.
    /// </summary>
    Task<ServerReading?> ReadAsync(string photoId, bool cachedOnly, CancellationToken cancellationToken);
}

/// <summary>Shapes one reading as the phone's model would have uploaded it, so it is grounded by the very same code.</summary>
public static class ServerReadInput
{
    /// <summary>
    /// A reader item carries a title, a creator and a kind, and claims T1 as the phone's confident model reads do; the scorer demotes anything the
    /// catalogue does not match. A read cut short counts as a timeout with its items kept; a failed read is an error row with none.
    /// </summary>
    public static EvalPhotoInput Of(string photoId, ServerReading reading)
    {
        var status = reading.Result.Status;
        var ok = status is ShelfReadStatus.Ok or ShelfReadStatus.CutShort;
        return new EvalPhotoInput(
            photoId,
            ScanEngine.AppleModel, // the grounding is the model engine's; the row is labelled server_model afterwards
            ok ? EvalOutcome.Ok : EvalOutcome.Error,
            null,
            // A cover is its first item with a title, as the scan takes it.
            ok ? [.. (reading.Cover ? reading.Result.Items.Where(item => !string.IsNullOrWhiteSpace(item.Title)).Take(1) : reading.Result.Items).Select(Item)] : [],
            0,
            reading.LatencyMs,
            null,
            ThermalState.Nominal,
            0,
            TimedOut: status == ShelfReadStatus.CutShort ? true : null);
    }

    private static EvalReadItemInput Item(ShelfReadItem item) => new(ReadOf(item), ResolvedStep.Model, ScanTier.T1);

    /// <summary>
    /// What the reader's item says as a read: its title, its creator when printed and its kind, with no box. The server's own scan
    /// endpoint turns the same items into reads with this, so the eval row and the app ground the very same read. A cover read's item carries more
    /// (format, platform, edition, whether it is bare); a shelf item has none of it.
    /// </summary>
    public static IdentifyItemInput ReadOf(ShelfReadItem item) => new(
        null, null, null, item.Title, string.IsNullOrWhiteSpace(item.Creator) ? null : item.Creator,
        string.IsNullOrWhiteSpace(item.Edition) ? null : item.Edition, CompletenessOf(item), KindOf(item.Kind), item.Format, null, PlatformOf(item.Platform), null,
        ServerRead: true);

    /// <summary>A bare item's completeness, by what it is: a tape or cartridge out of its box, or a disc without its case. Nothing is claimed for a packaged one, or when the format is not known.</summary>
    private static ItemCompleteness? CompletenessOf(ShelfReadItem item) => !item.Loose ? null : item.Format switch
    {
        ReleaseFormat.Vhs or ReleaseFormat.Betamax or ReleaseFormat.GameCartridge or ReleaseFormat.GameCard => ItemCompleteness.CartOnly,
        ReleaseFormat.Dvd or ReleaseFormat.Bluray or ReleaseFormat.UhdBluray or ReleaseFormat.Laserdisc or ReleaseFormat.GameDisc => ItemCompleteness.DiscOnly,
        _ => null,
    };

    private static string? PlatformOf(string platform) =>
        string.IsNullOrWhiteSpace(platform) ? null : PlatformNames.TryGetCanonical(platform, out var canonical) ? canonical : platform;

    private static WorkKind? KindOf(ShelfItemKind kind) => kind switch
    {
        ShelfItemKind.Book => WorkKind.Book,
        ShelfItemKind.Film => WorkKind.Film,
        ShelfItemKind.Tv => WorkKind.Tv,
        ShelfItemKind.Game => WorkKind.Game,
        _ => null,
    };
}
