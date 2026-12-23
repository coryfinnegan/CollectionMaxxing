using CollectionMaxxing.Application.Accounts;
using CollectionMaxxing.Application.Common;
using CollectionMaxxing.Domain.Common;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CollectionMaxxing.Application.Evals;

/// <summary>
/// The worker's other job, after the resumable run's: when the API starts as another server version than the one that made the latest result, ground and
/// score the last phone run's kept readings (<c>latest-inputs.json</c>) again with this version's own code, as a new run marked with the run it came from.
/// Most recognition fixes change only the PC's half of a run, so this measures one minutes after it deploys, with no phone. A phone-side fix still needs
/// a phone run.
/// <list type="bullet">
/// <item>It decides once per start, whatever the answer, and a try that fails is logged by the type of its error and not repeated until the next start.</item>
/// <item>A photo whose grounding fails is tried again after a wait, as in the phone run, and given up on alone only after the last try (<c>grounding_failed</c>
/// in the skipped list); the rest are scored. The re-scored run is partial when the phone's was, or when a photo was given up here, and not otherwise.
/// When no photo can be grounded nothing is written.</item>
/// <item>It never touches an open run. A run that opens while it works, waits between tries included, stops it at once, and the phone run goes ahead;
/// nothing half done is written.</item>
/// <item>An empty <c>reground.request</c> file in the results folder asks for one now, even when the version is unchanged. The file is deleted as the
/// request is taken, and it waits while a phone run is open.</item>
/// <item>It acts as the person who opened the run, with the libraries they belong to now, as the phone run's grounding does, and it grounds with the same
/// <see cref="EvalRunScoring.GroundPhotoAsync"/> and a fresh memo. It writes the usual result files, and no draft truth files.</item>
/// </list>
/// </summary>
public sealed class EvalRegrounder(
    IGoldenSet golden,
    IEvalResults results,
    IEvalInputs inputs,
    IEvalAnswerRecordings recordings,
    IEvalRunStore store,
    EvalRunCoordinator coordinator,
    EvalRunScoring scoring,
    CurrentUser currentUser,
    IMembershipReader memberships,
    IOptions<EvalsOptions> options,
    IIdGenerator ids,
    TimeProvider clock,
    ILogger<EvalRegrounder> logger,
    IServerReadings? serverReadings = null)
{
    /// <summary>
    /// How long to wait before the first try at the photos the server's reader did not read (a busy graphics card is usually a game or a render, which takes
    /// a while). Each later pause is twice the one before, up to <see cref="UnreadMaxPause"/>.
    /// </summary>
    public static readonly TimeSpan UnreadRetryPause = TimeSpan.FromMinutes(10);

    /// <summary>The longest pause between two tries.</summary>
    public static readonly TimeSpan UnreadMaxPause = TimeSpan.FromHours(1);

    /// <summary>
    /// How many times the unread photos are tried again before the worker stops until the next start or run, so a reader that is down for hours does not spin.
    /// </summary>
    public const int UnreadMaxTries = 8;

    private static readonly DomainError NothingGrounded = new(ErrorKind.Conflict, "evals.nothing_grounded", "None of the kept phone readings could be grounded.");

    /// <summary>
    /// How long to wait after the first, second… failure of a photo before trying it again: the phone run's own waits, short of its last (longest)
    /// one, since this is a one-off re-score with nobody waiting on an answer. One more failure than there are waits gives the photo up.
    /// </summary>
    private static readonly IReadOnlyList<TimeSpan> RetryAfter = [.. EvalRunProcessor.RetryAfter.Take(EvalRunProcessor.RetryAfter.Count - 1)];

    public async Task<EvalRunStep> StepAsync(EvalRunProgress progress, CancellationToken cancellationToken)
    {
        var step = await RegroundStepAsync(progress, cancellationToken);
        return step == EvalRunStep.Idle ? await RetryUnreadAsync(progress, cancellationToken) : step;
    }

    private async Task<EvalRunStep> RegroundStepAsync(EvalRunProgress progress, CancellationToken cancellationToken)
    {
        if (!golden.IsAvailable || !store.IsConfigured || !inputs.IsConfigured)
        {
            return EvalRunStep.Idle;
        }

        // Once it has decided, and with no request file, there is nothing to look at: the common pass reads no run file at all.
        if (progress.RegroundDecided && !inputs.HasRegroundRequest())
        {
            return EvalRunStep.Idle;
        }

        if (await RunIsOpenAsync(cancellationToken))
        {
            if (!progress.RegroundWaitLogged)
            {
                progress.RegroundWaitLogged = true;
                logger.LogInformation("Eval re-ground: waiting for the open phone run to finish; its readings are never touched.");
            }

            return EvalRunStep.Idle;
        }

        var requested = inputs.TakeRegroundRequest();
        if (!requested && progress.RegroundDecided)
        {
            return EvalRunStep.Idle;
        }

        var latest = results.LoadLatestSummary();
        if (!requested && !NeedsRegrounding(progress, latest))
        {
            return EvalRunStep.Idle;
        }

        return KeptFor(latest) is { } kept ? await RegroundAsync(progress, kept, requested, cancellationToken) : EvalRunStep.Idle;
    }

    /// <summary>The automatic check, made once per start: true when the latest result was made by another server version than this one.</summary>
    private bool NeedsRegrounding(EvalRunProgress progress, EvalSummary? latest)
    {
        progress.RegroundDecided = true;
        if (!options.Value.RegroundOnStart)
        {
            logger.LogInformation("Eval re-ground on start is switched off (Evals:RegroundOnStart); a reground.request file still asks for one.");
            return false;
        }

        if (latest?.ServerNotRead is not null && serverReadings is { IsConfigured: true })
        {
            // The reader owes photos of the result this start finds: try them now (a new server version re-grounds below, which reads them anyway). Switched off with the re-ground.
            progress.Unread = new UnreadServerPhotos(0, clock.GetUtcNow());
        }

        var sha = BuildSha.Resolve(options.Value);
        if (latest is null)
        {
            logger.LogInformation("Eval re-ground: there is no result yet, so there is nothing to re-ground.");
            return false;
        }

        if (latest.BuildSha == sha)
        {
            if (logger.IsEnabled(LogLevel.Information))
            {
                logger.LogInformation("Eval re-ground: the last result was made by this server version ({Sha}), so there is nothing to re-ground.", sha);
            }

            return false;
        }

        return true;
    }

    /// <summary>The kept readings when they are the ones the latest result came from, else null (said in the log).</summary>
    private KeptRunInputs? KeptFor(EvalSummary? latest)
    {
        if (inputs.Load() is not { } kept)
        {
            logger.LogInformation("Eval re-ground: the PC holds no phone readings of the last run, so there is nothing to re-ground.");
            return null;
        }

        // The latest result came from these readings if it is their run, or the run made from them on an earlier start.
        if (latest is not null && latest.RunId != kept.RunId && latest.RegroundedFrom?.RunId != kept.RunId)
        {
            logger.LogInformation("Eval re-ground: the kept phone readings belong to another run than the latest result, so they are not scored over it.");
            return null;
        }

        return kept;
    }

    private async Task<EvalRunStep> RegroundAsync(EvalRunProgress progress, KeptRunInputs kept, bool requested, CancellationToken stopping)
    {
        progress.RegroundDecided = true; // one try per start, a requested one included: a failed request is not followed by an automatic retry
        // The token is taken before the open run is looked at again: a run opened from here on cancels it, and one opened before is seen by the look.
        using var interrupted = CancellationTokenSource.CreateLinkedTokenSource(stopping, coordinator.RunOpenedToken);
        try
        {
            if (logger.IsEnabled(LogLevel.Information))
            {
                logger.LogInformation(
                    "Eval re-ground: scoring the phone readings of run {RunId} again with server version {Sha} ({Why}).",
                    kept.RunId,
                    BuildSha.Resolve(options.Value),
                    requested ? "requested" : "new server version");
            }

            var scored = await GroundAndScoreAsync(kept, interrupted.Token);
            if (scored is null)
            {
                return Interrupted(progress);
            }

            if (!scored.IsSuccess)
            {
                logger.LogWarning("Eval re-ground failed ({Failure}); it is tried again on the next start or request.", scored.Error!.Code);
                return EvalRunStep.Idle;
            }

            ArmRetry(progress, scored.Value.Summary, 0);
            return EvalRunStep.Worked;
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (interrupted.IsCancellationRequested)
        {
            await Task.Yield(); // the cancelling thread may be running this inline: carry on from the pool
            return Interrupted(progress);
        }
        catch (Exception exception)
        {
            // The message may name a path or a title; only the type is logged. The decision stays made: no new try before the next start or request.
            logger.LogWarning("Eval re-ground failed ({Failure}); it is tried again on the next start or request.", exception.GetType().Name);
            return EvalRunStep.Idle;
        }
    }

    /// <summary>After a result is written: when it lacks photos the reader did not read, the next try at them is due after the pause, until the tries are used up.</summary>
    private void ArmRetry(EvalRunProgress progress, EvalSummary written, int tries)
    {
        if (written.ServerNotRead is null || serverReadings is not { IsConfigured: true })
        {
            progress.Unread = null;
            return;
        }

        if (tries >= UnreadMaxTries)
        {
            progress.Unread = null;
            logger.LogWarning("Eval re-ground: the server's reader still has {Count} photos unread after {Tries} tries; no more until the next start or run.", written.ServerNotRead.PhotoIds.Count, tries);
            return;
        }

        progress.Unread = new UnreadServerPhotos(tries, clock.GetUtcNow() + PauseAfter(tries));
    }

    private static TimeSpan PauseAfter(int tries) =>
        TimeSpan.FromTicks(Math.Min(UnreadRetryPause.Ticks * (1L << Math.Min(tries, 16)), UnreadMaxPause.Ticks));

    /// <summary>
    /// The server's reader did not read some golden photos of the latest result (a busy graphics card made its reads time out): once the pause is over and no phone run
    /// is open, read just those again, at the reader's own turn (<see cref="IServerReadings"/> waits on the same gate as the scanner), and score the kept readings again
    /// when they are all in (or, on the last try, when more are in than before). The pause is on the injected clock, the tries are bounded
    /// (<see cref="UnreadMaxTries"/>) and a phone run that opens stops the read at once. A pass with nothing owed reads no file.
    /// </summary>
    private async Task<EvalRunStep> RetryUnreadAsync(EvalRunProgress progress, CancellationToken stopping)
    {
        if (progress.Unread is not { } due || clock.GetUtcNow() < due.DueAt || serverReadings is not { IsConfigured: true } || !golden.IsAvailable || !store.IsConfigured || !inputs.IsConfigured)
        {
            return EvalRunStep.Idle;
        }

        if (await RunIsOpenAsync(stopping))
        {
            return EvalRunStep.Idle; // waits for the run; the state stays
        }

        var latest = results.LoadLatestSummary();
        if (latest?.ServerNotRead is not { } owed || KeptFor(latest) is not { } kept)
        {
            progress.Unread = null;
            return EvalRunStep.Idle;
        }

        using var interrupted = CancellationTokenSource.CreateLinkedTokenSource(stopping, coordinator.RunOpenedToken);
        var tries = due.Tries + 1;
        try
        {
            var stillUnread = 0;
            foreach (var photoId in owed.PhotoIds)
            {
                // Only these photos are read: every other reading is kept on disk and not asked for again.
                if (await ReadOneAsync(photoId, interrupted.Token) is false)
                {
                    stillUnread++;
                }
            }

            if (logger.IsEnabled(LogLevel.Information))
            {
                logger.LogInformation("Eval re-ground: tried the server's reader again on {Count} photos (try {Try} of {Tries}); {Left} still unread.", owed.PhotoIds.Count, tries, UnreadMaxTries, stillUnread);
            }

            var improved = stillUnread < owed.PhotoIds.Count;
            if (stillUnread > 0 && !(improved && tries >= UnreadMaxTries))
            {
                progress.Unread = tries >= UnreadMaxTries ? null : new UnreadServerPhotos(tries, clock.GetUtcNow() + PauseAfter(tries));
                if (progress.Unread is null)
                {
                    logger.LogWarning("Eval re-ground: the server's reader still has {Count} photos unread after {Tries} tries; no more until the next start or run.", stillUnread, tries);
                }

                return EvalRunStep.Idle;
            }

            var scored = await GroundAndScoreAsync(kept, interrupted.Token);
            if (scored is null)
            {
                progress.Unread = due; // a phone run opened: nothing was written, and the tries made do not count against this one
                return EvalRunStep.Idle;
            }

            if (!scored.IsSuccess)
            {
                logger.LogWarning("Eval re-ground of the unread photos failed ({Failure}); no more tries until the next start or run.", scored.Error!.Code);
                progress.Unread = null;
                return EvalRunStep.Idle;
            }

            ArmRetry(progress, scored.Value.Summary, tries);
            return EvalRunStep.Worked;
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (interrupted.IsCancellationRequested)
        {
            await Task.Yield();
            progress.Unread = due; // a phone run opened: it goes ahead, and this try is made again afterwards
            logger.LogInformation("Eval re-ground: reading the unread photos stopped because a phone run was opened; the phone run goes ahead.");
            return EvalRunStep.Idle;
        }
        catch (Exception exception)
        {
            logger.LogWarning("Eval re-ground of the unread photos failed ({Failure}); no more tries until the next start or run.", exception.GetType().Name);
            progress.Unread = null;
            return EvalRunStep.Idle;
        }
    }

    /// <summary>One read of a photo the reader owes. True when it was read (or is not the reader's to read any more), false when it ended unread again. Never throws but for cancellation.</summary>
    private async Task<bool> ReadOneAsync(string photoId, CancellationToken cancellationToken)
    {
        try
        {
            return await serverReadings!.ReadAsync(photoId, false, cancellationToken) is not { } reading || ServerNotReadReasons.Of(reading.Result.Status) is null;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Eval re-ground: reading an unread photo failed ({Failure}).", exception.GetType().Name);
            return false;
        }
    }

    /// <summary>A phone run opened, so nothing was written. The next pass after that run (or its discarding) decides afresh.</summary>
    private EvalRunStep Interrupted(EvalRunProgress progress)
    {
        progress.RegroundDecided = false;
        logger.LogInformation("Eval re-ground: stopped because a phone run was opened; the phone run goes ahead.");
        return EvalRunStep.Idle;
    }

    /// <summary>Grounds and scores the kept readings as a new run. Null when a phone run is open: nothing was written.</summary>
    private async Task<Result<EvalRunResult>?> GroundAndScoreAsync(KeptRunInputs kept, CancellationToken cancellationToken)
    {
        if (await RunIsOpenAsync(cancellationToken))
        {
            return null;
        }

        // A job has no signed-in caller: act as the person who opened the run, with the libraries they belong to now.
        if (kept.OpenedBy is { } opener)
        {
            currentUser.Initialize(opener, await memberships.GetMembershipsAsync(opener, cancellationToken));
        }

        var skipped = new List<SkippedPhoto>(kept.Skipped);
        var truthSet = scoring.Prepare(kept.Photos.Select(p => p.PhotoId).Distinct(StringComparer.Ordinal), skipped);
        var memo = new EvalGroundingMemo();
        // The answers the phone run's own scoring recorded: served as they were, whatever the providers, their cache and the library did since. A run from before
        // recordings has none: this re-score records as it goes, and the next one replays.
        var recording = recordings.Load(kept.RunId) ?? new EvalAnswerRecording(kept.RunId, kept.ReadAt, EvalRecordingOrigin.Missing);
        var photos = new List<GroundedPhoto>();
        var givenUp = 0;
        foreach (var photo in kept.Photos.Where(p => truthSet.Listing.ContainsKey(p.PhotoId)))
        {
            if (await GroundWithRetriesAsync(photo, memo, recording, cancellationToken) is { } grounded)
            {
                photos.AddRange(grounded);
            }
            else
            {
                skipped.Add(new SkippedPhoto(photo.PhotoId, EvalRunProcessor.GroundingFailed));
                givenUp++;
            }

            // The token stops a wait on a provider, or between tries, at once; this stops the work between photos as well.
            cancellationToken.ThrowIfCancellationRequested();
            if (await RunIsOpenAsync(cancellationToken))
            {
                return null;
            }
        }

        if (photos.Count == 0)
        {
            return NothingGrounded; // a result with no photo in it must not replace a real one, whether none grounded or none was kept
        }

        // Written under the gate, after one last look: a run that opens after this starts to write waits for it, and one that opened before is left alone.
        using var gate = await coordinator.EnterAsync(cancellationToken);
        if (store.Load() is { State: not OpenRunState.Done })
        {
            return null;
        }

        var run = new EvalRunToScore(
            ids.NewId().ToString("N"),
            clock.GetUtcNow(),
            kept.Device,
            kept.ConfigVersion,
            kept.Partial || givenUp > 0, // the phone's own flag, and partial besides only when this re-ground had to leave a photo out
            kept.BaselineNote,
            photos,
            new EvalRegroundedFrom(kept.RunId, kept.ReadAt),
            recording);
        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation("Eval re-ground grounded {Grounded} distinct reads and reused {Reused} repeats.", memo.Grounded, memo.Reused);
        }

        return await scoring.ScoreAsync(run, truthSet, skipped, cancellationToken);
    }

    /// <summary>
    /// Grounds one photo's reads, trying again after a wait when it fails, as a phone run does (<see cref="EvalRunProcessor"/>). Null once the last
    /// try has failed too: the photo is given up on. The wait runs on the injected clock, and a run that opens while it waits cancels it at once
    /// (<paramref name="cancellationToken"/> is the one <see cref="RegroundAsync"/> links to the open-run token), so nothing is written.
    /// </summary>
    private async Task<IReadOnlyList<GroundedPhoto>?> GroundWithRetriesAsync(KeptPhoto photo, EvalGroundingMemo memo, EvalAnswerRecording recording, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await scoring.GroundPhotoAsync(photo.Results, memo, cancellationToken, ServerReadMode.Read, recording);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                // Only the type of the error is logged: its message may name a path or a title.
                if (attempt >= RetryAfter.Count)
                {
                    logger.LogError(
                        "Eval re-ground: a photo could not be grounded after {Tries} tries ({Failure}); it is left out of the score.", attempt + 1, exception.GetType().Name);
                    return null;
                }

                logger.LogWarning(
                    "Eval re-ground: a photo could not be grounded ({Failure}); try {Try} of {Tries}, again soon.", exception.GetType().Name, attempt + 1, RetryAfter.Count + 1);
                await Task.Delay(RetryAfter[attempt], clock, cancellationToken);
            }
        }
    }

    /// <summary>Whether a phone run is open or being scored. Read under the gate, as every writer of the run file holds it, so a read never meets a write half way.</summary>
    private async Task<bool> RunIsOpenAsync(CancellationToken cancellationToken)
    {
        using var gate = await coordinator.EnterAsync(cancellationToken);
        return store.Load() is { State: not OpenRunState.Done };
    }
}
