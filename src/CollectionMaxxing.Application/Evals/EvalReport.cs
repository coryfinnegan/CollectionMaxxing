using System.Globalization;
using System.Text;
using CollectionMaxxing.Domain.Catalog.Matching;

namespace CollectionMaxxing.Application.Evals;

/// <summary>A scored run: the summary (safe to commit), the misses and the markdown report (both stay on the PC: they have titles).</summary>
public sealed record EvaluatedRun(EvalSummary Summary, IReadOnlyList<EvalMiss> Misses, string ReportMarkdown);

/// <summary>Turns a grounded run and the truth into the summary, the M3 gate table, the regression check and the report. Pure.</summary>
public static class EvalReport
{
    /// <summary>How many of the worst misses the report lists per engine.</summary>
    public const int MaxMissesPerEngine = 40;

    private const int MaxSkippedListed = 100;

    /// <summary>Starts the reason of a regression skip made because the server rows lack photos the reader did not read; the rest is <see cref="ServerNotRead.Describe"/>.</summary>
    private const string ServerPartialPrefix = "server rows partial, ";

    /// <summary>
    /// A one-time note in the gate section: gate results before ADR-032 measured the model alone, so they are not comparable with these.
    /// Drop it once no report from before the switch is still being compared.
    /// </summary>
    private const string GateRowNote = "Gate measured on the combined row since ADR-032; earlier runs measured the model alone.";

    public static EvaluatedRun Evaluate(
        GroundedRun run,
        IReadOnlyDictionary<string, TruthEntry> truths,
        IReadOnlyDictionary<string, double>? baseline,
        string buildSha,
        IReadOnlyList<SkippedPhoto> skipped,
        int photosInSet = 0,
        ScoringThresholds? scoring = null,
        string? baselineThresholdHash = null,
        EvalRegroundedFrom? regroundedFrom = null,
        string? serverReader = null,
        string? replayNote = null,
        bool serverReaderSetUp = false)
    {
        var readerBoxes = run.Photos.Where(p => p.Engine == ServerEngines.Model && p.ReaderBoxes is not null)
            .OrderBy(p => p.PhotoId, StringComparer.Ordinal).Select(p => (p.PhotoId, p.ReaderBoxes!)).ToList();
        var scored = EvalScorer.Score(run.Photos, truths);
        var metrics = EvalRegression.Flatten(scored.Engines);
        var notRead = ServerNotReadOf(run, truths);
        // Server rows that lack photos are partial: the regression check does not judge their numbers (the gate already falls back to the phone's rows when the server's shelf slice is short).
        var judged = notRead is null ? metrics : metrics.Where(m => !ServerEngines.Is(EngineOfMetric(m.Key))).ToDictionary(m => m.Key, m => m.Value, StringComparer.Ordinal);
        var thresholdHash = EvalThresholds.Fingerprint(scoring ?? new ScoringThresholds());
        var note = string.IsNullOrWhiteSpace(run.BaselineNote) ? null : run.BaselineNote.Trim();
        var check = EvalRegression.Check(
            run.Partial ? null : baseline, judged, run.Partial, new ThresholdAttestation(thresholdHash, baselineThresholdHash, note), EvalRegression.Denominators(scored.Engines));
        if (notRead is not null)
        {
            // Say what was not judged: the server rows' numbers are left out of the comparison, and the result itself gives the reason.
            check = check with { Skipped = [.. check.Skipped ?? [], new RegressionSkip(ServerEngines.Vision, ServerPartialPrefix + notRead.Describe())] };
        }

        var summary = new EvalSummary(
            run.RunId,
            run.At.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            buildSha,
            run.ConfigVersion,
            run.Device,
            run.Photos.Count(p => truths.ContainsKey(p.PhotoId) && !ServerEngines.Is(p.Engine)),
            skipped,
            scored.Engines,
            M3Gate.Evaluate(scored.Engines, run.Partial, [.. SlowCoverReads(run, truths), .. NoKeptReading(run, truths, serverReaderSetUp)]),
            check,
            metrics,
            run.Partial,
            run.Photos.Where(p => truths.ContainsKey(p.PhotoId)).Select(p => p.PhotoId).Distinct(StringComparer.Ordinal).Count(),
            photosInSet,
            thresholdHash,
            note,
            regroundedFrom,
            notRead);
        return new EvaluatedRun(summary, scored.Misses, Markdown(summary, scored.Misses, serverReader, scored.SetAside, replayNote, readerBoxes));
    }

    private const string SlowReadsMeasure = "single.slow_pc_reads";

    private const string NoReadingMeasure = "server_rows.no_kept_reading";

    /// <summary>
    /// The single-set covers whose PC read alone took longer than the app waits (<see cref="M3Gate.AppCoverWaitMs"/>), and the single top-1 if those
    /// showed the phone's result instead. Nothing when the run has no server row on a single.
    /// </summary>
    private static IEnumerable<GateMeasure> SlowCoverReads(GroundedRun run, IReadOnlyDictionary<string, TruthEntry> truths)
    {
        var vision = run.Photos.Where(p => p.Engine == M3Gate.VisionEngine).Select(p => p.PhotoId).ToHashSet(StringComparer.Ordinal);
        var reads = run.Photos.Where(p => p.Engine == ServerEngines.Model && p.NotRead is null && vision.Contains(p.PhotoId)
            && truths.TryGetValue(p.PhotoId, out var truth) && truth.Set == GoldenSets.Single).ToList();
        if (reads.Count == 0)
        {
            yield break;
        }

        // A read the app stops waiting for leaves the phone's result, which is what the cover rule makes of a read that never answered.
        var slow = reads.Count(p => p.LatencyMs > M3Gate.AppCoverWaitMs);
        var asShown = EvalScorer.Score(
            [.. run.Photos.Select(p => p.Engine == ServerEngines.Model && p.LatencyMs > M3Gate.AppCoverWaitMs && truths.TryGetValue(p.PhotoId, out var truth) && truth.Set == GoldenSets.Single
                ? p with { Outcome = "error", Items = [] }
                : p)],
            truths).Engines.GetValueOrDefault(ServerEngines.Vision)?.Single?.Top1Pct;
        yield return new GateMeasure(
            SlowReadsMeasure,
            $"information: server_vision's single accuracy is once the PC has answered; the app stops waiting after {M3Gate.AppCoverWaitMs} ms (COVER_WAIT_MS)",
            string.Create(CultureInfo.InvariantCulture, $"{slow} of {reads.Count} reads over {M3Gate.AppCoverWaitMs} ms; top-1 {asShown:0.##}% with the phone's result for those"),
            M3Gate.Info);
    }

    /// <summary>
    /// The photos the phone read that have no reading from a set-up PC reader at all (a read that failed has its row, and is named by
    /// <see cref="ServerNotRead"/>): their set is then measured from the phone's row, which would otherwise happen without a word.
    /// </summary>
    private static IEnumerable<GateMeasure> NoKeptReading(GroundedRun run, IReadOnlyDictionary<string, TruthEntry> truths, bool serverReaderSetUp)
    {
        var (single, shelf) = serverReaderSetUp ? WithoutReading(run, truths) : (0, 0);
        if (single + shelf == 0)
        {
            yield break;
        }

        yield return new GateMeasure(
            NoReadingMeasure,
            "information: no PC reading is kept for these photos, so a set holding one is measured from the phone's row; a live run starts no PC read",
            $"single: {Photos(single)}, shelf: {Photos(shelf)}",
            M3Gate.Info);
    }

    private static (int Single, int Shelf) WithoutReading(GroundedRun run, IReadOnlyDictionary<string, TruthEntry> truths)
    {
        var read = run.Photos.Where(p => p.Engine == ServerEngines.Model).Select(p => p.PhotoId).ToHashSet(StringComparer.Ordinal);
        var missing = run.Photos.Where(p => p.Engine == M3Gate.VisionEngine && !read.Contains(p.PhotoId) && truths.ContainsKey(p.PhotoId))
            .Select(p => p.PhotoId).Distinct(StringComparer.Ordinal).Select(id => truths[id].Set).ToList();
        return (missing.Count(set => set == GoldenSets.Single), missing.Count(set => set != GoldenSets.Single));
    }

    private static string Photos(int count) => count + (count == 1 ? " photo" : " photos");

    private static string EngineOfMetric(string metric) => metric.Contains('.', StringComparison.Ordinal) ? metric[..metric.IndexOf('.', StringComparison.Ordinal)] : metric;

    /// <summary>The photos with a truth file whose server read ended unread (<see cref="GroundedPhoto.NotRead"/>), or null when every read gave an answer.</summary>
    private static ServerNotRead? ServerNotReadOf(GroundedRun run, IReadOnlyDictionary<string, TruthEntry> truths)
    {
        var unread = run.Photos.Where(p => p.Engine == ServerEngines.Model && p.NotRead is not null && truths.ContainsKey(p.PhotoId))
            .GroupBy(p => p.PhotoId, StringComparer.Ordinal).Select(g => g.First()).OrderBy(p => p.PhotoId, StringComparer.Ordinal).ToList();
        if (unread.Count == 0)
        {
            return null;
        }

        var withVision = run.Photos.Where(p => p.Engine == M3Gate.VisionEngine).Select(p => p.PhotoId).ToHashSet(StringComparer.Ordinal);
        return new ServerNotRead(
            [.. unread.Select(p => p.PhotoId)],
            unread.Count(p => p.NotRead == ServerNotReadReasons.TimedOut),
            unread.Count(p => p.NotRead != ServerNotReadReasons.TimedOut),
            new SortedDictionary<string, int>(StringComparer.Ordinal)
            {
                [ServerEngines.Model] = unread.Count,
                [ServerEngines.Vision] = unread.Count(p => withVision.Contains(p.PhotoId)),
            })
        {
            NotAsked = unread.Count(p => p.NotRead == ServerNotReadReasons.Busy),
        };
    }

    private static string Kept(string count, string set) => $"{count} {set} {(count == "1" ? "photo" : "photos")}";

    /// <summary>The report that stays on the PC: the gate table, the regression check and the worst misses by id (truth against what was read).</summary>
    public static string Markdown(EvalSummary summary, IReadOnlyList<EvalMiss> misses, string? serverReader = null, IReadOnlyList<EvalSetAside>? setAside = null, string? replayNote = null, IReadOnlyList<(string PhotoId, ReaderBoxMeasure Measure)>? readerBoxes = null)
    {
        var text = new StringBuilder();
        if (summary.RegroundedFrom is { } from)
        {
            // First line of the file: a reader must know before anything else that no phone took part in this run.
            text.Append("Re-scored the phone readings of run ").Append(from.RunId).Append(" (read ")
                .Append(from.ReadAt.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)).Append(" UTC) with server version ")
                .Append(summary.BuildSha).AppendLine("; no new phone run was made.").AppendLine();
        }

        text.Append("# Eval report ").Append(summary.Date).Append(" (").Append(summary.BuildSha).AppendLine(")").AppendLine();
        text.Append("Run ").Append(summary.RunId).Append(", config ").Append(summary.ConfigVersion).Append(", ")
            .Append(summary.Device.Model).Append(" / ").Append(summary.Device.OsVersion).Append(" / app ").Append(summary.Device.AppVersion)
            .Append(summary.Device.BuildNumber is { } build ? " build " + build : string.Empty)
            .AppendLine().AppendLine();
        text.Append("Scored ").Append(summary.ScoredPhotos).Append(" photos; skipped ").Append(summary.Skipped.Count).AppendLine(".").AppendLine();
        if (replayNote is not null)
        {
            text.AppendLine(replayNote).AppendLine();
        }

        foreach (var skip in summary.Skipped.Take(MaxSkippedListed))
        {
            // Ids and a reason word only: a photo skipped for a bad read, or scored with items trimmed (trimmed_items_120_of_151).
            text.Append("- `").Append(skip.PhotoId).Append("`: ").AppendLine(skip.Reason);
        }

        if (summary.Skipped.Count > 0)
        {
            text.AppendLine();
        }

        if (summary.Partial)
        {
            text.Append("**Partial run: ").Append(summary.PhotosRun).Append(summary.PhotosInSet > 0 ? " of " + summary.PhotosInSet : string.Empty)
                .AppendLine(" photos.** The phone cancelled it, so the gate says incomplete and it is not compared with the baseline or used as one.").AppendLine();
        }

        if (summary.ServerNotRead is { } unread)
        {
            text.Append("**Server rows partial: ").Append(unread.Describe()).AppendLine(".** They are left out of `server_model` and `server_vision`, so those rows are not compared with the baseline and the gate does not read them; the phone's rows are judged as usual. They are read again later, on their own.")
                .Append("Not read: ").Append(string.Join(", ", unread.PhotoIds.Select(id => "`" + id + "`"))).AppendLine(".").AppendLine();
        }

        text.Append("## M3 gate: ").AppendLine(summary.Gate.Verdict.ToUpperInvariant()).AppendLine();
        if (summary.Gate.Engine is ServerEngines.Vision or M3Gate.ServerSinglesMeasuredEngine)
        {
            text.Append("The gate measures what the app shows when the PC's reader is on (`").Append(summary.Gate.Engine)
                .Append("`): the server-first row (`server_vision`) on ")
                .Append(summary.Gate.Engine == ServerEngines.Vision ? "shelves and single covers" : "single covers, the phone's combined row (`apple_vision`) on shelves")
                .AppendLine(". Single accuracy is once the PC has answered. A single cover's speed is reading time only, the PC's read plus Vision's: it is not how soon a cover shows, and leaves out ").Append(M3Gate.ServerSingleTimeLeavesOut)
                .Append(". The app shows the phone's result when a read takes more than ").Append(M3Gate.AppCoverWaitMs)
                .Append(" ms (`COVER_WAIT_MS` in `app/src/features/scan/pipeline/shelfUpgrade.ts`); `").Append(SlowReadsMeasure).Append("` counts those. Shelf speed and thermals read the phone's combined row. The model-only and Vision-only sections below are for diagnosis.").AppendLine();
        }
        else if (summary.Gate.Engine == M3Gate.ServerFirstMeasuredEngine)
        {
            text.AppendLine("The gate measures what the app shows when the PC's reader is on (`server_vision+apple_vision`): on a shelf the server-first row (`server_vision`), the server's items plus the Vision items the rule keeps; on a single cover the phone's combined row (`apple_vision`). Speed and thermals read the phone's combined row. The model-only and Vision-only sections below are for diagnosis.").AppendLine();
        }
        else
        {
            text.Append("The gate measures what the app shows, the combined row (`").Append(summary.Gate.Engine)
                .AppendLine("`): on a shelf Vision's items plus the model's unconfirmed additions (where the run holds the model's shelf reads; the phone may read a shelf with Vision alone), on a single cover Vision's read (a run from before holds the model's read, with the cover checks). The model-only and Vision-only sections below are for diagnosis.").AppendLine();
        }

        if (summary.Gate.Measures.FirstOrDefault(m => m.Name == NoReadingMeasure) is { Actual: { } owed })
        {
            var counts = owed.Split(", ").Select(part => part.Split(": ")).ToDictionary(part => part[0], part => part[1].Split(' ')[0]);
            text.Append("No PC reading is kept for ").Append(Kept(counts["single"], "single")).Append(" and ").Append(Kept(counts["shelf"], "shelf"))
                .AppendLine(", so the gate reads the phone's row for a set that holds one. A live run uses kept readings only and starts no PC read; the re-score reads them.").AppendLine();
        }

        text.AppendLine(GateRowNote).AppendLine();
        text.AppendLine("| Measure | Bar | Measured | Result |").AppendLine("|---|---|---|---|");
        foreach (var measure in summary.Gate.Measures)
        {
            text.Append("| ").Append(measure.Name).Append(" | ").Append(measure.Bar).Append(" | ").Append(measure.Actual ?? "-").Append(" | ").Append(measure.Status).AppendLine(" |");
        }

        var comparison = summary.Gate.Comparison;
        text.AppendLine().Append("Apple model alone against Vision text, top-1: ")
            .Append(comparison.AppleTop1Pct?.ToString("0.##", CultureInfo.InvariantCulture) ?? "n/a").Append("% against ")
            .Append(comparison.VisionTop1Pct?.ToString("0.##", CultureInfo.InvariantCulture) ?? "n/a").AppendLine("% (information; not part of the verdict).").AppendLine();

        text.Append("## Regression check: ").AppendLine(summary.Regression.Status).AppendLine();
        if (summary.Regression.Status == EvalRegression.Incomplete)
        {
            text.AppendLine("The run's thresholds moved from the baseline's and no baseline note was sent: re-run acceptance with a note, or update the baseline.").AppendLine();
        }

        foreach (var item in summary.Regression.Regressions)
        {
            text.Append("- ").Append(item.Metric).Append(": ").Append(Number(item.Baseline)).Append(" -> ").Append(Number(item.Actual))
                .Append(" (").Append(EvalRegression.Describe(item)).AppendLine(")");
        }

        // A baseline metric whose definition changed is not compared. Say so, once per reason, so the change does not pass silently.
        foreach (var partialSkip in (summary.Regression.Skipped ?? []).Where(s => s.Reason.StartsWith(ServerPartialPrefix, StringComparison.Ordinal)))
        {
            text.AppendLine().Append("Not compared: ").Append(partialSkip.Metric).Append(" (").Append(partialSkip.Reason[ServerPartialPrefix.Length..]).AppendLine("). It is compared again once the reader has read them.");
        }

        foreach (var group in (summary.Regression.Skipped ?? []).Where(s => !s.Reason.StartsWith(ServerPartialPrefix, StringComparison.Ordinal)).GroupBy(s => s.Reason, StringComparer.Ordinal))
        {
            text.AppendLine().Append("Not compared: ").Append(string.Join(", ", group.Select(s => s.Metric))).Append(". The baseline's value is from before ")
                .Append(group.Key).AppendLine(", so it is not the same measure as this run's. It is compared again once the baseline is replaced by a run of this version.");
        }

        foreach (var (engine, numbers) in summary.Engines)
        {
            text.AppendLine().Append("## ").AppendLine(engine).AppendLine();
            if (engine == EvalCombination.Engine)
            {
                text.AppendLine("The row the M3 gate measures, built from the rows above. A shelf is Vision's read, as the scanner shows it. A run from before may also hold the model's shelf reads: there it is the Vision text items first, then the Apple model's items Vision did not read, shelf latency is Vision's plus the model's (a failed model's wait included, and then Vision's items stand), and the first item is Vision's. Single pictures are Vision's read; a run from before holds the model's read there, and it is that.").AppendLine();
            }

            if (ServerEngines.Is(engine))
            {
                text.Append("The server read the golden photos itself with its own shelf reader")
                    .Append(serverReader is null ? string.Empty : " (" + serverReader + ")")
                    .AppendLine(engine == ServerEngines.Vision
                        ? ". Built with the combination rule above from the `server_model` row and the `vision_pipeline` row. The M3 gate measures its shelf slice when it covers every shelf photo, and its single slice when it covers every single photo (see the gate section), and the regression check judges it."
                        : ". Its items are grounded as the phone model's are. This row is for diagnosis only: outside the gate, and the regression check never judges it.").AppendLine();
            }

            AppendSlice(text, "Shelf", numbers.Shelf);
            AppendSlice(text, "Single", numbers.Single);
            if (ServerEngines.Is(engine) && summary.ServerNotRead is { } notRead)
            {
                text.Append("- Not read, so not in these numbers: ").Append(notRead.ByRow.GetValueOrDefault(engine)).Append(" (timed out ").Append(notRead.TimedOut).Append(", failed ").Append(notRead.Failed - notRead.NotAsked).Append(notRead.NotAsked > 0 ? ", not asked " + notRead.NotAsked : string.Empty).AppendLine(").");
            }

            if (engine == ServerEngines.Model && readerBoxes is { Count: > 0 })
            {
                AppendReaderBoxes(text, readerBoxes);
            }

            text.Append("Thermal state at the end: ").AppendLine(numbers.ThermalAtEnd ?? "n/a").AppendLine();

            var own = misses.Where(m => m.Engine == engine).OrderBy(m => Severity(m.Kind)).ThenBy(m => m.PhotoId, StringComparer.Ordinal).ToList();
            var aside = (setAside ?? []).Where(a => a.Engine == engine).GroupBy(a => a.PhotoId, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal).ToList();
            if (aside.Count > 0)
            {
                text.Append("### Set aside (").Append(aside.Sum(g => g.Count())).AppendLine(" rows)").AppendLine();
                text.AppendLine("Rows that name an item the truth lists as also in the frame, outside the shelves it covers. They are not predicted, right, wrong or invented.").AppendLine();
                foreach (var photoRows in aside)
                {
                    text.Append("- `").Append(photoRows.Key).Append("`: ").Append(photoRows.Count()).Append(" set aside (")
                        .Append(string.Join("; ", photoRows.Select(r => "\"" + r.Title + "\""))).AppendLine(")");
                }

                text.AppendLine();
            }

            text.Append("### Worst misses (").Append(Math.Min(own.Count, MaxMissesPerEngine)).Append(" of ").Append(own.Count).AppendLine(")").AppendLine();
            foreach (var miss in own.Take(MaxMissesPerEngine))
            {
                text.Append("- `").Append(miss.PhotoId).Append("` (").Append(miss.Set).Append(", ").Append(miss.Kind).Append("): truth ")
                    .Append(miss.Truth is null ? "(none)" : "\"" + miss.Truth + "\"").Append(", read ")
                    .Append(miss.Read is null ? "(none)" : "\"" + miss.Read + "\"");
                if (miss.CoverCue is { } cue)
                {
                    // What the single picture's cover cue saw: why its format was or was not corrected.
                    text.Append(", cover cue `").Append(cue).Append('`');
                }

                text.AppendLine();
            }
        }

        return text.ToString();
    }

    /// <summary>The reader's boxes turn against the phone's pieces, per photo and over all of them. Information only: not in the gate, the metrics, the baseline or the regression check.</summary>
    private static void AppendReaderBoxes(StringBuilder text, IReadOnlyList<(string PhotoId, ReaderBoxMeasure Measure)> photos)
    {
        var matched = photos.Sum(p => p.Measure.Matched);
        var contained = photos.Sum(p => p.Measure.Contained);
        text.Append("- Reader boxes (information; not part of the gate or the regression check): ").Append(photos.Count).Append(" photos, ")
            .Append(photos.Sum(p => p.Measure.Boxed)).Append(" of ").Append(photos.Sum(p => p.Measure.Items)).Append(" items boxed; the reader's box holds the matched phone piece's centre for ")
            .Append(contained).Append(" of ").Append(matched).Append(matched == 0 ? string.Empty : " (" + Number(Math.Round(100.0 * contained / matched, 1)) + "%)").AppendLine(".");
        foreach (var (photoId, measure) in photos)
        {
            text.Append("  - `").Append(photoId).Append("`: ").AppendLine(measure.Describe());
        }
    }

    private static int Severity(string kind) => kind switch
    {
        "invented" => 0,
        "unreconciled" => 0,
        "refused" => 1,
        "timeout" => 2,
        "error" => 2,
        _ => 3,
    };

    private static string Number(double value) => value.ToString("0.##", CultureInfo.InvariantCulture);

    private static void AppendSlice(StringBuilder text, string name, SliceMetrics? slice)
    {
        if (slice is null)
        {
            return;
        }

        text.Append("- ").Append(name).Append(": ").Append(slice.Photos).Append(" photos, recall ").Append(Percent(slice.RecallPct))
            .Append(", precision ").Append(Percent(slice.PrecisionPct)).Append(", top-1 ").Append(Percent(slice.Top1Pct))
            .Append(", top-3 ").Append(Percent(slice.Top3Pct)).Append(", invented ").Append(slice.InventedTitles)
            .Append(", refusals ").Append(slice.Refusals).Append(", timeouts ").Append(slice.Timeouts).Append(" (").Append(Percent(slice.TimeoutPct)).Append("), p50 ").Append(slice.LatencyP50Ms?.ToString(CultureInfo.InvariantCulture) ?? "n/a")
            .Append(" ms, p95 ").Append(slice.LatencyP95Ms?.ToString(CultureInfo.InvariantCulture) ?? "n/a").AppendLine(" ms");
        text.Append("  review ").Append(Percent(slice.ReviewRatePct)).Append(", auto-add precision ").Append(Percent(slice.AutoAddPrecisionPct))
            .Append(" (").Append(slice.CorrectAutoAdds).Append(" of ").Append(slice.AutoAdds).Append("), tiers T0 ").Append(slice.T0Auto)
            .Append(" / T1 ").Append(slice.T1Auto).Append(" / T2 ").Append(slice.T2Review).Append(" / provisional ").Append(slice.ProvisionalItems)
            .Append(", duplicates ").Append(slice.DuplicateClean is { } clean ? clean ? "clean" : "dirty" : "n/a")
            .Append(", first results p50 ").Append(Millis(slice.TimeToFirstResultsP50Ms)).Append(" / p95 ").Append(Millis(slice.TimeToFirstResultsP95Ms))
            .Append(", run trustworthy ").Append(Millis(slice.TotalTimeToTrustworthyMs))
            .Append(", unreconciled ").Append(slice.UnreconciledPhotos).Append(", excess unreadable ").AppendLine(slice.ExcessUnreadable.ToString(CultureInfo.InvariantCulture));
    }

    private static string Millis(long? value) => value is { } v ? v.ToString(CultureInfo.InvariantCulture) + " ms" : "n/a";

    private static string Percent(double? value) => value is { } v ? Number(v) + "%" : "n/a";
}
