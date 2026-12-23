using CollectionMaxxing.Application.Accounts;
using CollectionMaxxing.Application.Common;
using CollectionMaxxing.Application.Jobs;
using CollectionMaxxing.Application.Scanning.ShelfReading;
using CollectionMaxxing.Domain.Catalog.Matching;
using CollectionMaxxing.Domain.Scanning;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CollectionMaxxing.Application.Scanning.Identify;

/// <summary>
/// Background job: resolves an item that its <c>/identify</c> request ran out of time for. It runs as the person who scanned
/// it, in their library, so what it reads and writes is what they could. It asks again from the read kept on the candidate
/// (no phone needed). If the providers still can't answer, the candidate becomes an Error (the person can search by hand)
/// instead of waiting forever. Safe to run twice: a candidate that is no longer Pending is left alone, and a decision the
/// person already made is never overwritten (<see cref="CandidateResolver.ApplyAsync"/>). It grounds one read on its own, so it
/// cannot make the pass over a whole picture that <c>/identify</c> and the eval make (<see cref="SeriesNeighbour"/>, which asks a
/// spine again with its neighbour's series): a stored read has no box and the job has no neighbours' answers. That pass therefore
/// never leaves a read Pending for the job to finish.
/// </summary>
public sealed class ResolvePendingIdentify(
    IAppDbContext db,
    CurrentUser currentUser,
    IMembershipReader memberships,
    ISessionLock sessionLock,
    IdentifyGrounding grounding,
    CandidateResolver resolver,
    AutoCommit autoCommit,
    ReleaseCovers releaseCovers,
    ScanningOptions options,
    TimeProvider clock,
    ILogger<ResolvePendingIdentify> logger) : IJobHandler<IdentifyItems.ResolveJob>, IJobFailureHandler<IdentifyItems.ResolveJob>
{
    /// <summary>The job failed for good (retries used up): the row becomes an Error instead of waiting for days.</summary>
    public Task OnFailedForGoodAsync(IdentifyItems.ResolveJob job, string lastError, CancellationToken cancellationToken) =>
        ResolveGaveUp.SettleAsync(db, sessionLock, logger, job.LibraryId, job.SessionId, job.CandidateId, lastError, cancellationToken);

    public async Task HandleAsync(IdentifyItems.ResolveJob job, CancellationToken cancellationToken)
    {
        // A job has no signed-in caller; it takes the identity of the scan's owner, with the libraries they belong to
        // now. The payload may be days old, and someone removed from the library since must get nothing written into it.
        var current = await memberships.GetMembershipsAsync(job.UserId, cancellationToken);
        if (current.All(m => m.LibraryId != job.LibraryId))
        {
            logger.LogWarning("Dropping the identify job for candidate {CandidateId}: the person no longer belongs to the library.", job.CandidateId);
            return;
        }

        currentUser.Initialize(job.UserId, current);

        var candidate = await db.ScanCandidates.FirstOrDefaultAsync(
            c => c.Id == job.CandidateId && c.SessionId == job.SessionId, cancellationToken);
        if (candidate is null || candidate.Resolution != CandidateResolution.Pending)
        {
            return;
        }

        var open = await db.ScanSessions.AnyAsync(s => s.Id == job.SessionId && s.Status == ScanSessionStatus.Open, cancellationToken);
        if (!open)
        {
            return;
        }

        var (stored, profile) = StoredRead.From(candidate);
        var facts = await WithSnapKindAsync(candidate, stored, cancellationToken);
        var answer = await grounding.GroundAsync(facts, profile, options.JobResolveBudget, cancellationToken);
        if (job.ProofItemId is null && profile == ScoringProfileKind.ShelfSpine)
        {
            answer = await WithKindPassAsync(candidate, facts, profile, answer, cancellationToken);
        }

        // The answer lands under the session's lock, on rows read fresh inside it: a request that resolved the same
        // candidate while the providers were being asked wins, and this run becomes the no-op it should be.
        await using (await sessionLock.AcquireAsync(job.SessionId, cancellationToken))
        {
            var session = await ScanSessions.FindMineAsync(db, currentUser, job.SessionId, cancellationToken);
            var row = await db.ScanCandidates.FirstOrDefaultAsync(
                c => c.Id == job.CandidateId && c.SessionId == job.SessionId, cancellationToken);
            if (row is not null)
            {
                await db.ScanCandidates.Entry(row).ReloadAsync(cancellationToken); // what another request did meanwhile, not the copy read before the lock
            }

            if (session is null || session.Status != ScanSessionStatus.Open || row is null || row.Resolution != CandidateResolution.Pending)
            {
                return;
            }

            // A cover snap the server has read: its cards are picked over all its rows, as they are without any earlier pick.
            var snap = job.ProofItemId is null && row.SnapId is { } snapId
                ? await db.ScanSnaps.FirstOrDefaultAsync(s => s.Id == snapId && s.SessionId == row.SessionId, cancellationToken)
                : null;
            if (snap is not null)
            {
                await db.ScanSnaps.Entry(snap).ReloadAsync(cancellationToken);
            }

            var cover = snap is not null && CoverSettle.IsCover(snap.ShotKind);
            var coverRows = cover && snap!.ServerReadAt is not null ? await CoverSettle.RowsAsync(db, snap, cancellationToken) : null;
            if (coverRows is not null)
            {
                CoverSettle.RevealAll(coverRows);
            }

            await resolver.ApplyAsync(job.LibraryId, row, answer, cancellationToken);
            if (job.ProofItemId is { } proofItemId)
            {
                // An edition proof finishes as its request would have: upgrade on a match of the item's own work, a
                // T2 row otherwise, never an auto-add (docs/16 §11). The role is the one the person has now (read above from
                // the memberships): a proof queued by an editor who has since been made a viewer changes nothing.
                if (!await ProofUpgrade.TryApplyAsync(db, session, row, proofItemId, currentUser.RoleIn(job.LibraryId), clock, cancellationToken)
                    && row.Resolution != CandidateResolution.Pending)
                {
                    row.Tier = ScanTier.T2;
                }
            }
            var coverFiles = new List<string>();
            if (coverRows is not null)
            {
                await SettleCoverAsync(session, snap!, coverRows, row, answer, job.UserId, coverFiles, cancellationToken);
            }
            else if (job.ProofItemId is null && !cover && profile == ScoringProfileKind.ShelfSpine && row.Resolution == CandidateResolution.NotFound)
            {
                // The job's answer is final: a shelf spine the catalogue found nothing for is skipped, as /identify skips one it answered
                // itself (UnfoundSpines), so a row the job settles ends where the request would have left it.
                CandidateSkip.Apply(row, UnfoundSpines.StepName);
            }
            else if (job.ProofItemId is null && await ServerReadRepeat.IsRepeatAsync(db, row, cancellationToken)
                && ShelfSnapSettle.TheServersToChange(row, await ShelfSnapSettle.PickedAsync(db, [row], cancellationToken)))
            {
                // A server shelf read whose release a phone row of the snap already shows: that row is the row, never a second item. A row the
                // person acted on is theirs: it is left as it is, and the settle below decides about the phone row instead.
                CandidateSkip.Apply(row, RepeatReads.StepName);
            }
            else if (job.ProofItemId is null)
            {
                // A row of a shelf snap ends as it would have had the catalogue answered it inside the request's budget: for a phone row, the
                // places and repeats of its photo; for it and for a row of the server's own read that is not an exact repeat (checked above),
                // the server-first settle when the server has read the snap, so a phone row that is now the same item as a late server row
                // is left out and lends it its box. Only a row that stands is added.
                var skip = row.Resolution == CandidateResolution.Pending
                    ? null
                    : await LateShelfRow.FinishAsync(db, resolver, row, answer, cancellationToken);
                if (skip is null)
                {
                    await autoCommit.TryAddAsync(session, row, job.UserId, currentUser.RoleIn(job.LibraryId), cancellationToken, coverFiles);
                }
            }

            if (row.Resolution == CandidateResolution.Pending)
            {
                ResolveGaveUp.Apply(row); // gave up; the person can search by hand
            }

            try
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            catch
            {
                await releaseCovers.DeleteFilesAsync(coverFiles); // nothing points at the covers just downloaded
                throw;
            }
        }
    }

    /// <summary>
    /// The row the job answered, on a cover snap the server has read: its photo's passes (a phone row), then <see cref="CoverCard.Pick"/> over
    /// the snap, then the automatic add of a card that was eligible for one, never beside a row a person touched.
    /// </summary>
    private async Task SettleCoverAsync(
        ScanSession session, ScanSnap snap, List<ScanCandidate> rows, ScanCandidate row, BarcodeResolution answer, Guid userId,
        List<string> coverFiles, CancellationToken cancellationToken)
    {
        if (row.Resolution == CandidateResolution.Pending)
        {
            ResolveGaveUp.Apply(row);
        }
        else if (row.Source != CandidateSource.PictureServerModel
            && await LateShelfRow.PassesAsync(db, resolver, row, answer, cancellationToken) is { } step)
        {
            CandidateSkip.Apply(row, step);
        }

        var verdict = CoverSettle.Apply(db, snap, rows, await ShelfSnapSettle.PickedAsync(db, rows, cancellationToken));
        if (!verdict.MayAdd)
        {
            return;
        }

        foreach (var card in verdict.Cards.Where(card => card.Source != CandidateSource.PictureServerModel))
        {
            await autoCommit.TryAddAsync(session, card, userId, currentUser.RoleIn(session.LibraryId), cancellationToken, coverFiles);
        }
    }

    /// <summary>
    /// The kind pass identify makes over a whole shot (<see cref="ShotKindRule"/>), for the one read the job answers: asked again as the kind
    /// the snap's other reads say it is of, when it names none and its answer is ambiguous and of another kind. The snap's other reads join the
    /// vote only; they are not asked again. A read with no snap, or alone in it, has no vote to count and is left as it was.
    /// </summary>
    private async Task<BarcodeResolution> WithKindPassAsync(
        ScanCandidate candidate, ReadFacts facts, ScoringProfileKind profile, BarcodeResolution answer, CancellationToken cancellationToken)
    {
        if (candidate.SnapId is not { } snapId || answer.Verdict != ResolutionVerdict.Ambiguous)
        {
            return answer;
        }

        var others = await db.ScanCandidates.AsNoTracking()
            .Where(c => c.SessionId == candidate.SessionId && c.SnapId == snapId && c.Id != candidate.Id && c.Resolution != CandidateResolution.Pending)
            .ToListAsync(cancellationToken);
        if (others.Count == 0)
        {
            return answer;
        }

        var kinds = await ShelfSnapSettle.KindsAsync(db, others, cancellationToken);
        var vote = others.Select(other =>
        {
            var (otherFacts, otherProfile) = StoredRead.From(other);
            var matched = other.Resolution is CandidateResolution.Matched or CandidateResolution.Ambiguous;
            return new ShotKindRead(
                otherProfile == ScoringProfileKind.ShelfSpine && otherFacts.ProductCode is null && otherFacts.SearchText is not null,
                otherFacts.Kind,
                other.Resolution switch
                {
                    CandidateResolution.Matched => ResolutionVerdict.Matched,
                    CandidateResolution.Ambiguous => ResolutionVerdict.Ambiguous,
                    _ => ResolutionVerdict.NotFound,
                },
                matched && ShelfSnapSettle.BestOf(other) is { } best && kinds.TryGetValue(best.ReleaseId, out var kind) ? kind : null);
        }).ToList();

        using var pass = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        pass.CancelAfter(ShotKindRule.Budget);
        var retried = await grounding.RetryShotKindAsync(
            [new ShotKindRetry(facts, profile, answer, read => AskWithinAsync(read, pass.Token, cancellationToken), pass.Token)],
            null,
            (releaseIds, token) => ShotKindRule.LocalKindsAsync(db, releaseIds, token),
            cancellationToken,
            vote,
            (releaseIds, token) => SeriesNeighbour.LocalTitlesAsync(db, releaseIds, token));
        return retried[0];
    }

    /// <summary>Asks the providers about one read within the pass's budget; an ask the budget runs out on is a failed answer, never an exception.</summary>
    private async Task<ProviderAnswers> AskWithinAsync(ReadFacts facts, CancellationToken budget, CancellationToken cancellationToken)
    {
        try
        {
            return await grounding.AskProvidersAsync(facts, cancellationToken, budget);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new ProviderAnswers([], [new TraceStep("budget", "timeout", 0)], true);
        }
    }

    /// <summary>
    /// A read that names no kind is asked again with the kind its snap was of, as the request would have asked it
    /// (<see cref="KindContext"/>). The kind the request settled on is in the read itself when it had one, which is the only place
    /// the shelf's own print survives; otherwise the snap's rows are read again for the kind they agree on, and the snap's other
    /// rows keep the kinds they were read with. A row with no snap, or alone in it (a barcode, a bound cover), has no context.
    /// </summary>
    private async Task<ReadFacts> WithSnapKindAsync(ScanCandidate candidate, ReadFacts facts, CancellationToken cancellationToken)
    {
        if (facts.Kind is not null || facts.KindContext is not null || candidate.SnapId is not { } snapId)
        {
            return facts;
        }

        var reads = await db.ScanCandidates.AsNoTracking()
            .Where(c => c.SessionId == candidate.SessionId && c.SnapId == snapId)
            .Select(c => c.InferredJson)
            .ToListAsync(cancellationToken);
        return KindContext.Dominant(reads.Select(StoredRead.KindOf)) is { } snapKind ? facts with { KindContext = snapKind } : facts;
    }
}
