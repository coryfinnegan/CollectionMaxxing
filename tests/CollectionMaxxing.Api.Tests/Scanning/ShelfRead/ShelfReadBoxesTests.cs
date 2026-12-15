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
        landed.ShouldAllBe(r => r.BoxSource == BoxSource.Server, "the reader's own box is marked as the reader's");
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
        row.BoxSource.ShouldBe(BoxSource.Server);
    }

    [Fact]
    public async Task A_readers_box_over_a_place_a_standing_row_holds_gets_no_box_and_the_standing_row_is_unchanged()
    {
        await CatalogAsync(Harbor, ScanData.Upc(9960), ReleaseFormat.Paperback, WorkKind.Book, year: 1996);
        var (editor, sessionId) = await ArrangeAsync(Meadow);
        using var _ = editor;
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "shelf_segment", PhoneBook(Harbor, 0.30));
        var phone = (await RowsAsync(sessionId, server: false)).Single();
        var accepted = await DecideAsync(editor, sessionId, phone.Id, new { decision = "accepted" });
        accepted.StatusCode.ShouldBe(HttpStatusCode.OK, await accepted.Content.ReadAsStringAsync());
        ReaderFinds([Meadow], [new ShelfBox(0.28, 0.05, 0.08, 0.9)]); // the accepted row's piece is right there

        await CandidatesOfAsync(await ReadShelfAsync(editor, sessionId, snap));
        await EventuallyAsync(() => Task.FromResult(_locates), n => n > 0);
        await SettledAsync();

        (await RowsAsync(sessionId)).Single().BoxX.ShouldBeNull("a standing row already lights that place");
        var kept = (await RowsAsync(sessionId, server: false)).Single();
        kept.BoxX.ShouldBe(phone.BoxX);
        kept.Decision.ShouldBe(CandidateDecision.Accepted);
    }

    [Fact]
    public async Task One_spine_off_with_two_phone_pieces_in_the_readers_box_the_row_takes_the_readers_own_box_not_a_neighbours()
    {
        var (editor, sessionId) = await ArrangeAsync(Meadow);
        using var _ = editor;
        // Two free pieces side by side (centres 0.325 and 0.375); the reader's box covers both: the row cannot tell which spine it is.
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "shelf_segment", PhoneBook("Zzyzx Qwerty Unknown", 0.30), PhoneBook("Xylo Quux Nothing", 0.35));
        ReaderFinds([Meadow], [new ShelfBox(0.30, 0.05, 0.10, 0.9)]); // centre 0.35: 0.025 from both

        await CandidatesOfAsync(await ReadShelfAsync(editor, sessionId, snap));
        var row = (await EventuallyAsync(() => RowsAsync(sessionId), rows => rows.All(r => r.BoxX is not null))).Single();

        row.BoxX.ShouldBe(0.30);
        row.BoxSource.ShouldBe(BoxSource.Server);
    }

    [Fact]
    public async Task Two_phone_pieces_in_the_readers_box_one_within_reach_and_one_not_the_row_still_takes_the_readers_own_box()
    {
        var (editor, sessionId) = await ArrangeAsync(Meadow);
        using var _ = editor;
        // Centres 0.325 (0.015 from the reader's centre 0.34: within reach) and 0.375 (inside the box, 0.035 away): the row cannot tell which spine it is.
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "shelf_segment", PhoneBook("Zzyzx Qwerty Unknown", 0.30), PhoneBook("Xylo Quux Nothing", 0.35));
        ReaderFinds([Meadow], [new ShelfBox(0.28, 0.05, 0.12, 0.9)]);

        await CandidatesOfAsync(await ReadShelfAsync(editor, sessionId, snap));
        var row = (await EventuallyAsync(() => RowsAsync(sessionId), rows => rows.All(r => r.BoxX is not null))).Single();

        row.BoxX.ShouldBe(0.28);
        row.BoxSource.ShouldBe(BoxSource.Server);
    }

    [Fact]
    public async Task A_piece_inside_the_readers_box_but_more_than_a_fiftieth_from_its_centre_is_not_lent()
    {
        var (editor, sessionId) = await ArrangeAsync(Meadow);
        using var _ = editor;
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "shelf_segment", PhoneBook("Zzyzx Qwerty Unknown", 0.30));
        ReaderFinds([Meadow], [new ShelfBox(0.30, 0.05, 0.12, 0.9)]); // centre 0.36 against the piece's 0.325: 0.035, inside the box

        await CandidatesOfAsync(await ReadShelfAsync(editor, sessionId, snap));
        var row = (await EventuallyAsync(() => RowsAsync(sessionId), rows => rows.All(r => r.BoxX is not null))).Single();

        row.BoxX.ShouldBe(0.30);
        row.BoxSource.ShouldBe(BoxSource.Server);
    }

    [Fact]
    public async Task Two_readers_boxes_over_one_piece_the_closest_takes_it_whatever_the_read_order_and_the_other_gets_no_box()
    {
        var (editor, sessionId) = await ArrangeAsync(Harbor, Meadow);
        using var _ = editor;
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "shelf_segment", PhoneBook("Zzyzx Qwerty Unknown", 0.30)); // centre 0.325
        // Harbor (read first) is 0.005 off; Meadow (read second) is dead centre.
        ReaderFinds([Harbor, Meadow], [new ShelfBox(0.27, 0.05, 0.10, 0.9), new ShelfBox(0.30, 0.05, 0.05, 0.9)]);

        await CandidatesOfAsync(await ReadShelfAsync(editor, sessionId, snap));
        var rows = await EventuallyAsync(() => RowsAsync(sessionId), r => r.Count == 2 && r.Any(x => x.BoxX is not null));
        await SettledAsync();
        rows = await RowsAsync(sessionId);

        var piece = (await RowsAsync(sessionId, server: false)).Single();
        rows.Count(r => r.BoxX is not null).ShouldBe(1);
        var lit = rows.Single(r => r.BoxX is not null);
        lit.BoxX.ShouldBe(piece.BoxX);
        lit.BoxSource.ShouldBe(piece.BoxSource);
        lit.IdempotencyKey!.EndsWith(":1", StringComparison.Ordinal).ShouldBeTrue("the second read is the closer one");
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

    /// <summary>Each call of the reader answers its own title with its own boxes turn, which says when it ran.</summary>
    private void ReaderScript(List<string> events, params (string Title, ShelfBox Box)[] byCall)
    {
        Reader.Answer = call =>
        {
            lock (events)
            {
                events.Add($"read{call}");
            }

            return ScriptedReader.Found(byCall[call - 1].Title) with
            {
                Locate = _ =>
                {
                    lock (events)
                    {
                        events.Add($"locate{call}");
                    }

                    return Task.FromResult<IReadOnlyList<ShelfBox?>>([byCall[call - 1].Box]);
                },
            };
        };
    }

    private static async Task<HttpResponseMessage> TwoReadsAsync(
        HttpClient editor, Guid sessionId, Guid snap1, Guid snap2, TaskCompletionSource hold1)
    {
        var first = ReadShelfAsync(editor, sessionId, snap1);
        await Task.Delay(300);
        var second = ReadShelfAsync(editor, sessionId, snap2);
        await Task.Delay(700); // the second request is queued behind the held first read
        hold1.SetResult();
        (await first).StatusCode.ShouldBe(HttpStatusCode.OK);
        return await second;
    }

    [Fact]
    public async Task A_waiting_read_is_served_before_a_pending_boxes_turn_and_the_boxes_still_land_afterwards()
    {
        var (editor, sessionId) = await ArrangeAsync(Harbor, Meadow);
        using var _ = editor;
        var snap1 = await IdentifyShelfSnapAsync(editor, sessionId);
        var snap2 = await IdentifyShelfSnapAsync(editor, sessionId);
        var events = new List<string>();
        ReaderScript(events, (Harbor, new ShelfBox(0.10, 0.05, 0.06, 0.9)), (Meadow, new ShelfBox(0.40, 0.05, 0.06, 0.9)));
        var hold1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Reader.Hold = (call, token) => call == 1 ? hold1.Task.WaitAsync(token) : Task.CompletedTask;

        var second = await TwoReadsAsync(editor, sessionId, snap1, snap2, hold1);

        second.StatusCode.ShouldBe(HttpStatusCode.OK);
        var landed = await EventuallyAsync(() => RowsAsync(sessionId), rows => rows.Count == 2 && rows.All(r => r.BoxX is not null));
        landed.Select(r => r.BoxX).Order().ShouldBe([0.10, 0.40]);
        lock (events)
        {
            events.IndexOf("read2").ShouldBeLessThan(events.IndexOf("locate1"), "the waiting read goes before the first snap's boxes turn: " + string.Join(",", events));
        }
    }

    [Fact]
    public async Task A_boxes_turn_that_cannot_start_within_the_limit_is_dropped_and_the_read_is_intact()
    {
        Settings["ShelfReader:BoxesWaitSeconds"] = "1";
        var (editor, sessionId) = await ArrangeAsync(Harbor, Meadow);
        using var _ = editor;
        var snap1 = await IdentifyShelfSnapAsync(editor, sessionId);
        var snap2 = await IdentifyShelfSnapAsync(editor, sessionId);
        var events = new List<string>();
        ReaderScript(events, (Harbor, new ShelfBox(0.10, 0.05, 0.06, 0.9)), (Meadow, new ShelfBox(0.40, 0.05, 0.06, 0.9)));
        var hold1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hold2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Reader.Hold = (call, token) => call == 1 ? hold1.Task.WaitAsync(token) : call == 2 ? hold2.Task.WaitAsync(token) : Task.CompletedTask;

        var first = ReadShelfAsync(editor, sessionId, snap1);
        await Task.Delay(300);
        var second = ReadShelfAsync(editor, sessionId, snap2);
        await Task.Delay(700);
        hold1.SetResult();
        (await first).StatusCode.ShouldBe(HttpStatusCode.OK); // read 1 answers with its titles; read 2 now holds the reader
        await Task.Delay(2500); // longer than the limit: the first snap's boxes turn has given up
        hold2.SetResult();
        (await second).StatusCode.ShouldBe(HttpStatusCode.OK);
        await EventuallyAsync(() => RowsAsync(sessionId), rows => rows.Any(r => r.BoxX is not null));
        await SettledAsync();

        var rows = await RowsAsync(sessionId);
        rows.Count.ShouldBe(2);
        rows.Single(r => r.IdempotencyKey!.Contains(snap1.ToString("N"), StringComparison.Ordinal)).BoxX.ShouldBeNull("dropped: no boxes for the first snap");
        rows.Single(r => r.IdempotencyKey!.Contains(snap2.ToString("N"), StringComparison.Ordinal)).BoxX.ShouldBe(0.40);
        lock (events)
        {
            events.ShouldNotContain("locate1");
        }
    }
}
