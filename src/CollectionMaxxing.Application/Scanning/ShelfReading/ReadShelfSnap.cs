using System.Diagnostics;
using CollectionMaxxing.Application.Catalog.Providers;
using CollectionMaxxing.Application.Common;
using CollectionMaxxing.Application.Evals;
using CollectionMaxxing.Application.GameSerials;
using CollectionMaxxing.Application.Jobs;
using CollectionMaxxing.Application.Scanning.Identify;
using CollectionMaxxing.Application.Scanning.Photo;
using CollectionMaxxing.Application.ShelfReading;
using CollectionMaxxing.Domain.Catalog;
using CollectionMaxxing.Domain.Catalog.Matching;
using CollectionMaxxing.Domain.Common;
using CollectionMaxxing.Domain.Scanning;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CollectionMaxxing.Application.Scanning.ShelfReading;

/// <summary>
/// What a shelf read answers: the rows it added, then the phone's rows it skipped, and how many items the reader read (for the log; never their words).
/// <see cref="BoxesAfterwards"/> is the rest of the read when the reader has a boxes turn: the caller answers first, then runs it (with the token that
/// stops the work, not the phone's request) and waits for it to return before it lets go of the scope the handler was made in. It holds the reader's turn
/// until it returns, never fails, and gives the rows boxes when the reader found them. Null when there is nothing more to do.
/// </summary>
public sealed record ShelfReadAnswer(CandidatesDto Candidates, int ItemsRead, Func<CancellationToken, Task>? BoxesAfterwards = null);

/// <summary>
/// Use case: the phone has had <c>identify</c> answer a shelf or cover snap, and now sends the same picture for the server's own reader (ADR-033).
/// A cover or loose-item snap is one item, read with the cover prompt and settled by <see cref="CoverCard.Pick"/>.
/// The picture is read once, in memory: it is never stored and nothing of it outlives the request. What the reader finds is grounded
/// as <c>identify</c> grounds a read, and <see cref="PcShelfUpgrade"/> settles the snap, server first (#814): the server's finds are
/// added (<see cref="CandidateSource.PictureServerModel"/>, unconfirmed: a person ticks them in Review, nothing adds them by itself),
/// except one whose release a row of the snap already has, which stays the row for it; the phone's rows the rule leaves out become
/// server skips (<see cref="SkipReason.ServerDidNotSee"/>, with Put back), never a row the person acted on. A snap is read once;
/// sending it again changes nothing more and answers the same rows.
/// </summary>
public static class ReadShelfSnap
{
    public sealed record Command(Guid SessionId, Guid SnapId, byte[] Jpeg);

    public sealed class Handler(
        IAppDbContext db,
        IIdGenerator ids,
        ICurrentUser currentUser,
        TimeProvider clock,
        ISessionLock sessionLock,
        IdentifyGrounding grounding,
        CandidateResolver resolver,
        IJobQueue jobs,
        ScanningOptions options,
        IGameSerialLookup serials,
        IShelfReaderSetup setup,
        IShelfReader reader,
        IShelfStillMaker stills,
        ShelfReadGate gate,
        ShelfReadsUnderWay underWay,
        ShelfReaderState readerState,
        ILogger<Handler> logger)
    {
        /// <summary>The most items one reading may add; a reader that lists more is cut off here (the same cap <c>identify</c> has).</summary>
        private const int MaxItems = IdentifyCleaning.MaxItems;

        /// <summary>
        /// <paramref name="cancellationToken"/> stops the work (the API shutting down, not the phone's request); <paramref name="dropped"/> is the phone's
        /// request going away, which only ends a wait: for the reader's turn, or for a twin request's read to finish. Once the reader has the picture the
        /// read is finished and kept whatever the phone does.
        /// </summary>
        public async Task<Result<ShelfReadAnswer>> HandleAsync(Command command, CancellationToken cancellationToken, CancellationToken dropped = default)
        {
            var userId = currentUser.UserId
                ?? throw new InvalidOperationException("ReadShelfSnap needs a signed-in caller; the endpoint requires authorization.");

            if (await ScanSessions.FindMineAsync(db, currentUser, command.SessionId, cancellationToken) is not { } session)
            {
                return ScanningErrors.SessionNotFound;
            }

            // No reader set up: nothing below is touched (not the still maker, not the gate, not the reader).
            if (!setup.IsSetUp)
            {
                return ShelfReadErrors.ReaderOff;
            }

            if (session.Status != ScanSessionStatus.Open)
            {
                return ScanningErrors.SessionClosed;
            }

            // The snap exists only once identify has answered it.
            var snap = await db.ScanSnaps.FirstOrDefaultAsync(s => s.Id == command.SnapId && s.SessionId == session.Id, cancellationToken);
            if (snap is null)
            {
                return ShelfReadErrors.SnapNotFound;
            }

            if (snap.ShotKind is ShotKind.Barcode || snap.AssetId is not null)
            {
                return ShelfReadErrors.NotAShelf;
            }

            // A cover shot for a row already scanned (identify's candidateId) upgrades that row in place: it keeps the key it was made with, so
            // it is not one of this snap's own. A server read is not taken onto it.
            var ownKeys = $"snap:{snap.Id:N}:";
            if (CoverSettle.IsCover(snap.ShotKind) && await db.ScanCandidates.AnyAsync(
                c => c.SessionId == session.Id && c.SnapId == snap.Id && (c.IdempotencyKey == null || !c.IdempotencyKey.StartsWith(ownKeys)), cancellationToken))
            {
                return ShelfReadErrors.BoundCover;
            }

            if (snap.ServerReadAt is not null)
            {
                return await RowsOfAsync(session, snap, cancellationToken);
            }

            // A twin of this request may be reading the snap right now (the phone asked again after a drop): wait for it, then answer from what it stored.
            while (!underWay.TryBegin(snap.Id, out var running))
            {
                await running.WaitAsync(dropped);
                await db.ScanSnaps.Entry(snap).ReloadAsync(cancellationToken);
                if (snap.ServerReadAt is not null)
                {
                    return await RowsOfAsync(session, snap, cancellationToken);
                }
            }

            try
            {
                return await ReadAndKeepAsync(session, snap, command, userId, dropped, cancellationToken);
            }
            finally
            {
                underWay.End(snap.Id);
            }
        }

        private async Task<Result<ShelfReadAnswer>> ReadAndKeepAsync(
            ScanSession session, ScanSnap snap, Command command, Guid userId, CancellationToken dropped, CancellationToken cancellationToken)
        {
            // The reader does one picture at a time. Whoever leaves this block (an answer, a failure) frees it. Only the wait for the turn
            // gives up when the phone goes away; a read the reader has started is finished (#873).
            // A stuck reader (a busy graphics card) is said to be busy at once: the phone shows its own read and asks again later.
            if (readerState.RetryAfter is not null)
            {
                return ShelfReadErrors.ReaderBusy;
            }

            ShelfReadResult read;
            IDisposable? turn;
            using (var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, dropped))
            {
                turn = await gate.EnterAsync(waiting.Token);
            }

            if (turn is null)
            {
                return ShelfReadErrors.ReaderBusy;
            }

            try
            {
                // A twin of this request may have read the snap while this one waited for its turn.
                await db.ScanSnaps.Entry(snap).ReloadAsync(cancellationToken);
                if (snap.ServerReadAt is not null)
                {
                    return await RowsOfAsync(session, snap, cancellationToken);
                }

                var cover = CoverSettle.IsCover(snap.ShotKind);
                var still = cover ? stills.MakeCover(command.Jpeg) : stills.Make(command.Jpeg);
                if (still is null)
                {
                    return JpegSanitizer.Damaged;
                }

                read = cover ? await reader.ReadCoverAsync(still, cancellationToken) : await reader.ReadAsync(still, cancellationToken);
            }
            finally
            {
                turn.Dispose(); // reads go first: the reader is free again the moment the titles are read
            }

            {
                if (read.Status == ShelfReadStatus.Off)
                {
                    return ShelfReadErrors.ReaderOff;
                }

                if (read.Status == ShelfReadStatus.Busy)
                {
                    return ShelfReadErrors.ReaderBusy; // it got stuck while this request waited for its turn
                }

                if (!PcShelfUpgrade.IsUsable(read.Status))
                {
                    return ShelfReadErrors.ReaderUnavailable; // nothing was changed; the snap can be sent again
                }

                _keptHere = false;
                var answered = await KeepAsync(session, snap, read.Items, userId, cancellationToken);
                if (answered.IsSuccess && _keptHere && read.Locate is { } locate)
                {
                    return answered.Value with { BoxesAfterwards = token => LocateAndApplyAsync(session, snap, read.Items, locate, token) };
                }

                return answered;
            }
        }

        /// <summary>This request wrote the snap's server rows (not a twin before it): only then are the reader's boxes for them.</summary>
        private bool _keptHere;

        /// <summary>
        /// Runs the boxes turn after the read's answer is out, then gives the snap's server rows their boxes (<see cref="ServerBoxes"/>), in the session's lock.
        /// The turn takes the reader only when it is idle and no read waits (<see cref="ShelfReadGate.WaitWhenIdleAsync"/>), so a read always goes first; one that
        /// cannot start within <see cref="ShelfReadGate.BoxesWait"/> is dropped. The reader is given back the moment the turn's HTTP call ends, before any
        /// database work. Never fails the read: a dropped or empty turn, a session closed or cleaned up since, or any failure leaves the rows as they are. Only the
        /// API stopping cancels it.
        /// </summary>
        private async Task LocateAndApplyAsync(
            ScanSession session, ScanSnap snap, IReadOnlyList<ShelfReadItem> found, Func<CancellationToken, Task<IReadOnlyList<ShelfBox?>>> locate, CancellationToken stopping)
        {
            try
            {
                IReadOnlyList<ShelfBox?> boxes;
                using (var waiting = CancellationTokenSource.CreateLinkedTokenSource(stopping))
                {
                    waiting.CancelAfter(gate.BoxesWait);
                    IDisposable turn;
                    try
                    {
                        turn = await gate.WaitWhenIdleAsync(waiting.Token);
                    }
                    catch (OperationCanceledException) when (!stopping.IsCancellationRequested)
                    {
                        logger.LogInformation("The boxes turn could not start in time; the rows keep no boxes.");
                        return;
                    }

                    using (turn)
                    {
                        boxes = await locate(stopping);
                    }
                }

                var byRead = new Dictionary<int, ShelfBox>();
                var readIndex = 0;
                for (var i = 0; i < found.Count && readIndex < MaxItems; i++)
                {
                    if (string.IsNullOrWhiteSpace(found[i].Title))
                    {
                        continue; // not a read: it has no row, as in KeepAsync
                    }

                    if (i < boxes.Count && boxes[i] is { } box)
                    {
                        byRead[readIndex] = box;
                    }

                    readIndex++;
                }

                if (byRead.Count == 0)
                {
                    return;
                }

                await using (await sessionLock.AcquireAsync(session.Id, stopping))
                {
                    // The rows this scope's context still holds are as the read made them; whatever the person did since is in the database,
                    // so ServerBoxes looks at the database's rows.
                    var status = await db.ScanSessions.AsNoTracking().Where(s => s.Id == session.Id).Select(s => (ScanSessionStatus?)s.Status).FirstOrDefaultAsync(stopping);
                    if (status != ScanSessionStatus.Open)
                    {
                        return; // closed or cleaned up since
                    }

                    var gained = await ServerBoxes.ApplyAsync(db, session.Id, snap.Id, byRead, stopping);
                    if (logger.IsEnabled(LogLevel.Information))
                    {
                        logger.LogInformation("Shelf boxes put on {Rows} of {Items} server rows.", gained, byRead.Count);
                    }
                }
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                // the API is stopping: the rows have no boxes
            }
#pragma warning disable CA1031 // The titles are answered and kept; whatever goes wrong with the boxes must not fail the read.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                logger.LogWarning("Putting the reader's boxes on the rows failed ({Failure}); the rows have none.", exception.GetType().Name);
            }
        }

        /// <summary>
        /// Grounds what the reader found and lets <see cref="PcShelfUpgrade"/> settle the snap: the server's finds stand (unconfirmed, for
        /// review) except one whose release a row of the snap already has, which stays the row for it; the phone's rows the rule leaves out
        /// become server skips (<see cref="SkipReason.ServerDidNotSee"/>) unless the person acted on them.
        /// </summary>
        private async Task<Result<ShelfReadAnswer>> KeepAsync(
            ScanSession session, ScanSnap snap, IReadOnlyList<ShelfReadItem> found, Guid userId, CancellationToken cancellationToken)
        {
            var cover = CoverSettle.IsCover(snap.ShotKind);
            var reads = found.Where(item => !string.IsNullOrWhiteSpace(item.Title)).Take(cover ? 1 : MaxItems).Select(ServerReadInput.ReadOf).ToList();
            var items = IdentifyCleaning.Clean(reads, cover ? IdentifyKind.Cover : IdentifyKind.Shelf, serials);
            var answers = await GroundAsync(items, cover, cancellationToken);

            // An unfound spine has nothing to review (UnfoundSpines), as in the eval row: it is a skipped read, which the rule never sees.
            var unfound = UnfoundSpines.Of([.. items.Select((item, i) => new UnfoundRead(item.Profile, answers[i].Verdict))]).ToHashSet();
            var made = new List<ScanCandidate>();
            var madeFacts = new List<ReadFacts>();
            for (var i = 0; i < items.Count; i++)
            {
                if (unfound.Contains(i))
                {
                    continue;
                }

                var item = items[i];
                var candidate = new ScanCandidate
                {
                    Id = ids.NewId(),
                    LibraryId = session.LibraryId,
                    SessionId = session.Id,
                    Source = CandidateSource.PictureServerModel,
                    ShotKind = snap.ShotKind,
                    VisibleText = item.Facts.ShownText,
                    SnapId = snap.Id,
                    Resolution = CandidateResolution.Pending,
                    Decision = CandidateDecision.Undecided,
                    InferredJson = StoredRead.Serialize(item.Facts, item.Profile, unconfirmed: true), // a row of its own is never confirmed: see Settle
                    IdempotencyKey = $"snap:{snap.Id:N}:server:{i}",
                    CreatedAt = clock.GetUtcNow(),
                };

                // Written onto the row as identify writes an answer, so the best release is what the row will show.
                await resolver.ApplyAsync(session.LibraryId, candidate, answers[i], cancellationToken);
                made.Add(candidate);
                madeFacts.Add(item.Facts);
            }

            var added = new List<ScanCandidate>();
            var skipped = new List<ScanCandidate>();
            await using (await sessionLock.AcquireAsync(session.Id, cancellationToken))
            {
                await db.ScanSessions.Entry(session).ReloadAsync(cancellationToken);
                if (db.ScanSessions.Entry(session).State == EntityState.Detached)
                {
                    return ScanningErrors.SessionNotFound; // cleaned up mid-read; the finds die with the session
                }

                if (session.Status != ScanSessionStatus.Open)
                {
                    return ScanningErrors.SessionClosed;
                }

                await db.ScanSnaps.Entry(snap).ReloadAsync(cancellationToken);
                if (snap.ServerReadAt is not null)
                {
                    return await RowsOfAsync(session, snap, cancellationToken);
                }

                // The rows the phone's identify made for this snap, read fresh under the lock: what the person did with them is what counts.
                var phoneRows = await db.ScanCandidates
                    .Where(c => c.SessionId == session.Id && c.SnapId == snap.Id
                        && (c.Source == CandidateSource.PictureText || c.Source == CandidateSource.PictureAppleModel))
                    .OrderBy(c => c.Seq)
                    .ToListAsync(cancellationToken);
                var picked = await ShelfSnapSettle.PickedAsync(db, phoneRows, cancellationToken);
                // A cover's read is saved as it came; the cards are picked over the rows once it is in (below).
                var settled = cover
                    ? new ShelfSnapSettle.Settled([.. made], [])
                    : ShelfSnapSettle.Settle(
                        made, madeFacts, phoneRows, await ShelfSnapSettle.KindsAsync(db, [.. made, .. phoneRows], cancellationToken), picked);

                var nextSeq = (await db.ScanCandidates.Where(c => c.SessionId == session.Id).MaxAsync(c => (int?)c.Seq, cancellationToken) ?? 0) + 1;
                // Every read of the server is saved, in its order: one a phone row stands in for is saved already skipped as a repeat of that row
                // (the skip a job-answered server row gets from ServerReadRepeat), so the whole read can be found again when a phone row answers
                // later and the snap is settled again; the app shows it as skipped, never as a card.
                var standingIn = new HashSet<ScanCandidate>((settled.StandsIn ?? []).Select(pair => pair.Server), ReferenceEqualityComparer.Instance);
                foreach (var candidate in made.Where(c => settled.Added.Contains(c) || standingIn.Contains(c)))
                {
                    var folded = standingIn.Contains(candidate);
                    if (folded)
                    {
                        CandidateSkip.Apply(candidate, RepeatReads.StepName);
                    }

                    db.ScanCandidates.Add(candidate);
                    var entry = db.ScanCandidates.Entry(candidate);
                    entry.Property(c => c.Seq).CurrentValue = nextSeq++; // Seq is history, so it is written through EF
                    if (settled.Places is { } places && places.TryGetValue(candidate, out var place))
                    {
                        // Its place on the photo (#835): init-only, so written through the entry as identify writes them.
                        entry.Property(c => c.SegmentId).CurrentValue = place.SegmentId;
                        if (place.BoxFrom is { } from)
                        {
                            entry.Property(c => c.BoxX).CurrentValue = from.BoxX;
                            entry.Property(c => c.BoxY).CurrentValue = from.BoxY;
                            entry.Property(c => c.BoxW).CurrentValue = from.BoxW;
                            entry.Property(c => c.BoxH).CurrentValue = from.BoxH;
                            entry.Property(c => c.BoxSource).CurrentValue = from.BoxSource;
                        }
                    }

                    if (!folded)
                    {
                        added.Add(candidate); // a folded read is not news to the phone: the row it stands in for is already its card
                    }
                }

                foreach (var row in settled.LeftOut)
                {
                    CandidateSkip.Apply(row, ServerDidNotSee.StepName);
                    skipped.Add(row);
                }

                if (cover)
                {
                    var rows = await CoverSettle.RowsAsync(db, snap, cancellationToken);
                    rows.AddRange(made); // not saved yet, so not found by the query
                    var verdict = CoverSettle.Apply(db, snap, rows);
                    added = [.. made.Where(verdict.Cards.Contains)];
                    skipped = verdict.NewlySkipped;
                }

                snap.ServerReadAt = clock.GetUtcNow();
                await db.SaveChangesAsync(cancellationToken);
                _keptHere = true;
            }

            // A read the providers ran out of time for is finished by the same job that finishes identify's (on a cover, also one not showing now).
            var pending = (cover ? made : added).Where(c => c.Resolution == CandidateResolution.Pending)
                .Select(c => new JobToEnqueue(
                    new IdentifyItems.ResolveJob(session.LibraryId, session.Id, c.Id, userId),
                    new JobEnqueueOptions(null, $"{IdentifyItems.ResolveJobType}:{c.Id}")))
                .ToList();
            if (pending.Count > 0)
            {
                await jobs.EnqueueManyAsync(IdentifyItems.ResolveJobType, pending, cancellationToken);
            }

            return new ShelfReadAnswer(new CandidatesDto(await CandidateProjection.ToDtosAsync(db, [.. added, .. skipped], cancellationToken)), found.Count);
        }

        /// <summary>
        /// What a second request for the same snap answers: the rows the first read added, in order, then the phone's rows it skipped
        /// (each as it is now: one the person put back since is shown as they left it).
        /// </summary>
        private async Task<Result<ShelfReadAnswer>> RowsOfAsync(ScanSession session, ScanSnap snap, CancellationToken cancellationToken)
        {
            var rows = await db.ScanCandidates.AsNoTracking()
                .Where(c => c.SessionId == session.Id && c.SnapId == snap.Id)
                .OrderBy(c => c.Seq)
                .ToListAsync(cancellationToken);
            var added = rows.Where(c => c.Source == CandidateSource.PictureServerModel
                && SkipReasons.Of(c.Decision, c.AlreadyOwnedCount, CandidateJson.ReadTrace(c.TraceJson)) != SkipReason.Repeat);
            var skipped = rows.Where(c => c.Source != CandidateSource.PictureServerModel
                && CandidateJson.ReadTrace(c.TraceJson).Steps.Any(step => step.Provider == ServerDidNotSee.StepName));
            return new ShelfReadAnswer(new CandidatesDto(await CandidateProjection.ToDtosAsync(db, [.. added, .. skipped], cancellationToken)), 0);
        }
        /// <summary>
        /// Grounds the reads the way <c>identify</c> does, within its budget: the catalogue and the providers are asked for every read at
        /// once, a read that found nothing is asked again trimmed, then the series pass and the kind pass over the whole shelf. A read the
        /// budget runs out on comes back Pending. A <paramref name="cover"/> is one item: the passes over a whole shelf are not made.
        /// </summary>
        private async Task<List<BarcodeResolution>> GroundAsync(List<CleanItem> items, bool cover, CancellationToken cancellationToken)
        {
            var answers = new BarcodeResolution[items.Count];
            var toAsk = new List<int>();
            for (var i = 0; i < items.Count; i++)
            {
                if (items[i].Facts.SearchText is null)
                {
                    answers[i] = grounding.Score(items[i].Facts, items[i].Profile, LocalPool.Empty, ProviderAnswers.None);
                }
                else
                {
                    toAsk.Add(i);
                }
            }

            var pools = await grounding.FindLocalManyAsync([.. toAsk.Select(i => items[i].Facts)], cancellationToken);
            var local = new Dictionary<int, LocalPool>();
            for (var k = 0; k < toAsk.Count; k++)
            {
                local[toAsk[k]] = pools[k];
            }

            using (ProviderCalls.FailFast()) // a person is waiting
            {
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                budget.CancelAfter(options.ResolveBudget);
                using var places = new SemaphoreSlim(Math.Max(1, options.Parallelism));
                var started = Stopwatch.GetTimestamp();
                Task<ProviderAnswers> Ask(ReadFacts facts) => AskOneAsync(facts, places, started, budget.Token, cancellationToken);

                // A read nothing matched is then asked for its film's alternative titles, once, after its place is given back: the
                // reads waiting for a place are not held up by it.
                var asked = await Task.WhenAll(toAsk.Select(async i =>
                {
                    var providers = await Ask(items[i].Facts);
                    return (Index: i, Answers: await grounding.WithAlternativeTitlesAsync(
                        items[i].Facts, items[i].Profile, local[i], providers, cancellationToken, budget.Token));
                }));
                var scored = asked.Select(a => (a.Index, a.Answers, Answer: grounding.Score(items[a.Index].Facts, items[a.Index].Profile, local[a.Index], a.Answers))).ToList();
                var retried = await grounding.RetryTrimmedAsync(
                    [.. scored.Select(s => new TrimmedRetry(items[s.Index].Facts, items[s.Index].Profile, s.Answer, Ask, budget.Token, local[s.Index]))],
                    cancellationToken);
                var last = await Task.WhenAll(scored.Select((s, k) => grounding.WithSubtitledWorksAsync(
                    items[s.Index].Facts, items[s.Index].Profile, local[s.Index], s.Answers, s.Answer, retried[k], cancellationToken, budget.Token)));
                for (var k = 0; k < scored.Count; k++)
                {
                    answers[scored[k].Index] = last[k];
                }

                if (cover)
                {
                    return [.. answers];
                }

                using var passes = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                passes.CancelAfter(SeriesNeighbour.Budget);
                Task<ProviderAnswers> AskAgain(ReadFacts facts) => AskOneAsync(facts, places, Stopwatch.GetTimestamp(), passes.Token, cancellationToken);

                var withSeries = await grounding.RetrySeriesAsync(
                    [.. items.Select((item, i) => new SeriesRetry(item.Facts, item.Profile, item.Box, answers[i], AskAgain, passes.Token))],
                    (releaseIds, token) => SeriesNeighbour.LocalTitlesAsync(db, releaseIds, token),
                    cancellationToken);
                for (var i = 0; i < items.Count; i++)
                {
                    answers[i] = withSeries[i];
                }

                using var kindPass = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                kindPass.CancelAfter(ShotKindRule.Budget);
                Task<ProviderAnswers> AskKind(ReadFacts facts) => AskOneAsync(facts, places, Stopwatch.GetTimestamp(), kindPass.Token, cancellationToken);

                var withKind = await grounding.RetryShotKindAsync(
                    [.. items.Select((item, i) => new ShotKindRetry(item.Facts, item.Profile, answers[i], AskKind, kindPass.Token))],
                    null,
                    (releaseIds, token) => ShotKindRule.LocalKindsAsync(db, releaseIds, token),
                    cancellationToken,
                    localTitles: (releaseIds, token) => SeriesNeighbour.LocalTitlesAsync(db, releaseIds, token));
                for (var i = 0; i < items.Count; i++)
                {
                    answers[i] = withKind[i];
                }
            }

            return [.. answers];
        }

        /// <summary>Asks the providers about one read when a place is free, within the budget; an ask the budget runs out on, or that fails, is a failed answer (Pending), never an exception.</summary>
        private async Task<ProviderAnswers> AskOneAsync(ReadFacts facts, SemaphoreSlim places, long started, CancellationToken budget, CancellationToken cancellationToken)
        {
            try
            {
                await places.WaitAsync(budget);
                try
                {
                    return await grounding.AskProvidersAsync(facts, cancellationToken, budget);
                }
                finally
                {
                    places.Release();
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return Failed("budget", "timeout", started);
            }
#pragma warning disable CA1031 // Whatever goes wrong with one item must not fail the picture.
            catch (Exception exception) when (exception is not OperationCanceledException)
#pragma warning restore CA1031
            {
                logger.LogWarning("Looking up a shelf read failed ({Failure}); leaving it pending.", exception.GetType().Name);
                return Failed("resolver", "failed", started);
            }
        }

        private static ProviderAnswers Failed(string provider, string outcome, long started) =>
            new([], [new TraceStep(provider, outcome, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds)], true);
    }
}
