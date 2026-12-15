using System.Text.Json;
using CollectionMaxxing.Application.Evals;
using CollectionMaxxing.Application.Scanning.Identify;
using CollectionMaxxing.Application.ShelfReading;
using CollectionMaxxing.Domain.Scanning;
using CollectionMaxxing.TestSupport.Evals;
using static CollectionMaxxing.Recognition.Evals.EvalFixtures;

namespace CollectionMaxxing.Recognition.Evals;

/// <summary>
/// How well the reader's boxes turn placed the items is information: it is measured per photo against the phone's pieces, shown in the report and kept
/// with the run's server_model row, and nothing judges it: the metrics, the baseline's key set and the regression check are what they were. Neutral titles.
/// </summary>
public sealed class ReaderBoxesInformationTests : IDisposable
{
    private readonly SyntheticGolden _golden = new();

    public void Dispose() => _golden.Dispose();

    private static EvalReadItemInput Piece(string title, double x, double y, double w, double h) => new(
        new IdentifyItemInput(null, null, null, title, null, null, null, null, null, null, null, null, Box: new ReadBoxInput(x, y, w, h)), ResolvedStep.VisionText, ScanTier.T1);

    private static ShelfReadItem Item(string title, ShelfBox? box) => new(title, "", ShelfItemKind.Book, box);

    private static string Json(object value) => JsonSerializer.Serialize(value);

    [Fact]
    public void The_measure_counts_how_often_the_readers_box_holds_the_matched_pieces_centre_and_the_median_offset()
    {
        ShelfReadItem[] items =
        [
            Item("Quiet Harbor Atlas", new ShelfBox(0.10, 0.10, 0.05, 0.80)), // holds the piece's centre (0.12 to 0.14 wide: centre 0.13)
            Item("Lantern Row", new ShelfBox(0.20, 0.10, 0.05, 0.80)), // piece centre 0.29: misses by 0.065 from its centre 0.225
            Item("Paper Moon", null), // no box
            Item("Unseen Title Here", new ShelfBox(0.50, 0.10, 0.05, 0.80)), // no phone piece reads it
        ];
        EvalReadItemInput[] phone =
        [
            Piece("Quiet Harbor Atlas", 0.12, 0.30, 0.02, 0.20),
            Piece("Lantern Row", 0.28, 0.30, 0.02, 0.20),
            Piece("Paper Moon", 0.60, 0.30, 0.02, 0.20),
        ];

        var measure = ReaderBoxMeasure.Of(items, phone)!;

        measure.Items.ShouldBe(4);
        measure.Boxed.ShouldBe(3);
        measure.Matched.ShouldBe(2);
        measure.Contained.ShouldBe(1);
        measure.MedianOffset.ShouldBe(0.035); // offsets 0.005 (0.125 against 0.13) and 0.065 (0.225 against 0.29)
        measure.Describe().ShouldContain("1 of 2");
    }

    [Fact]
    public void A_piece_that_two_items_read_alike_is_not_counted_and_a_reader_with_no_box_has_no_measure()
    {
        ShelfReadItem[] items = [Item("Dune", new ShelfBox(0.1, 0.1, 0.05, 0.8))];
        EvalReadItemInput[] twins = [Piece("Dune", 0.12, 0.3, 0.02, 0.2), Piece("Dune", 0.62, 0.3, 0.02, 0.2)];

        ReaderBoxMeasure.Of(items, twins)!.Matched.ShouldBe(0);
        ReaderBoxMeasure.Of([Item("Dune", null)], twins).ShouldBeNull();
        ReaderBoxMeasure.Of(items, null)!.Matched.ShouldBe(0);
    }

    private static GroundedPhoto ServerRow(ReaderBoxMeasure? measure) =>
        Photo("s1", ServerEngines.Model, [T1(Matched("Paper Moon"))], latencyMs: 12000, firstItemMs: null) with { ReaderBoxes = measure };

    [Fact]
    public void The_report_and_the_results_json_carry_it_and_the_metrics_baseline_and_regression_check_do_not_change()
    {
        _golden.AddShelf("s1", new[] { "Quiet Harbor", "Lantern Row", "Paper Moon" }.Select(t => ShelfItem(t)));
        var truths = TruthsOf(_golden);
        GroundedPhoto[] phone =
        [
            Photo("s1", Apple, [T1(Matched("Quiet Harbor"))], latencyMs: 4000, firstItemMs: 900),
            Photo("s1", Vision, [Kept(Matched("Lantern Row", resolvedBy: "vision_text"))], latencyMs: 700, firstItemMs: null),
        ];
        var baseline = EvalRegression.Flatten(EvalScorer.Score([.. phone, ServerRow(null)], truths).Engines);
        var measure = new ReaderBoxMeasure(3, 3, 2, 1, 0.05);

        var without = EvalReport.Evaluate(RunOf([.. phone, ServerRow(null)]), truths, baseline, "abc1234", [], serverReader: "model m, prompt hash h");
        var with = EvalReport.Evaluate(RunOf([.. phone, ServerRow(measure)]), truths, baseline, "abc1234", [], serverReader: "model m, prompt hash h");

        with.ReportMarkdown.ShouldContain("Reader boxes (information; not part of the gate or the regression check)");
        with.ReportMarkdown.ShouldContain("`s1`: 3 of 3 items boxed; 1 of 2 matched phone pieces");
        with.ReportMarkdown.ShouldContain("median horizontal offset 0.05 ");
        without.ReportMarkdown.ShouldNotContain("Reader boxes");
        Json(with.Summary.Metrics).ShouldBe(Json(without.Summary.Metrics));
        Json(with.Summary.Regression).ShouldBe(Json(without.Summary.Regression));
        Json(with.Summary.Engines).ShouldBe(Json(without.Summary.Engines));
        with.Summary.Metrics.Keys.ShouldNotContain(key => key.Contains("box", StringComparison.OrdinalIgnoreCase));
        Json(with.Summary).ShouldNotContain("ReaderBoxes");
        Json(RunOf(ServerRow(measure))).ShouldContain("\"ReaderBoxes\"");
        Json(RunOf(ServerRow(null))).ShouldNotContain("ReaderBoxes");
    }
}
