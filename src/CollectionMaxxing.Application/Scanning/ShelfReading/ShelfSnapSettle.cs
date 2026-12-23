using CollectionMaxxing.Application.Common;
using CollectionMaxxing.Application.Scanning.Identify;
using CollectionMaxxing.Domain.Catalog;
using CollectionMaxxing.Domain.Catalog.Matching;
using CollectionMaxxing.Domain.Scanning;
using Microsoft.EntityFrameworkCore;

namespace CollectionMaxxing.Application.Scanning.ShelfReading;

/// <summary>
/// How a snap is settled once the server has read it: <see cref="PcShelfUpgrade"/> over the snap's rows (<see cref="Settle"/>). Both
/// <see cref="ReadShelfSnap"/> (the server's read arriving) and the resolve job (a phone row answering after it,
/// <see cref="SettleAgainAsync"/>) ask it, so a phone row ends the same whether the catalogue answered it inside identify's budget or
/// the job answered it later.
/// </summary>
internal static class ShelfSnapSettle
{
    /// <summary>What the read does to the snap: the server's rows to add, and the phone's rows that become server skips.</summary>
    internal sealed record Settled(
        List<ScanCandidate> Added,
        List<ScanCandidate> LeftOut,
        IReadOnlyDictionary<ScanCandidate, Place>? Places = null,
        IReadOnlyList<(ScanCandidate Server, ScanCandidate Phone)>? StandsIn = null,
        IReadOnlyDictionary<ScanCandidate, string>? Reasons = null,
        IReadOnlyList<ScanCandidate>? Unskip = null,
        IReadOnlyList<ScanCandidate>? PutAway = null);

    /// <summary>Where an added server row sits on the photo (#835): the phone's segment id, and the phone row whose box it takes (null: none agrees).</summary>
    internal sealed record Place(string? SegmentId, ScanCandidate? BoxFrom);

    /// <summary>The trace step that says why a phone row the settle keeps stands (<see cref="Reasons"/>).</summary>
    internal const string StepName = "shelf_settle";

    /// <summary>
    /// The outcome of the <see cref="StepName"/> trace step a phone row carries when a late settle skipped it as the repeat of a server row (the
    /// server row stands, with the row's box): such a row is the server's skip, told apart from a repeat the reading made (one book in one place),
    /// and a later settle may stand it again when the rule keeps it as a copy.
    /// </summary>
    internal const string FoldedOutcome = "folded";

    /// <summary>The ways a kept phone row can stand, as the outcome of its <see cref="StepName"/> trace step.</summary>
    internal static class Reasons
    {
        /// <summary>The rule keeps it: it names something the server did not read.</summary>
        public const string NamesNew = "names_new";

        /// <summary>It stands in for a server read of the same release (the server's row is not added again, or is the one skipped).</summary>
        public const string StandsIn = "stands_in";

        /// <summary>The rule would leave it out, but the person acted on it, so the server leaves it as it is.</summary>
        public const string ActedOn = "acted_on";

        /// <summary>It has no answer yet, so there is nothing to judge.</summary>
        public const string Pending = "pending";

        /// <summary>The server named no release: no evidence against the phone's rows, so they all stand.</summary>
        public const string PhoneStands = "phone_stands";
    }

    /// <summary>
    /// <see cref="PcShelfUpgrade"/> over the snap. The phone's rows are told apart by how identify stored them: a row whose read is
    /// marked unconfirmed is one only the phone's model read (M: the phone marks a model read Vision has nothing at; identify clears
    /// the mark where the two engines read the same release at one place); every other picture row is Vision's (V). A row identify
    /// skipped (a repeat, a lost place, a fragment, an unfound spine) is a skipped read, which the rule never sees, as in the eval.
    /// A server row whose release a phone row already has is not added again: that row is the row (a Vision row is confirmed already;
    /// a model row stays unconfirmed, as the server row would have been). A phone row the rule leaves out (a Vision row it does not
    /// keep, a model row) becomes a server skip, but only while it is the server's to change: still undecided or as the server
    /// decided it, not edited, not added, not kept as a provisional record, and answered (a row still Pending has no release to judge).
    /// <paramref name="folded"/> (a late settle only) are the phone rows an earlier settle skipped as the repeat of a server row: they are
    /// judged with the rest, as they would have been had they stood, and the ones the rule now keeps as a copy of a server read's release
    /// are <see cref="Settled.Unskip"/>.
    /// </summary>
    internal static Settled Settle(
        List<ScanCandidate> server,
        List<ReadFacts> serverFacts,
        List<ScanCandidate> phone,
        IReadOnlyDictionary<Guid, WorkKind> kinds,
        IReadOnlySet<Guid> picked,
        IReadOnlySet<ScanCandidate>? folded = null)
    {
        var standing = phone.Where(row => !SkippedByTheReading(row) || folded?.Contains(row) == true).ToList();
        var vision = standing.Where(row => !StoredRead.IsUnconfirmed(row.InferredJson)).ToList();
        var model = standing.Where(row => StoredRead.IsUnconfirmed(row.InferredJson)).ToList();
        var serverReads = server.Select((row, i) => ShelfReadOf(row, serverFacts[i], kinds)).ToList();
        var visionReads = vision.Select(row => ShelfReadOf(row, StoredRead.From(row).Facts, kinds)).ToList();
        var modelReads = model.Select(row => ShelfReadOf(row, StoredRead.From(row).Facts, kinds)).ToList();
        var decision = PcShelfUpgrade.Decide(serverReads, visionReads);

        var added = new List<ScanCandidate>();
        var pairs = new List<(ScanCandidate Server, ScanCandidate Phone)>();
        var standsIn = new HashSet<ScanCandidate>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < server.Count; i++)
        {
            // The row the phone already has for this release, Vision's first: the server's row is not shown twice.
            var key = serverReads[i].Release;
            // A Vision row kept as another copy of this release (R2) is not the server's stand-in: the server's find is the copy it read.
            var same = key is null ? null
                : vision.Where((_, j) => visionReads[j].Release == key && !decision.VisionKept[j]).FirstOrDefault()
                    ?? vision.Where((_, j) => visionReads[j].Release == key).FirstOrDefault()
                    ?? model.Where((_, j) => modelReads[j].Release == key).FirstOrDefault();
            if (same is not null && model.Contains(same) && (TheServersToChange(same, picked) || LeftOutByTheServer(same)))
            {
                // D4: the phone model's row (no box of its own, mostly) is not the stand-in when a boxed Vision row the rule left out is the same item:
                // that row is the card, with its box, and the model row is left out (it already is, in a later settle). A model row the person acted on stays the stand-in.
                same = vision.Where((row, j) => !decision.VisionKept[j] && visionReads[j].Box is not null && PcShelfUpgrade.SameItem(serverReads[i], visionReads[j]))
                    .FirstOrDefault() ?? same;
            }

            if (same is null)
            {
                added.Add(server[i]); // unconfirmed: had a Vision row named its release, that row would be the row
            }
            else
            {
                standsIn.Add(same);
                pairs.Add((server[i], same));
            }
        }

        if (decision.PhoneStands)
        {
            // the server named no release: no evidence against the phone's rows
            return new Settled(
                added, [], PlacesOf(added, server, serverReads, phone, [], kinds, lend: false), pairs,
                ReasonsOf(vision, visionReads, model, decision, standsIn, []));
        }

        var leftOut = vision.Where((row, j) => !decision.VisionKept[j] && !standsIn.Contains(row) && TheServersToChange(row, picked))
            .Concat(model.Where(row => !standsIn.Contains(row) && TheServersToChange(row, picked)))
            .OrderBy(row => row.Seq)
            .ToList();
        var unskip = vision.Where((row, j) => folded?.Contains(row) == true && decision.VisionKept[j] && visionReads[j].Release is { } key && serverReads.Any(read => read.Release == key))
            .ToList();
        return new Settled(
            added, leftOut, PlacesOf(added, server, serverReads, phone, leftOut, kinds, lend: true, unskip), pairs,
            ReasonsOf(vision, visionReads, model, decision, standsIn, leftOut), unskip);
    }

    /// <summary>A snap of one item: its server read is settled by <see cref="SettleCover"/>, never by the shelf's rule.</summary>
    internal static bool IsCover(ScanSnap snap) => snap.ShotKind is ShotKind.SingleCover or ShotKind.LooseItem;

    /// <summary>
    /// <see cref="PcShelfUpgrade.DecideCover"/> over a cover snap, which holds at most one server row. When that row names a release it is the snap's row:
    /// every other picture row becomes a server skip while it is the server's to change, except one naming the same release, which stands in for it.
    /// When it names none, or a phone row a printed code identified names another one, the phone's rows stand and the server row is put away (<see cref="Settled.PutAway"/>: saved skipped, so the person sees one
    /// card); one still Pending is left to show until the job answers it, and one with no phone row to stand beside is the card.
    /// </summary>
    internal static Settled SettleCover(
        List<ScanCandidate> server,
        List<ReadFacts> serverFacts,
        List<ScanCandidate> phone,
        IReadOnlySet<Guid> picked,
        IReadOnlySet<ScanCandidate>? folded = null)
    {
        if (server.Count == 0)
        {
            return new Settled([], []);
        }

        var row = server[0];
        var kinds = new Dictionary<Guid, WorkKind>();
        var standing = phone.Where(p => !SkippedByTheReading(p) || folded?.Contains(p) == true).ToList();
        // A row the person rejected is no evidence, whatever identified it.
        var reads = standing.Select(p => ShelfReadOf(p, StoredRead.From(p).Facts, kinds)).Select((read, i) => RejectedByAPerson(standing[i]) ? read with { FromCode = false } : read).ToList();
        var serverRead = ShelfReadOf(row, serverFacts[0], kinds);
        var decision = PcShelfUpgrade.DecideCover(serverRead, reads);
        var segment = phone.Select(p => p.SegmentId).FirstOrDefault(id => id is not null);
        var reasons = new Dictionary<ScanCandidate, string>(ReferenceEqualityComparer.Instance);

        if (decision.PhoneStands)
        {
            foreach (var other in standing.Where(p => !IsSkipped(p)))
            {
                reasons[other] = other.Resolution == CandidateResolution.Pending ? Reasons.Pending : Reasons.PhoneStands;
            }

            var putAway = row.Resolution != CandidateResolution.Pending && standing.Count > 0;
            return new Settled(
                putAway ? [] : [row], [],
                new Dictionary<ScanCandidate, Place>(ReferenceEqualityComparer.Instance) { [row] = new Place(segment, null) },
                Reasons: reasons, PutAway: putAway ? [row] : []);
        }

        // The row the phone already has for this release: one that stands now before one folded away earlier, a confirmed read before the model's alone.
        var same = standing.Where((_, i) => reads[i].Release == serverRead.Release)
            .OrderBy(p => folded?.Contains(p) == true)
            .ThenBy(p => StoredRead.IsUnconfirmed(p.InferredJson))
            .ThenBy(p => p.Seq)
            .FirstOrDefault();
        var leftOut = standing.Where(p => !ReferenceEquals(p, same) && TheServersToChange(p, picked)).OrderBy(p => p.Seq).ToList();
        foreach (var other in standing.Where(p => !leftOut.Contains(p) && !IsSkipped(p)))
        {
            reasons[other] = other.Resolution == CandidateResolution.Pending ? Reasons.Pending
                : ReferenceEquals(other, same) ? Reasons.StandsIn
                : Reasons.ActedOn;
        }

        // There is one item, so the box of a row that is going away is the server row's place.
        var held = standing.Where(p => !leftOut.Contains(p)).Select(BoxOf).OfType<ReadBox>().ToList();
        var donor = leftOut.FirstOrDefault(p => BoxOf(p) is { } box && !HeldByAStandingRow(box, held));
        return new Settled(
            same is null ? [row] : [], leftOut,
            new Dictionary<ScanCandidate, Place>(ReferenceEqualityComparer.Instance) { [row] = new Place(donor?.SegmentId ?? segment, donor) },
            same is null ? [] : [(row, same)],
            reasons);
    }

    /// <summary>Why each phone row the settle keeps stands (<see cref="Reasons"/>). A row already skipped, and a row the settle leaves out, has none.</summary>
    private static Dictionary<ScanCandidate, string> ReasonsOf(
        List<ScanCandidate> vision,
        List<PcShelfUpgrade.ShelfRead> visionReads,
        List<ScanCandidate> model,
        PcShelfUpgrade.Decision decision,
        HashSet<ScanCandidate> standsIn,
        List<ScanCandidate> leftOut)
    {
        var going = new HashSet<ScanCandidate>(leftOut, ReferenceEqualityComparer.Instance);
        var reasons = new Dictionary<ScanCandidate, string>(ReferenceEqualityComparer.Instance);
        string? ReasonOf(ScanCandidate row, bool kept)
        {
            if (going.Contains(row) || IsSkipped(row))
            {
                return null;
            }

            return row.Resolution == CandidateResolution.Pending ? Reasons.Pending
                : standsIn.Contains(row) ? Reasons.StandsIn
                : decision.PhoneStands ? Reasons.PhoneStands
                : kept ? Reasons.NamesNew
                : Reasons.ActedOn;
        }

        for (var j = 0; j < vision.Count; j++)
        {
            if (ReasonOf(vision[j], decision.VisionKept[j]) is { } reason)
            {
                reasons[vision[j]] = reason;
            }
        }

        foreach (var row in model)
        {
            if (ReasonOf(row, kept: false) is { } reason)
            {
                reasons[row] = reason;
            }
        }

        return reasons;
    }

    /// <summary>
    /// The place of each server row that is added (<see cref="PcShelfUpgrade.PlacesOf"/>). A box may only be lent by a phone read that
    /// will not keep showing after this read: a row this read leaves out (<paramref name="leftOut"/>) or one identify had already
    /// skipped (a fragment, a repeat). Never by a row that stands (kept, standing in for a server release, or acted on by the person),
    /// and never by a skipped row whose box is in the same place as a standing row's (<c>ReadBox.SamePlaceAs</c>: they share at
    /// least the share of the smaller box the rest of the code base counts as one place), so two cards never light one spine. When
    /// the phone's rows all stand (<paramref name="lend"/> false) no box is lent. A row with a donor carries the donor's segment id;
    /// one without carries the snap's first phone segment id, boxed or not.
    /// </summary>
    private static Dictionary<ScanCandidate, Place> PlacesOf(
        List<ScanCandidate> added,
        List<ScanCandidate> server,
        List<PcShelfUpgrade.ShelfRead> serverReads,
        List<ScanCandidate> phone,
        List<ScanCandidate> leftOut,
        IReadOnlyDictionary<Guid, WorkKind> kinds,
        bool lend,
        IReadOnlyList<ScanCandidate>? standAgain = null)
    {
        var snapSegment = phone.Select(row => row.SegmentId).FirstOrDefault(id => id is not null);
        var donors = new List<ScanCandidate>();
        if (lend)
        {
            var going = new HashSet<ScanCandidate>(leftOut, ReferenceEqualityComparer.Instance);
            var again = new HashSet<ScanCandidate>(standAgain ?? [], ReferenceEqualityComparer.Instance); // skipped rows the rule stands again are standing rows
            var standing = phone.Where(row => again.Contains(row) || (!going.Contains(row) && !SkippedByTheReading(row))).Select(BoxOf).OfType<ReadBox>().ToList();
            donors = [.. phone.Where(row => !again.Contains(row) && (going.Contains(row) || SkippedByTheReading(row))
                && BoxOf(row) is { } box && !HeldByAStandingRow(box, standing))];
        }

        // Every other phone read at a donor's place, whatever became of it: a longer read there that names another book blocks the donor.
        var donorReads = donors.Select(row => new PcShelfUpgrade.PlaceDonor(
            ShelfReadOf(row, StoredRead.From(row).Facts, kinds),
            [.. phone.Where(other => !ReferenceEquals(other, row) && BoxOf(other) is { } box && BoxOf(row) is { } mine && mine.SamePlaceAs(box))
                .Select(other => ShelfReadOf(other, StoredRead.From(other).Facts, kinds))])).ToList();
        var chosen = PcShelfUpgrade.PlacesOf([.. added.Select(row => serverReads[server.IndexOf(row)])], donorReads, serverReads);
        var places = new Dictionary<ScanCandidate, Place>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < added.Count; i++)
        {
            var donor = chosen[i] is { } at ? donors[at] : null;
            places[added[i]] = new Place(donor is null ? snapSegment : donor.SegmentId ?? snapSegment, donor);
        }

        return places;
    }

    /// <summary>Whether a row that stands shows its read in the same place as <paramref name="box"/>: that box is not for lending, or two cards would light one spine.</summary>
    internal static bool HeldByAStandingRow(ReadBox box, IEnumerable<ReadBox> standing) => standing.Any(other => other.SamePlaceAs(box));

    /// <summary>
    /// The row's exact box: the one a phone piece drew. The reader's own box (<see cref="BoxSource.Server"/>) is approximate, so it is no box here: it holds no
    /// place, feeds no same-place test or copies rule, and an exact box that becomes available replaces it (<see cref="TakePlaceAsync"/>).
    /// </summary>
    internal static ReadBox? BoxOf(ScanCandidate row) => row.BoxSource == BoxSource.Server ? null : AnyBoxOf(row);

    /// <summary>The row's box, exact or the reader's approximate one.</summary>
    internal static ReadBox? AnyBoxOf(ScanCandidate row) =>
        row.BoxX is { } x && row.BoxY is { } y && row.BoxW is { } w && row.BoxH is { } h ? new ReadBox(x, y, w, h) : null;

    /// <summary>The trace step a search again leaves (<c>SearchForCandidate</c>).</summary>
    private const string SearchStep = "search";

    /// <summary>The outcome of every server skip's trace step (<see cref="CandidateSkip"/>).</summary>
    private const string SkippedOutcome = "skipped";

    /// <summary>A row identify skipped as a read (a repeat, a lost place, a fragment, an unfound spine): no read of the shelf for the rule.</summary>
    internal static bool SkippedByTheReading(ScanCandidate row) =>
        SkipReasons.Of(row.Decision, row.AlreadyOwnedCount, CandidateJson.ReadTrace(row.TraceJson))
            is SkipReason.Repeat or SkipReason.Place or SkipReason.Fragment or SkipReason.UnfoundSpine;

    /// <summary>A row the server left out because its own read did not see it (<see cref="ServerDidNotSee"/>), and nobody has touched since.</summary>
    internal static bool LeftOutByTheServer(ScanCandidate row) =>
        SkipReasons.Of(row.Decision, row.AlreadyOwnedCount, CandidateJson.ReadTrace(row.TraceJson)) == SkipReason.ServerDidNotSee;

    /// <summary>A row the person rejected (a rejection with no server <c>AutoDecision</c> beside it): it holds no place on the shelf against a read that answers later.</summary>
    internal static bool RejectedByAPerson(ScanCandidate row) =>
        row.Decision == CandidateDecision.Rejected && CandidateJson.ReadTrace(row.TraceJson).AutoDecision != CandidateDecision.Rejected;

    /// <summary>A row the server skipped for any reason of its own (the server's read, a repeat, a place, a fragment, an unfound spine).</summary>
    internal static bool IsSkipped(ScanCandidate row) =>
        SkipReasons.Of(row.Decision, row.AlreadyOwnedCount, CandidateJson.ReadTrace(row.TraceJson)) is not null;

    /// <summary>
    /// Whether the server may still skip a phone row: nothing the person did is on it, and nothing added it. Each way a person acts on a
    /// row leaves one of these marks, and any one of them keeps the row as it is: accepting or rejecting it (a decision with no
    /// <c>AutoDecision</c> beside it: deciding clears the server's own); picking a release (the matched release is no longer the first
    /// alternative, and a pick of another option is kept as match feedback, <paramref name="picked"/>); searching again (a <c>search</c>
    /// trace step); changing the format, platform, edition or copies (<see cref="ScanCandidate.UserEdited"/>, <see cref="ScanCandidate.Copies"/>);
    /// putting a skipped row back (a <c>skipped</c> step on a row that is no longer the server's skip); adding it, or it being added by
    /// itself (<see cref="ScanCandidate.CreatedItemId"/>, <see cref="ScanCandidate.AutoCommittedItemIds"/>); keeping it as a provisional
    /// record (<see cref="ScanCandidate.ProvisionalId"/>); undoing its auto-add or setting it back to undecided (a matched read that is
    /// not model-only, owned or wishlisted is ticked by the resolver, so only a person makes one undecided). A row still Pending has no
    /// answer to judge. A row the server already skipped for another reason keeps that reason.
    /// </summary>
    internal static bool TheServersToChange(ScanCandidate row, IReadOnlySet<Guid> picked)
    {
        var trace = CandidateJson.ReadTrace(row.TraceJson);
        var first = CandidateJson.ReadAlternatives(row.AlternativesJson) is { Count: > 0 } alternatives ? alternatives[0].ReleaseId : (Guid?)null;
        var asTheServerLeftIt = row.Decision switch
        {
            CandidateDecision.Undecided => !(row.Resolution == CandidateResolution.Matched
                && !StoredRead.IsUnconfirmed(row.InferredJson)
                && row.AlreadyOwnedCount == 0
                && trace.WishlistItemId is null),
            CandidateDecision.Accepted => trace.AutoDecision == CandidateDecision.Accepted,
            _ => false,
        };
        return asTheServerLeftIt
            && (row.MatchedReleaseId is null || row.MatchedReleaseId == first)
            && !picked.Contains(row.Id)
            && !trace.Steps.Any(step => step.Provider == SearchStep || step.Outcome == SkippedOutcome)
            && !row.UserEdited
            && row.Copies == 1
            && row.CreatedItemId is null
            && row.AutoCommittedItemIds is null
            && row.ProvisionalId is null
            && row.Resolution != CandidateResolution.Pending;
    }

    /// <summary>A row as the rule reads it: the text it was searched with, the kind it was read as, and the release it shows first.</summary>
    internal static PcShelfUpgrade.ShelfRead ShelfReadOf(ScanCandidate row, ReadFacts facts, IReadOnlyDictionary<Guid, WorkKind> kinds)
    {
        var best = BestOf(row);
        return new(
            facts.SearchText,
            facts.Kind,
            best?.Title,
            best?.Year,
            best is not null && kinds.TryGetValue(best.ReleaseId, out var kind) ? kind : null,
            BoxOf(row),
            facts.LineList,
            facts.Creator,
            best?.Creators,
            facts.ProductCode is not null);
    }

    internal static StoredAlternative? BestOf(ScanCandidate row) =>
        CandidateJson.ReadAlternatives(row.AlternativesJson) is { Count: > 0 } alternatives ? alternatives[0] : null;

    /// <summary>The kind of the release each row shows first: from the catalogue, or from a release this request is adding (not saved yet).</summary>
    internal static async Task<IReadOnlyDictionary<Guid, WorkKind>> KindsAsync(IAppDbContext db, IEnumerable<ScanCandidate> rows, CancellationToken cancellationToken)
    {
        var releaseIds = rows.Select(BestOf).OfType<StoredAlternative>().Select(best => best.ReleaseId).Distinct().ToList();
        var kinds = new Dictionary<Guid, WorkKind>(await ShotKindRule.LocalKindsAsync(db, releaseIds, cancellationToken));
        foreach (var releaseId in releaseIds.Where(id => !kinds.ContainsKey(id)))
        {
            if (db.Releases.Local.FirstOrDefault(r => r.Id == releaseId) is { } release
                && db.Works.Local.FirstOrDefault(w => w.Id == release.WorkId) is { } work)
            {
                kinds[releaseId] = work.Kind;
            }
        }

        return kinds;
    }

    /// <summary>The ids of the rows a person picked another release for (match feedback): the server never changes those.</summary>
    internal static async Task<HashSet<Guid>> PickedAsync(IAppDbContext db, IEnumerable<ScanCandidate> rows, CancellationToken cancellationToken)
    {
        var ids = rows.Select(c => c.Id).ToList();
        return (await db.MatchFeedback.AsNoTracking().Where(f => ids.Contains(f.CandidateId)).Select(f => f.CandidateId)
            .ToListAsync(cancellationToken)).ToHashSet();
    }

    /// <summary>
    /// The server has already read this snap, and a phone row (<paramref name="self"/>, answered by the job just now) has its answer: settle
    /// the snap again with the same rule <see cref="Settle"/> applies when the server's read arrives, so the row ends as it would have
    /// had it been answered before the read. The caller holds the session's lock. Rows are read fresh inside it; a row the person
    /// acted on is never changed (<see cref="TheServersToChange"/>).
    /// <list type="bullet">
    /// <item>A phone row the rule leaves out becomes a server skip (<see cref="ServerDidNotSee"/>).</item>
    /// <item>A phone row that names the release of a server row already added is a repeat of it: one of the two is skipped (<see cref="RepeatReads"/>).
    /// The one the person acted on stays; with neither acted on the server's row stays, and takes the phone row's box and segment when it has none.</item>
    /// <item>A server row with no box takes the place of a phone row that is going away (<see cref="PcShelfUpgrade.PlacesOf"/>).</item>
    /// <item>The late row, when it stands, gets a trace step saying why (<see cref="Reasons"/>); so does a row still Pending, once.</item>
    /// </list>
    /// Returns the step that skips <paramref name="self"/>, or null when it stands; the caller applies it.
    /// </summary>
    public static async Task<string?> SettleAgainAsync(IAppDbContext db, ScanSnap snap, ScanCandidate self, CancellationToken cancellationToken)
    {
        // Tracked, read inside the lock: a row the passes of this same call already skipped is seen as skipped, and nothing is read again
        // over a change not yet saved.
        var rows = await db.ScanCandidates
            .Where(c => c.SessionId == snap.SessionId && c.SnapId == snap.Id)
            .OrderBy(c => c.Seq)
            .ToListAsync(cancellationToken);
        var phone = rows
            .Where(c => c.Source is CandidateSource.PictureText or CandidateSource.PictureAppleModel)
            .Select(c => c.Id == self.Id ? self : c)
            .ToList();
        // The server's whole read, in its order: the rows that stand and the ones skipped as a repeat of the phone row that stands in for them.
        var server = rows.Where(c => c.Source == CandidateSource.PictureServerModel).ToList();
        var picked = await PickedAsync(db, phone, cancellationToken);
        var folded = new HashSet<ScanCandidate>(phone.Where(FoldedByTheServer), ReferenceEqualityComparer.Instance);
        List<ReadFacts> serverFacts = [.. server.Select(row => StoredRead.From(row).Facts)];
        var settled = IsCover(snap)
            ? SettleCover(server, serverFacts, phone, picked, folded)
            : Settle(server, serverFacts, phone, await KindsAsync(db, [.. server, .. phone], cancellationToken), picked, folded);

        var skips = new Dictionary<Guid, string>();
        foreach (var serverRow in settled.PutAway ?? [])
        {
            if (TheServersToChange(serverRow, picked))
            {
                skips[serverRow.Id] = RepeatReads.StepName;
            }
        }
        var viaServerRow = new HashSet<Guid>(); // the phone rows skipped here as the repeat of a server row: marked, so a later settle can stand them again
        var lends = new List<(ScanCandidate Server, ScanCandidate Phone)>();
        foreach (var (serverRow, phoneRow) in settled.StandsIn ?? [])
        {
            if (IsSkipped(serverRow) || folded.Contains(phoneRow))
            {
                continue; // the phone row already stands in for this read (or the person put it aside), or it is already the repeat: it is never the repeat again
            }

            if (TheServersToChange(phoneRow, picked))
            {
                // The server's row is the row: the phone's is a repeat of it (and the person's own row, when they acted on one, is never the repeat).
                skips[phoneRow.Id] = RepeatReads.StepName;
                viaServerRow.Add(phoneRow.Id);
                lends.Add((serverRow, phoneRow));
            }
            else if (TheServersToChange(serverRow, picked))
            {
                skips[serverRow.Id] = RepeatReads.StepName;
            }
        }

        foreach (var row in settled.LeftOut)
        {
            skips.TryAdd(row.Id, ServerDidNotSee.StepName);
        }

        // A phone row the server folded away that the rule now keeps as a copy stands again, unless a row that stands holds its place.
        foreach (var row in settled.Unskip ?? [])
        {
            if (StillTheServersSkip(row, picked) && BoxOf(row) is { } box)
            {
                var lentOut = rows.Where(other => other.Source == CandidateSource.PictureServerModel && !IsSkipped(other) && BoxOf(other) == box).ToList();
                var standing = rows
                    .Where(other => !ReferenceEquals(other, row) && !IsSkipped(other) && !skips.ContainsKey(other.Id) && !RejectedByAPerson(other)
                        && !(lentOut.Contains(other) && TheServersToChange(other, picked)))
                    .Select(BoxOf).OfType<ReadBox>().ToList();
                if (!HeldByAStandingRow(box, standing))
                {
                    foreach (var lender in lentOut.Where(other => TheServersToChange(other, picked)))
                    {
                        TakeBoxBack(db, lender); // the server's row borrowed this box when the row was folded; it gets another place below
                    }

                    StandAgain(row);
                }
            }
        }

        foreach (var (serverRow, phoneRow) in lends)
        {
            await LendAsync(db, serverRow, phoneRow, phone, cancellationToken);
        }

        foreach (var (serverRow, place) in settled.Places ?? new Dictionary<ScanCandidate, Place>())
        {
            if (BoxOf(serverRow) is null && !IsSkipped(serverRow) && !skips.ContainsKey(serverRow.Id) && (place.BoxFrom is not null || place.SegmentId is not null))
            {
                // A box another server row that stands already holds is not lent again: two cards never light one spine.
                var heldByAServerRow = place.BoxFrom is not null && BoxOf(place.BoxFrom) is { } box
                    && rows.Any(other => other.Source == CandidateSource.PictureServerModel && !ReferenceEquals(other, serverRow) && !IsSkipped(other)
                        && !skips.ContainsKey(other.Id) && BoxOf(other) is { } held && held.SamePlaceAs(box));
                await TakePlaceAsync(db, serverRow, heldByAServerRow ? null : place.BoxFrom, place.SegmentId, cancellationToken);
            }
        }

        foreach (var (id, step) in skips.Where(skip => skip.Key != self.Id))
        {
            if (await FreshAsync(db, id, cancellationToken) is { } other && TheServersToChange(other, picked))
            {
                CandidateSkip.Apply(other, step);
                if (viaServerRow.Contains(id))
                {
                    MarkFolded(other);
                }
            }
        }

        // Why the late row stands, when it does. No other row is written for it: a row's version is the phone's to see.
        if (settled.Reasons is { } reasons && reasons.TryGetValue(self, out var reason) && !skips.ContainsKey(self.Id))
        {
            Stamp(self, reason);
        }

        if (skips.TryGetValue(self.Id, out var own) && TheServersToChange(self, picked))
        {
            if (viaServerRow.Contains(self.Id))
            {
                MarkFolded(self);
            }

            return own;
        }

        return null;
    }

    /// <summary>A phone row a late settle skipped as the repeat of a server row (<see cref="FoldedOutcome"/>), still the server's skip: nothing a person did is on it.</summary>
    internal static bool FoldedByTheServer(ScanCandidate row) =>
        SkippedByTheReading(row) && CandidateJson.ReadTrace(row.TraceJson).Steps.Any(step => step.Provider == StepName && step.Outcome == FoldedOutcome);

    /// <summary>Whether a skipped phone row is still as the server skipped it: not edited, not added, no copies changed, nothing picked.</summary>
    private static bool StillTheServersSkip(ScanCandidate row, HashSet<Guid> picked) =>
        SkipReasons.Of(row.Decision, row.AlreadyOwnedCount, CandidateJson.ReadTrace(row.TraceJson)) is not null
        && !picked.Contains(row.Id) && !row.UserEdited && row.Copies == 1 && row.CreatedItemId is null && row.AutoCommittedItemIds is null && row.ProvisionalId is null;

    private static void MarkFolded(ScanCandidate row)
    {
        var trace = CandidateJson.ReadTrace(row.TraceJson);
        row.TraceJson = CandidateJson.Serialize(trace with { Steps = [.. trace.Steps.Where(step => step.Provider != StepName), new TraceStep(StepName, FoldedOutcome, 0)] });
    }

    /// <summary>Takes a skip of the server back: the row is undecided again, with the reason it stands. Saves nothing.</summary>
    private static void StandAgain(ScanCandidate row)
    {
        var trace = CandidateJson.ReadTrace(row.TraceJson);
        row.Decision = CandidateDecision.Undecided;
        row.TraceJson = CandidateJson.Serialize(trace with
        {
            Steps = [.. trace.Steps.Where(step => !(step.Provider == RepeatReads.StepName && step.Outcome == SkippedOutcome) && step.Provider != StepName),
                new TraceStep(StepName, Reasons.NamesNew, 0)],
            AutoDecision = null,
        });
    }

    /// <summary>A server row gives back the box it borrowed (written through the entry, as it was lent). Saves nothing.</summary>
    private static void TakeBoxBack(IAppDbContext db, ScanCandidate serverRow)
    {
        var entry = db.ScanCandidates.Entry(serverRow);
        entry.Property(c => c.BoxX).CurrentValue = null;
        entry.Property(c => c.BoxY).CurrentValue = null;
        entry.Property(c => c.BoxW).CurrentValue = null;
        entry.Property(c => c.BoxH).CurrentValue = null;
    }

    /// <summary>
    /// Every read of the server is stood for by exactly one row, unless a person acted to remove it: its own row, or the phone row it was folded into
    /// (saved skipped as a repeat of that row). When a late answer takes the stand-in phone row's place (it is skipped for a lost place, a repeat of a
    /// stronger read, or the server's rule), the folded read is the card: the server's skip is cleared and it takes the box and segment of the phone
    /// row it stood behind. A skip the person made (no <c>AutoDecision</c> beside it) is never cleared, and nor is a read whose stand-in row the
    /// person set aside. Saves nothing; the caller holds the session's lock.
    /// </summary>
    public static async Task RestoreUnrepresentedReadsAsync(IAppDbContext db, ScanSnap snap, CancellationToken cancellationToken)
    {
        var rows = await db.ScanCandidates
            .Where(c => c.SessionId == snap.SessionId && c.SnapId == snap.Id)
            .OrderBy(c => c.Seq)
            .ToListAsync(cancellationToken);
        var phone = rows.Where(c => c.Source is CandidateSource.PictureText or CandidateSource.PictureAppleModel).ToList();
        var standing = phone.Where(row => !GoneFromTheShelf(row)).Select(ReleaseKeyOf).OfType<PcShelfUpgrade.ReleaseKey>().ToHashSet();
        // The stand-in pairing of the settle (D4): a row that stands and is the same item as a folded read stands for it too, whatever release it
        // names, but only a row that is no other server read's own release (a row that stands for a different read of the server is not this one's).
        var serverKeys = rows.Where(c => c.Source == CandidateSource.PictureServerModel).Select(ReleaseKeyOf).OfType<PcShelfUpgrade.ReleaseKey>().ToHashSet();
        var standingReads = phone.Where(row => !GoneFromTheShelf(row) && BestOf(row) is not null && !(ReleaseKeyOf(row) is { } own && serverKeys.Contains(own)))
            .Select(row => ShelfReadOf(row, StoredRead.From(row).Facts, new Dictionary<Guid, WorkKind>())).ToList();
        // On a cover a row a printed code identified keeps the card against the server's other title (SettleCover): that read stays put away.
        if (IsCover(snap) && phone.Any(row => !GoneFromTheShelf(row) && !RejectedByAPerson(row) && BestOf(row) is not null && StoredRead.From(row).Facts.ProductCode is not null))
        {
            return;
        }

        var snapSegment = phone.Select(row => row.SegmentId).FirstOrDefault(id => id is not null);
        var standingBoxes = phone.Where(row => !GoneFromTheShelf(row)).Select(BoxOf).OfType<ReadBox>().ToList();
        foreach (var folded in rows.Where(c => c.Source == CandidateSource.PictureServerModel
            && SkipReasons.Of(c.Decision, c.AlreadyOwnedCount, CandidateJson.ReadTrace(c.TraceJson)) == SkipReason.Repeat))
        {
            if (ReleaseKeyOf(folded) is not { } key || standing.Contains(key)
                || standingReads.Any(read => PcShelfUpgrade.SameItem(ShelfReadOf(folded, StoredRead.From(folded).Facts, new Dictionary<Guid, WorkKind>()), read)))
            {
                continue;
            }

            var behind = phone.FirstOrDefault(row => ReleaseKeyOf(row) == key && BoxOf(row) is not null)
                ?? phone.FirstOrDefault(row => ReleaseKeyOf(row) == key);
            var trace = CandidateJson.ReadTrace(folded.TraceJson);
            folded.Decision = CandidateDecision.Undecided;
            folded.TraceJson = CandidateJson.Serialize(trace with
            {
                Steps = [.. trace.Steps.Where(step => !(step.Provider == RepeatReads.StepName && step.Outcome == SkippedOutcome))],
                AutoDecision = null,
            });
            if (behind is not null)
            {
                // The same rule as the in-time path: a box a standing row holds is not lent (the read is still a card, with no box).
                var lend = BoxOf(behind) is not { } box || !HeldByAStandingRow(box, standingBoxes);
                await TakePlaceAsync(db, folded, lend ? behind : null, lend ? behind.SegmentId ?? snapSegment : snapSegment, cancellationToken);
            }
        }
    }

    /// <summary>A phone row the server or the reading took off the shelf (a repeat, a lost place, a fragment, an unfound spine, the server's own rule): it stands for nothing. An owned or wishlisted row still shows its tape.</summary>
    internal static bool GoneFromTheShelf(ScanCandidate row) =>
        SkipReasons.Of(row.Decision, row.AlreadyOwnedCount, CandidateJson.ReadTrace(row.TraceJson))
            is SkipReason.Repeat or SkipReason.Place or SkipReason.Fragment or SkipReason.UnfoundSpine or SkipReason.ServerDidNotSee;

    private static PcShelfUpgrade.ReleaseKey? ReleaseKeyOf(ScanCandidate row) =>
        BestOf(row) is { } best ? PcShelfUpgrade.ReleaseKey.Of(best.Title, best.Year) : null;

    /// <summary>Records on a row why the settle keeps it, replacing the reason an earlier settle gave it. Saves nothing.</summary>
    private static void Stamp(ScanCandidate row, string reason)
    {
        var trace = CandidateJson.ReadTrace(row.TraceJson);
        if (trace.Steps.Any(step => step.Provider == StepName && step.Outcome == reason))
        {
            return;
        }

        row.TraceJson = CandidateJson.Serialize(trace with { Steps = [.. trace.Steps.Where(step => step.Provider != StepName), new TraceStep(StepName, reason, 0)] });
    }

    /// <summary>A server row takes the place of the phone row it stands in for: its box and segment, each only when it has none.</summary>
    private static async Task LendAsync(IAppDbContext db, ScanCandidate serverRow, ScanCandidate phoneRow, List<ScanCandidate> phone, CancellationToken cancellationToken)
    {
        var segment = phoneRow.SegmentId ?? phone.Select(row => row.SegmentId).FirstOrDefault(id => id is not null);
        await TakePlaceAsync(db, serverRow, phoneRow, segment, cancellationToken);
    }

    private static async Task TakePlaceAsync(IAppDbContext db, ScanCandidate serverRow, ScanCandidate? boxFrom, string? segmentId, CancellationToken cancellationToken)
    {
        if (await FreshAsync(db, serverRow.Id, cancellationToken) is not { } tracked)
        {
            return;
        }

        var entry = db.ScanCandidates.Entry(tracked);
        if (BoxOf(tracked) is null && boxFrom is not null && BoxOf(boxFrom) is not null && boxFrom.BoxX is { } x && boxFrom.BoxY is { } y && boxFrom.BoxW is { } w && boxFrom.BoxH is { } h)
        {
            // init-only: written through the entry, as identify writes them.
            entry.Property(c => c.BoxX).CurrentValue = x;
            entry.Property(c => c.BoxY).CurrentValue = y;
            entry.Property(c => c.BoxW).CurrentValue = w;
            entry.Property(c => c.BoxH).CurrentValue = h;
            entry.Property(c => c.BoxSource).CurrentValue = boxFrom.BoxSource;
        }

        if (tracked.SegmentId is null && segmentId is not null)
        {
            entry.Property(c => c.SegmentId).CurrentValue = segmentId;
        }
    }

    /// <summary>The row as this call holds it: tracked, so a change made earlier in the same call and not yet saved is the one seen.</summary>
    private static async Task<ScanCandidate?> FreshAsync(IAppDbContext db, Guid id, CancellationToken cancellationToken)
    {
        return await db.ScanCandidates.FirstOrDefaultAsync(c => c.Id == id, cancellationToken);
    }
}
