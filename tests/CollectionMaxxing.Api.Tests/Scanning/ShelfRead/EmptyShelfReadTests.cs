using System.Net;
using CollectionMaxxing.Api.Tests.Support;
using CollectionMaxxing.Application.ShelfReading;
using CollectionMaxxing.Domain.Scanning;

namespace CollectionMaxxing.Api.Tests.Scanning.ShelfRead;

// A shelf the phone read no text on: identify takes an empty item list, and the server's read supplies every row. Made-up titles; real Postgres.
public class EmptyShelfReadTests(ApiFixture api) : LateShelfRowTestBase(api)
{
    private const string Harbor = "Quill Harbor Tides";
    private const string Lantern = "Ashen Lantern Row";

    private static async Task<(Guid Snap, Dictionary<string, object?> Body)> IdentifyEmptyShelfAsync(HttpClient editor, Guid sessionId)
    {
        var snap = Guid.NewGuid();
        var body = Body(snap, []);
        body["shotKind"] = "shelf_segment";
        var response = await editor.PostAsync(IdentifyUrl(sessionId), Json(body));
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        (await ReadJsonAsync(response)).GetProperty("candidates").GetArrayLength().ShouldBe(0);
        return (snap, body);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_shelf_snap_with_no_phone_rows_gets_every_server_row_and_nothing_is_skipped(bool late)
    {
        Catalog.Answer(Harbor, Film(Harbor, "f-harbor"), held: late);
        Catalog.Answer(Lantern, Film(Lantern, "f-lantern"), held: late);
        var (editor, sessionId) = await ArrangeAsync();
        using var _ = editor;
        var (snap, _) = await IdentifyEmptyShelfAsync(editor, sessionId);
        Reader.Answer = _ => Found((Harbor, ShelfItemKind.Film), (Lantern, ShelfItemKind.Film));

        var answered = await CandidatesOfAsync(await ReadShelfAsync(editor, sessionId, snap));
        answered.Count.ShouldBe(2);
        Catalog.Release();
        await RunJobsAsync();

        var rows = await RowsAsync(sessionId);
        rows.Count.ShouldBe(2);
        rows.ShouldAllBe(r => r.Source == CandidateSource.PictureServerModel && r.Resolution == CandidateResolution.Matched);
        rows.Select(SkippedBy).ShouldAllBe(step => step == null);
    }

    [Fact]
    public async Task Sending_an_empty_shelf_again_makes_nothing_more()
    {
        Catalog.Answer(Harbor, Film(Harbor, "f-harbor"));
        var (editor, sessionId) = await ArrangeAsync();
        using var _ = editor;
        var (snap, body) = await IdentifyEmptyShelfAsync(editor, sessionId);
        (await editor.PostAsync(IdentifyUrl(sessionId), Json(body))).StatusCode.ShouldBe(HttpStatusCode.OK);
        Reader.Answer = _ => Found((Harbor, ShelfItemKind.Film));
        await ReadShelfAsync(editor, sessionId, snap);

        var again = await editor.PostAsync(IdentifyUrl(sessionId), Json(body));

        again.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await ReadJsonAsync(again)).GetProperty("candidates").GetArrayLength().ShouldBe(1);
        (await CandidatesOfAsync(await ReadShelfAsync(editor, sessionId, snap))).Count.ShouldBe(1);
        (await RowsAsync(sessionId)).Count.ShouldBe(1);
        Reader.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task An_empty_shelf_whose_picture_never_comes_leaves_nothing_a_person_would_see()
    {
        var (editor, sessionId) = await ArrangeAsync();
        using var _ = editor;

        await IdentifyEmptyShelfAsync(editor, sessionId);
        await RunJobsAsync();

        (await RowsAsync(sessionId)).ShouldBeEmpty();
        var session = await GetSessionAsync(editor, sessionId);
        session.GetProperty("candidates").GetArrayLength().ShouldBe(0);
        session.GetProperty("segments").GetArrayLength().ShouldBe(0);
        foreach (var counter in session.GetProperty("counters").EnumerateObject())
        {
            counter.Value.GetInt32().ShouldBe(0, counter.Name);
        }
    }
}
