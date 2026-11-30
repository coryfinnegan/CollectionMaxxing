using CollectionMaxxing.Api.Tests.Support;
using CollectionMaxxing.Application.ShelfReading;
using CollectionMaxxing.Domain.Scanning;
using Microsoft.EntityFrameworkCore;

namespace CollectionMaxxing.Api.Tests.Scanning.ShelfRead;

// A box the reader drew (source "server") is approximate: the settle never counts it as a placed box, and an exact box that becomes available replaces it
// (the late-row path). The reader's box is written straight into the row here, as the boxes turn writes it. Made-up titles; real Postgres; a fake reader.
public class ShelfReadBoxesSettleTests(ApiFixture api) : LateShelfRowTestBase(api)
{
    private const string Harbor = "Quill Harbor Tides";
    private const string HarborRead = "QUILL HARBOR TIDS";
    private const string Other = "Ashen Lantern Row";

    private async Task GiveReaderBoxAsync(Guid rowId, double x)
    {
        await using var context = Db.CreateContext();
        await context.Database.ExecuteSqlAsync(
            $"update scan_candidates set box_x = {x}, box_y = {0.05}, box_w = {0.06}, box_h = {0.9}, box_source = {"server"} where id = {rowId}");
    }

    [Fact]
    public async Task A_server_row_with_the_readers_box_gains_the_exact_phone_box_when_the_late_phone_row_lends_it()
    {
        var film = Film(Harbor, "f-harbor");
        Catalog.Answer(Harbor, film);
        Catalog.Answer(HarborRead, film, held: true);
        var (editor, sessionId) = await ArrangeAsync();
        using var _ = editor;
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "shelf_segment", Boxed(Read(title: HarborRead), 0.1));
        Reader.Answer = _ => Found((Harbor, ShelfItemKind.Film));
        (await ReadShelfAsync(editor, sessionId, snap)).StatusCode.ShouldBe(System.Net.HttpStatusCode.OK);
        var server = (await RowsAsync(sessionId)).Single(r => r.Source == CandidateSource.PictureServerModel);
        await GiveReaderBoxAsync(server.Id, 0.08);

        Catalog.Release();
        await RunJobsAsync();

        var after = (await RowsAsync(sessionId)).Single(r => r.Source == CandidateSource.PictureServerModel);
        after.BoxX.ShouldBe(0.1, "the phone's exact box replaces the reader's");
        after.BoxW.ShouldBe(0.05);
        after.BoxSource.ShouldNotBe(BoxSource.Server);
        after.BoxSource.ShouldNotBeNull();
    }

    [Fact]
    public async Task A_readers_box_on_one_server_row_does_not_block_a_lend_to_another_row_at_that_place()
    {
        var film = Film(Harbor, "f-harbor");
        Catalog.Answer(Harbor, film);
        Catalog.Answer(Other, Film(Other, "f-other"));
        Catalog.Answer(HarborRead, film, held: true);
        var (editor, sessionId) = await ArrangeAsync();
        using var _ = editor;
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "shelf_segment", Boxed(Read(title: HarborRead), 0.1));
        Reader.Answer = _ => Found((Harbor, ShelfItemKind.Film), (Other, ShelfItemKind.Film));
        (await ReadShelfAsync(editor, sessionId, snap)).StatusCode.ShouldBe(System.Net.HttpStatusCode.OK);
        var otherRow = (await RowsAsync(sessionId)).Single(r => r.Source == CandidateSource.PictureServerModel && string.Equals(ReleaseOf(r)?.Title, Other, StringComparison.OrdinalIgnoreCase));
        await GiveReaderBoxAsync(otherRow.Id, 0.1); // the reader put the other title where the phone's piece is

        Catalog.Release();
        await RunJobsAsync();

        var rows = (await RowsAsync(sessionId)).Where(r => r.Source == CandidateSource.PictureServerModel).ToList();
        var harbor = rows.Single(r => r.Id != otherRow.Id);
        harbor.BoxX.ShouldBe(0.1);
        harbor.BoxSource.ShouldNotBe(BoxSource.Server);
        rows.Single(r => r.Id == otherRow.Id).BoxSource.ShouldBe(BoxSource.Server, "its own approximate box is left as it was");
    }

    [Fact]
    public async Task The_copies_rule_ignores_a_readers_box_two_copies_still_end_as_two_cards()
    {
        var film = Film(Harbor, "f-harbor");
        Catalog.Answer(Harbor, film);
        Catalog.Answer("QUILL HARBOR TIDS", film, held: true);
        Catalog.Answer("QUILL HARBOUR TIDES", film, held: true);
        var (editor, sessionId) = await ArrangeAsync();
        using var _ = editor;
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "shelf_segment", Boxed(Read(title: "QUILL HARBOR TIDS"), 0.2), Boxed(Read(title: "QUILL HARBOUR TIDES"), 0.6));
        Reader.Answer = _ => Found((Harbor, ShelfItemKind.Film));
        (await ReadShelfAsync(editor, sessionId, snap)).StatusCode.ShouldBe(System.Net.HttpStatusCode.OK);
        var server = (await RowsAsync(sessionId)).Single(r => r.Source == CandidateSource.PictureServerModel);
        await GiveReaderBoxAsync(server.Id, 0.58);

        foreach (var title in new[] { "QUILL HARBOR TIDS", "QUILL HARBOUR TIDES" })
        {
            Catalog.Open(title);
            await RunJobsAsync();
        }

        var rows = await RowsAsync(sessionId);
        var cards = rows.Where(r => SkippedBy(r) is null && r.Resolution != CandidateResolution.Pending).Select(r => r.BoxX).OrderBy(x => x).ToList();
        cards.ShouldBe([0.2, 0.6]);
        rows.ShouldAllBe(r => r.BoxSource != BoxSource.Server);
    }
}
