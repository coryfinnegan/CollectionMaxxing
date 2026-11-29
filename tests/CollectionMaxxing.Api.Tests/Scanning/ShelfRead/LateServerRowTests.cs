using CollectionMaxxing.Api.Tests.Support;
using CollectionMaxxing.Application.Catalog.Providers;
using CollectionMaxxing.Application.ShelfReading;
using CollectionMaxxing.Domain.Scanning;
using Microsoft.EntityFrameworkCore;

namespace CollectionMaxxing.Api.Tests.Scanning.ShelfRead;

// #899 part 1: a row of the server's own read that the catalogue did not answer at the read is answered later by the resolve job. It ends as it would
// have had it been answered in time: a phone row that is now the same item as it is left out and lends it its box, nothing a person did is changed, and
// every read of the server is still stood for. The titles are the owner's cookbook scan.
public class LateServerRowTests(ApiFixture api) : LateShelfRowTestBase(api)
{
    private const string TuscanVision = "TOSCAN COOKBOOK";
    private const string TuscanServer = "THE LUSCAN COOKBOOK";

    private static ProviderRelease CookBook(string title, string id, int year, params string[] creators) =>
        Book(title, id) with { Year = year, Creators = creators };

    private static ProviderRelease TuscanOf2020 => CookBook("Tuscan Cookbook", "b-tuscan-2020", 2020, "Booksumo Press");

    private static ProviderRelease TuscanOf1978 => CookBook("The Tuscan Cookbook", "b-tuscan-1978", 1978, "Wilma Pezzini");

    private static Dictionary<string, object?> VisionRead(string title, double x) => Boxed(Read(title: title, kind: "book"), x);

    /// <summary>The phone reads of a snap, then the server's read of it (title and the creator it read), the catalogue as the test scripted it.</summary>
    private async Task<(HttpClient Editor, Guid SessionId, Guid SnapId)> ReadAsync(Dictionary<string, object?>[] phoneReads, params (string Title, string Creator)[] server)
    {
        var (editor, sessionId) = await ArrangeAsync();
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "shelf_segment", [.. phoneReads]);
        Reader.Answer = _ => new([.. server.Select(item => new ShelfReadItem(item.Title, item.Creator, ShelfItemKind.Book))], ShelfReadStatus.Ok);
        (await ReadShelfAsync(editor, sessionId, snap)).StatusCode.ShouldBe(System.Net.HttpStatusCode.OK);
        return (editor, sessionId, snap);
    }

    /// <summary>
    /// Lets the catalogue answer these reads one at a time, in this order, and runs only the job of the one just let go: a job that finds its title still
    /// held would answer from the local catalogue alone, as a provider that is down does.
    /// </summary>
    private async Task AnswerInOrderAsync(Guid sessionId, params string[] titles)
    {
        var rows = await RowsAsync(sessionId);
        var ids = titles.ToDictionary(title => title, title => rows.Single(r => r.VisibleText == title).Id);
        await SetRunAfterAsync(ids.Values, "2100-01-01");
        foreach (var title in titles)
        {
            Catalog.Open(title);
            await SetRunAfterAsync([ids[title]], "2000-01-01");
            await RunJobsAsync();
        }
    }

    private async Task SetRunAfterAsync(IEnumerable<Guid> candidateIds, string when)
    {
        await using var context = Db.CreateContext();
        foreach (var id in candidateIds)
        {
            var like = $"%{id}%";
            await context.Database.ExecuteSqlInterpolatedAsync($"UPDATE jobs SET run_after = {DateTimeOffset.Parse(when + "T00:00:00Z")} WHERE status = 'pending' AND payload::text ILIKE {like}");
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_server_row_the_job_answers_as_a_vision_rows_item_is_one_card_with_the_vision_rows_box_whichever_answers_first(bool visionFirst)
    {
        // The owner's scan: the server's read and the phone's row of the same book were both answered by the job, the phone's first.
        Catalog.Answer(TuscanVision, TuscanOf2020, held: true);
        Catalog.Answer(TuscanServer, TuscanOf1978, held: true);
        var (editor, sessionId, _) = await ReadAsync([VisionRead(TuscanVision, 0.3)], (TuscanServer, "Wilma Pazzini"));
        using var _1 = editor;
        (await RowsAsync(sessionId)).ShouldAllBe(r => r.Resolution == CandidateResolution.Pending, "neither was answered inside the budget");

        await AnswerInOrderAsync(sessionId, visionFirst ? [TuscanVision, TuscanServer] : [TuscanServer, TuscanVision]);

        var rows = await RowsAsync(sessionId);
        rows.ShouldAllBe(r => r.Resolution != CandidateResolution.Pending);
        var cards = rows.Where(r => SkippedBy(r) is null).ToList();
        cards.Count.ShouldBe(1, "one card for one book: " + string.Join(", ", rows.Select(r => $"{r.Source}:{r.VisibleText}:{ReleaseOf(r)?.Year}:{SkippedBy(r)}")));
        var detail = string.Join(", ", rows.Select(r => $"{r.Source}:{r.VisibleText}:{ReleaseOf(r)?.Year}:{SkippedBy(r)}:{r.BoxX}:{r.Decision}:{r.Resolution}:[{string.Join(";", StepsOf(r).Select(st => st.Provider + "=" + st.Outcome))}]"));
        cards[0].Source.ShouldBe(CandidateSource.PictureServerModel, "the server's read is the card, lit where the spine is: " + detail);
        cards[0].BoxX.ShouldBe(0.3, detail);
        SkippedBy(ReadAs(rows, TuscanVision)).ShouldBeOneOf(["server_read", "repeat"], "the same item as the server's row (or its release, when the catalogue answered with it): left out: " + detail);
        AssertEveryServerReadIsStoodFor(rows);
    }

    [Fact]
    public async Task A_server_row_answered_later_beside_a_vision_row_that_names_something_else_leaves_both_standing()
    {
        Catalog.Answer("ASHEN LANTERN ROW", CookBook("Ashen Lantern Row", "b-lantern", 2001));
        Catalog.Answer(TuscanServer, TuscanOf1978, held: true);
        var (editor, sessionId, _) = await ReadAsync([VisionRead("ASHEN LANTERN ROW", 0.3)], (TuscanServer, "Wilma Pazzini"));
        using var _1 = editor;

        Catalog.Release();
        await RunJobsAsync();

        var rows = await RowsAsync(sessionId);
        SkippedBy(ReadAs(rows, "ASHEN LANTERN ROW")).ShouldBeNull();
        rows.Single(r => r.Source == CandidateSource.PictureServerModel).BoxX.ShouldBeNull("nothing of the phone's is at its place");
        rows.Count(r => SkippedBy(r) is null).ShouldBe(2);
    }

    [Fact]
    public async Task A_server_row_answered_later_leaves_a_vision_row_the_person_edited_as_it_is()
    {
        Catalog.Answer(TuscanVision, TuscanOf2020, held: true);
        Catalog.Answer(TuscanServer, TuscanOf1978, held: true);
        var (editor, sessionId, _) = await ReadAsync([VisionRead(TuscanVision, 0.3)], (TuscanServer, "Wilma Pazzini"));
        using var _1 = editor;
        var vision = ReadAs(await RowsAsync(sessionId), TuscanVision);
        (await DecideAsync(editor, sessionId, vision.Id, new { edition = "Large Print" })).StatusCode.ShouldBe(System.Net.HttpStatusCode.OK);

        await AnswerInOrderAsync(sessionId, TuscanVision, TuscanServer);

        var rows = await RowsAsync(sessionId);
        SkippedBy(ReadAs(rows, TuscanVision)).ShouldBeNull("the person's edit keeps it");
        ReadAs(rows, TuscanVision).UserEdited.ShouldBeTrue();
        rows.Single(r => r.Source == CandidateSource.PictureServerModel).BoxX.ShouldBeNull("a box a standing row holds is not lent");
    }

    [Fact]
    public async Task A_server_row_answered_later_never_puts_back_a_vision_row_the_person_rejected()
    {
        Catalog.Answer(TuscanVision, TuscanOf2020, held: true);
        Catalog.Answer(TuscanServer, TuscanOf1978, held: true);
        var (editor, sessionId, _) = await ReadAsync([VisionRead(TuscanVision, 0.3)], (TuscanServer, "Wilma Pazzini"));
        using var _1 = editor;
        var vision = ReadAs(await RowsAsync(sessionId), TuscanVision);
        (await DecideAsync(editor, sessionId, vision.Id, new { decision = "rejected" })).StatusCode.ShouldBe(System.Net.HttpStatusCode.OK);

        await AnswerInOrderAsync(sessionId, TuscanVision, TuscanServer);

        var rows = await RowsAsync(sessionId);
        ReadAs(rows, TuscanVision).Decision.ShouldBe(CandidateDecision.Rejected);
        SkippedBy(ReadAs(rows, TuscanVision)).ShouldBeNull("the person's own rejection, not the server's skip");
        SkippedBy(rows.Single(r => r.Source == CandidateSource.PictureServerModel)).ShouldBeNull("the server's read is still a card");
    }

    [Fact]
    public async Task A_server_row_answered_later_with_the_release_of_a_standing_vision_row_is_still_the_repeat()
    {
        Catalog.Answer(TuscanVision, TuscanOf2020, held: true);
        Catalog.Answer(TuscanServer, TuscanOf2020, held: true);
        var (editor, sessionId, _) = await ReadAsync([VisionRead(TuscanVision, 0.3)], (TuscanServer, "Wilma Pazzini"));
        using var _1 = editor;

        await AnswerInOrderAsync(sessionId, TuscanVision, TuscanServer);

        var rows = await RowsAsync(sessionId);
        SkippedBy(ReadAs(rows, TuscanVision)).ShouldBeNull();
        SkippedBy(rows.Single(r => r.Source == CandidateSource.PictureServerModel)).ShouldBe("repeat", "the exact repeat of the release is the one rule that was there before");
    }

    private static ProviderRelease SouthernBest => CookBook("The Best of Southern Living Cookbook: Over 500 Of Our All-time Favorite Recipes", "b-sl-best", 2017, "The Editors of Southern Living");

    private static ProviderRelease SouthernChristmas => CookBook("Southern Living Christmas Cookbook", "b-sl-xmas", 2008, "Oxmoor House");

    [Fact]
    public async Task The_boxed_vision_row_stands_in_for_a_server_read_in_place_of_a_boxless_model_row_and_no_second_card_comes_back_after_a_late_settle()
    {
        const string Vision = "Che Southern Living Cookbok";
        const string Model = "The Southern Living Cookbook";
        Catalog.Answer(Vision, SouthernBest);
        Catalog.Answer(Model, SouthernChristmas);
        Catalog.Answer("ASHEN LANTERN ROW", CookBook("Ashen Lantern Row", "b-lantern", 2001), held: true);
        var (editor, sessionId) = await ArrangeAsync();
        using var _1 = editor;
        var model = Read(title: Model, kind: "book");
        model["unconfirmed"] = true; // the phone model's own read: no box
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "shelf_segment", VisionRead(Vision, 0.1), model, VisionRead("ASHEN LANTERN ROW", 0.6));
        Reader.Answer = _ => new([new ShelfReadItem(Model, "Oxmoor House", ShelfItemKind.Book)], ShelfReadStatus.Ok);
        (await ReadShelfAsync(editor, sessionId, snap)).StatusCode.ShouldBe(System.Net.HttpStatusCode.OK);

        var read = await RowsAsync(sessionId);
        SkippedBy(ReadAs(read, Vision)).ShouldBeNull("the boxed Vision row is the card for the server's read");
        SkippedBy(read.Single(r => r.Source != CandidateSource.PictureServerModel && r.VisibleText == Model)).ShouldBe("server_read", "the boxless model row is left out");
        SkippedBy(read.Single(r => r.Source == CandidateSource.PictureServerModel)).ShouldBe("repeat", "the server's read is folded into the Vision row");

        Catalog.Release();
        await RunJobsAsync();

        var rows = await RowsAsync(sessionId);
        var cards = rows.Where(r => SkippedBy(r) is null && r.Resolution != CandidateResolution.Pending).ToList();
        cards.Select(r => r.BoxX).OrderBy(x => x).ToList().ShouldBe([0.1, 0.6], "two books, two cards, each with a box: the folded read did not come back as a card of its own");
        SkippedBy(rows.Single(r => r.Source == CandidateSource.PictureServerModel)).ShouldBe("repeat");
        AssertEveryServerReadIsStoodFor(rows, 0, ("Southern Living Christmas Cookbook", Vision));
    }
}
