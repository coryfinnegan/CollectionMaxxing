using CollectionMaxxing.Application.Evals;
using CollectionMaxxing.Application.ShelfReading;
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

    private static GroundedItem Spine(string title) => NotFound(title) with { Read = new GroundedRead(null, null, null, null, null, null, "shelf_spine") };

    [Fact]
    public void A_phone_spine_read_that_found_nothing_gives_way_to_the_servers_title()
    {
        var row = ServerRow(Phone(Spine("Zebra Opvs")), Server(NotFound("Zebra Opus Nowhere")));

        row.Items.Select(i => (i.ReadTitle, i.Unconfirmed)).ShouldBe([("Zebra Opus Nowhere", true)]);
    }

    [Fact]
    public void Of_two_phone_items_of_the_servers_release_the_confirmed_one_is_the_card()
    {
        var doubtful = Book("Quill Harbor Tides") with { Unconfirmed = true, ResolvedBy = "model" };
        var sure = Book("Quill Harbor Tides") with { ResolvedBy = "vision_text" };

        var row = ServerRow(Phone(doubtful, sure), Server(Book("Quill Harbor Tides")));

        row.Items.ShouldBe([sure]);
    }

    [Fact]
    public void An_unsure_phone_item_does_not_take_the_card_from_the_servers_sure_match_of_the_same_release()
    {
        var unsure = Book("Quill Harbor Tides") with { Verdict = "ambiguous", ResolvedBy = "vision_text" };

        var row = ServerRow(Phone(unsure), Server(Book("Quill Harbor Tides")));

        row.Items.Select(i => (i.Verdict, i.Unconfirmed)).ShouldBe([("matched", true)], "the server's item, as the app keeps it");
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
    }

    [Fact]
    public void A_server_measured_single_speed_says_it_is_reading_time_only_and_what_it_leaves_out()
    {
        var run = Evaluate(ARunFromTheNewApp());

        var speed = Measure(run, "speed.single_p50");
        speed.Bar.ShouldStartWith("<= 2500 ms of reading time only (the PC's read plus Vision's); not how soon a cover shows: ");
        foreach (var leftOut in new[] { "identify round trip and matching", "shrinking", "upload", "the reader's queue", "the model's cold load", "the second matching" })
        {
            speed.Bar.ShouldContain(leftOut);
            run.ReportMarkdown.ShouldContain(leftOut);
        }

        speed.Status.ShouldBe("pass", "the bar and the pass rule are unchanged");
        Measure(Evaluate(ARunFromTheNewApp(withSecondServer: false)), "speed.single_p50").Bar.ShouldBe("<= 2500 ms");
    }

    [Theory]
    [InlineData(8000, 0, "100%")]
    [InlineData(8001, 1, "50%")]
    public void Single_reads_over_the_apps_wait_are_counted_and_scored_as_the_phones_result(int readMs, int over, string top1)
    {
        M3Gate.AppCoverWaitMs.ShouldBe(8000);
        var rows = ARunFromTheNewApp();
        rows[1] = rows[1] with { LatencyMs = readMs };

        var run = Evaluate(rows);

        var slow = Measure(run, "single.slow_pc_reads");
        slow.Status.ShouldBe("info");
        slow.Actual.ShouldBe($"{over} of 2 reads over 8000 ms; top-1 {top1} with the phone's result for those");
        slow.Bar.ShouldBe("information: server_vision's single accuracy is once the PC has answered; the app stops waiting after 8000 ms (COVER_WAIT_MS)");
        run.ReportMarkdown.ShouldContain("once the PC has answered");
        run.ReportMarkdown.ShouldContain("app/src/features/scan/pipeline/shelfUpgrade.ts");
        Measure(run, "top1.book_spine").Actual.ShouldBe("100%", "the main accuracy is unchanged");
    }

    [Fact]
    public void A_set_up_reader_with_a_photo_it_has_no_reading_for_is_named_with_the_count()
    {
        _golden.AddShelf("s1", [ShelfItem("Ashen Lantern Row", "book", null)]);
        _golden.AddSingle("c2", new SyntheticGolden.SingleItem("Velvet Orchard Road", "paperback", "n_a", EvalKinds.BookSpine));
        var run = RunOf([.. ARunFromTheNewApp(withSecondServer: false), Photo("s1", Vision, [Book("Ashen Lantern Row")])]);

        var live = EvalReport.Evaluate(run, Truths(), null, "abc1234", [], serverReaderSetUp: true);

        var missing = Measure(live, "server_rows.no_kept_reading");
        missing.Actual.ShouldBe("single: 1 photo, shelf: 1 photo");
        missing.Status.ShouldBe("info");
        missing.Bar.ShouldBe("information: no PC reading is kept for these photos, so a set holding one is measured from the phone's row; a live run starts no PC read");
        live.ReportMarkdown.ShouldContain("No PC reading is kept for 1 single photo and 1 shelf photo");
        EvalReport.Evaluate(run, Truths(), null, "abc1234", []).Summary.Gate.Measures.ShouldNotContain(m => m.Name == "server_rows.no_kept_reading", "no reader, nothing owed");
    }

    private static EngineSummary Template() =>
        new SingleCoverServerTests().Evaluate(ARunFromTheNewApp()).Summary.Engines[ServerVision];

    private static GateTable Gate(Func<SliceMetrics, SliceMetrics> phone, Func<SliceMetrics, SliceMetrics> server)
    {
        var slice = Template().Single! with
        {
            PredictedItems = 200,
            InventedTitles = 1,
            AutoAdds = 100,
            CorrectAutoAdds = 100,
            ByKind = new Dictionary<string, KindMetrics>(StringComparer.Ordinal) { [EvalKinds.BookSpine] = Template().Single!.ByKind[EvalKinds.BookSpine] with { Items = 10, Top1Hits = 10, Top3Hits = 10 } },
        };
        return M3Gate.Evaluate(new Dictionary<string, EngineSummary>(StringComparer.Ordinal)
        {
            [Combined] = new(null, phone(slice), "fair", null),
            [ServerVision] = new(null, server(slice), "fair", null),
        });
    }

    private static string? Actual(GateTable gate, string name) => gate.Measures.Single(m => m.Name == name).Actual;

    [Fact]
    public void Single_top3_is_read_from_the_server_row()
    {
        var gate = Gate(p => p with { ByKind = new Dictionary<string, KindMetrics>(StringComparer.Ordinal) { [EvalKinds.BookSpine] = p.ByKind[EvalKinds.BookSpine] with { Top3Hits = 0 } } }, s => s);

        Actual(gate, "top3.book_spine").ShouldBe("100%");
    }

    [Fact]
    public void Single_predicted_items_are_read_from_the_server_row()
    {
        Actual(Gate(p => p with { PredictedItems = 4 }, s => s), "invented_titles").ShouldBe("0.5%");
    }

    [Fact]
    public void Single_invented_titles_are_read_from_the_server_row()
    {
        Actual(Gate(p => p with { InventedTitles = 100 }, s => s), "invented_titles").ShouldBe("0.5%");
    }

    [Fact]
    public void Single_automatic_adds_are_read_from_the_server_row()
    {
        Actual(Gate(p => p with { CorrectAutoAdds = 0 }, s => s), "auto_add_precision").ShouldBe("100%");
        Actual(Gate(p => p with { AutoAdds = 400 }, s => s), "auto_add_precision").ShouldBe("100%");
    }

    [Fact]
    public void Both_sets_covered_by_the_server_row_are_labelled_server_vision_alone()
    {
        _golden.AddShelf("s1", [ShelfItem("Ashen Lantern Row", "book", null)]);

        var run = Evaluate([.. ARunFromTheNewApp(), Photo("s1", Vision, [Book("Ashen Lantern Row")]), Photo("s1", ServerModel, [Book("Ashen Lantern Row")])]);

        run.Summary.Gate.Engine.ShouldBe("server_vision");
    }

    [Fact]
    public void A_cover_reading_is_its_first_titled_item_as_the_app_takes_it()
    {
        var reading = new ServerReading(
            new ShelfReadResult(
                [new ShelfReadItem(" ", "", ShelfItemKind.Book), new ShelfReadItem("Quill Harbor Tides", "", ShelfItemKind.Book), new ShelfReadItem("Spare Words", "", ShelfItemKind.Book)],
                ShelfReadStatus.Ok),
            10,
            Cover: true);

        ServerReadInput.Of("c1", reading).Items!.Select(i => i.Read.Title).ShouldBe(["Quill Harbor Tides"]);
        ServerReadInput.Of("c1", reading with { Cover = false }).Items!.Count.ShouldBe(3);
    }

    [Fact]
    public void A_card_takes_the_place_of_the_phones_skipped_segments()
    {
        var row = ServerRow(Phone(Book("Copper Meadow Song")) with { SkippedSegments = 1 }, Server(Book("Quill Harbor Tides")));

        row.SkippedSegments.ShouldBeNull();
        ServerRow(Phone() with { SkippedSegments = 1 }, Server()).SkippedSegments.ShouldBe(1, "with no card the skipped read is still accounted for");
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
