using System.Text.Json;
using System.Text.Json.Nodes;
using CollectionMaxxing.Application.Evals;
using CollectionMaxxing.TestSupport.Evals;
using static CollectionMaxxing.Recognition.Evals.EvalFixtures;

namespace CollectionMaxxing.Recognition.Evals;

/// <summary>
/// A golden photo the server's reader did not read (its read timed out or failed, say while a game holds the graphics card) is "not read", not "read and found
/// nothing": it is left out of both server rows, which are partial for that reason; the regression check and the gate do not judge the server rows on it, the report
/// names it and counts the timeouts truthfully, and the phone's own rows are judged as they always were. Made-up titles throughout.
/// </summary>
public sealed class UnreadServerPhotosTests : IDisposable
{
    private const string ServerModel = ServerEngines.Model;
    private const string ServerVision = ServerEngines.Vision;

    private readonly SyntheticGolden _golden = new();

    public void Dispose() => _golden.Dispose();

    private static string[] Titles(int shelf) => [$"Quill Harbor Tides {shelf}", $"Copper Meadow Song {shelf}"];

    private static string Id(int shelf) => "s" + shelf;

    private IReadOnlyDictionary<string, TruthEntry> Truths()
    {
        for (var i = 1; i <= 5; i++)
        {
            _golden.AddShelf(Id(i), Titles(i).Select(t => ShelfItem(t, "book", null)));
        }

        return TruthsOf(_golden);
    }

    private static GroundedItem Book(string title) => T1(Matched(title, platform: null, kind: "book", format: "paperback"));

    /// <summary>The phone reads each shelf's first book with the model and nothing with Vision.</summary>
    private static List<GroundedPhoto> Phone()
    {
        var rows = new List<GroundedPhoto>();
        for (var i = 1; i <= 5; i++)
        {
            rows.Add(Photo(Id(i), Apple, [Book(Titles(i)[0])], latencyMs: 4000, firstItemMs: 900));
            rows.Add(Photo(Id(i), Vision, [], latencyMs: 700, firstItemMs: null));
        }

        return rows;
    }

    private static GroundedPhoto Read(int shelf) =>
        Photo(Id(shelf), ServerModel, Titles(shelf).Select(Book), latencyMs: 12000, firstItemMs: null);

    private static GroundedPhoto Unread(int shelf, string reason = ServerNotReadReasons.TimedOut) =>
        Photo(Id(shelf), ServerModel, [], latencyMs: 120003, firstItemMs: null, outcome: "error") with { NotRead = reason };

    private EvaluatedRun Evaluate(IEnumerable<GroundedPhoto> photos, IReadOnlyDictionary<string, double>? baseline = null) =>
        EvalReport.Evaluate(RunOf([.. photos]), Truths(), baseline, "abc1234", []);

    private static List<GroundedPhoto> TwoOfFiveUnread() =>
        [.. Phone(), Read(1), Read(2), Read(3), Unread(4), Unread(5)];

    private static List<GroundedPhoto> AllRead() =>
        [.. Phone(), Read(1), Read(2), Read(3), Read(4), Read(5)];

    [Fact]
    public void Unread_photos_are_left_out_of_both_server_rows_so_their_sums_cover_the_photos_that_were_read()
    {
        var run = Evaluate(TwoOfFiveUnread());

        run.Summary.Engines[ServerModel].Shelf!.Photos.ShouldBe(3);
        run.Summary.Engines[ServerModel].Shelf!.TruthItems.ShouldBe(6);
        run.Summary.Engines[ServerModel].Shelf!.Failures.ShouldBe(0, "a read that never ended is not a failed answer");
        run.Summary.Engines[ServerVision].Shelf!.Photos.ShouldBe(3);
        run.Summary.Engines[Apple].Shelf!.Photos.ShouldBe(5, "the phone's rows are untouched");
        run.Summary.Engines[Vision].Shelf!.Photos.ShouldBe(5);
        run.Summary.ScoredPhotos.ShouldBe(Evaluate(Phone()).Summary.ScoredPhotos, "the scored photos are the phone's rows, as ever");
        run.Summary.Partial.ShouldBeFalse("the run itself is whole; only the server rows are partial");
    }

    [Fact]
    public void The_summary_names_the_unread_photos_and_counts_the_timeouts_and_failures_of_the_server_rows()
    {
        var run = Evaluate([.. Phone(), Read(1), Read(2), Read(3), Unread(4), Unread(5, ServerNotReadReasons.Failed)]);

        var unread = run.Summary.ServerNotRead!;
        unread.PhotoIds.ShouldBe(["s4", "s5"]);
        unread.TimedOut.ShouldBe(1);
        unread.Failed.ShouldBe(1);
        unread.ByRow[ServerModel].ShouldBe(2);
        unread.ByRow[ServerVision].ShouldBe(2);
        unread.Describe().ShouldBe("2 photos not read: the reader timed out on 1 and failed on 1");
    }

    [Fact]
    public void The_report_says_which_photos_were_not_read_and_why_and_says_the_server_rows_are_partial()
    {
        var run = Evaluate(TwoOfFiveUnread());

        run.ReportMarkdown.ShouldContain("**Server rows partial: 2 photos not read: the reader timed out on 2.**");
        run.ReportMarkdown.ShouldContain("Not read: `s4`, `s5`.");
        run.ReportMarkdown.ShouldContain("Not read, so not in these numbers: 2 (timed out 2, failed 0).");
    }

    [Fact]
    public void The_regression_check_does_not_judge_the_server_rows_on_a_partial_read_and_still_judges_the_phones_rows()
    {
        var clean = Evaluate(AllRead());
        var baseline = clean.Summary.Metrics;
        baseline.Keys.ShouldContain(k => k.StartsWith("server_vision.", StringComparison.Ordinal));

        var cleanAgain = Evaluate(AllRead(), baseline);
        var partial = Evaluate(TwoOfFiveUnread(), baseline);

        cleanAgain.Summary.Regression.Status.ShouldBe("ok");
        partial.Summary.Regression.Status.ShouldBe("ok", "the server rows, read on 3 of 5 photos, are not compared");
        partial.Summary.Regression.Compared.ShouldBeLessThan(cleanAgain.Summary.Regression.Compared);

        // The phone's rows are judged as today: a drop there is still a regression.
        var worse = baseline.ToDictionary(m => m.Key, m => ServerEngines.Is(m.Key.Split('.')[0]) ? m.Value : m.Key.EndsWith(".top1", StringComparison.Ordinal) ? m.Value + 20 : m.Value);
        Evaluate(TwoOfFiveUnread(), worse).Summary.Regression.Status.ShouldBe("regressed");
    }

    [Fact]
    public void The_regression_result_says_which_server_row_it_did_not_judge_and_why_and_a_whole_result_says_nothing()
    {
        var baseline = Evaluate(AllRead()).Summary.Metrics;

        var partial = Evaluate(TwoOfFiveUnread(), baseline);
        var whole = Evaluate(AllRead(), baseline);

        var skip = partial.Summary.Regression.Skipped!.Single();
        skip.Metric.ShouldBe(ServerVision);
        skip.Reason.ShouldContain("2 photos not read: the reader timed out on 2");
        partial.ReportMarkdown.ShouldContain("Not compared: server_vision (2 photos not read");
        (whole.Summary.Regression.Skipped ?? []).ShouldBeEmpty();
    }

    [Fact]
    public void The_gate_reads_the_phones_rows_when_the_server_rows_miss_shelf_photos_and_does_not_judge_the_partial_server_row()
    {
        var withoutServer = Evaluate(Phone());
        var partial = Evaluate(TwoOfFiveUnread());

        partial.Summary.Gate.Engine.ShouldBe(EvalCombination.Engine);
        JsonSerializer.Serialize(partial.Summary.Gate.Measures).ShouldBe(JsonSerializer.Serialize(withoutServer.Summary.Gate.Measures));
    }

    [Fact]
    public void With_every_photo_read_the_server_rows_are_whole_and_nothing_is_said_about_unread_photos()
    {
        var run = Evaluate(AllRead());

        run.Summary.ServerNotRead.ShouldBeNull();
        run.Summary.Engines[ServerModel].Shelf!.Photos.ShouldBe(5);
        run.Summary.Gate.Engine.ShouldBe(M3Gate.ServerFirstMeasuredEngine);
        run.ReportMarkdown.ShouldNotContain("Server rows partial");
    }

    [Fact]
    public void A_read_that_ended_with_no_items_is_a_real_answer_and_is_scored_as_found_nothing()
    {
        var run = Evaluate([.. Phone(), Read(1), Read(2), Read(3), Read(4), Photo(Id(5), ServerModel, [], latencyMs: 12000, firstItemMs: null)]);

        run.Summary.ServerNotRead.ShouldBeNull();
        run.Summary.Engines[ServerModel].Shelf!.Photos.ShouldBe(5);
    }

    [Fact]
    public void A_reader_that_is_off_gives_no_server_rows_as_before()
    {
        var run = Evaluate(Phone());

        run.Summary.Engines.ShouldNotContainKey(ServerModel);
        run.Summary.Engines.ShouldNotContainKey(ServerVision);
        run.Summary.ServerNotRead.ShouldBeNull();
    }

    [Fact]
    public void When_the_reader_read_nothing_at_all_there_are_no_server_rows_and_every_photo_is_named()
    {
        var run = Evaluate([.. Phone(), Unread(1), Unread(2), Unread(3), Unread(4), Unread(5)]);

        run.Summary.Engines.ShouldNotContainKey(ServerModel);
        run.Summary.Engines.ShouldNotContainKey(ServerVision);
        run.Summary.ServerNotRead!.PhotoIds.Count.ShouldBe(5);
    }

    [Fact]
    public void The_new_fields_are_additive_in_the_result_file_so_a_file_written_before_them_still_reads()
    {
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var whole = JsonSerializer.SerializeToNode(Evaluate(AllRead()).Summary, web)!.AsObject();
        var partial = JsonSerializer.SerializeToNode(Evaluate(TwoOfFiveUnread()).Summary, web)!.AsObject();

        whole.ContainsKey("serverNotRead").ShouldBeFalse("absent when every photo was read, so an unchanged result file is unchanged");
        partial["serverNotRead"]!["photoIds"]!.AsArray().Select(n => n!.GetValue<string>()).ShouldBe(["s4", "s5"]);
        whole.Deserialize<EvalSummary>(web)!.ServerNotRead.ShouldBeNull();
        partial.Deserialize<EvalSummary>(web)!.ServerNotRead!.TimedOut.ShouldBe(2);
    }

    [Fact]
    public void A_whole_read_scores_the_same_as_the_clean_run_it_becomes_once_the_unread_photos_are_in()
    {
        var clean = Evaluate(AllRead());
        var retried = Evaluate([.. Phone(), Read(1), Read(2), Read(3), Read(4), Read(5)]);

        JsonSerializer.Serialize(retried.Summary.Engines).ShouldBe(JsonSerializer.Serialize(clean.Summary.Engines));
        retried.Summary.ServerNotRead.ShouldBeNull();
    }
}
