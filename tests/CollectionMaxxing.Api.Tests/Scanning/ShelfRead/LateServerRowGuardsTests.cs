using CollectionMaxxing.Api.Tests.Support;
using CollectionMaxxing.Application.Catalog.Providers;
using CollectionMaxxing.Application.ShelfReading;
using CollectionMaxxing.Domain.Scanning;
using Microsoft.EntityFrameworkCore;

namespace CollectionMaxxing.Api.Tests.Scanning.ShelfRead;

// Review of #904: a folded read is brought back by the restore unless the row the settle paired with it stands, and the guards of the late server path
// (what a person did is never changed, a held place is never lent) each have a test.
public class LateServerRowGuardsTests(ApiFixture api) : LateShelfRowTestBase(api)
{
    private const string Ember = "Ember Copper Letters";
    private const string Ladders = "Ember Copper Ladders";
    private const string Quartz = "Quartz Meridian Tales";

    private static ProviderRelease CookBook(string title, string id, int year, params string[] creators) =>
        Book(title, id) with { Year = year, Creators = creators };

    private static Dictionary<string, object?> VisionRead(string title, double x) => Boxed(Read(title: title, kind: "book"), x);

    private async Task<(HttpClient Editor, Guid SessionId)> ReadAsync(Dictionary<string, object?>[] phone, params string[] server)
    {
        var (editor, sessionId) = await ArrangeAsync();
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "shelf_segment", [.. phone]);
        Reader.Answer = _ => new([.. server.Select(title => new ShelfReadItem(title, string.Empty, ShelfItemKind.Book))], ShelfReadStatus.Ok);
        (await ReadShelfAsync(editor, sessionId, snap)).StatusCode.ShouldBe(System.Net.HttpStatusCode.OK);
        return (editor, sessionId);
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

    /// <summary>Lets these reads answer one at a time, in this order, running only the job of the one just let go.</summary>
    private async Task AnswerInOrderAsync(List<ScanCandidate> rows, params (string Title, CandidateSource Source)[] order)
    {
        Guid IdOf((string Title, CandidateSource Source) key) => rows.Single(r => r.VisibleText == key.Title && (r.Source == CandidateSource.PictureServerModel) == (key.Source == CandidateSource.PictureServerModel)).Id;
        await SetRunAfterAsync(rows.Select(r => r.Id), "2100-01-01"); // no other job of the snap runs, whatever it is still held for
        foreach (var key in order)
        {
            Catalog.Open(key.Title);
            await SetRunAfterAsync([IdOf(key)], "2000-01-01");
            await RunJobsAsync();
        }
    }

    [Fact]
    public async Task A_folded_read_is_brought_back_when_the_row_that_stood_in_for_it_loses_its_place_even_beside_a_standing_row_that_looks_like_it()
    {
        // Two server reads, Ember and Ember's near namesake: each is folded into its own Vision row. A late, stronger model read then wins Ember's place.
        Catalog.Answer("EMBER COPPER LETTRS", CookBook(Ember, "b-ember", 2001));
        Catalog.Answer("EMBER COPPER LADDERS", CookBook(Ladders, "b-ladders", 2001));
        Catalog.Answer(Ember, CookBook(Ember, "b-ember", 2001));
        Catalog.Answer(Ladders, CookBook(Ladders, "b-ladders", 2001));
        Catalog.Answer(Quartz, Film(Quartz, "f-quartz"), held: true);
        var model = Boxed(Read(title: Quartz, kind: "film"), 0.1);
        model["unconfirmed"] = true;
        var (editor, sessionId) = await ReadAsync([VisionRead("EMBER COPPER LETTRS", 0.1), VisionRead("EMBER COPPER LADDERS", 0.5), model], Ember, Ladders);
        using var _1 = editor;

        Catalog.Release();
        await RunJobsAsync();

        var rows = await RowsAsync(sessionId);
        SkippedBy(ReadAs(rows, "EMBER COPPER LETTRS")).ShouldBe("place", "the late model read took Ember's place");
        var cards = rows.Where(r => SkippedBy(r) is null && r.Decision != CandidateDecision.Rejected && r.Resolution != CandidateResolution.Pending).ToList();
        cards.Count(r => r.VisibleText is Ember or "EMBER COPPER LETTRS").ShouldBe(1, "Ember keeps a card: its folded read is brought back");
        cards.Count(r => r.VisibleText is Ladders or "EMBER COPPER LADDERS").ShouldBe(1);
        AssertEveryServerReadIsStoodFor(rows);
    }

    private static readonly string[] Bases = ["Quill Harbor Tides", "Amber Fox Lane", "Marble Owl Cove", "Tidal Beacon Hill", "Copper Lamp Garden", "Silver Moth Parade"];

    private static readonly int[][] Orders = [[0, 1, 2], [0, 2, 1], [1, 0, 2], [1, 2, 0], [2, 0, 1], [2, 1, 0]];

    /// <summary>One phone read (V) and two late server reads of its spine (S1 the same item under another release, S2 the phone's own release), answered in each of the six orders.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public async Task Two_late_server_rows_and_a_late_phone_row_of_one_spine_end_the_same_in_every_order(int order)
    {
        var bas = Bases[order]; // each order gets its own made-up titles, so the local catalogue of one never leaks into another
        var misread = bas[..^1].ToUpperInvariant();
        var annual = bas + " Annual";
        Catalog.Answer(misread, CookBook(bas, "b-v-" + order, 2001), held: true);
        Catalog.Answer(annual, CookBook(annual, "b-s1-" + order, 1990), held: true);
        Catalog.Answer(bas, CookBook(bas, "b-v-" + order, 2001), held: true);
        var (editor, sessionId) = await ReadAsync([VisionRead(misread, 0.3)], annual, bas);
        using var _1 = editor;
        var rows = await RowsAsync(sessionId);
        string[] roles = [misread, annual, bas];
        (string, CandidateSource)[] keys = [(misread, CandidateSource.PictureText), (annual, CandidateSource.PictureServerModel), (bas, CandidateSource.PictureServerModel)];

        await AnswerInOrderAsync(rows, [.. Orders[order].Select(i => keys[i])]);

        var after = await RowsAsync(sessionId);
        after.ShouldAllBe(r => r.Resolution != CandidateResolution.Pending);
        var cards = after.Where(r => SkippedBy(r) is null && r.Decision != CandidateDecision.Rejected).Select(r => r.BoxX).OrderBy(x => x).ToList();
        var detail = string.Join(" | ", roles.Select((title, i) => $"{new[] { "V", "S1", "S2" }[i]}={SkippedBy(after.Single(r => r.VisibleText == title)) ?? "card"}@{after.Single(r => r.VisibleText == title).BoxX}"));
        cards.ShouldBe([null, 0.3], $"two server reads, two cards, one of them at the spine, whichever answers first: order {string.Join(",", Orders[order].Select(i => new[] { "V", "S1", "S2" }[i]))}: {detail}");
        AssertEveryServerReadIsStoodFor(after);
    }

    private const string Harbor = "Quill Harbor Tides";
    private const string HarborMisread = "QUILL HARBOR TIDS";

    private static ProviderRelease HarborOf2001 => CookBook(Harbor, "b-harbor-2001", 2001, "Ines Carver");

    [Fact]
    public async Task A_pending_server_row_the_person_edited_is_not_skipped_when_the_job_answers_it()
    {
        Catalog.Answer(HarborMisread, HarborOf2001, held: true);
        Catalog.Answer(Harbor, HarborOf2001, held: true);
        var (editor, sessionId) = await ReadAsync([VisionRead(HarborMisread, 0.3)], Harbor);
        using var _1 = editor;
        var rows = await RowsAsync(sessionId);
        var server = rows.Single(r => r.Source == CandidateSource.PictureServerModel);
        (await DecideAsync(editor, sessionId, server.Id, new { edition = "Large Print" })).StatusCode.ShouldBe(System.Net.HttpStatusCode.OK);

        await AnswerInOrderAsync(rows, (HarborMisread, CandidateSource.PictureText), (Harbor, CandidateSource.PictureServerModel));

        var after = await RowsAsync(sessionId);
        var edited = after.Single(r => r.Source == CandidateSource.PictureServerModel);
        edited.UserEdited.ShouldBeTrue();
        SkippedBy(edited).ShouldBeNull("the person's edit keeps the server's row as they left it");
    }

    [Fact]
    public async Task A_server_row_and_a_phone_row_of_one_release_that_the_person_both_edited_are_both_left_as_they_are_by_a_late_answer()
    {
        Catalog.Answer(Harbor, HarborOf2001);
        Catalog.Answer(HarborMisread, HarborOf2001, held: true);
        var (editor, sessionId) = await ReadAsync([VisionRead(HarborMisread, 0.3)], Harbor);
        using var _1 = editor;
        var rows = await RowsAsync(sessionId);
        foreach (var row in rows)
        {
            (await DecideAsync(editor, sessionId, row.Id, new { edition = "Large Print" })).StatusCode.ShouldBe(System.Net.HttpStatusCode.OK);
        }

        Catalog.Release();
        await RunJobsAsync();

        var after = await RowsAsync(sessionId);
        after.ShouldAllBe(r => SkippedBy(r) == null, "neither row is the server's to change");
    }

    [Fact]
    public async Task A_model_row_the_person_edited_keeps_standing_in_for_the_server_read_and_the_boxed_vision_row_is_left_out()
    {
        const string Vision = "Che Southern Living Cookbok";
        const string Model = "The Southern Living Cookbook";
        Catalog.Answer(Vision, CookBook("The Best of Southern Living Cookbook: Over 500 Of Our All-time Favorite Recipes", "b-sl-best", 2017, "The Editors of Southern Living"));
        Catalog.Answer(Model, CookBook("Southern Living Christmas Cookbook", "b-sl-xmas", 2008, "Oxmoor House"));
        var (editor, sessionId) = await ArrangeAsync();
        using var _1 = editor;
        var model = Read(title: Model, kind: "book");
        model["unconfirmed"] = true;
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "shelf_segment", VisionRead(Vision, 0.1), model);
        var modelRow = (await RowsAsync(sessionId)).Single(r => r.VisibleText == Model);
        (await DecideAsync(editor, sessionId, modelRow.Id, new { edition = "Large Print" })).StatusCode.ShouldBe(System.Net.HttpStatusCode.OK);
        Reader.Answer = _ => new([new ShelfReadItem(Model, "Oxmoor House", ShelfItemKind.Book)], ShelfReadStatus.Ok);

        (await ReadShelfAsync(editor, sessionId, snap)).StatusCode.ShouldBe(System.Net.HttpStatusCode.OK);

        var rows = await RowsAsync(sessionId);
        SkippedBy(rows.Single(r => r.Source != CandidateSource.PictureServerModel && r.VisibleText == Model)).ShouldBeNull("the person's row stays the stand-in");
        SkippedBy(rows.Single(r => r.VisibleText == Vision)).ShouldBe("server_read", "the boxed Vision row is not swapped in over a row the person acted on");
        SkippedBy(rows.Single(r => r.Source == CandidateSource.PictureServerModel)).ShouldBe("repeat");
    }

    [Fact]
    public async Task A_server_skipped_copy_whose_place_a_standing_row_now_holds_is_not_stood_again()
    {
        var film = HarborOf2001;
        Catalog.Answer(Harbor, film);
        Catalog.Answer(HarborMisread, film, held: true);
        Catalog.Answer("QUILL HARBOUR TIDES", film, held: true);
        var (editor, sessionId) = await ReadAsync([VisionRead(HarborMisread, 0.2), VisionRead("QUILL HARBOUR TIDES", 0.6)], Harbor);
        using var _1 = editor;
        var rows = await RowsAsync(sessionId);
        await AnswerInOrderAsync(rows, (HarborMisread, CandidateSource.PictureText));
        // The first copy is folded into the server's row, which now sits at its place; the person accepts it.
        var server = (await RowsAsync(sessionId)).Single(r => r.Source == CandidateSource.PictureServerModel);
        server.BoxX.ShouldBe(0.2);
        (await DecideAsync(editor, sessionId, server.Id, new { decision = "accepted" })).StatusCode.ShouldBe(System.Net.HttpStatusCode.OK);

        await AnswerInOrderAsync(rows, ("QUILL HARBOUR TIDES", CandidateSource.PictureText));

        var after = await RowsAsync(sessionId);
        var cards = after.Where(r => SkippedBy(r) is null && r.Decision != CandidateDecision.Rejected).ToList();
        cards.Select(r => r.BoxX).ToList().ShouldBe([0.2], "the place is held by the row the person accepted: the copy does not stand on it too");
        SkippedBy(ReadAs(after, HarborMisread)).ShouldNotBeNull();
    }
}
