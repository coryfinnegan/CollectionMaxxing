using System.Globalization;

namespace CollectionMaxxing.Application.Evals;

/// <summary>
/// The M3 gate (docs/02, "The M3 gate"): what the app shows must meet every bar below on the golden photos. That is the
/// combined row (<see cref="MeasuredEngine"/>, built by <see cref="EvalCombination"/>, ADR-032): Vision's items (plus, where an older run
/// holds the model's reads, the model's unconfirmed additions on a shelf and the model's own read on a single cover). Where the server-first row
/// (<see cref="ServerEngines.Vision"/>) covers every photo of a set, that set is measured from it instead. The bars are the ones in docs/02.
/// Pure: the numbers come from <see cref="EvalScorer"/>. A measure with no photos behind it is <c>no_data</c>, which keeps
/// the verdict from saying <c>pass</c> on a golden set that does not cover everything yet.
/// </summary>
/// <remarks>
/// <para>
/// The model-only and Vision-only rows stay in the report for diagnosis, and two measures still look at them:
/// <c>model_timeouts</c> reads the model's own row and <c>top1.beats_vision_text</c> compares the model with the Vision text engine.
/// The second is information (<see cref="Info"/>): it is shown, and the verdict ignores it.
/// </para>
/// <para>
/// A photo needs a Vision row for a combined row (the phone does not ask the model to read anything). A run without them has no combined row and every measure that reads it is <c>no_data</c>, so it is
/// <c>incomplete</c>, never a pass.
/// </para>
/// </remarks>
public static class M3Gate
{
    /// <summary>The Apple model's own row. The gate does not measure it (ADR-032); it is read for the model's timeouts and for the comparison with Vision text.</summary>
    public const string Engine = "apple_model";
    public const string VisionEngine = "vision_pipeline";

    /// <summary>The row the gate measures: the combined row, which is what the app shows (ADR-032).</summary>
    public const string MeasuredEngine = EvalCombination.Engine;

    /// <summary>
    /// What <see cref="GateTable.Engine"/> says when the shelf measures came from the server-first row (<see cref="ServerEngines.Vision"/>) and the single-cover
    /// measures from the phone's combined row. The label is the shelf's row, then the singles' row where they differ; <see cref="ServerEngines.Vision"/> alone
    /// means both came from it (ADR-033).
    /// </summary>
    public const string ServerFirstMeasuredEngine = ServerEngines.Vision + "+" + MeasuredEngine;

    /// <summary>The label when the single-cover measures came from the server-first row and the shelf measures from the phone's combined row.</summary>
    public const string ServerSinglesMeasuredEngine = MeasuredEngine + "+" + ServerEngines.Vision;

    public const string Pass = "pass";
    public const string Fail = "fail";
    public const string NoData = "no_data";
    public const string Incomplete = "incomplete";

    /// <summary>A measure that is shown but is not part of the verdict.</summary>
    public const string Info = "info";

    /// <summary>p50 per single item, in milliseconds.</summary>
    public const long SingleP50Ms = 2500;

    /// <summary>What <c>speed.single_p50</c> times when it is measured on the server row: the two reads and nothing around them.</summary>
    public const string ServerSingleTimeLeavesOut =
        "the identify round trip and matching, shrinking, upload, the reader's queue, the model's cold load and the second matching";

    /// <summary>
    /// How long the app waits for the PC's read of a cover before it shows the phone's result: <c>COVER_WAIT_MS</c> in
    /// <c>app/src/features/scan/pipeline/shelfUpgrade.ts</c>, which the app counts from the upload. Change the two together.
    /// </summary>
    public const long AppCoverWaitMs = 8000;

    /// <summary>The first card from a shelf, in milliseconds (p50 over shelf pictures).</summary>
    public const long ShelfFirstItemMs = 2000;

    /// <summary>The whole shelf, in milliseconds (p50 over shelf pictures).</summary>
    public const long ShelfTotalMs = 8000;

    /// <summary>Invented titles that survive grounding must be under this share of items (percent).</summary>
    public const double MaxInventedPct = 1.0;

    /// <summary>Guardrail refusals must be under this share of golden photos (percent).</summary>
    public const double MaxRefusalPct = 2.0;

    /// <summary>Auto-added items (T0 + T1, which no human saw) must be right at least this often (percent). Stricter than precision overall.</summary>
    public const double MinAutoAddPrecisionPct = 99.0;

    /// <param name="partial">The run was cancelled part way: the verdict is <c>incomplete</c> whatever the measures say.</param>
    /// <param name="information">Measures made from the photos themselves, shown after the bars. Each is <see cref="Info"/>, so none moves the verdict.</param>
    public static GateTable Evaluate(IReadOnlyDictionary<string, EngineSummary> engines, bool partial = false, IReadOnlyList<GateMeasure>? information = null)
    {
        engines.TryGetValue(MeasuredEngine, out var shown);
        engines.TryGetValue(Engine, out var model);
        engines.TryGetValue(VisionEngine, out var vision);
        engines.TryGetValue(ServerEngines.Vision, out var server);
        var serverShelf = Covers(server?.Shelf, shown?.Shelf);
        var serverSingle = Covers(server?.Single, shown?.Single);
        var shelf = serverShelf ? server!.Shelf : shown?.Shelf;
        var single = serverSingle ? server!.Single : shown?.Single;
        var measuredEngine = Label(serverShelf, serverSingle, shown);
        var measures = new List<GateMeasure>();

        foreach (var (kind, target) in EvalKinds.Targets)
        {
            var (items, hits, _) = KindTops(shelf, single, kind);
            var actual = EvalScorer.Pct(hits, items);
            measures.Add(Measure($"top1.{kind}", $">= {target.Top1:0.#}%", actual is null ? null : $"{actual:0.##}%", actual is { } a ? a >= target.Top1 : null));
        }

        foreach (var (kind, target) in EvalKinds.Targets)
        {
            var (items, _, hits) = KindTops(shelf, single, kind);
            var actual = EvalScorer.Pct(hits, items);
            measures.Add(Measure($"top3.{kind}", $">= {target.Top3:0.#}%", actual is null ? null : $"{actual:0.##}%", actual is { } a ? a >= target.Top3 : null));
        }

        // Information, not a bar (ADR-032): it compares the model's own row with Vision's, shows the numbers, and the verdict
        // ignores it.
        var modelTop1 = OverallTop1(model, asReadBy: model);
        var visionTop1 = OverallTop1(vision, asReadBy: model);
        var beats = modelTop1 is { } at && visionTop1 is { } vt ? at > vt : (bool?)null;
        measures.Add(new GateMeasure(
            "top1.beats_vision_text",
            "information: the model against the Vision text engine; not part of the verdict",
            modelTop1 is null || visionTop1 is null ? null : $"{modelTop1:0.##}% vs {visionTop1:0.##}%",
            Info));

        // Shelf speed is the combined row's: the phone's own items show first, and the server's arrive later. A single cover's is the measured
        // row's. Where that is the server row it is reading time only, the PC's read (the kept reading's own) plus Vision's, and the bar says so:
        // it is not how soon a cover shows.
        var singleSpeed = Latency("speed.single_p50", SingleP50Ms, single?.LatencyP50Ms);
        measures.Add(serverSingle
            ? singleSpeed with { Bar = $"{singleSpeed.Bar} of reading time only (the PC's read plus Vision's); not how soon a cover shows: leaves out {ServerSingleTimeLeavesOut}" }
            : singleSpeed);
        measures.Add(Latency("speed.shelf_first_item_p50", ShelfFirstItemMs, shown?.Shelf?.FirstItemP50Ms));
        measures.Add(Latency("speed.shelf_total_p50", ShelfTotalMs, shown?.Shelf?.LatencyP50Ms));

        var predicted = (shelf?.PredictedItems ?? 0) + (single?.PredictedItems ?? 0);
        var invented = (shelf?.InventedTitles ?? 0) + (single?.InventedTitles ?? 0);
        var inventedPct = EvalScorer.Pct(invented, predicted);
        measures.Add(Measure("invented_titles", $"< {MaxInventedPct:0.#}% of items", inventedPct is null ? null : $"{inventedPct:0.##}%", inventedPct is { } ip ? ip < MaxInventedPct : null));

        var autoAdds = (shelf?.AutoAdds ?? 0) + (single?.AutoAdds ?? 0);
        var correctAutoAdds = (shelf?.CorrectAutoAdds ?? 0) + (single?.CorrectAutoAdds ?? 0);
        var autoAddPct = EvalScorer.Pct(correctAutoAdds, autoAdds);
        measures.Add(Measure(
            "auto_add_precision",
            $">= {MinAutoAddPrecisionPct:0.#}% of auto-adds right",
            autoAddPct is null ? null : $"{autoAddPct:0.##}%",
            autoAddPct is { } ap ? ap >= MinAutoAddPrecisionPct : null));

        var photos = (shelf?.Photos ?? 0) + (single?.Photos ?? 0);
        var refusals = (shelf?.Refusals ?? 0) + (single?.Refusals ?? 0);
        var refusalPct = EvalScorer.Pct(refusals, photos);
        measures.Add(Measure("guardrail_refusals", $"< {MaxRefusalPct:0.#}% of photos", refusalPct is null ? null : $"{refusalPct:0.##}%", refusalPct is { } rp ? rp < MaxRefusalPct : null));

        measures.Add(ModelTimeouts(model, phoneRead: shown is not null));

        measures.Add(Thermals(shown));
        measures.AddRange(information ?? []);

        var verdict = partial ? Incomplete : measures.Any(m => m.Status == Fail) ? Fail : measures.Any(m => m.Status == NoData) ? Incomplete : Pass;
        return new GateTable(
            measuredEngine,
            verdict,
            measures,
            new VisionComparison(
                modelTop1,
                visionTop1,
                modelTop1 is { } a1 && visionTop1 is { } v1 ? Math.Round(a1 - v1, 2) : null,
                beats,
                model?.Single?.LatencyP50Ms,
                vision?.Single?.LatencyP50Ms));
    }

    /// <summary>
    /// Whether the server-first slice of a set stands for the combined one. The app shows the server's read when it arrives, so it is measured, but only
    /// when it covers every photo of the set the combined row covers: a photo the reader has no row for (no reading kept, or not read: timed out, failed,
    /// <see cref="GroundedPhoto.NotRead"/>) would otherwise leave the measures over fewer photos than the phone's.
    /// </summary>
    /// <remarks>
    /// Coverage compares photo counts, not photo sets. That is enough here: both rows are built from the same golden photos, a photo that was not read is
    /// left out of the server rows (the row is short, so the phone's row stands), and the gate only sees aggregates.
    /// </remarks>
    private static bool Covers(SliceMetrics? server, SliceMetrics? phone) => phone is { Photos: > 0 } && server is { } read && read.Photos >= phone.Photos;

    private static string Label(bool serverShelf, bool serverSingle, EngineSummary? shown) => (serverShelf, serverSingle) switch
    {
        (false, false) => MeasuredEngine,
        (true, false) => ServerFirstMeasuredEngine,
        (true, true) => ServerEngines.Vision,
        (false, true) => shown?.Shelf is null ? ServerEngines.Vision : ServerSinglesMeasuredEngine,
    };

    private static GateMeasure Measure(string name, string bar, string? actual, bool? met) =>
        new(name, bar, actual, met is null ? NoData : met.Value ? Pass : Fail);

    /// <summary>
    /// How often the model timed out, from the model's own row, not the combined one. When the model times out on a shelf the scanner
    /// keeps Vision's items, so that photo is Vision's read on the combined row (a fallback, not a timeout, see <see cref="EvalCombination"/>)
    /// and the rate there would hide a slow model. What the wait cost the person is already in the speed measures, which are the combined
    /// row's (the shelf total includes the wait for the model), so this is reported and never fails.
    /// </summary>
    private static GateMeasure ModelTimeouts(EngineSummary? model, bool phoneRead)
    {
        if (model is null && phoneRead)
        {
            return new GateMeasure("model_timeouts", "information: the phone did not ask the on-device model", null, Info);
        }

        var photos = (model?.Shelf?.Photos ?? 0) + (model?.Single?.Photos ?? 0);
        var timeouts = (model?.Shelf?.Timeouts ?? 0) + (model?.Single?.Timeouts ?? 0);
        var timeoutPct = EvalScorer.Pct(timeouts, photos);
        return Measure("model_timeouts", "reported from the model's own row; counted in the speed measures", timeoutPct is null ? null : $"{timeoutPct:0.##}%", timeoutPct is null ? null : true);
    }

    private static GateMeasure Latency(string name, long barMs, long? actualMs) =>
        Measure(name, $"<= {barMs} ms", actualMs is null ? null : $"{actualMs} ms", actualMs is { } ms ? ms <= barMs : null);

    /// <summary>
    /// Fifteen minutes of continuous scanning must not drop the engine below the speed bar. A run is a few minutes of photos, so
    /// this checks what that can show: the phone ended no hotter than "fair", and the last third of the single pictures still met the bar.
    /// The combined row carries both numbers itself: its thermal state is that of the last photo's combined read (Vision's on a shelf;
    /// the model's on a single cover), and its late single latency is the model's own.
    /// </summary>
    private static GateMeasure Thermals(EngineSummary? shown)
    {
        const string bar = "ends nominal or fair; late photos still <= 2500 ms";
        if (shown?.ThermalAtEnd is not { } thermal)
        {
            return Measure("thermals", bar, null, null);
        }

        var cool = thermal is "nominal" or "fair";
        var lateOk = shown.LateSingleLatencyP50Ms is not { } late || late <= SingleP50Ms;
        var actual = string.Create(CultureInfo.InvariantCulture, $"{thermal}; late p50 {(shown.LateSingleLatencyP50Ms is { } l ? l + " ms" : "n/a")}");
        return Measure("thermals", bar, actual, cool && lateOk);
    }

    private static (int Items, int Top1Hits, int Top3Hits) KindTops(SliceMetrics? shelf, SliceMetrics? single, string kind)
    {
        var items = 0;
        var hits = 0;
        var top3 = 0;
        void Add(SliceMetrics? slice, string key)
        {
            if (slice?.ByKind.TryGetValue(key, out var k) == true)
            {
                items += k.Items;
                hits += k.Top1Hits;
                top3 += k.Top3Hits;
            }
        }

        Add(single, kind);
        if (kind == EvalKinds.BookSpine)
        {
            Add(shelf, "book"); // books on a shelf are spines
        }

        return (items, hits, top3);
    }

    /// <summary>
    /// Top-1 over the engine's golden items, shelf and single together, in the slices <paramref name="asReadBy"/> has: the model is not
    /// asked to read a shelf, so it is compared with Vision text only on what both read.
    /// </summary>
    private static double? OverallTop1(EngineSummary? engine, EngineSummary? asReadBy)
    {
        var shelf = asReadBy?.Shelf is null ? null : engine?.Shelf;
        var single = asReadBy?.Single is null ? null : engine?.Single;
        var items = (shelf?.TruthItems ?? 0) + (single?.TruthItems ?? 0);
        var hits = (shelf?.Top1Hits ?? 0) + (single?.Top1Hits ?? 0);
        return EvalScorer.Pct(hits, items);
    }
}
