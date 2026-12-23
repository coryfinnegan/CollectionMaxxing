using CollectionMaxxing.Application.Common;
using CollectionMaxxing.Application.Scanning.Identify;
using CollectionMaxxing.Domain.Catalog.Matching;
using CollectionMaxxing.Domain.Scanning;
using Microsoft.EntityFrameworkCore;

namespace CollectionMaxxing.Application.Scanning.ShelfReading;

/// <summary>
/// Puts <see cref="CoverCard.Pick"/> onto a cover snap's rows: a row that is no card gets the server's skip, and one that is a card again has
/// it taken back exactly as it was. The rule itself never writes a row the person acted on. The caller holds the session's lock and saves.
/// </summary>
internal static class CoverSettle
{
    /// <summary>The trace step that remembers what a row was before this skip, so it can be taken back.</summary>
    private const string HiddenStep = "cover_card";

    private const string SearchStep = "search";

    private const string SkippedOutcome = "skipped";

    /// <summary>The trace step that says a person decided something about the row, where its state alone would not (a take-back, one copy again).</summary>
    internal const string PersonStep = "cover_person";

    /// <summary>The cards, the phone rows this call skipped, and whether a card may still be added by itself.</summary>
    internal sealed record Outcome(List<ScanCandidate> Cards, List<ScanCandidate> NewlySkipped, bool MayAdd);

    /// <summary>A snap of one item, whose server read is settled here and never by the shelf's rule.</summary>
    internal static bool IsCover(ShotKind? shot) => shot is ShotKind.SingleCover or ShotKind.LooseItem;

    /// <summary>
    /// Every picture row of the snap, tracked, in creation order: its own, and any of its phone rows a later "Snap cover" shot moved away
    /// (the person's doing, so no second card is made beside it). <paramref name="everyLibrary"/> is for a caller with no signed-in person.
    /// </summary>
    internal static async Task<List<ScanCandidate>> RowsAsync(IAppDbContext db, ScanSnap snap, CancellationToken cancellationToken, bool everyLibrary = false)
    {
        var own = $"snap:{snap.Id:N}:";
        var query = everyLibrary ? db.ScanCandidates.IgnoreQueryFilters() : db.ScanCandidates;
        return await query
            .Where(c => c.SessionId == snap.SessionId && c.LibraryId == snap.LibraryId && c.Source != CandidateSource.Barcode
                && (c.SnapId == snap.Id || (c.IdempotencyKey != null && c.IdempotencyKey.StartsWith(own))))
            .OrderBy(c => c.Seq)
            .ToListAsync(cancellationToken);
    }

    /// <summary>The cover shot a row is one of the reads of (the one it was made in), or null when it is not a cover's.</summary>
    internal static async Task<Guid?> ShotOfAsync(IAppDbContext db, Guid sessionId, Guid candidateId, CancellationToken cancellationToken)
    {
        var row = await db.ScanCandidates.AsNoTracking()
            .Where(c => c.SessionId == sessionId && c.Id == candidateId && c.Source != CandidateSource.Barcode)
            .Select(c => new { c.SnapId, c.IdempotencyKey })
            .FirstOrDefaultAsync(cancellationToken);
        var snapId = row?.IdempotencyKey is { Length: > 37 } key && key.StartsWith("snap:", StringComparison.Ordinal)
            && Guid.TryParseExact(key.AsSpan(5, 32), "N", out var made)
                ? made
                : row?.SnapId;
        if (snapId is null)
        {
            return null;
        }

        var shot = await db.ScanSnaps.AsNoTracking().Where(s => s.Id == snapId && s.SessionId == sessionId)
            .Select(s => s.ShotKind).FirstOrDefaultAsync(cancellationToken);
        return IsCover(shot) ? snapId : null;
    }

    /// <summary>That shot, once the server has read it: from then on the rule says which of its rows show.</summary>
    internal static async Task<ScanSnap?> ReadShotAsync(IAppDbContext db, Guid sessionId, Guid? snapId, CancellationToken cancellationToken) =>
        snapId is null
            ? null
            : await db.ScanSnaps.FirstOrDefaultAsync(
                s => s.Id == snapId && s.SessionId == sessionId && s.ServerReadAt != null, cancellationToken);

    /// <summary>
    /// Called before a person's change is written onto a row the rule skipped: the skip is taken back, so the change lands on the row as it
    /// was read. A default the server had accepted is not brought back with it.
    /// </summary>
    internal static void TakeForThePerson(ScanCandidate row)
    {
        if (IsHidden(row))
        {
            Reveal(row);
            LeaveUnticked(row);
        }
    }

    /// <summary>Remembers that a person decided something about this row, so the rule keeps it as theirs.</summary>
    internal static void MarkKept(ScanCandidate row)
    {
        var trace = CandidateJson.ReadTrace(row.TraceJson);
        row.TraceJson = CandidateJson.Serialize(trace with
        {
            Steps = [.. trace.Steps.Where(step => step.Provider != PersonStep), new TraceStep(PersonStep, "kept", 0)],
        });
    }

    /// <summary>
    /// Runs the rule again after a person's decision, over the rows as the decision left them. It adds nothing, and a row it brings back is
    /// not accepted: a commit adds every accepted row, whether or not the person has seen it.
    /// </summary>
    internal static async Task AfterPersonAsync(IAppDbContext db, ScanSnap snap, CancellationToken cancellationToken)
    {
        var rows = await RowsAsync(db, snap, cancellationToken);
        var hidden = rows.Where(IsHidden).ToList();
        var verdict = Apply(db, snap, rows, await ShelfSnapSettle.PickedAsync(db, rows, cancellationToken));
        foreach (var row in verdict.Cards.Where(hidden.Contains))
        {
            LeaveUnticked(row);
        }
    }

    /// <summary>A default accept becomes undecided, and is marked so: an undecided match would otherwise read as one the person took back.</summary>
    private static void LeaveUnticked(ScanCandidate row)
    {
        var trace = CandidateJson.ReadTrace(row.TraceJson);
        if (row.Decision == CandidateDecision.Accepted && trace.AutoDecision == CandidateDecision.Accepted)
        {
            row.Decision = CandidateDecision.Undecided;
            row.TraceJson = CandidateJson.Serialize(trace with { AutoDecision = CandidateDecision.Undecided });
        }
    }

    /// <summary>Takes back every skip of this class that nobody has touched, so the passes and the resolver see the rows as the reading left them.</summary>
    internal static void RevealAll(IEnumerable<ScanCandidate> rows)
    {
        foreach (var row in rows.Where(IsHidden))
        {
            Reveal(row);
        }
    }

    /// <summary>Picks the cards among <paramref name="rows"/> (<see cref="RowsAsync"/>) and writes that onto them.</summary>
    internal static Outcome Apply(IAppDbContext db, ScanSnap snap, List<ScanCandidate> rows, IReadOnlySet<Guid> picked)
    {
        var read = rows.Select(row => Read(row, snap.Id, picked)).ToList();
        var verdict = CoverCard.Pick(read);
        var cards = new List<ScanCandidate>();
        var skipped = new List<ScanCandidate>();
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (verdict.Shown[i])
            {
                if (IsHidden(row))
                {
                    Reveal(row);
                }

                cards.Add(row);
            }
            else if (read[i] is { Hand: CoverHand.Untouched, Aside: false } && !IsHidden(row))
            {
                Hide(row, read[i].Server ? RepeatReads.StepName : ServerDidNotSee.StepName);
                if (!read[i].Server)
                {
                    skipped.Add(row);
                }
            }
        }

        Place(db, snap, rows, cards);
        return new Outcome(cards, skipped, verdict.MayAdd);
    }

    private static CoverRow Read(ScanCandidate row, Guid snapId, IReadOnlySet<Guid> picked)
    {
        var server = row.Source == CandidateSource.PictureServerModel;
        var (facts, profile) = StoredRead.From(row);
        var best = ShelfSnapSettle.BestOf(row);
        var lookup = row.Resolution switch
        {
            CandidateResolution.Pending => CoverLookup.Pending,
            CandidateResolution.Error => CoverLookup.GaveUp,
            _ => best is null ? CoverLookup.Nothing : CoverLookup.Named,
        };
        var hand = HandOf(row, snapId, picked);
        return new CoverRow(
            server,
            lookup,
            best is null ? null : PcShelfUpgrade.ReleaseKey.Of(best.Title, best.Year),
            Coded: !server && facts.ProductCode is not null,
            Hand: hand,
            Aside: hand == CoverHand.Untouched && !IsHidden(row) && ShelfSnapSettle.SkippedByTheReading(row),
            Unconfirmed: StoredRead.IsUnconfirmed(row.InferredJson),
            Unfound: !server && lookup == CoverLookup.Nothing && profile == ScoringProfileKind.ShelfSpine,
            Titled: !server || facts.SearchText is not null,
            Ambiguous: row.Resolution == CandidateResolution.Ambiguous);
    }

    /// <summary>
    /// What a person did with a row. A rejection with no server default beside it is theirs; so is every mark a person leaves by keeping a row:
    /// accepting it, picking another release, searching, editing, copies, adding it, putting a skipped row back, or moving it to another shot.
    /// </summary>
    private static CoverHand HandOf(ScanCandidate row, Guid snapId, IReadOnlySet<Guid> picked)
    {
        var trace = CandidateJson.ReadTrace(row.TraceJson);
        if (row.Decision == CandidateDecision.Rejected && trace.AutoDecision != CandidateDecision.Rejected)
        {
            return CoverHand.Rejected;
        }

        var first = CandidateJson.ReadAlternatives(row.AlternativesJson) is { Count: > 0 } alternatives ? alternatives[0].ReleaseId : (Guid?)null;
        var kept = row.SnapId != snapId
            || picked.Contains(row.Id)
            || row.UserEdited
            || row.Copies != 1
            || row.CreatedItemId is not null
            || row.AutoCommittedItemIds is not null
            || row.ProvisionalId is not null
            || trace.Steps.Any(step => step.Provider is SearchStep or PersonStep)
            || (row.MatchedReleaseId is not null && row.MatchedReleaseId != first)
            || (row.Decision == CandidateDecision.Accepted && trace.AutoDecision != CandidateDecision.Accepted)
            || (row.Decision == CandidateDecision.Undecided
                && (trace.Steps.Any(step => step.Outcome == SkippedOutcome)
                    || (row.Resolution == CandidateResolution.Matched && trace.AutoDecision != CandidateDecision.Undecided && !StoredRead.IsUnconfirmed(row.InferredJson)
                        && row.AlreadyOwnedCount == 0 && trace.WishlistItemId is null)));
        return kept ? CoverHand.Kept : CoverHand.Untouched;
    }

    /// <summary>Skipped by this class and still as it left it: a person's decision on the row clears the server's default.</summary>
    internal static bool IsHidden(ScanCandidate row)
    {
        var trace = CandidateJson.ReadTrace(row.TraceJson);
        return row.Decision == CandidateDecision.Rejected && trace.AutoDecision == CandidateDecision.Rejected
            && trace.Steps.Any(step => step.Provider == HiddenStep);
    }

    private static void Hide(ScanCandidate row, string step)
    {
        var before = CandidateJson.ReadTrace(row.TraceJson);
        var was = $"{row.Decision}/{before.AutoDecision}/{row.Tier}";
        CandidateSkip.Apply(row, step);
        var trace = CandidateJson.ReadTrace(row.TraceJson);
        row.TraceJson = CandidateJson.Serialize(trace with { Steps = [.. trace.Steps, new TraceStep(HiddenStep, was, 0)] });
    }

    private static void Reveal(ScanCandidate row)
    {
        var trace = CandidateJson.ReadTrace(row.TraceJson);
        var steps = trace.Steps.ToList();
        var mark = steps.FindLastIndex(step => step.Provider == HiddenStep);
        var was = steps[mark].Outcome.Split('/');
        steps.RemoveRange(mark - 1, 2); // the skip and its memory, written together
        row.Decision = Enum.Parse<CandidateDecision>(was[0]);
        row.Tier = was[2].Length == 0 ? null : Enum.Parse<ScanTier>(was[2]);
        row.TraceJson = CandidateJson.Serialize(trace with
        {
            Steps = steps,
            AutoDecision = was[1].Length == 0 ? null : Enum.Parse<CandidateDecision>(was[1]),
        });
    }

    /// <summary>A server card with no box takes the box of a phone row that is not showing (there is one item), and the phone's segment.</summary>
    private static void Place(IAppDbContext db, ScanSnap snap, List<ScanCandidate> rows, List<ScanCandidate> cards)
    {
        if (cards.FirstOrDefault(c => c.Source == CandidateSource.PictureServerModel) is not { } server)
        {
            return;
        }

        var phone = rows.Where(c => c.Source != CandidateSource.PictureServerModel && c.SnapId == snap.Id).ToList();
        var held = phone.Where(cards.Contains).Select(ShelfSnapSettle.BoxOf).OfType<ReadBox>().ToList();
        var donor = ShelfSnapSettle.BoxOf(server) is null
            ? phone.FirstOrDefault(c => !cards.Contains(c) && ShelfSnapSettle.BoxOf(c) is { } box && !ShelfSnapSettle.HeldByAStandingRow(box, held))
            : null;
        var entry = db.ScanCandidates.Entry(server);
        if (donor is not null)
        {
            // init-only: written through the entry, as identify writes them.
            entry.Property(c => c.BoxX).CurrentValue = donor.BoxX;
            entry.Property(c => c.BoxY).CurrentValue = donor.BoxY;
            entry.Property(c => c.BoxW).CurrentValue = donor.BoxW;
            entry.Property(c => c.BoxH).CurrentValue = donor.BoxH;
            entry.Property(c => c.BoxSource).CurrentValue = donor.BoxSource;
        }

        if (server.SegmentId is null && (donor?.SegmentId ?? phone.Select(c => c.SegmentId).FirstOrDefault(id => id is not null)) is { } segment)
        {
            entry.Property(c => c.SegmentId).CurrentValue = segment;
        }
    }
}
