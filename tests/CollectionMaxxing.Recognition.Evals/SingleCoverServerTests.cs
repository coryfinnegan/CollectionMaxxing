using CollectionMaxxing.Application.Evals;
using CollectionMaxxing.TestSupport.Evals;
using static CollectionMaxxing.Recognition.Evals.EvalFixtures;

namespace CollectionMaxxing.Recognition.Evals;

/// <summary>
/// Single covers once the PC reads them: the phone sends Vision's read alone, the <c>server_vision</c> row follows the app's cover rule
/// (<c>PcShelfUpgrade.DecideCover</c>), and the gate measures it when it covers every single photo. Made-up titles throughout.
/// </summary>
public sealed class SingleCoverServerTests : IDisposable
{
    private const string Combined = EvalCombination.Engine;
    private const string ServerModel = ServerEngines.Model;
    private const string ServerVision = ServerEngines.Vision;

    private static readonly DateTimeOffset Captured = new(2026, 12, 22, 9, 0, 0, TimeSpan.Zero);

    private readonly SyntheticGolden _golden = new();

    public void Dispose() => _golden.Dispose();

    private IReadOnlyDictionary<string, TruthEntry> Truths()
    {
        _golden.AddSingle("c1", new SyntheticGolden.SingleItem("Quill Harbor Tides", "paperback", "n_a", EvalKinds.BookSpine));
        return TruthsOf(_golden);
    }

    private static GroundedItem Book(string title) => T1(Matched(title, platform: null, kind: "book", format: "paperback"));

    private static GroundedPhoto Phone(params GroundedItem[] items) => Photo("c1", Vision, items, latencyMs: 500, firstItemMs: 400, thermal: "fair", capturedAt: Captured);

    private static GroundedPhoto Server(params GroundedItem[] items) => Photo("c1", ServerModel, items, latencyMs: 1400, firstItemMs: null);

    private GroundedPhoto ServerRow(params GroundedPhoto[] rows) => EvalCombination.OfServerRead(rows, Truths()).Single();

    [Fact]
    public void A_single_with_no_model_row_scores_the_phone_only_row_from_Vision_alone()
    {
        var built = EvalCombination.Of([Phone(Book("Copper Meadow Song"))], Truths()).Single();

        built.Engine.ShouldBe(Combined);
        built.Items.Select(i => i.ReadTitle).ShouldBe(["Copper Meadow Song"]);
        built.Outcome.ShouldBe("ok");
        built.FellBackFrom.ShouldBeNull();
        built.LatencyMs.ShouldBe(500);
    }

    [Fact]
    public void When_the_server_names_another_release_its_item_is_the_only_one_unconfirmed_and_the_person_waited_for_both_reads()
    {
        var row = ServerRow(Phone(Book("Copper Meadow Song")), Server(Book("Quill Harbor Tides")));

        row.Engine.ShouldBe(ServerVision);
        row.Items.Select(i => (i.ReadTitle, i.Unconfirmed)).ShouldBe([("Quill Harbor Tides", true)]);
        row.LatencyMs.ShouldBe(1900);
        row.FirstItemMs.ShouldBe(1900, "the phone holds its own read back while the PC answers");
        row.ThermalState.ShouldBe("fair");
        row.CapturedAt.ShouldBe(Captured);
    }

    [Fact]
    public void A_phone_item_naming_the_same_release_stands_in_for_the_servers()
    {
        var phone = Book("Quill Harbor Tides") with { ResolvedBy = "vision_text" };

        var row = ServerRow(Phone(Book("Copper Meadow Song"), phone), Server(Book("Quill Harbor Tides")));

        row.Items.ShouldBe([phone]);
    }

    [Fact]
    public void A_phone_item_a_printed_code_identified_keeps_the_card_against_the_servers_other_release()
    {
        var coded = Book("Copper Meadow Song") with { FromCode = true };

        var row = ServerRow(Phone(coded), Server(Book("Quill Harbor Tides")));

        row.Items.ShouldBe([coded]);
        row.LatencyMs.ShouldBe(1900);
    }

    [Fact]
    public void When_the_server_names_no_release_the_phones_items_stand()
    {
        var row = ServerRow(Phone(Book("Copper Meadow Song")), Server(NotFound("Zebra Opus Nowhere")));

        row.Items.Select(i => i.ReadTitle).ShouldBe(["Copper Meadow Song"]);
    }

    [Fact]
    public void When_the_server_names_no_release_and_the_phone_has_nothing_its_item_is_the_card()
    {
        var row = ServerRow(Phone(), Server(NotFound("Zebra Opus Nowhere")));

        row.Items.Select(i => (i.ReadTitle, i.Unconfirmed)).ShouldBe([("Zebra Opus Nowhere", true)]);
    }

    [Fact]
    public void When_the_server_reads_nothing_the_phones_items_stand_and_the_wait_still_counts()
    {
        var row = ServerRow(Phone(Book("Copper Meadow Song")), Server());

        row.Items.Select(i => i.ReadTitle).ShouldBe(["Copper Meadow Song"]);
        row.LatencyMs.ShouldBe(1900);
    }

    [Fact]
    public void A_server_read_that_failed_leaves_Visions_row()
    {
        var failed = Photo("c1", ServerModel, [], latencyMs: 0, firstItemMs: null, outcome: "error");

        var row = ServerRow(Phone(Book("Copper Meadow Song")), failed);

        row.Items.Select(i => i.ReadTitle).ShouldBe(["Copper Meadow Song"]);
        row.LatencyMs.ShouldBe(500);
    }

    [Fact]
    public void The_servers_row_follows_the_cover_rule_even_where_an_older_run_holds_the_models_row()
    {
        var model = Photo("c1", Apple, [Book("Ashen Lantern Row")], latencyMs: 2000);
        var vision = Phone(Book("Copper Meadow Song"));

        var row = ServerRow(model, vision, Server(NotFound("Zebra Opus Nowhere")));

        row.Items.Select(i => i.ReadTitle).ShouldBe(["Copper Meadow Song"], "the phone's side is Vision's row, not the Apple model's");
        EvalCombination.Of([model, vision], Truths()).Single().Items.Select(i => i.ReadTitle).ShouldBe(["Ashen Lantern Row"]);
    }

    [Theory]
    [InlineData("single_cover")]
    [InlineData("loose_item")]
    public void A_shelf_set_photo_labelled_one_item_follows_the_cover_rule(string shotKind)
    {
        _golden.AddShelf("s1", [ShelfItem("Quill Harbor Tides", "book", null)], shotKind: shotKind);
        var vision = Photo("s1", Vision, [Book("Copper Meadow Song")]);
        var server = Photo("s1", ServerModel, [Book("Quill Harbor Tides")]);

        var row = EvalCombination.OfServerRead([vision, server], TruthsOf(_golden)).Single();

        row.Items.Select(i => i.ReadTitle).ShouldBe(["Quill Harbor Tides"]);
    }

    private static List<GroundedPhoto> ARunFromTheNewApp(bool withSecondServer = true)
    {
        List<GroundedPhoto> run =
        [
            Phone(Book("Copper Meadow Song")),
            Server(Book("Quill Harbor Tides")),
            Photo("c2", Vision, [], latencyMs: 700, firstItemMs: null, capturedAt: Captured),
        ];
        if (withSecondServer)
        {
            run.Add(Photo("c2", ServerModel, [Book("Velvet Orchard Road")], latencyMs: 3000, firstItemMs: null));
        }

        return run;
    }

    private EvaluatedRun Evaluate(IEnumerable<GroundedPhoto> photos)
    {
        _golden.AddSingle("c2", new SyntheticGolden.SingleItem("Velvet Orchard Road", "paperback", "n_a", EvalKinds.BookSpine));
        return EvalReport.Evaluate(RunOf([.. photos]), Truths(), null, "abc1234", []);
    }

    private static GateMeasure Measure(EvaluatedRun run, string name) => run.Summary.Gate.Measures.Single(m => m.Name == name);

    [Fact]
    public void With_a_server_row_for_every_single_the_gate_measures_it_its_time_included()
    {
        var run = Evaluate(ARunFromTheNewApp());

        run.Summary.Gate.Engine.ShouldBe(ServerVision);
        Measure(run, "top1.book_spine").Actual.ShouldBe("100%");
        Measure(run, "speed.single_p50").Actual.ShouldBe("1900 ms", "the PC's read and then the phone's, never the phone's time alone");
        run.ReportMarkdown.ShouldContain("the PC's read time plus the phone's");
    }

    [Fact]
    public void A_server_row_that_misses_a_single_leaves_the_single_measures_on_the_phones_row()
    {
        var run = Evaluate(ARunFromTheNewApp(withSecondServer: false));

        run.Summary.Gate.Engine.ShouldBe(Combined);
        Measure(run, "speed.single_p50").Actual.ShouldBe("500 ms");
    }

    [Fact]
    public void The_gate_label_says_when_only_the_singles_came_from_the_server()
    {
        _golden.AddShelf("s1", [ShelfItem("Ashen Lantern Row", "book", null)]);

        var run = Evaluate([.. ARunFromTheNewApp(), Photo("s1", Vision, [Book("Ashen Lantern Row")])]);

        run.Summary.Gate.Engine.ShouldBe("apple_vision+server_vision");
    }

    [Fact]
    public void A_run_with_no_model_rows_is_not_missing_the_models_timeouts()
    {
        var measure = Measure(Evaluate(ARunFromTheNewApp()), "model_timeouts");

        measure.Status.ShouldBe(M3Gate.Info);
        measure.Actual.ShouldBeNull();
    }

    [Fact]
    public void A_baseline_with_model_single_numbers_does_not_call_their_absence_a_regression()
    {
        var baseline = new Dictionary<string, double> { ["apple_model.single.top1"] = 100, ["apple_model.single.recall"] = 100 };
        _golden.AddSingle("c2", new SyntheticGolden.SingleItem("Velvet Orchard Road", "paperback", "n_a", EvalKinds.BookSpine));

        var check = EvalReport.Evaluate(RunOf([.. ARunFromTheNewApp()]), Truths(), baseline, "abc1234", []).Summary.Regression;

        check.Regressions.ShouldBeEmpty();
    }
}
