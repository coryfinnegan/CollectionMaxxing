using System.Net;
using System.Text.Json;
using CollectionMaxxing.Api.Tests.Support;
using CollectionMaxxing.Application.ShelfReading;
using CollectionMaxxing.Domain.Catalog;
using CollectionMaxxing.Domain.Libraries;
using CollectionMaxxing.Domain.Scanning;
using CollectionMaxxing.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace CollectionMaxxing.Api.Tests.Scanning.ShelfRead;

// The reader's boxes turn: the titles are stored and answered first, the boxes land in the same server-owned task afterwards and the rows gain them (the
// change counter moves, so the phone's feed carries them). A row takes a free phone piece's box when one is near, otherwise the reader's own, which the contract
// calls "server". A fake reader whose boxes turn the test holds or lets go; real Postgres; made-up titles.
public class ShelfReadBoxesTests(ApiFixture api) : ShelfReadTest(api)
{
    private const string Harbor = "Quill Harbor Tides";
    private const string Meadow = "Copper Meadow Song";
    private const string Segment = "seg-boxes";

    private int _locates;

    private static Dictionary<string, object?> PhoneBook(string title, double x, string segment = Segment)
    {
        var read = Read(title: title, kind: "book", format: "paperback", year: 1996, segmentId: segment);
        read["box"] = new { x, y = 0.1, width = 0.05, height = 0.8 };
        return read;
    }

    private async Task<(HttpClient Editor, Guid SessionId)> ArrangeAsync(params string[] catalogue)
    {
        var library = await CreateLibraryAsync();
        for (var i = 0; i < catalogue.Length; i++)
        {
            await CatalogAsync(catalogue[i], ScanData.Upc(9950 + i));
        }

        var editor = As(library, LibraryRole.Editor);
        return (editor, await StartSessionWithoutAutoCommitAsync(editor, library.Id));
    }

    private async Task<List<ScanCandidate>> RowsAsync(Guid sessionId, bool server = true)
    {
        await using var context = Db.CreateContext();
        return await context.ScanCandidates.IgnoreQueryFilters().AsNoTracking()
            .Where(c => c.SessionId == sessionId && (c.Source == CandidateSource.PictureServerModel) == server).OrderBy(c => c.Seq).ToListAsync();
    }

    /// <summary>The reader finds these titles; its boxes turn waits for the test (or answers at once when <paramref name="release"/> is null).</summary>
    private void ReaderFinds(string[] titles, ShelfBox?[] boxes, TaskCompletionSource? release = null, Exception? fails = null)
    {
        Reader.Answer = _ => ScriptedReader.Found(titles) with
        {
            Locate = async token =>
            {
                Interlocked.Increment(ref _locates);
                if (release is not null)
                {
                    await release.Task.WaitAsync(token);
                }

                return fails is null ? boxes : throw fails;
            },
        };
    }

    private static async Task<T> EventuallyAsync<T>(Func<Task<T>> look, Func<T, bool> done)
    {
        var until = DateTime.UtcNow.AddSeconds(15);
        var seen = await look();
        while (!done(seen) && DateTime.UtcNow < until)
        {
            await Task.Delay(50);
            seen = await look();
        }

        return seen;
    }

    private static async Task<List<JsonElement>> AddedAsync(HttpResponseMessage response) =>
        [.. (await CandidatesOfAsync(response)).Where(c => SourceOf(c) == "picture_server_model")];

    private static async Task SettledAsync() => await Task.Delay(400); // the boxes turn has answered (nothing to wait for when it adds nothing)

    [Fact]
    public async Task The_titles_are_answered_before_the_boxes_turn_ends_and_the_rows_gain_boxes_when_it_lands()
    {
        var (editor, sessionId) = await ArrangeAsync(Harbor, Meadow);
        using var _ = editor;
        var snap = await IdentifyShelfSnapAsync(editor, sessionId);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ReaderFinds([Harbor, Meadow], [new ShelfBox(0.10, 0.05, 0.06, 0.9), new ShelfBox(0.40, 0.05, 0.06, 0.9)], release);

        var first = await AddedAsync(await ReadShelfAsync(editor, sessionId, snap)).WaitAsync(TimeSpan.FromSeconds(10));

        first.Select(ReleaseTitle).ShouldBe([Harbor, Meadow]);
        first.ShouldAllBe(c => c.GetProperty("box").ValueKind == JsonValueKind.Null, "the first answer carries the titles with no box");
        var held = await RowsAsync(sessionId);
        held.ShouldAllBe(r => r.BoxX == null);

        // A second ask while the boxes are under way: the stored rows, never a second read.
        var again = await AddedAsync(await ReadShelfAsync(editor, sessionId, snap)).WaitAsync(TimeSpan.FromSeconds(10));
        again.Select(c => c.GetProperty("id").GetGuid()).ShouldBe(first.Select(c => c.GetProperty("id").GetGuid()));
        Reader.Calls.ShouldBe(1);
        _locates.ShouldBe(1);

        release.SetResult();
        var landed = await EventuallyAsync(() => RowsAsync(sessionId), rows => rows.All(r => r.BoxX is not null));

        landed.Select(r => r.BoxX).ShouldBe([0.10, 0.40]);
        landed.ShouldAllBe(r => r.BoxSource == null, "the reader's own box has no stored source");
        for (var i = 0; i < landed.Count; i++)
        {
            landed[i].ChangeSeq.ShouldBeGreaterThan(held[i].ChangeSeq, "the phone's change feed carries the new box");
            landed[i].Decision.ShouldBe(held[i].Decision);
        }

        var afterwards = await AddedAsync(await ReadShelfAsync(editor, sessionId, snap));
        afterwards.ShouldAllBe(c => c.GetProperty("boxSource").GetString() == "server");
        afterwards.ShouldAllBe(c => c.GetProperty("box").ValueKind == JsonValueKind.Object);
        Reader.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task A_boxes_turn_with_no_boxes_leaves_the_rows_as_the_titles_made_them()
    {
        var (editor, sessionId) = await ArrangeAsync(Harbor, Meadow);
        using var _ = editor;
        var snap = await IdentifyShelfSnapAsync(editor, sessionId);
        ReaderFinds([Harbor, Meadow], [null, null]);

        var answered = await AddedAsync(await ReadShelfAsync(editor, sessionId, snap));
        await SettledAsync();

        answered.Select(ReleaseTitle).ShouldBe([Harbor, Meadow]);
        (await RowsAsync(sessionId)).ShouldAllBe(r => r.BoxX == null);
    }

    [Fact]
    public async Task A_boxes_turn_that_throws_never_fails_the_read_and_a_later_ask_still_answers_the_rows()
    {
        var (editor, sessionId) = await ArrangeAsync(Harbor);
        using var _ = editor;
        var snap = await IdentifyShelfSnapAsync(editor, sessionId);
        ReaderFinds([Harbor], [], fails: new InvalidOperationException("the reader's boxes turn broke"));

        (await AddedAsync(await ReadShelfAsync(editor, sessionId, snap))).Select(ReleaseTitle).ShouldBe([Harbor]);
        await SettledAsync();

        (await RowsAsync(sessionId)).ShouldAllBe(r => r.BoxX == null);
        (await AddedAsync(await ReadShelfAsync(editor, sessionId, snap))).Select(ReleaseTitle).ShouldBe([Harbor]);
        Reader.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task A_free_phone_piece_near_the_readers_box_lends_its_exact_box_and_source()
    {
        var (editor, sessionId) = await ArrangeAsync(Meadow);
        using var _ = editor;
        // A phone read nothing in the catalogue names: the server skips it (an unfound spine), so its box is free. The reader's box is about its centre.
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "shelf_segment", PhoneBook("Zzyzx Qwerty Unknown", 0.30));
        var piece = (await RowsAsync(sessionId, server: false)).Single();
        piece.BoxX.ShouldNotBeNull();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ReaderFinds([Meadow], [new ShelfBox(0.27, 0.05, 0.08, 0.9)], release); // centre 0.31 against the piece's 0.325

        await CandidatesOfAsync(await ReadShelfAsync(editor, sessionId, snap));
        (await RowsAsync(sessionId)).Single().BoxX.ShouldBeNull("the titles came first");
        release.SetResult();
        var row = (await EventuallyAsync(() => RowsAsync(sessionId), rows => rows.All(r => r.BoxX is not null))).Single();

        row.BoxX.ShouldBe(piece.BoxX);
        row.BoxY.ShouldBe(piece.BoxY);
        row.BoxW.ShouldBe(piece.BoxW);
        row.BoxH.ShouldBe(piece.BoxH);
        row.BoxSource.ShouldBe(piece.BoxSource, "a phone box keeps the phone's source: the app draws it exact");
        row.BoxSource.ShouldNotBeNull();
    }

    [Fact]
    public async Task A_phone_piece_too_far_from_the_readers_box_is_not_taken()
    {
        var (editor, sessionId) = await ArrangeAsync(Meadow);
        using var _ = editor;
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "shelf_segment", PhoneBook("Zzyzx Qwerty Unknown", 0.30));
        ReaderFinds([Meadow], [new ShelfBox(0.50, 0.05, 0.08, 0.9)]); // centre 0.54: 0.215 away

        await CandidatesOfAsync(await ReadShelfAsync(editor, sessionId, snap));
        var row = (await EventuallyAsync(() => RowsAsync(sessionId), rows => rows.All(r => r.BoxX is not null))).Single();

        row.BoxX.ShouldBe(0.50);
        row.BoxSource.ShouldBeNull();
    }

    [Fact]
    public async Task A_phone_piece_a_standing_row_holds_is_not_taken_the_row_gets_the_readers_own_box()
    {
        await CatalogAsync(Harbor, ScanData.Upc(9960), ReleaseFormat.Paperback, WorkKind.Book, year: 1996);
        var (editor, sessionId) = await ArrangeAsync(Meadow);
        using var _ = editor;
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "shelf_segment", PhoneBook(Harbor, 0.30));
        var phone = (await RowsAsync(sessionId, server: false)).Single();
        var accepted = await DecideAsync(editor, sessionId, phone.Id, new { decision = "accepted" });
        accepted.StatusCode.ShouldBe(HttpStatusCode.OK, await accepted.Content.ReadAsStringAsync());
        ReaderFinds([Meadow], [new ShelfBox(0.28, 0.05, 0.08, 0.9)]); // centre 0.32: the accepted row's piece is right there

        await CandidatesOfAsync(await ReadShelfAsync(editor, sessionId, snap));
        var rows = await EventuallyAsync(() => RowsAsync(sessionId), r => r.Count > 0 && r.All(x => x.BoxX is not null));

        var row = rows.Single();
        row.BoxX.ShouldBe(0.28);
        row.BoxSource.ShouldBeNull("the reader's own, approximate");
        var kept = (await RowsAsync(sessionId, server: false)).Single();
        kept.BoxX.ShouldBe(phone.BoxX);
        kept.Decision.ShouldBe(CandidateDecision.Accepted);
    }

    [Fact]
    public async Task A_row_that_already_has_a_box_keeps_it_and_is_not_written_again()
    {
        var (editor, sessionId) = await ArrangeAsync(Harbor);
        using var _ = editor;
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "shelf_segment", PhoneBook("Quill Harbor", 0.30));
        var phone = (await RowsAsync(sessionId, server: false)).Single();
        ReaderFinds([Harbor], [new ShelfBox(0.70, 0.05, 0.08, 0.9)]);

        await CandidatesOfAsync(await ReadShelfAsync(editor, sessionId, snap));
        var before = await EventuallyAsync(() => RowsAsync(sessionId), rows => rows.Count == 1);
        await SettledAsync();
        var after = await RowsAsync(sessionId);

        before.Single().BoxX.ShouldBe(phone.BoxX, "the phone's lettering box came with the settle");
        after.Single().BoxX.ShouldBe(phone.BoxX);
        after.Single().Version.ShouldBe(before.Single().Version);
        after.Single().ChangeSeq.ShouldBe(before.Single().ChangeSeq);
    }

    [Fact]
    public async Task A_row_the_person_accepted_while_the_boxes_were_coming_gains_the_box_and_its_accept_stands()
    {
        var (editor, sessionId) = await ArrangeAsync(Harbor);
        using var _ = editor;
        var snap = await IdentifyShelfSnapAsync(editor, sessionId);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ReaderFinds([Harbor], [new ShelfBox(0.20, 0.05, 0.06, 0.9)], release);
        await CandidatesOfAsync(await ReadShelfAsync(editor, sessionId, snap));
        var row = (await RowsAsync(sessionId)).Single();
        (await DecideAsync(editor, sessionId, row.Id, new { decision = "accepted" })).StatusCode.ShouldBe(HttpStatusCode.OK);

        release.SetResult();
        var landed = (await EventuallyAsync(() => RowsAsync(sessionId), rows => rows.All(r => r.BoxX is not null))).Single();

        landed.BoxX.ShouldBe(0.20, landed.TraceJson);
        landed.Decision.ShouldBe(CandidateDecision.Accepted);
    }

    [Fact]
    public async Task A_row_the_person_rejected_while_the_boxes_were_coming_is_left_alone()
    {
        var (editor, sessionId) = await ArrangeAsync(Harbor);
        using var _ = editor;
        var snap = await IdentifyShelfSnapAsync(editor, sessionId);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ReaderFinds([Harbor], [new ShelfBox(0.20, 0.05, 0.06, 0.9)], release);
        await CandidatesOfAsync(await ReadShelfAsync(editor, sessionId, snap));
        var row = (await RowsAsync(sessionId)).Single();
        (await DecideAsync(editor, sessionId, row.Id, new { decision = "rejected" })).StatusCode.ShouldBe(HttpStatusCode.OK);

        release.SetResult();
        await SettledAsync();

        var after = (await RowsAsync(sessionId)).Single();
        after.BoxX.ShouldBeNull();
        after.Decision.ShouldBe(CandidateDecision.Rejected);
    }
}
