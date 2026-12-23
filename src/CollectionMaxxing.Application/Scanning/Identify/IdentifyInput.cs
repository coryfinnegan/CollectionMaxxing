using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CollectionMaxxing.Application.Common;
using CollectionMaxxing.Application.GameSerials;
using CollectionMaxxing.Domain.Catalog;
using CollectionMaxxing.Domain.Catalog.Matching;
using CollectionMaxxing.Domain.Common;
using CollectionMaxxing.Domain.Items;
using CollectionMaxxing.Domain.Scanning;

namespace CollectionMaxxing.Application.Scanning.Identify;

/// <summary>
/// One item as the phone sent it (the API maps its request to this). Nothing here is an image. <c>Box</c> is where the read sits in
/// the picture (x, y, width, height, each 0 to 1, origin top left); an older phone, or a read with no position, sends none. A box
/// is a hint: one that cannot be used (see <see cref="ReadBoxInput.Clamped"/>) is the same as none and never refuses the read.
/// <c>Unconfirmed</c> marks a shelf read only the picture model made, at a place the Vision text engine found nothing: it is matched like
/// any read, but its commit tier is T2 at most, so nothing adds it by itself (<see cref="CandidateResolver"/>).
/// <c>ServerRead</c> marks a read the server's own shelf reader made (<c>ServerReadInput.ReadOf</c>), never one the API maps from a request:
/// its title is the reader's whole answer, not a line of print (<see cref="ReadFacts.ServerRead"/>).
/// </summary>
public sealed record IdentifyItemInput(
    string? LocalId,
    string? SegmentId,
    string? Text,
    string? Title,
    string? Creator,
    string? Edition,
    ItemCompleteness? Completeness,
    WorkKind? Kind,
    ReleaseFormat? Format,
    int? Year,
    string? Platform,
    Guid? LocalMatchReleaseId,
    string? ProductCode = null,
    ReadBoxInput? Box = null,
    bool Unconfirmed = false,
    IReadOnlyList<string>? Lines = null,
    bool ServerRead = false,
    IReadOnlyList<string>? ProductCodes = null);

/// <summary>
/// What the phone read from one photo. <c>Kind</c> is a shelf read unless the phone says cover; <c>BoundCandidateId</c> ties
/// a cover read to the T2 row it was shot for (design §8(b)), which is then upgraded in place instead of adding candidates;
/// <c>BoundItemId</c> ties an edition-proof read to the library item it verifies (design §11), which is upgraded in place
/// on a match and never touched otherwise. <c>PrintKind</c> is the kind the shelf's own print says it is a shelf of (the phone's
/// <c>shelfKind.ts</c>), which the phone names only when at least two spines of the shelf print it: a snap-wide hint for
/// <see cref="KindContext"/>, which lets it speak only when no read names that kind. It is never a filter.
/// </summary>
public sealed record IdentifyInput(
    Guid? SnapId,
    SnapTrigger? Trigger,
    ScanEngine? Engine,
    FallbackReason? FellBackFrom,
    IReadOnlyList<IdentifyItemInput>? Items,
    ShotKind? ShotKind = null,
    IdentifyKind Kind = IdentifyKind.Shelf,
    Guid? BoundCandidateId = null,
    Guid? BoundItemId = null,
    WorkKind? PrintKind = null);

public static class IdentifyErrors
{
    public static readonly DomainError SnapInUse =
        new(ErrorKind.Conflict, "scan.snap_in_use", "That snapId was already used. Send a new snapId for a new picture.");
}

/// <summary>An item after cleaning: the facts to ground, the phone's claim about a known release, the profile chosen for it, where it sits (null when the phone said nothing), and whether only the picture model saw it.</summary>
internal sealed record CleanItem(
    string? LocalId, string? SegmentId, ReadFacts Facts, Guid? LocalMatchReleaseId, ScoringProfileKind Profile, ReadBox? Box = null, bool Unconfirmed = false);

/// <summary>Validates and cleans what the phone sent: limits, control characters, lengths.</summary>
internal static class IdentifyCleaning
{
    /// <summary>
    /// The most items one picture may carry. A real shelf here has 46 books, and the Vision engine reads one item per spine, so 40
    /// refused a whole shelf. The size of a request does not grow with it: the providers are asked within one budget
    /// (<c>ScanningOptions.ResolveBudget</c>), and an item the budget runs out on is Pending and finished by the background job.
    /// </summary>
    public const int MaxItems = 120;
    public const int MaxItemBytes = 16 * 1024;
    public const int MaxTextLength = 2000;
    public const int MaxFieldLength = 500;
    public const int MaxLocalIdLength = 100;
    public const int MaxSegmentIdLength = 100;
    public const int MaxPlatformLength = 100;
    private const int MinYear = 1000;
    private const int MaxYear = 2200;

    public static DomainError? Validate(IdentifyInput input)
    {
        if (input.SnapId is not { } snap || snap == Guid.Empty)
        {
            return ScanningErrors.Invalid("scan.snap_id_required", "Send a snapId for this picture.", "snapId");
        }

        if (input.Trigger is null)
        {
            return ScanningErrors.Invalid("scan.trigger_required", "Send the trigger: auto, shutter or import.", "trigger");
        }

        if (input.Engine is null)
        {
            return ScanningErrors.Invalid("scan.engine_required", "Send the engine that read the picture.", "engine");
        }

        // A picture the phone read no words on still makes its snap, with no rows: the server's reader reads it (:read-shelf).
        var wordless = input is
        {
            Items.Count: 0,
            ShotKind: Domain.Scanning.ShotKind.SingleCover or Domain.Scanning.ShotKind.LooseItem or Domain.Scanning.ShotKind.ShelfSegment,
            BoundCandidateId: null,
            BoundItemId: null,
        };
        if (input.Items is not { Count: > 0 } && !wordless)
        {
            return ScanningErrors.Invalid("scan.items_required", "Send at least one item.", "items");
        }

        if (input.Items!.Count > MaxItems)
        {
            return ScanningErrors.Invalid("scan.too_many_items", $"Send at most {MaxItems} items at a time.", "items");
        }

        if (input is { BoundCandidateId: not null, BoundItemId: not null })
        {
            return ScanningErrors.Invalid(
                "scan.bound_one_row", "A read belongs to one row: send a candidate or an item, not both.", "itemId");
        }

        if (input.BoundCandidateId is not null)
        {
            if (input.Kind != IdentifyKind.Cover)
            {
                return ScanningErrors.Invalid(
                    "scan.bound_cover_kind", "A read bound to a scanned item is a cover read: send kind cover.", "kind");
            }

            if (input.Items.Count != 1)
            {
                return ScanningErrors.Invalid(
                    "scan.bound_single_item", "A cover bound to a scanned item carries exactly one item.", "items");
            }
        }

        if (input.BoundItemId is not null)
        {
            if (input.Kind != IdentifyKind.EditionProof)
            {
                return ScanningErrors.Invalid(
                    "scan.bound_proof_kind", "A read bound to a library item is an edition proof: send kind edition_proof.", "kind");
            }

            if (input.Items.Count != 1)
            {
                return ScanningErrors.Invalid(
                    "scan.proof_single_item", "An edition proof carries exactly one item.", "items");
            }
        }

        if (input is { BoundItemId: null, Kind: IdentifyKind.EditionProof })
        {
            return ScanningErrors.Invalid(
                "scan.proof_item_required", "An edition proof is bound to a library item: send its itemId.", "itemId");
        }

        for (var i = 0; i < input.Items.Count; i++)
        {
            if (input.Items[i] is not { } item)
            {
                return ScanningErrors.Invalid("scan.item_invalid", "An item was empty.", $"items[{i}]");
            }

            if (SizeOf(item) > MaxItemBytes)
            {
                return ScanningErrors.Invalid("scan.item_too_large", $"An item can be at most {MaxItemBytes / 1024} KB of text.", $"items[{i}]");
            }

            if (!string.IsNullOrWhiteSpace(item.ProductCode) && !ProductCode.IsAcceptable(item.ProductCode))
            {
                return ScanningErrors.Invalid(
                    "scan.product_code_invalid",
                    $"A product code is at most {ProductCode.MaxInputLength} characters, shaped like SNS-ADNE-USA or SLUS-00594.",
                    $"items[{i}].productCode");
            }

            if (item.ProductCodes is { } alternatives
                && (alternatives.Count > ProductCode.MaxAlternatives || alternatives.Any(code => !ProductCode.IsAcceptable(code))))
            {
                return ScanningErrors.Invalid(
                    "scan.product_code_invalid",
                    $"At most {ProductCode.MaxAlternatives} other product codes, each at most {ProductCode.MaxInputLength} characters, shaped like SNS-ADNE-USA or SLUS-00594.",
                    $"items[{i}].productCodes");
            }
        }

        return null;
    }

    private static int SizeOf(IdentifyItemInput item) =>
        new[] { item.LocalId, item.SegmentId, item.Text, item.Title, item.Creator, item.Edition, item.Platform, item.ProductCode }
            .Sum(value => value is null ? 0 : Encoding.UTF8.GetByteCount(value))
        + (item.Lines?.Sum(line => line is null ? 0 : Encoding.UTF8.GetByteCount(line)) ?? 0)
        + (item.ProductCodes?.Sum(code => code is null ? 0 : Encoding.UTF8.GetByteCount(code)) ?? 0);

    /// <summary>
    /// Cleans the items of one snap, and tells each read that names no kind what kind the snap is of (<see cref="KindContext"/>): what
    /// the shelf's own print said (<paramref name="printKind"/>) when no read of the snap names that kind, else the kind the rest of
    /// the snap agreed on, else the print's kind when the reads that name a kind split and one names it. When the print speaks, a read whose own kind it denies loses that kind
    /// (<see cref="WithoutKindsThePrintDenies"/>), which changes how that read scores. The eval grounder cleans through here too, so the
    /// live path and the eval run treat a shelf's reads by one rule. A print kind belongs to a shelf: on a single cover or an edition
    /// proof the read's own kind already carries what that one item's print said, so this ignores it. <paramref name="snapKinds"/> are the
    /// kinds of the snap's other reads, which are not cleaned here (the eval cleans Vision's reads alone, and the picture model's reads of the
    /// same snap are beside them on /identify): they count where the print speaks and the snap's kind is decided, and add no read and take
    /// no kind off any read. Every read that names no platform is also told the platforms the snap's shot prints on a line of its own
    /// (<see cref="PrintedPlatforms"/>, with <paramref name="snapPlatforms"/> from the other reads the same way).
    /// </summary>
    public static List<CleanItem> Clean(
        IReadOnlyList<IdentifyItemInput> items,
        IdentifyKind kind = IdentifyKind.Shelf,
        IGameSerialLookup? serials = null,
        WorkKind? printKind = null,
        IReadOnlyList<WorkKind?>? snapKinds = null,
        IReadOnlyCollection<string>? snapPlatforms = null) =>
        WithSnapPlatforms(
            WithSnapKind(CleanEach(items, kind, serials), kind is IdentifyKind.Shelf ? printKind : null, snapKinds ?? []), items, snapPlatforms ?? []);

    /// <summary>
    /// The platforms a shot prints: the canonical name of every line, of every item, that as a whole line is a platform's name
    /// ("PlayStation.2" is PS2), sorted. It reads the raw lines the phone sent, which a cover read has as well as a spine read, and never a
    /// read's own platform field (the picture model's guess) nor a platform named inside a longer line ("PlayStation 2 Secret Codes").
    /// </summary>
    public static IReadOnlyList<string> PrintedPlatforms(IEnumerable<IdentifyItemInput> items) =>
    [
        .. items
            .SelectMany(item => item.Lines ?? [])
            .Select(line => PlatformNames.TryGetCanonical(line, out var canonical) ? canonical : null)
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal),
    ];

    /// <summary>
    /// Tells every read that names no platform which platforms the snap's shot prints (<see cref="ReadFacts.PlatformContext"/>): those its
    /// own items print and <paramref name="snapPlatforms"/>, the ones the snap's other reads print that are not cleaned here (the eval cleans
    /// each engine's reads alone). A read that names its platform is told nothing.
    /// </summary>
    private static List<CleanItem> WithSnapPlatforms(List<CleanItem> cleaned, IReadOnlyList<IdentifyItemInput> items, IReadOnlyCollection<string> snapPlatforms)
    {
        var printed = string.Join('|', PrintedPlatforms(items).Concat(snapPlatforms).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
        return printed.Length == 0
            ? cleaned
            : [.. cleaned.Select(c => string.IsNullOrWhiteSpace(c.Facts.Platform) ? c with { Facts = c.Facts with { PlatformContext = printed } } : c)];
    }

    private static List<CleanItem> WithSnapKind(List<CleanItem> cleaned, WorkKind? printKind, IReadOnlyList<WorkKind?> snapKinds)
    {
        // Whether the print speaks is settled on the kinds the reads came with, before any is taken off a read.
        var speaking = KindContext.PrintThatSpeaks(printKind, cleaned.Select(c => c.Facts.Kind).Concat(snapKinds));
        var reads = WithoutKindsThePrintDenies(cleaned, speaking);
        // The snap's kind is settled on the raw print: the print when it speaks, else the reads' majority, else (over a split that
        // names the print's kind) the print. Only a print that speaks takes a kind off a read.
        return KindContext.Of(printKind, reads.Select(c => c.Facts.Kind).Concat(snapKinds)) is { } snapKind
            ? [.. reads.Select(c => c.Facts.Kind is null ? c with { Facts = c.Facts with { KindContext = snapKind } } : c)]
            : reads;
    }

    /// <summary>
    /// The reads with a kind the shelf's print denies taken off them, when the print speaks: no read of the snap names the printed
    /// kind, so the engines have not told that kind apart on this shelf. The print is then better evidence of what the shelf holds than
    /// a kind an engine guessed for one spine from the picture: the picture model called every tape on one shelf a book, and the
    /// scanner lends that guess to the Vision read of the same spine before it sends the snap, so without this the print would never
    /// reach the read it is about. Such a read loses its kind, so the type term no longer counts for it and every provider is asked. A
    /// title-only read that its own kind used to put first can now tie with a release of another kind, and the snap's printed kind
    /// decides between them. That changes how the read scores, which is why the phone names the print only when two spines of the
    /// shelf print it, and why a single read of the printed kind keeps every read as it is, even over a split (the print then only
    /// names the snap's kind, in <see cref="KindContext.Of"/>). A book on a shelf of tapes is still found
    /// as a book. A read a product code identified is left alone: that kind came from the serial table, not from a guess.
    /// </summary>
    private static List<CleanItem> WithoutKindsThePrintDenies(List<CleanItem> cleaned, WorkKind? speakingKind)
    {
        if (speakingKind is not { } printed)
        {
            return cleaned;
        }

        return
        [
            .. cleaned.Select(c =>
                c.Facts is { Kind: { } kind, ProductCode: null } && kind != WorkKind.Other && !KindContext.InFamily(kind, printed)
                    ? c with { Facts = c.Facts with { Kind = null } }
                    : c),
        ];
    }

    private static List<CleanItem> CleanEach(IReadOnlyList<IdentifyItemInput> items, IdentifyKind kind, IGameSerialLookup? serials) =>
        items.Select(item =>
        {
            var read = new ReadFacts(
                Text(item.Title, MaxFieldLength),
                Text(item.Text, MaxTextLength),
                Text(item.Creator, MaxFieldLength),
                Text(item.Edition, MaxFieldLength),
                item.Completeness,
                item.Kind,
                item.Format,
                item.Year is >= MinYear and <= MaxYear ? item.Year : null,
                Text(item.Platform, MaxPlatformLength))
            {
                ServerRead = item.ServerRead,
            };

            // A product code that names exactly one game identifies the read (ADR-031); the title and platform it gives are the
            // table's, so they go in before the sanitiser, which then treats the read as the game it now is.
            if (serials is not null)
            {
                read = ProductCodeReads.Resolve(read, item.ProductCode, serials, item.ProductCodes);
            }

            // What the model put in a field that cannot hold it is dropped before anything scores or stores it.
            var facts = ReadSanitizer.Sanitize(read);
            var profile = ScoringProfileSelector.Choose(facts.Completeness, facts.Kind, facts.Format, items.Count, kind is IdentifyKind.Cover or IdentifyKind.EditionProof);

            // The author line as the phone sent it is kept on a spine read only: when the spine finds nothing, the sanitiser's verdict on
            // that line is not the last word (it drops a line with "the" in it, and a real title is often sent as the creator), and the
            // read is asked once more with it as the title (CreatorSwap). Any other read has no use for it, so it is not part of its value.
            if (profile == ScoringProfileKind.ShelfSpine && facts.ProductCode is null)
            {
                facts = facts with { CreatorAsRead = read.Creator, Lines = SpineLines.Clean(item.Lines) };
            }

            return new CleanItem(
                Text(item.LocalId, MaxLocalIdLength), Text(item.SegmentId, MaxSegmentIdLength), facts, item.LocalMatchReleaseId, profile, item.Box?.Clamped(),
                item.Unconfirmed);
        }).ToList();

    /// <summary>Strips control and invisible formatting characters (a newline or tab becomes a space), trims, and cuts to length. Empty becomes null.</summary>
    public static string? Text(string? value, int maxLength)
    {
        if (value is null)
        {
            return null;
        }

        var builder = new StringBuilder(Math.Min(value.Length, maxLength));
        foreach (var c in value)
        {
            if (c is '\n' or '\r' or '\t')
            {
                builder.Append(' ');
            }
            else if (!char.IsControl(c) && CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.Format)
            {
                builder.Append(c);
            }

            if (builder.Length > maxLength)
            {
                break;
            }
        }

        var cleaned = builder.ToString().Trim();
        if (cleaned.Length > maxLength)
        {
            cleaned = cleaned[..maxLength];
            if (char.IsHighSurrogate(cleaned[^1]))
            {
                cleaned = cleaned[..^1];
            }
        }

        return cleaned.Length == 0 ? null : cleaned;
    }
}

/// <summary>
/// What is kept of a read in the candidate's <c>inferred</c> column, so the card can show chips and the background job can ask
/// again without the phone. Camel-cased, enums as their API text, empty fields left out.
/// </summary>
public sealed record StoredRead
{
    public string? Title { get; init; }

    public string? Creator { get; init; }

    /// <summary>
    /// The author line as the phone sent it, on a spine read, written only when the sanitiser did not keep it as <see cref="Creator"/>
    /// (it drops a line with "the" in it, and a real title is often sent as the creator). The background job asks the read again, with
    /// this as the title when nothing was found (<see cref="CreatorSwap"/>); where the creator survived cleaning it is the creator, so
    /// nothing is stored twice and a read whose creator was kept is stored (and answered to the phone) as it always was.
    /// </summary>
    public string? CreatorAsRead { get; init; }

    public string? Edition { get; init; }

    public string? Completeness { get; init; }

    public string? Kind { get; init; }

    public string? Format { get; init; }

    public int? Year { get; init; }

    public string? Platform { get; init; }

    /// <summary>The product code that decided the title (ADR-031); with <see cref="ReadAs"/>, the words the read had before.</summary>
    public string? ProductCode { get; init; }

    public string? ReadAs { get; init; }

    public string? Profile { get; init; }

    /// <summary>
    /// True when only the picture model saw the read, at a place Vision found nothing. Kept in the read (a jsonb column, so no schema
    /// change) because the commit tier is decided again after the first answer: by the background job, and after the artwork re-score.
    /// Written only when true.
    /// </summary>
    public bool? Unconfirmed { get; init; }

    /// <summary>
    /// The kind the snap was of (<see cref="KindContext"/>), on a read that named none of its own. Kept in the read, the same jsonb
    /// column, because a read the providers ran out of time for is asked again later: the background job must order its releases the
    /// way the request would have, and the snap's own print is not in any read's kind for the job to find again.
    /// </summary>
    public string? SnapKind { get; init; }

    /// <summary>
    /// The platforms the snap's shot printed (<see cref="ReadFacts.PlatformContext"/>), on a read that named no platform. Kept in the read, the
    /// same jsonb column, for the same reason as <see cref="SnapKind"/>: the background job asks a pending read again as the request would have.
    /// </summary>
    public string? SnapPlatforms { get; init; }

    /// <summary>
    /// The lines of a spine's piece, newline-joined (<see cref="ReadFacts.Lines"/>). Kept for the same reason as <see cref="CreatorAsRead"/>: a read the
    /// providers ran out of time for is asked again by the background job, whose ladder ends with the other lines of the spine. Written only on a spine read that has some.
    /// </summary>
    public string? Lines { get; init; }

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string Serialize(ReadFacts facts, ScoringProfileKind profile, bool unconfirmed = false) => JsonSerializer.Serialize(
        new StoredRead
        {
            Title = facts.Title,
            Creator = facts.Creator,
            CreatorAsRead = facts.CreatorAsRead == facts.Creator ? null : facts.CreatorAsRead,
            Edition = facts.Edition,
            Completeness = facts.Completeness is { } completeness ? EnumText.ToText(completeness) : null,
            Kind = facts.Kind is { } kind ? EnumText.ToText(kind) : null,
            Format = facts.Format is { } format ? EnumText.ToText(format) : null,
            Year = facts.Year,
            Platform = facts.Platform,
            ProductCode = facts.ProductCode,
            ReadAs = facts.ReadAs,
            Profile = profile.ToString(),
            Unconfirmed = unconfirmed ? true : null,
            SnapKind = facts.KindContext is { } snapKind ? EnumText.ToText(snapKind) : null,
            SnapPlatforms = facts.PlatformContext,
            Lines = facts.Lines,
        },
        Options);

    /// <summary>The read and the profile that were stored on a candidate; a candidate without them reads as just its text.</summary>
    public static (ReadFacts Facts, ScoringProfileKind Profile) From(ScanCandidate candidate)
    {
        var stored = ReadStored(candidate.InferredJson);
        var profile = Enum.TryParse<ScoringProfileKind>(stored?.Profile, out var kind) ? kind : ScoringProfileKind.Cover;
        var facts = new ReadFacts(
            stored?.Title,
            candidate.VisibleText,
            stored?.Creator,
            stored?.Edition,
            EnumText.ParseOrNull<ItemCompleteness>(stored?.Completeness),
            EnumText.ParseOrNull<WorkKind>(stored?.Kind),
            EnumText.ParseOrNull<ReleaseFormat>(stored?.Format),
            stored?.Year,
            stored?.Platform,
            stored?.ProductCode,
            stored?.ReadAs,
            EnumText.ParseOrNull<WorkKind>(stored?.SnapKind),
            profile == ScoringProfileKind.ShelfSpine ? stored?.CreatorAsRead ?? stored?.Creator : null,
            profile == ScoringProfileKind.ShelfSpine ? stored?.Lines : null,
            stored?.SnapPlatforms);
        return (facts, profile);
    }

    /// <summary>Whether a stored read was marked unconfirmed (false when it was not, or cannot be read).</summary>
    public static bool IsUnconfirmed(string? inferredJson) => ReadStored(inferredJson)?.Unconfirmed == true;

    /// <summary>The kind a stored read named, or null when it named none (or the read cannot be read).</summary>
    public static WorkKind? KindOf(string? inferredJson) => EnumText.ParseOrNull<WorkKind>(ReadStored(inferredJson)?.Kind);

    private static StoredRead? ReadStored(string? inferredJson)
    {
        if (string.IsNullOrWhiteSpace(inferredJson))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<StoredRead>(inferredJson, Options);
        }
        catch (JsonException)
        {
            return null; // Unreadable: fall back to the text alone.
        }
    }
}
