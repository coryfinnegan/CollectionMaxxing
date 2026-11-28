using CollectionMaxxing.Domain.Items;
using CollectionMaxxing.Domain.Scanning;
using Microsoft.AspNetCore.Mvc;

namespace CollectionMaxxing.Api.Scanning;

/// <summary>
/// Body of <c>POST …/scan-sessions</c>. There are no modes: defaults only save typing at Review. <c>MediaHint</c> says what
/// is being scanned (mixed when missing) and <c>Channel</c> says where (home when missing; in a store, Review asks for each location later).
/// <c>AutoCommitTiers</c> says which tiers auto-add (none when missing, since #452; pre-cutover sessions never
/// auto-add whatever they carry, #489); <c>AutoCommitCopies</c> whether an exact-owned hit still adds another copy.
/// <c>UtcOffsetMinutes</c> is the phone's offset from UTC in minutes (−300 for US Central daylight time), from −720 to 840: the
/// server dates the items it adds for the session (a commit, an auto-add) by the day it gives. Without it (an older app) they get the UTC day.
/// </summary>
public sealed record CreateScanSessionRequest(
    Guid? DefaultLocationId = null,
    ItemStatus? DefaultStatus = null,
    ScanMediaHint? MediaHint = null,
    ScanChannel? Channel = null,
    IReadOnlyList<ScanTier>? AutoCommitTiers = null,
    bool AutoCommitCopies = false,
    int? UtcOffsetMinutes = null);

/// <summary>Query of <c>GET /api/v1/scan-sessions/{id}</c>: with <c>since</c>, only candidates after that sequence number.</summary>
public sealed record ScanSessionQuery([FromQuery(Name = "since")] int? Since = null);

public sealed record ScannedCode(string? Value = null, string? Symbology = null, int? Copies = null);

/// <summary>
/// Body of <c>POST …/barcodes</c>: up to 50 codes per call. Needs an <c>Idempotency-Key</c> header.
/// With <c>CandidateId</c> (Review's "Scan barcode", design §8(c)), the batch carries exactly one code and
/// upgrades that row in place instead of adding candidates.
/// </summary>
public sealed record BarcodeBatchRequest(IReadOnlyList<ScannedCode>? Codes = null, Guid? CandidateId = null);

/// <summary>
/// Where a read sits in its picture: <c>X</c>, <c>Y</c>, <c>Width</c> and <c>Height</c>, each a fraction of the picture from 0 to 1,
/// the origin at the top left (the phone's <c>Rect</c>). The width and height are above 0 and the box ends inside the picture. A box
/// is a hint and is never a reason to refuse a read: a value only just outside 0 to 1 (by 0.01) is moved into range, and a box that
/// is incomplete or further out than that is read as no box.
/// </summary>
public sealed record ItemBox(double? X = null, double? Y = null, double? Width = null, double? Height = null);

/// <summary>
/// One item the phone read in a photo. At most 16 KB. No image is ever sent. <c>Format</c> and <c>Year</c> are deliberate
/// additions to the original contract (SCAN-2a): without the format a VHS and a DVD of one film are indistinguishable.
/// <c>SegmentId</c> is the phone's own id for the segment the item belongs to, so the items of a multi-item snap stay linked (#338).
/// Every field is a claim to check against the catalogue, never a verdict: the server decides the match.
/// <c>ProductCode</c> is the code printed on a game cartridge or disc (<c>SNS-ADNE-USA</c>, <c>SLUS-00594</c>), at most 32
/// characters: when the server's table says it belongs to one game, the read is identified as that game (ADR-031).
/// <c>ProductCodes</c> (optional, at most 3) are the other codes the cover printed when the phone could not tell which was misread:
/// with several codes, the read is that game only when every code that names a game names the same one.
/// <c>Box</c> is where the read sits in the picture (optional): two reads of one release in one place are one item read twice,
/// in two places they are two items. Without a box (an older phone) two reads of one release are one item.
/// <c>Unconfirmed</c> (optional, false when left out) marks a read only the picture model made, at a place the Vision text engine found
/// nothing on a shelf shot: the catalogue may match it exactly, but nothing else saw it, so the server gives it commit tier T2 at most
/// (reviewed by the person, never auto-added). The candidates, their order and the verdict are not changed by it.
/// <c>Lines</c> (optional, an older phone sends none) are the lines of the spine's piece the Vision engine read, the one chosen as <c>Title</c>
/// among them: when the spine would otherwise be skipped, another line is asked, and what it finds is offered only if the release's author is printed on the same spine. At most 12 are kept, each cut to 500 characters.
/// </summary>
public sealed record IdentifyItem(
    string? LocalId = null,
    string? SegmentId = null,
    string? Text = null,
    string? Title = null,
    string? Creator = null,
    string? Edition = null,
    ItemCompleteness? Completeness = null,
    CollectionMaxxing.Domain.Catalog.WorkKind? Kind = null,
    CollectionMaxxing.Domain.Catalog.ReleaseFormat? Format = null,
    int? Year = null,
    string? Platform = null,
    Guid? LocalMatchReleaseId = null,
    string? ProductCode = null,
    ItemBox? Box = null,
    bool? Unconfirmed = null,
    IReadOnlyList<string>? Lines = null,
    IReadOnlyList<string>? ProductCodes = null);

/// <summary>
/// Body of <c>POST …/identify</c>: what the phone read from one photo (at most 120 items, 256 KB). <c>FellBackFrom</c> says why
/// the preferred engine wasn't used (a deliberate addition, SCAN-2a), or carries the classifier's reshoot signal (#344);
/// <c>ShotKind</c> says what the phone's framing said the shot was (#338); <c>Kind</c> is a shelf read unless the phone says
/// cover; <c>CandidateId</c> ties a cover read to the T2 row it was shot for, upgrading it in place (#344);
/// <c>ItemId</c> ties an edition-proof read to the library item it verifies, upgrading it in place (#346);
/// <c>PrintKind</c> is the kind this shelf's own print says it is a shelf of; the phone names it only when at least two
/// spines of the shelf print it. It speaks only when no read of the snap names that kind: then it lists releases of that kind
/// first for a read that names no kind of its own, and takes a kind it denies off a read, which changes how that read scores.
/// When a read names the kind, every read keeps its own kind and the print is left out. Idempotent per <c>SnapId</c>.
/// </summary>
public sealed record IdentifyRequest(
    Guid? SnapId = null,
    SnapTrigger? Trigger = null,
    ShotKind? ShotKind = null,
    ScanEngine? Engine = null,
    FallbackReason? FellBackFrom = null,
    IReadOnlyList<IdentifyItem>? Items = null,
    IdentifyKind? Kind = null,
    Guid? CandidateId = null,
    Guid? ItemId = null,
    CollectionMaxxing.Domain.Catalog.WorkKind? PrintKind = null);

/// <summary>A feature-print distance the phone computed between the item and a release's artwork.</summary>
public sealed record ReleaseDistance(Guid? ReleaseId = null, double? Distance = null);

/// <summary>Body of <c>POST …/candidates/{cid}:art</c>: the server re-scores the candidate with these distances.</summary>
public sealed record ArtDistancesRequest(IReadOnlyList<ReleaseDistance>? Distances = null);

/// <summary>
/// Body of <c>PATCH …/candidates/{cid}</c>: accept, reject, or choose an alternative release; change how many copies; or
/// correct the format, platform or edition (SCAN-1d). A blank <c>Edition</c> clears the correction.
/// </summary>
public sealed record DecideCandidateRequest(
    CandidateDecision? Decision = null,
    Guid? ReleaseId = null,
    int? Copies = null,
    CollectionMaxxing.Domain.Catalog.ReleaseFormat? Format = null,
    string? Platform = null,
    string? Edition = null);

/// <summary>What Review changes for one scanned item at commit; a field left out means "use the default".</summary>
public sealed record CommitOverrideRequest(
    Guid? CandidateId = null, Guid? LocationId = null, ItemStatus? Status = null, ItemCondition? Condition = null, int? Copies = null);

/// <summary>
/// Optional body of <c>POST …/commit</c> (SCAN-1d): <c>AddTo</c> is the location for every item, <c>Status</c> and
/// <c>Condition</c> apply to every item, and <c>Overrides</c> change single scanned items. Applied in the commit's own
/// transaction; with no body the commit is exactly what it was before.
/// <c>AcquiredOn</c> is the day the phone is in (YYYY-MM-DD): the day every new item is dated, in place of the day the session's
/// UTC offset gives. It can be at most one day past the server's UTC day.
/// </summary>
public sealed record CommitScanRequest(
    Guid? AddTo = null,
    ItemStatus? Status = null,
    ItemCondition? Condition = null,
    IReadOnlyList<CommitOverrideRequest>? Overrides = null,
    DateOnly? AcquiredOn = null);

/// <summary>
/// Body of <c>POST …/candidates/{cid}:search</c>: re-search with the user's own words. <c>ContextWorkIds</c> carries the
/// segment neighbours' works (#344): a ranking bias toward them, never a filter.
/// </summary>
public sealed record SearchCandidateRequest(string? Text = null, IReadOnlyList<Guid>? ContextWorkIds = null);

/// <summary>
/// Optional body of <c>POST …/auto-commit:undo</c>: which auto-add to take back. Missing undoes the most recent
/// standing auto-add of the session.
/// </summary>
public sealed record UndoAutoCommitRequest(Guid? CandidateId = null);

/// <summary>
/// Body of <c>POST …/provisionals</c> (#345): the T2 row to keep as unverified, and the uploaded segment crop to claim
/// as its visual anchor (null when the phone had no crop to send).
/// </summary>
public sealed record CreateProvisionalRequest(Guid? CandidateId = null, Guid? CropAssetId = null);

/// <summary>Body of <c>POST …/provisionals/{pid}:promote</c> (#345): keep the crop as the new item's cover (the default).</summary>
public sealed record PromoteProvisionalRequest(bool? KeepCrop = null);

/// <summary>Body of <c>POST …/provisionals/{pid}:resolve</c> (#345): the library item this kept row is.</summary>
public sealed record ResolveProvisionalRequest(Guid? ItemId = null);
