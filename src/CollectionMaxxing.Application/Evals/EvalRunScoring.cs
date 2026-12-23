using CollectionMaxxing.Application.Common;
using CollectionMaxxing.Application.Scanning.Identify;
using CollectionMaxxing.Application.ShelfReading;
using CollectionMaxxing.Domain.Catalog;
using CollectionMaxxing.Domain.Catalog.Matching;
using CollectionMaxxing.Domain.Common;
using CollectionMaxxing.Domain.Items;
using CollectionMaxxing.Domain.Scanning;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CollectionMaxxing.Application.Evals;

/// <summary>The golden photos a run covers, the truth of those that have a valid truth file, and the ones that have none (a draft is written for them).</summary>
public sealed record EvalTruthSet(
    IReadOnlyDictionary<string, GoldenPhotoDto> Listing,
    IReadOnlyDictionary<string, TruthEntry> Truths,
    IReadOnlyList<string> WithoutTruth);

/// <summary>
/// A run ready to be scored: who ran it, and every engine result of every photo, grounded. <c>RegroundedFrom</c> is set when the PC made the run by
/// itself from an earlier run's kept phone readings: the summary carries it, the report says so, and no draft truth files are written for it.
/// <c>Recording</c> is the provider answers the grounding of this run used (<see cref="EvalAnswerRecording"/>), kept with the run's files once it is scored.
/// </summary>
public sealed record EvalRunToScore(
    string RunId,
    DateTimeOffset At,
    EvalDevice Device,
    string ConfigVersion,
    bool Partial,
    string? BaselineNote,
    IReadOnlyList<GroundedPhoto> Photos,
    EvalRegroundedFrom? RegroundedFrom = null,
    EvalAnswerRecording? Recording = null);

/// <summary>
/// The two halves of a run that every way of making one shares: grounding what the phone read in one photo through the code <c>/identify</c> uses,
/// and scoring grounded photos against the truth files with the live scoring options, writing the result files, the report and the draft truth files.
/// The one-shot route (<see cref="SubmitEvalRun"/>) does both inside its request; the resumable run grounds each photo in the background as it arrives and scores
/// once when the phone finishes. Both write the same files.
/// </summary>
public sealed class EvalRunScoring(
    IGoldenSet golden,
    IEvalResults results,
    EvalGrounder grounder,
    IOptions<EvalsOptions> options,
    IOptionsMonitor<ScoringOptions> scoring,
    ILogger<EvalRunScoring> logger,
    IServerReadings? serverReadings = null,
    IEvalAnswerRecordings? recordings = null)
{
    /// <summary>Grounds the items one engine read in one photo, as a dry run (nothing is persisted), and keeps what the PC knows of the reading.</summary>
    private async Task<GroundedPhoto> GroundAsync(
        EvalPhotoInput result,
        EvalGroundingMemo memo,
        CancellationToken cancellationToken,
        IReadOnlyList<WorkKind?>? kindsOfTheSnap = null,
        IReadOnlyCollection<string>? platformsOfTheSnap = null,
        IdentifyKind identifyKind = IdentifyKind.Shelf,
        bool oneItem = false)
    {
        var shot = result.Outcome == EvalOutcome.Ok
            ? await grounder.GroundWithSkipsAsync(result.Engine!.Value, result.Items ?? [], memo, result.PrintKind, cancellationToken, kindsOfTheSnap, platformsOfTheSnap, identifyKind, oneItem)
            : new GroundedShot([], 0);
        var items = shot.Items;
        return new GroundedPhoto(
            result.PhotoId!,
            EnumText.ToText(result.Engine!.Value),
            result.FellBackFrom is { } reason ? EnumText.ToText(reason) : null,
            EnumText.ToText(result.Outcome!.Value),
            items,
            result.UnreadableCount ?? 0,
            result.LatencyMs!.Value,
            result.FirstItemMs,
            EnumText.ToText(result.Thermal!.Value),
            result.CapturedCount ?? 0,
            result.CapturedAt,
            result.DuplicateRescan is { } evidence
                ? new DuplicateRescan(evidence.OwnedHits, evidence.AnsweredOnCard, evidence.UnsolicitedAdds)
                : null,
            result.Engine == ScanEngine.VisionPipeline ? result.OcrLines?.Select(l => new GroundedOcrLine(l.Text!, l.X!.Value, l.Y!.Value, l.Width!.Value, l.Height!.Value)).ToList() : null,
            result.Engine == ScanEngine.VisionPipeline ? result.OcrPieces?.Select(p => (IReadOnlyList<int>)[.. p]).ToList() : null,
            EvalCoverCue.Clean(result.CoverCue),
            result.Engine == ScanEngine.VisionPipeline && result.PrintKind is { } printKind ? EnumText.ToText(printKind) : null,
            OcrProbes: result.Engine == ScanEngine.VisionPipeline ? GroundedProbes(result.OcrProbes) : null,
            TimedOut: result.TimedOut == true ? true : null,
            SkippedSegments: shot.SkippedSegments > 0 ? shot.SkippedSegments : null,
            SkippedItems: shot.Skipped is { Count: > 0 } ? shot.Skipped : null);
    }

    /// <summary>The probes as the PC keeps them. The checks at the door have already made every field present and within range; nothing here scores them.</summary>
    private static List<GroundedOcrProbe>? GroundedProbes(IReadOnlyList<EvalOcrProbeInput>? probes) =>
        probes?.Select(p => new GroundedOcrProbe(
            p.Name!,
            p.Ms!.Value,
            [.. p.Lines!.Select(l => new GroundedOcrProbeLine(l.Text!, l.Confidence!.Value, l.Pass!.Value, l.X!.Value, l.Y!.Value, l.Width!.Value, l.Height!.Value))])).ToList();

    /// <summary>
    /// Grounds every engine row of one photo, as <see cref="GroundAsync"/> grounds one, and then, only for a shelf's apple_model row
    /// when its vision_pipeline row named the shelf's printed kind, grounds the model's same items again with that kind lent
    /// (<see cref="GroundedPhoto.ItemsLentPrint"/>): the way <c>/identify</c> grounds the model's and Vision's reads of one snap
    /// together, so <see cref="EvalCombination"/> can ground the model-only places it takes from this row as the app does. The
    /// apple_model row's own <see cref="GroundedPhoto.Items"/> gets no second grounding, so it stays whatever its own upload asked
    /// for — the phone never sends a print on that photo, so today it always measures the model alone. The memo already answers a
    /// read whose cleaning the lent kind does not change, so only a read the print denies is asked again.
    /// The vision_pipeline row's kind pass is also told the kinds of the model's standing reads (<see cref="EvalCombination.StandingModelKinds"/>:
    /// those the app would send, the shelf's print backs or sitting on a Vision read), as <c>/identify</c> is on the phone when the model runs;
    /// that row's shot kind is no longer Vision's alone, and a model read the app would not send does not vote.
    /// </summary>
    /// <remarks>
    /// With <paramref name="server"/> other than <see cref="ServerReadMode.None"/> and a reader set up (<see cref="IServerReadings.IsConfigured"/>), the server also reads the photo itself and a
    /// <see cref="ServerEngines.Model"/> row is added after every row above, grounded as the model's items are and with the printed kind lent too
    /// (<see cref="GroundServerRowAsync"/>). It reads nothing the phone's rows are made from: no row above, and no <c>printedPlatforms</c>, changes for it.
    /// A live phone run only uses a cached reading (<see cref="ServerReadMode.CachedOnly"/>), the re-ground reads on a miss, the one-shot route never asks.
    /// A failure of the server row (anything but cancellation) gives that photo an error row and never touches the phone's rows.
    /// </remarks>
    public async Task<IReadOnlyList<GroundedPhoto>> GroundPhotoAsync(
        IReadOnlyList<EvalPhotoInput> results,
        EvalGroundingMemo memo,
        CancellationToken cancellationToken,
        ServerReadMode server = ServerReadMode.None,
        EvalAnswerRecording? recording = null)
    {
        using var recordingScope = recording?.Begin(); // the provider answers and the catalogue cutoff of this run, for this flow and the tasks it starts
        results = [.. results.Select(EvalSpineLines.Rebuild)]; // a run from before the phone sent each spine's lines gets them from its pieces
        // The app sends one identify per snap holding both engines' reads, so a platform printed on any line of the shot is printed for every
        // read of it: each row is told the platforms of all the rows' lines (IdentifyCleaning.PrintedPlatforms).
        var printedPlatforms = IdentifyCleaning.PrintedPlatforms(
            results.Where(r => r.Outcome == EvalOutcome.Ok).SelectMany(r => r.Items ?? []).Select(i => i.Read));
        var grounded = new List<GroundedPhoto>(results.Count);
        var oneItem = results.Count > 0 && results[0].PhotoId is { } shotId && EvalShots.IsOneItem(golden, shotId);
        var appleIndex = -1;
        var visionIndex = -1;
        for (var i = 0; i < results.Count; i++)
        {
            grounded.Add(await GroundAsync(results[i], memo, cancellationToken, platformsOfTheSnap: printedPlatforms, oneItem: oneItem));
            if (results[i].Engine == ScanEngine.AppleModel)
            {
                appleIndex = i;
            }
            else if (results[i].Engine == ScanEngine.VisionPipeline)
            {
                visionIndex = i;
            }
        }

        // The app sends one identify per snap holding both engines' reads, so the shot's kind is taken from Vision's reads and the model's
        // together. Only the model reads the app would send vote (EvalCombination.StandingModelKinds: the print backs them, or they sit on
        // a Vision read), so the Vision row's kind pass is told the kinds those name and the row is grounded again with them; the memo
        // answers every read the kinds do not change.
        if (appleIndex >= 0 && visionIndex >= 0 && results[appleIndex].Outcome == EvalOutcome.Ok && results[visionIndex].Outcome == EvalOutcome.Ok
            && EvalCombination.StandingModelKinds(grounded[visionIndex], grounded[appleIndex]) is { Count: > 0 } modelKinds)
        {
            grounded[visionIndex] = await GroundAsync(results[visionIndex], memo, cancellationToken, modelKinds, printedPlatforms, oneItem: oneItem);
        }

        var apple = appleIndex >= 0 ? results[appleIndex] : null;
        var printKind = results.FirstOrDefault(r => r.Engine == ScanEngine.VisionPipeline && r.Outcome == EvalOutcome.Ok)?.PrintKind;
        if (apple is { Outcome: EvalOutcome.Ok } && printKind is { } kind)
        {
            grounded[appleIndex] = await WithPrintLentAsync(grounded[appleIndex], apple, kind, memo, printedPlatforms, oneItem, cancellationToken);
        }

        if (server != ServerReadMode.None && serverReadings is { IsConfigured: true } && results.Count > 0 && results[0].PhotoId is { } photoId)
        {
            try
            {
                if (await serverReadings.ReadAsync(photoId, server == ServerReadMode.CachedOnly, cancellationToken) is { } reading)
                {
                    var phoneReads = visionIndex >= 0 && results[visionIndex].Outcome == EvalOutcome.Ok ? results[visionIndex].Items : null;
                    var row = await GroundServerRowAsync(photoId, reading, printKind, memo, printedPlatforms, cancellationToken);
                    grounded.Add(row with { ReaderBoxes = ReaderBoxMeasure.Of(reading.Result.Items, phoneReads), NotRead = ServerNotReadReasons.Of(reading.Result.Status) });
                }
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                // Only the type is logged: the message may name a title or a path. The phone's rows stand as they are.
                logger.LogWarning("The server's reading of a photo failed ({Failure}); it has an error row.", exception.GetType().Name);
                var failed = await GroundAsync(ServerReadInput.Of(photoId, new ServerReading(ShelfReadResult.Empty(ShelfReadStatus.Unavailable), 0)), memo, cancellationToken);
                grounded.Add(failed with { Engine = ServerEngines.Model, NotRead = ServerNotReadReasons.Failed });
            }
        }

        return grounded;
    }

    /// <summary>The row's own items stay as they are; its same items are grounded again with the shelf's printed kind lent (<see cref="GroundedPhoto.ItemsLentPrint"/>).</summary>
    private async Task<GroundedPhoto> WithPrintLentAsync(
        GroundedPhoto row, EvalPhotoInput input, WorkKind printKind, EvalGroundingMemo memo, IReadOnlyCollection<string> printedPlatforms, bool oneItem, CancellationToken cancellationToken)
    {
        var lent = await grounder.GroundWithSkipsAsync(
            ScanEngine.AppleModel, input.Items ?? [], memo, printKind, cancellationToken, platformsOfTheSnap: printedPlatforms, oneItem: oneItem);
        return row with
        {
            ItemsLentPrint = lent.Items,
            SkippedItemsLentPrint = lent.Skipped is { Count: > 0 } ? lent.Skipped : null,
            SkippedSegmentsLentPrint = lent.SkippedSegments > 0 ? lent.SkippedSegments : null,
        };
    }

    /// <summary>
    /// The <see cref="ServerEngines.Model"/> row of one photo: the reader's items grounded through the very call the model engine's items go through
    /// (<see cref="GroundAsync"/>, the same memo), and, when the vision row named the shelf's printed kind and the read answered, grounded again with it lent
    /// as the phone's model row is. Only the label differs. The reader's kinds feed nothing else: the platforms and the printed kind are the phone's.
    /// A cover reading is grounded as <c>:read-shelf</c> grounds a cover: as a cover read, with nothing lent from the phone's rows.
    /// </summary>
    private async Task<GroundedPhoto> GroundServerRowAsync(
        string photoId, ServerReading reading, WorkKind? printKind, EvalGroundingMemo memo, IReadOnlyCollection<string> printedPlatforms, CancellationToken cancellationToken)
    {
        var input = ServerReadInput.Of(photoId, reading);
        if (reading.Cover)
        {
            return (await GroundAsync(input, memo, cancellationToken, identifyKind: IdentifyKind.Cover)) with { Engine = ServerEngines.Model };
        }

        var row = (await GroundAsync(input, memo, cancellationToken, platformsOfTheSnap: printedPlatforms)) with { Engine = ServerEngines.Model };
        return input.Outcome == EvalOutcome.Ok && printKind is { } kind
            ? await WithPrintLentAsync(row, input, kind, memo, printedPlatforms, oneItem: false, cancellationToken) // a shelf read: the cover read returned above
            : row;
    }

    /// <summary>
    /// Looks the photos up in the golden folder: the ones it does not list, and the ones with no truth file or an invalid one, are added to
    /// <paramref name="skipped"/> (in the order of <paramref name="photoIds"/>), and the rest get their truth.
    /// </summary>
    public EvalTruthSet Prepare(IEnumerable<string> photoIds, List<SkippedPhoto> skipped)
    {
        var listing = golden.List().ToDictionary(p => p.Id, StringComparer.Ordinal);
        var truths = new Dictionary<string, TruthEntry>(StringComparer.Ordinal);
        var withoutTruth = new List<string>();
        foreach (var id in photoIds)
        {
            if (!listing.TryGetValue(id, out var photo))
            {
                skipped.Add(new SkippedPhoto(id, "unknown_photo"));
            }
            else if (golden.ReadTruth(id) is not { } text)
            {
                skipped.Add(new SkippedPhoto(id, "no_truth"));
                withoutTruth.Add(id);
            }
            else if (TruthFiles.Parse(id, photo.Set, text) is { } truth)
            {
                truths[id] = truth;
            }
            else
            {
                skipped.Add(new SkippedPhoto(id, "invalid_truth"));
            }
        }

        return new EvalTruthSet(listing, truths, withoutTruth);
    }

    /// <summary>
    /// Scores the run, writes its result files and the draft truth files (none for a run that is <see cref="EvalRunToScore.RegroundedFrom"/> an earlier
    /// one), and returns the summary. Fails only when the results folder cannot be written, and then nothing is half written.
    /// </summary>
    public async Task<Result<EvalRunResult>> ScoreAsync(
        EvalRunToScore run, EvalTruthSet truthSet, IReadOnlyList<SkippedPhoto> skipped, CancellationToken cancellationToken)
    {
        var grounded = new GroundedRun(
            run.RunId,
            run.At,
            run.Device,
            run.ConfigVersion,
            run.Photos,
            run.Partial,
            string.IsNullOrWhiteSpace(run.BaselineNote) ? null : run.BaselineNote.Trim());
        cancellationToken.ThrowIfCancellationRequested(); // stopping is fine before the files start to be written, not in the middle of them
        var baseline = results.LoadBaselineDoc();
        var evaluated = EvalReport.Evaluate(
            grounded, truthSet.Truths, baseline?.Metrics, BuildSha.Resolve(options.Value), skipped, truthSet.Listing.Count,
            scoring.CurrentValue.Thresholds, baseline?.ThresholdHash, run.RegroundedFrom,
            serverReadings is { IsConfigured: true } && run.Photos.Any(p => p.Engine == ServerEngines.Model) ? serverReadings.ReaderLabel : null,
            run.Recording?.Stats.Describe(),
            serverReaderSetUp: serverReadings is { IsConfigured: true });

        try
        {
            // Once writing has started it finishes: a stop half way would leave some of the four files, and the next try would write the run again.
            await results.SaveAsync(evaluated.Summary, grounded, evaluated.ReportMarkdown, CancellationToken.None);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The exception's message names a path; only its type is logged.
            logger.LogWarning("The eval results could not be written ({Failure}).", exception.GetType().Name);
            return EvalErrors.ResultsNotWritable;
        }

        await KeepRecordingAsync(run.Recording, cancellationToken);

        // A re-score is the PC's own work on readings it already drafted truth for: it leaves the golden folder as the owner has it.
        var drafts = run.RegroundedFrom is null ? WriteDrafts(truthSet.WithoutTruth, run.Photos, truthSet.Listing) : 0;
        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "Eval run {RunId}: scored {Scored} photos, skipped {Skipped}, wrote {Drafts} draft truth files; M3 gate {Verdict}.",
                run.RunId,
                evaluated.Summary.ScoredPhotos,
                skipped.Count,
                drafts,
                evaluated.Summary.Gate.Verdict);
        }

        return new EvalRunResult(run.RunId, evaluated.Summary);
    }

    /// <summary>Keeps the provider answers the run used beside its other files. A failure is logged by type and never fails the run: its result files are written.</summary>
    private async Task KeepRecordingAsync(EvalAnswerRecording? recording, CancellationToken cancellationToken)
    {
        if (recording is null || recordings is not { IsConfigured: true })
        {
            return;
        }

        try
        {
            await recordings.SaveAsync(recording, CancellationToken.None);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("The provider answers of the eval run could not be kept ({Failure}).", exception.GetType().Name);
        }
    }

    private int WriteDrafts(IReadOnlyList<string> withoutTruth, IReadOnlyList<GroundedPhoto> photos, IReadOnlyDictionary<string, GoldenPhotoDto> listing)
    {
        var written = 0;
        foreach (var id in withoutTruth)
        {
            if (golden.HasDraft(id))
            {
                continue; // the owner may be correcting it
            }

            var best = photos.Where(p => p.PhotoId == id && !ServerEngines.Is(p.Engine) && p.Outcome == "ok" && p.Items.Count > 0)
                .OrderByDescending(p => p.Items.Count(i => i.Verdict == "matched"))
                .ThenByDescending(p => p.Items.Count)
                .FirstOrDefault();
            if (best is null)
            {
                continue;
            }

            var json = listing[id].Set == GoldenSets.Shelf ? ShelfDraft(best) : SingleDraft(best);
            if (golden.TryWriteDraft(id, json) || results.TryWriteDraft(id, json))
            {
                written++;
            }
        }

        return written;
    }

    private static string ShelfDraft(GroundedPhoto best) => TruthFiles.WriteShelfDraft(
        best.Items.Select(i =>
        {
            var top = i.Best;
            return new ShelfTruthItem(top?.Title ?? i.ReadTitle ?? string.Empty, top?.Kind ?? "other", top?.Platform, top?.Year);
        }).Where(i => i.Title.Length > 0),
        best.UnreadableCount);

    private static string SingleDraft(GroundedPhoto best)
    {
        var item = best.Items[0];
        var top = item.Best;
        var format = EnumText.ParseOrNull<ReleaseFormat>(top?.Format);
        var completeness = EnumText.ParseOrNull<ItemCompleteness>(item.ReadCompleteness);
        return TruthFiles.WriteSingleDraft(new SingleTruth(
            top?.Title ?? item.ReadTitle ?? string.Empty,
            top?.Platform,
            top?.Format ?? "unknown",
            item.ReadCompleteness ?? "n_a",
            null,
            EvalKinds.Guess(format, completeness)));
    }
}
