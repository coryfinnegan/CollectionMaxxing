using CollectionMaxxing.Application.Evals;
using CollectionMaxxing.TestSupport.Evals;
using static CollectionMaxxing.Recognition.Evals.EvalFixtures;

namespace CollectionMaxxing.Recognition.Evals;

/// <summary>
/// The scanner reads a shelf with Vision alone (#933), so the phone sends no <c>apple_model</c> row for a shelf photo. The combined row there is
/// Vision's, and a model row that was never asked for is not a failure or a missing read to the gate or the regression check. Single pictures are
/// still read by both engines, and runs from before have model shelf rows, which score as they did (<see cref="CombinedEngineTests"/>).
/// </summary>
public sealed class ShelfWithoutModelRowTests : IDisposable
{
    private const string Combined = EvalCombination.Engine;
    private const string ServerModel = ServerEngines.Model;
    private const string ServerVision = ServerEngines.Vision;

    private readonly SyntheticGolden _golden = new();

    public void Dispose() => _golden.Dispose();

    private static GroundedItem Guess(string title) => Kept(Matched(title, resolvedBy: "vision_text"));

    private static GroundedPhoto VisionShelf(params string[] titles) => Photo("s1", Vision, [.. titles.Select(Guess)], latencyMs: 700, firstItemMs: 300);

    private IReadOnlyDictionary<string, TruthEntry> Arrange(string? shotKind = null)
    {
        _golden.AddShelf("s1", [ShelfItem("Star Fox 64"), ShelfItem("Mario Kart 64")], shotKind: shotKind);
        _golden.AddSingle("c1", new SyntheticGolden.SingleItem("Banjo-Kazooie", "game_cartridge", "cart_only", EvalKinds.LooseCartridge, "Nintendo 64"));
        return TruthsOf(_golden);
    }

    /// <summary>What the new app sends: Vision alone for the shelf, the model and Vision for the single.</summary>
    private static List<GroundedPhoto> ARunFromTheNewApp() =>
    [
        VisionShelf("Star Fox 64", "Mario Kart 64"),
        Photo("c1", Apple, [T1(Matched("Banjo-Kazooie"))], latencyMs: 2000),
        Photo("c1", Vision, [Guess("Banjo-Kazooie")], latencyMs: 700),
    ];

    [Theory]
    [InlineData(null)]
    [InlineData("single_cover")] // the runner reads the whole shelf set as shelves, whatever the truth labels the shot
    [InlineData("loose_item")]
    public void The_combined_row_of_a_shelf_photo_with_no_model_row_is_Visions(string? shotKind)
    {
        var truths = Arrange(shotKind);
        var vision = VisionShelf("Star Fox 64") with { CapturedCount = 1 };

        var built = EvalCombination.Of([vision], truths).Single();

        built.Engine.ShouldBe(Combined);
        built.Items.ShouldBe(vision.Items);
        built.Outcome.ShouldBe("ok");
        built.FellBackFrom.ShouldBeNull();
        built.TimedOut.ShouldBeNull();
        built.LatencyMs.ShouldBe(700);
        built.FirstItemMs.ShouldBe(300);
        built.CapturedCount.ShouldBe(1);
    }

    [Fact]
    public void A_shelf_Vision_read_with_no_first_item_time_shows_its_first_item_at_the_end_of_its_read()
    {
        var truths = Arrange();

        var built = EvalCombination.Of([VisionShelf("Star Fox 64") with { FirstItemMs = null }], truths).Single();

        built.FirstItemMs.ShouldBe(700);
    }

    [Fact]
    public void A_single_picture_with_no_model_row_still_gets_no_combined_row()
    {
        var truths = Arrange();

        EvalCombination.Of([Photo("c1", Vision, [Guess("Banjo-Kazooie")])], truths).ShouldBeEmpty();
    }

    [Fact]
    public void The_new_apps_run_scores_the_combined_shelf_from_Vision_and_the_model_has_no_shelf_slice()
    {
        var truths = Arrange();

        var scored = EvalScorer.Score(ARunFromTheNewApp(), truths);

        var shelf = scored.ShelfOf(Combined);
        shelf.Photos.ShouldBe(1);
        shelf.Top1Hits.ShouldBe(2);
        shelf.Failures.ShouldBe(0);
        shelf.Timeouts.ShouldBe(0);
        shelf.Refusals.ShouldBe(0);
        shelf.Fallbacks.ShouldBe(0);
        shelf.LatencyP50Ms.ShouldBe(700);
        scored.Engines[Apple].Shelf.ShouldBeNull();
        scored.SoloOf(Combined).Top1Hits.ShouldBe(1);
    }

    [Fact]
    public void The_gate_measures_the_shelf_from_the_combined_row_and_has_data_for_every_measure_it_had_before()
    {
        var truths = Arrange();

        var gate = EvalReport.Evaluate(RunOf([.. ARunFromTheNewApp()]), truths, null, "abc1234", []).Summary.Gate;

        gate.Engine.ShouldBe(Combined);
        foreach (var name in new[] { "speed.shelf_first_item_p50", "speed.shelf_total_p50", "speed.single_p50", "guardrail_refusals", "model_timeouts", "thermals" })
        {
            gate.Measures.Single(m => m.Name == name).Status.ShouldNotBe(M3Gate.NoData, name);
        }

        gate.Measures.Single(m => m.Name == "model_timeouts").Actual.ShouldBe("0%");
    }

    [Fact]
    public void The_model_is_compared_with_Vision_text_only_on_the_pictures_the_model_read()
    {
        var truths = Arrange();
        var run = ARunFromTheNewApp();
        run[0] = VisionShelf(); // Vision finds nothing on the shelf, which the model was never asked to read

        var comparison = EvalReport.Evaluate(RunOf([.. run]), truths, null, "abc1234", []).Summary.Gate.Comparison;

        comparison.AppleTop1Pct.ShouldBe(100);
        comparison.VisionTop1Pct.ShouldBe(100);
    }

    [Fact]
    public void A_baseline_with_model_shelf_numbers_does_not_call_their_absence_a_regression()
    {
        var truths = Arrange();
        List<GroundedPhoto> before =
        [
            Photo("s1", Apple, [T1(Matched("Star Fox 64"))], latencyMs: 4000),
            .. ARunFromTheNewApp(),
        ];
        var baseline = EvalReport.Evaluate(RunOf([.. before]), truths, null, "abc1234", []).Summary.Metrics
            .Where(m => !m.Key.StartsWith(Combined + ".", StringComparison.Ordinal))
            .ToDictionary(m => m.Key, m => m.Value);
        baseline.Keys.ShouldContain($"{Apple}.shelf.top1");

        var after = EvalReport.Evaluate(RunOf([.. ARunFromTheNewApp()]), truths, baseline, "abc1234", []).Summary;

        after.Regression.Status.ShouldBe("ok");
        after.Regression.Regressions.ShouldBeEmpty();
        after.Metrics.Keys.ShouldNotContain($"{Apple}.shelf.top1");
    }

    [Fact]
    public void The_server_first_row_is_built_and_measured_without_a_model_row()
    {
        var truths = Arrange();
        List<GroundedPhoto> run = [.. ARunFromTheNewApp(), Photo("s1", ServerModel, [T1(Matched("Star Fox 64"))], latencyMs: 9000)];

        var evaluated = EvalReport.Evaluate(RunOf([.. run]), truths, null, "abc1234", []).Summary;

        evaluated.Engines[ServerVision].Shelf!.Photos.ShouldBe(1);
        evaluated.Gate.Engine.ShouldBe(M3Gate.ServerFirstMeasuredEngine);
    }

    [Fact]
    public void A_server_read_that_failed_leaves_Visions_row_when_there_is_no_model_row()
    {
        var truths = Arrange();
        var vision = VisionShelf("Star Fox 64");
        var failed = Photo("s1", ServerModel, [], latencyMs: 100, outcome: "error");

        var built = EvalCombination.OfServerRead([vision, failed], truths).Single();

        built.Engine.ShouldBe(ServerVision);
        built.Items.ShouldBe(vision.Items);
        built.Outcome.ShouldBe("ok");
        built.FellBackFrom.ShouldBeNull();
        built.LatencyMs.ShouldBe(700);
    }

    [Fact]
    public void The_report_says_what_the_combined_row_is_on_a_shelf()
    {
        var truths = Arrange();

        var report = EvalReport.Evaluate(RunOf([.. ARunFromTheNewApp()]), truths, null, "abc1234", []).ReportMarkdown;

        report.ShouldContain("on a shelf Vision's items");
        report.ShouldContain("A run from before may also hold the model's shelf reads");
    }
}
