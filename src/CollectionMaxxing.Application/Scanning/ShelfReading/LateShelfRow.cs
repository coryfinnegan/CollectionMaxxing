using CollectionMaxxing.Application.Common;
using CollectionMaxxing.Application.Scanning.Identify;
using CollectionMaxxing.Domain.Scanning;
using Microsoft.EntityFrameworkCore;

namespace CollectionMaxxing.Application.Scanning.ShelfReading;

/// <summary>
/// What a row of a shelf snap goes through when the resolve job answers it, after <c>/identify</c> (a phone row) or <c>:read-shelf</c> (a row of the
/// server's own read) ran out of time for it. One rule: a row ends the same whether the catalogue answered it inside the budget or the job did later.
/// So the job runs what the request would have run on that answer, against the snap's other rows as they are now: for a phone row, the places and
/// repeats of one photo (<see cref="RepeatReads"/>, <see cref="ReadPlaces"/>); for both, once the server has read the snap, the settle of
/// <see cref="ShelfSnapSettle"/> (a phone row that is now the same item as a late server row is left out and lends it its box). Everything here runs under
/// the session's lock, on rows read fresh inside it, and a row the person acted on is never changed (<see cref="ShelfSnapSettle.TheServersToChange"/>).
/// </summary>
internal static class LateShelfRow
{
    /// <summary>
    /// Finishes <paramref name="row"/>, a row of a snap (a phone row, or one of the server's own reads) the job has just answered
    /// (<paramref name="answer"/>, written onto the row by the caller). Applies to the row the step that skips it, and returns it (<see cref="RepeatReads.StepName"/>, <see cref="ReadPlaces.StepName"/> or
    /// <see cref="ServerDidNotSee.StepName"/>), or null when it stands (the caller may then add it). Other rows of the snap it changes are
    /// skipped here, saved by the caller. A row that is not a row of a snap is left to the caller's other rules (null).
    /// </summary>
    public static async Task<string?> FinishAsync(
        IAppDbContext db, CandidateResolver resolver, ScanCandidate row, BarcodeResolution answer, CancellationToken cancellationToken)
    {
        if (row.SnapId is not { } snapId
            || row.Source is not (CandidateSource.PictureText or CandidateSource.PictureAppleModel or CandidateSource.PictureServerModel))
        {
            return null;
        }

        var snap = await db.ScanSnaps.FirstOrDefaultAsync(s => s.Id == snapId && s.SessionId == row.SessionId, cancellationToken);
        if (snap is null)
        {
            return null;
        }

        await db.ScanSnaps.Entry(snap).ReloadAsync(cancellationToken);

        // A server row has no places or repeats of the photo to settle (the server's own read is judged against the phone's rows by the settle alone).
        var step = (row.Source == CandidateSource.PictureServerModel ? null : await PassesAsync(db, resolver, row, answer, cancellationToken))
            ?? (snap.ServerReadAt is null ? null : await ShelfSnapSettle.SettleAgainAsync(db, snap, row, cancellationToken));
        if (step is not null)
        {
            CandidateSkip.Apply(row, step);
        }

        if (snap.ServerReadAt is not null)
        {
            // Whatever took a place in this call, every read of the server is still stood for by one row.
            await ShelfSnapSettle.RestoreUnrepresentedReadsAsync(db, snap, cancellationToken);
        }

        return step;
    }

    /// <summary>
    /// A cover snap's server row that the job answered with a release a phone row already shows (it is skipped as a repeat of that row): the snap's
    /// other phone rows are still settled against it, as they would have been had the catalogue answered inside the request (<c>SettleCover</c>).
    /// Nothing happens for a shelf snap, or for a row that is not the server's.
    /// </summary>
    public static async Task SettleCoverRepeatAsync(IAppDbContext db, ScanCandidate row, CancellationToken cancellationToken)
    {
        if (row.SnapId is not { } snapId
            || await db.ScanSnaps.FirstOrDefaultAsync(s => s.Id == snapId && s.SessionId == row.SessionId, cancellationToken) is not { } snap)
        {
            return;
        }

        await db.ScanSnaps.Entry(snap).ReloadAsync(cancellationToken);
        if (snap.ServerReadAt is not null && ShelfSnapSettle.IsCover(snap))
        {
            await ShelfSnapSettle.SettleAgainAsync(db, snap, row, cancellationToken);
        }
    }

    /// <summary>
    /// The passes <c>/identify</c> makes over a photo's reads once they are answered: one book in one place (a repeat of a stronger read of the
    /// same release), and one item per place (the read that grounds better holds it). The rows answered so far are the photo: a row still Pending
    /// has no answer, so it neither takes a place nor loses one, and a row the person rejected holds no place against the late read. When the late row is the stronger it is the other row that is skipped.
    /// </summary>
    private static async Task<string?> PassesAsync(
        IAppDbContext db, CandidateResolver resolver, ScanCandidate row, BarcodeResolution answer, CancellationToken cancellationToken)
    {
        // Tracked and read inside the lock: what this call changes is what the settle after it sees.
        var all = await db.ScanCandidates
            .Where(c => c.SessionId == row.SessionId && c.SnapId == row.SnapId
                && (c.Source == CandidateSource.PictureText || c.Source == CandidateSource.PictureAppleModel))
            .OrderBy(c => c.Seq)
            .ToListAsync(cancellationToken);
        var set = all
            .Select(c => c.Id == row.Id ? row : c)
            .Where(c => c.Id == row.Id || (c.Resolution != CandidateResolution.Pending && !ShelfSnapSettle.SkippedByTheReading(c) && !ShelfSnapSettle.RejectedByAPerson(c)))
            .ToList();
        var self = set.FindIndex(c => c.Id == row.Id);
        if (set.Count < 2 || self < 0)
        {
            return null;
        }

        var answers = set.Select((c, i) => i == self ? StoredAnswer.Of(c) with { FoundByTrimmedSpan = answer.FoundByTrimmedSpan } : StoredAnswer.Of(c)).ToList();
        var boxes = set.Select(c => ShelfSnapSettle.BoxOf(c)).ToList();
        var unconfirmed = set.Select(c => StoredRead.IsUnconfirmed(c.InferredJson)).ToList();
        var repeats = RepeatReads.Of(answers, boxes).ToHashSet();
        var confirmedByRepeat = RepeatReads.ConfirmedByOtherEngine(answers, unconfirmed, boxes).ToHashSet();
        var lostPlace = ReadPlaces.Weaker(
            [.. set.Select((c, i) => ReadPlaces.Of(
                answers[i],
                repeats.Contains(i) ? null : boxes[i],
                unconfirmed[i],
                StoredRead.From(c).Facts.SearchText,
                ShelfSnapSettle.BestOf(c)?.Title))]).ToHashSet();

        var picked = await ShelfSnapSettle.PickedAsync(db, set, cancellationToken);
        var ownStep = repeats.Contains(self) ? RepeatReads.StepName : lostPlace.Contains(self) ? ReadPlaces.StepName : null;
        for (var i = 0; i < set.Count; i++)
        {
            if (i == self || !(repeats.Contains(i) || lostPlace.Contains(i)))
            {
                continue;
            }

            // A stronger late read takes the place of one answered before it, unless the person acted on that row or it was added: then
            // that row stands, and the late read is the one skipped (never two cards for one spine, never an item added twice).
            if (ShelfSnapSettle.TheServersToChange(set[i], picked))
            {
                CandidateSkip.Apply(set[i], repeats.Contains(i) ? RepeatReads.StepName : ReadPlaces.StepName);
            }
            else
            {
                ownStep ??= repeats.Contains(i) ? RepeatReads.StepName : ReadPlaces.StepName;
            }
        }

        if (ownStep is not null && ShelfSnapSettle.TheServersToChange(row, picked))
        {
            return ownStep;
        }

        if (confirmedByRepeat.Contains(self) && unconfirmed[self])
        {
            // The two engines agree at this place: the read is no longer the model's alone, so it is answered again as a confirmed read.
            var (facts, profile) = StoredRead.From(row);
            row.InferredJson = StoredRead.Serialize(facts, profile, unconfirmed: false);
            await resolver.ApplyAsync(row.LibraryId, row, answer, cancellationToken);
        }

        return null;
    }
}

/// <summary>The answer a stored row stands for, rebuilt from what was written onto it: its verdict, the releases it offers (best first) and its trace.</summary>
internal static class StoredAnswer
{
    public static BarcodeResolution Of(ScanCandidate row)
    {
        var verdict = row.Resolution switch
        {
            CandidateResolution.Matched => ResolutionVerdict.Matched,
            CandidateResolution.Ambiguous => ResolutionVerdict.Ambiguous,
            CandidateResolution.Pending => ResolutionVerdict.Pending,
            _ => ResolutionVerdict.NotFound,
        };
        var options = CandidateJson.ReadAlternatives(row.AlternativesJson) is { Count: > 0 } alternatives
            ? alternatives.Select(a => new ResolutionOption(a.ReleaseId, null, a.Score)).ToList()
            : [];
        return new BarcodeResolution(verdict, options, null, CandidateJson.ReadTrace(row.TraceJson).Steps);
    }
}
