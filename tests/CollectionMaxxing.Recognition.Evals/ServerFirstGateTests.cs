using CollectionMaxxing.Application.Evals;
using CollectionMaxxing.TestSupport.Evals;
using static CollectionMaxxing.Recognition.Evals.EvalFixtures;

namespace CollectionMaxxing.Recognition.Evals;

/// <summary>
/// The M3 gate and the regression check with the server's own reader on (#856, ADR-033): the app shows the server-first row on a shelf and the phone's
/// combined row on a single cover, so the gate measures that pair. Made-up titles throughout.
/// </summary>
public sealed class ServerFirstGateTests : IDisposable
{
    private const string Combined = EvalCombination.Engine;
    private const string ServerModel = ServerEngines.Model;

    private static readonly string[] ShelfOne = ["Quill Harbor Tides", "Copper Meadow Song"];
    private static readonly string[] ShelfTwo = ["Ashen Lantern Row", "Velvet Orchard Road"];

    private readonly SyntheticGolden _golden = new();

    public void Dispose() => _golden.Dispose();

    private IReadOnlyDictionary<string, TruthEntry> Truths()
    {
        _golden.AddSingle("b1", new SyntheticGolden.SingleItem("Paper Lantern Atlas", "paperback", "n_a", EvalKinds.BookSpine));
        _golden.AddShelf("s1", ShelfOne.Select(t => ShelfItem(t, "book", null)));
        _golden.AddShelf("s2", ShelfTwo.Select(t => ShelfItem(t, "book", null)));
        return TruthsOf(_golden);
    }

    private static GroundedItem Book(string title) => T1(Matched(title, platform: null, kind: "book", format: "paperback"));

    /// <summary>The phone reads the single cover right and each shelf's first book only; its combined row is the same.</summary>
    private static List<GroundedPhoto> Phone(long shelfModelMs = 4000) =>
    [
        Photo("b1", Apple, [Book("Paper Lantern Atlas")], latencyMs: 2000, firstItemMs: null),
        Photo("b1", Vision, [Book("Paper Lantern Atlas")], latencyMs: 500, firstItemMs: null),
        Photo("s1", Apple, [Book(ShelfOne[0])], latencyMs: shelfModelMs, firstItemMs: 900),
        Photo("s1", Vision, [], latencyMs: 700, firstItemMs: null),
        Photo("s2", Apple, [Book(ShelfTwo[0])], latencyMs: shelfModelMs, firstItemMs: 900),
        Photo("s2", Vision, [], latencyMs: 700, firstItemMs: null),
    ];

    private static GroundedPhoto Server(string photoId, string[] titles, string outcome = "ok") =>
        Photo(photoId, ServerModel, outcome == "ok" ? titles.Select(Book) : [], latencyMs: 12000, firstItemMs: null, outcome: outcome);

    private EvaluatedRun Evaluate(IEnumerable<GroundedPhoto> photos) =>
        EvalReport.Evaluate(RunOf([.. photos]), Truths(), null, "abc1234", []);

    private static string Actual(EvaluatedRun run, string measure) => run.Summary.Gate.Measures.Single(m => m.Name == measure).Actual!;

    private EvaluatedRun WithServerForBothShelves() =>
        Evaluate([.. Phone(), Server("s1", ShelfOne), Server("s2", ShelfTwo)]);

    [Fact]
    public void With_a_server_first_row_for_every_shelf_photo_the_gate_reads_its_shelf_slice_and_the_phones_single_slice()
    {
        var without = Evaluate(Phone());
        var with = WithServerForBothShelves();

        // 1 single + 2 of 4 shelf books on the phone; 1 single + 4 of 4 with the server's read.
        Actual(without, "top1.book_spine").ShouldBe("60%");
        Actual(with, "top1.book_spine").ShouldBe("100%");
        Actual(with, "top3.book_spine").ShouldBe("100%");
    }

    [Fact]
    public void The_single_cover_measures_read_the_phones_combined_row()
    {
        var phoneSingle = Phone();
        phoneSingle[0] = Photo("b1", Apple, [Book("Some Other Title")], latencyMs: 2000, firstItemMs: null);
        phoneSingle[1] = Photo("b1", Vision, [], latencyMs: 500, firstItemMs: null);

        var run = Evaluate([.. phoneSingle, Server("s1", ShelfOne), Server("s2", ShelfTwo)]);

        // The single cover was missed by the phone: 4 of 5 books, all four from the server's shelves.
        Actual(run, "top1.book_spine").ShouldBe("80%");
    }

    [Fact]
    public void Invented_titles_and_auto_add_precision_add_the_server_first_shelf_slice_to_the_combined_single_slice()
    {
        // Vision names each shelf's books at tier 2 (a review), so the phone's own shelf slice has no auto-add. The server read them at tier 1 and Vision
        // confirms them, so they are auto-adds: s1 adds a confidently wrong match (a real title that is not on the shelf). The server shelf slice has 4
        // auto-adds, 3 right; the single cover has 1 of 1: 4 of 5, where the phone's shelf slice would read 100% (the single cover alone).
        var phone = Phone();
        phone[3] = Photo("s1", Vision, [T2(Book(ShelfOne[0])), T2(Book("Unrelated Garden Almanac"))], latencyMs: 700, firstItemMs: null);
        phone[5] = Photo("s2", Vision, [T2(Book(ShelfTwo[0])), T2(Book(ShelfTwo[1]))], latencyMs: 700, firstItemMs: null);
        var wrong = Photo("s1", ServerModel, [Book(ShelfOne[0]), Book("Unrelated Garden Almanac")], latencyMs: 12000, firstItemMs: null);
        var with = Evaluate([.. phone, wrong, Server("s2", ShelfTwo)]);
        var without = Evaluate(phone);

        Actual(without, "auto_add_precision").ShouldBe("100%");
        var serverShelf = with.Summary.Engines[ServerEngines.Vision].Shelf!;
        var phoneSingle = with.Summary.Engines[Combined].Single!;
        serverShelf.AutoAdds.ShouldBe(4);
        serverShelf.CorrectAutoAdds.ShouldBe(3);
        Actual(with, "auto_add_precision").ShouldBe("80%");

        var predicted = serverShelf.PredictedItems + phoneSingle.PredictedItems;
        var invented = EvalScorer.Pct(serverShelf.InventedTitles + phoneSingle.InventedTitles, predicted);
        Actual(with, "invented_titles").ShouldBe($"{invented:0.##}%");
    }

    [Fact]
    public void Guardrail_refusals_read_the_server_first_shelf_slice()
    {
        // The phone's model refused s1 and Vision read nothing, so the phone's combined row for s1 is the refusal. The server answered: its row is not one.
        var phone = Phone();
        phone[2] = Photo("s1", Apple, [], latencyMs: 4000, firstItemMs: null, outcome: "refused");

        var without = Evaluate(phone);
        var with = Evaluate([.. phone, Server("s1", ShelfOne), Server("s2", ShelfTwo)]);

        Actual(without, "guardrail_refusals").ShouldBe("33.33%");
        Actual(with, "guardrail_refusals").ShouldBe("0%");
    }

    [Fact]
    public void With_no_server_rows_the_gate_table_is_what_it_was()
    {
        var run = Evaluate(Phone());
        var gate = run.Summary.Gate;

        gate.Engine.ShouldBe(Combined);
        gate.Measures.Single(m => m.Name == "top1.book_spine").Actual.ShouldBe("60%");
        EvalReportText(run).ShouldNotContain("server-first row");
        EvalReportText(run).ShouldContain("on a shelf Vision's items plus the model's unconfirmed additions");
    }

    [Fact]
    public void A_server_first_row_that_misses_a_shelf_photo_leaves_the_gate_on_the_phones_combined_row()
    {
        var without = Evaluate(Phone());
        var partial = Evaluate([.. Phone(), Server("s1", ShelfOne)]); // no reading kept for s2, so no server_vision row for it

        partial.Summary.Engines.ShouldContainKey(ServerEngines.Vision);
        partial.Summary.Gate.Engine.ShouldBe(Combined);
        Json(partial.Summary.Gate.Measures).ShouldBe(Json(without.Summary.Gate.Measures));
    }

    [Fact]
    public void A_photo_the_reader_failed_on_still_counts_as_covered_and_reads_as_the_phones_row()
    {
        var run = Evaluate([.. Phone(), Server("s1", ShelfOne), Server("s2", ShelfTwo, outcome: "error")]);

        run.Summary.Gate.Engine.ShouldBe(M3Gate.ServerFirstMeasuredEngine);
        // s1 from the server (2 of 2), s2 is the phone's row (1 of 2), the single cover is right: 4 of 5.
        Actual(run, "top1.book_spine").ShouldBe("80%");
    }

    [Fact]
    public void Speed_and_thermals_always_read_the_phones_combined_row()
    {
        var without = Evaluate(Phone());
        var with = WithServerForBothShelves();

        foreach (var name in new[] { "speed.single_p50", "speed.shelf_first_item_p50", "speed.shelf_total_p50", "thermals", "model_timeouts" })
        {
            with.Summary.Gate.Measures.Single(m => m.Name == name).ShouldBe(without.Summary.Gate.Measures.Single(m => m.Name == name), name);
        }

        Actual(with, "speed.shelf_total_p50").ShouldBe("4700 ms"); // the phone's, not the server's 12.7 s
    }

    [Fact]
    public void The_gate_table_and_the_report_name_the_rows_they_measured()
    {
        var run = WithServerForBothShelves();

        run.Summary.Gate.Engine.ShouldBe("server_vision+apple_vision");
        EvalReportText(run).ShouldContain("on a shelf the server-first row (`server_vision`)");
        EvalReportText(run).ShouldNotContain("plus the model's unconfirmed additions");
    }

    [Fact]
    public void A_server_first_rate_that_falls_more_than_2_points_is_a_regression()
    {
        var baseline = new Dictionary<string, double> { ["server_vision.shelf.top1"] = 93.47 };

        EvalRegression.Check(baseline, new Dictionary<string, double> { ["server_vision.shelf.top1"] = 90 }).Status.ShouldBe(EvalRegression.Regressed);
        EvalRegression.Check(baseline, new Dictionary<string, double> { ["server_vision.shelf.top1"] = 91.5 }).Status.ShouldBe(EvalRegression.Ok);
    }

    [Fact]
    public void The_servers_own_reading_row_is_still_not_judged()
    {
        EvalRegression.IsJudged("server_model.shelf.top1").ShouldBeFalse();
        EvalRegression.IsJudged("server_vision.shelf.top1").ShouldBeTrue();

        var baseline = new Dictionary<string, double> { ["server_model.shelf.top1"] = 90, ["apple_vision.shelf.top1"] = 90 };
        EvalRegression.Check(baseline, new Dictionary<string, double> { ["server_model.shelf.top1"] = 10, ["apple_vision.shelf.top1"] = 90 }).Status.ShouldBe(EvalRegression.Ok);
    }

    [Fact]
    public void A_run_with_no_server_rows_is_not_a_regression_against_a_baseline_that_has_them()
    {
        var baseline = new Dictionary<string, double> { ["server_vision.shelf.top1"] = 93, ["server_vision.shelf.recall"] = 90, ["apple_vision.shelf.top1"] = 80 };

        var check = EvalRegression.Check(baseline, new Dictionary<string, double> { ["apple_vision.shelf.top1"] = 80 });

        check.Status.ShouldBe(EvalRegression.Ok);
        check.Compared.ShouldBe(1);
    }

    private static string Json(object value) => System.Text.Json.JsonSerializer.Serialize(value);

    private static string EvalReportText(EvaluatedRun run) => run.ReportMarkdown;
}
