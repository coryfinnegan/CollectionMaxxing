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

// POST …/snaps/{snapId}:read-shelf on a single-cover or loose-item snap: the PC's reader reads the one item with the cover
// prompt and the snap has one row. A fake reader; real Postgres; made-up game titles.
public class CoverReadTests(ApiFixture api) : ShelfReadTest(api)
{
    private const string Harbor = "Quill Harbor Tides";
    private const string Meadow = "Copper Meadow Song";

    private static ShelfReadResult Cover(string title) =>
        new([new ShelfReadItem(title, string.Empty, ShelfItemKind.Game, Format: ReleaseFormat.GameCartridge)], ShelfReadStatus.Ok);

    private static Dictionary<string, object?> PhoneRead(string title) => Read(title: title, kind: "game", format: "game_cartridge", year: 1996);

    private async Task<(TestLibrary Library, HttpClient Editor, Guid SessionId)> ArrangeAsync(object? session, params string[] catalogue)
    {
        var library = await CreateLibraryAsync();
        for (var i = 0; i < catalogue.Length; i++)
        {
            await CatalogAsync(catalogue[i], ScanData.Upc(9800 + i));
        }

        var editor = As(library, LibraryRole.Editor);
        var sessionId = session is null ? await StartSessionWithoutAutoCommitAsync(editor, library.Id) : await StartSessionAsync(editor, library.Id, session);
        return (library, editor, sessionId);
    }

    private async Task<List<ScanCandidate>> RowsAsync(Guid sessionId)
    {
        await using var context = Db.CreateContext();
        return await context.ScanCandidates.IgnoreQueryFilters().AsNoTracking().Where(c => c.SessionId == sessionId).OrderBy(c => c.Seq).ToListAsync();
    }

    private static string? SkipReason(JsonElement candidate) =>
        candidate.TryGetProperty("skipReason", out var reason) && reason.ValueKind == JsonValueKind.String ? reason.GetString() : null;

    [Theory]
    [InlineData("single_cover")]
    [InlineData("loose_item")]
    public async Task A_cover_snap_is_read_as_one_item_with_the_cover_read_and_its_row_replaces_the_phones_weaker_one(string shotKind)
    {
        var (_, editor, sessionId) = await ArrangeAsync(null, Harbor);
        using var _1 = editor;
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, shotKind, PhoneRead("Zyxx Blorp"), PhoneRead("Ninten"));
        Reader.Cover = _ => Cover(Harbor);

        var answered = await CandidatesOfAsync(await ReadShelfAsync(editor, sessionId, snap));

        Reader.CoverCalls.ShouldBe(1);
        Reader.Calls.ShouldBe(1);
        Stills.CoverCalls.ShouldBe(1);
        var server = answered.Single(c => SourceOf(c) == "picture_server_model");
        ReleaseTitle(server).ShouldBe(Harbor);
        var phone = answered.Where(c => SourceOf(c) != "picture_server_model").ToList();
        phone.Count.ShouldBe(2);
        phone.ShouldAllBe(c => SkipReason(c) == "server_did_not_see" && Decision(c) == "rejected");

        var putBack = await ReadJsonAsync(await DecideAsync(editor, sessionId, Id(phone[0]), new { decision = "undecided" }));
        SkipReason(putBack).ShouldBeNull();
    }

    [Fact]
    public async Task A_shelf_snap_is_still_read_with_the_shelf_read()
    {
        var (_, editor, sessionId) = await ArrangeAsync(null, Harbor);
        using var _1 = editor;
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "shelf_segment", PhoneRead(Harbor));

        (await ReadShelfAsync(editor, sessionId, snap)).StatusCode.ShouldBe(HttpStatusCode.OK);

        Reader.CoverCalls.ShouldBe(0);
        Stills.CoverCalls.ShouldBe(0);
        Reader.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task A_server_cover_row_never_adds_itself_even_in_a_session_that_adds_sure_matches()
    {
        var (_, editor, sessionId) = await ArrangeAsync(new { autoCommitTiers = new[] { "T0", "T1" } }, Harbor);
        using var _1 = editor;
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "single_cover", PhoneRead("Ninten"));
        Reader.Cover = _ => Cover(Harbor);

        (await ReadShelfAsync(editor, sessionId, snap)).StatusCode.ShouldBe(HttpStatusCode.OK);

        var server = (await RowsAsync(sessionId)).Single(r => r.Source == CandidateSource.PictureServerModel);
        server.Resolution.ShouldBe(CandidateResolution.Matched);
        server.Tier.ShouldBe(ScanTier.T2);
        server.Decision.ShouldBe(CandidateDecision.Undecided);
        server.CreatedItemId.ShouldBeNull();
    }

    [Fact]
    public async Task A_phone_row_of_the_same_release_stands_in_for_the_servers_row()
    {
        var (_, editor, sessionId) = await ArrangeAsync(null, Harbor);
        using var _1 = editor;
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "single_cover", PhoneRead(Harbor));
        var before = (await RowsAsync(sessionId)).Single();
        Reader.Cover = _ => Cover(Harbor);

        var answered = await CandidatesOfAsync(await ReadShelfAsync(editor, sessionId, snap));

        answered.ShouldBeEmpty("the phone's row is the card");
        var rows = await RowsAsync(sessionId);
        rows.Single(r => r.Id == before.Id).Decision.ShouldBe(before.Decision);
        rows.Single(r => r.Source == CandidateSource.PictureServerModel).Decision.ShouldBe(CandidateDecision.Rejected);
    }

    [Theory]
    [InlineData("Zzz Nothing Known Anywhere")]
    [InlineData("")]
    public async Task When_the_server_finds_nothing_the_phones_rows_stand_and_no_second_card_shows(string read)
    {
        var (_, editor, sessionId) = await ArrangeAsync(null, Harbor);
        using var _1 = editor;
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "single_cover", PhoneRead(Harbor));
        var before = (await RowsAsync(sessionId)).Single();
        Reader.Cover = _ => read.Length == 0 ? ShelfReadResult.Empty(ShelfReadStatus.Ok) : Cover(read);

        var answered = await CandidatesOfAsync(await ReadShelfAsync(editor, sessionId, snap));

        answered.ShouldBeEmpty();
        var phone = (await RowsAsync(sessionId)).Single(r => r.Id == before.Id);
        phone.Decision.ShouldBe(before.Decision);
    }

    [Fact]
    public async Task A_phone_row_the_person_accepted_stands_alone_and_the_servers_row_is_put_away()
    {
        var (_, editor, sessionId) = await ArrangeAsync(null, Harbor, Meadow);
        using var _1 = editor;
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "single_cover", PhoneRead(Meadow));
        var mine = (await RowsAsync(sessionId)).Single();
        (await DecideAsync(editor, sessionId, mine.Id, new { decision = "accepted" })).StatusCode.ShouldBe(HttpStatusCode.OK);
        Reader.Cover = _ => Cover(Harbor);

        var answered = await CandidatesOfAsync(await ReadShelfAsync(editor, sessionId, snap));

        answered.ShouldBeEmpty();
        Cards(await RowsAsync(sessionId)).ShouldHaveSingleItem().Id.ShouldBe(mine.Id);
    }

    // "SNS-8C-USA" is Clay Fighter in the bundled serial table.
    private const string Coded = "Clay Fighter";

    private static Dictionary<string, object?> CodedRead()
    {
        var read = Read(title: "Wrangler's 2", platform: "SUPER NINTENDO");
        read["productCode"] = "SNS-8C-USA";
        return read;
    }

    private void CodedGameIsKnown() => Games.Results.Add(ScanData.Game(Coded, "Super Nintendo Entertainment System", 1993, "g-clay-fighter"));

    [Fact]
    public async Task A_phone_row_a_printed_code_identified_stands_when_the_server_names_another_release_and_there_is_one_card()
    {
        CodedGameIsKnown();
        var (_, editor, sessionId) = await ArrangeAsync(null, Harbor);
        using var _1 = editor;
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "single_cover", CodedRead());
        var coded = (await RowsAsync(sessionId)).Single();
        coded.Resolution.ShouldBe(CandidateResolution.Matched);
        Reader.Cover = _ => Cover(Harbor);

        var answered = await CandidatesOfAsync(await ReadShelfAsync(editor, sessionId, snap));

        answered.ShouldBeEmpty("the code is stronger than a title reading: the server's row is not a card");
        var rows = await RowsAsync(sessionId);
        rows.Single(r => r.Id == coded.Id).Decision.ShouldBe(coded.Decision);
        rows.Single(r => r.Source == CandidateSource.PictureServerModel).Decision.ShouldBe(CandidateDecision.Rejected);
    }

    [Fact]
    public async Task A_phone_row_a_printed_code_identified_stands_in_for_a_server_read_of_the_same_release()
    {
        CodedGameIsKnown();
        var (_, editor, sessionId) = await ArrangeAsync(null);
        using var _1 = editor;
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "single_cover", CodedRead());
        var coded = (await RowsAsync(sessionId)).Single();
        Reader.Cover = _ => Cover(Coded);

        var answered = await CandidatesOfAsync(await ReadShelfAsync(editor, sessionId, snap));

        answered.ShouldBeEmpty();
        var rows = await RowsAsync(sessionId);
        rows.Single(r => r.Id == coded.Id).Decision.ShouldBe(coded.Decision);
        rows.Single(r => r.Source == CandidateSource.PictureServerModel).Decision.ShouldBe(CandidateDecision.Rejected);
    }

    [Theory]
    [InlineData("single_cover")]
    [InlineData("loose_item")]
    public async Task A_cover_the_phone_read_no_words_on_is_still_read_by_the_server_and_gets_a_row(string shotKind)
    {
        var (_, editor, sessionId) = await ArrangeAsync(null, Harbor);
        using var _1 = editor;
        var snap = Guid.NewGuid();
        var body = Body(snap, []);
        body["shotKind"] = shotKind;
        var identified = await editor.PostAsync(IdentifyUrl(sessionId), Json(body));
        identified.StatusCode.ShouldBe(HttpStatusCode.OK, await identified.Content.ReadAsStringAsync());
        (await ReadJsonAsync(identified)).GetProperty("candidates").GetArrayLength().ShouldBe(0);
        (await editor.PostAsync(IdentifyUrl(sessionId), Json(body))).StatusCode.ShouldBe(HttpStatusCode.OK, "sent again");
        Reader.Cover = _ => Cover(Harbor);

        var answered = await CandidatesOfAsync(await ReadShelfAsync(editor, sessionId, snap));

        ReleaseTitle(answered.ShouldHaveSingleItem()).ShouldBe(Harbor);
        SourceOf(answered[0]).ShouldBe("picture_server_model");
        (await RowsAsync(sessionId)).ShouldHaveSingleItem().Tier.ShouldBe(ScanTier.T2);
    }

    [Theory]
    [InlineData("shelf_segment")]
    [InlineData("unknown")]
    [InlineData("barcode")]
    [InlineData(null)]
    public async Task Any_other_shot_still_needs_at_least_one_item(string? shotKind)
    {
        var (_, editor, sessionId) = await ArrangeAsync(null);
        using var _1 = editor;
        var body = Body(Guid.NewGuid(), []);
        body["shotKind"] = shotKind;

        var response = await editor.PostAsync(IdentifyUrl(sessionId), Json(body));

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await ProblemCodeAsync(response)).ShouldBe("scan.items_required");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_cover_with_no_item_list_at_all_or_bound_to_a_row_is_still_refused(bool missingList)
    {
        var (_, editor, sessionId) = await ArrangeAsync(null);
        using var _1 = editor;
        var body = Body(Guid.NewGuid(), []);
        body["shotKind"] = "single_cover";
        if (missingList)
        {
            body["items"] = null;
        }
        else
        {
            body["kind"] = "cover";
            body["candidateId"] = Guid.NewGuid();
        }

        var response = await editor.PostAsync(IdentifyUrl(sessionId), Json(body));

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await ProblemCodeAsync(response)).ShouldBe("scan.items_required");
    }

    private static List<ScanCandidate> Cards(List<ScanCandidate> rows) =>
        [.. rows.Where(r => r.Decision != CandidateDecision.Rejected)];

    [Theory]
    [InlineData(Harbor, Harbor)]
    [InlineData(Harbor, Meadow)]
    public async Task A_row_the_person_rejected_does_not_take_the_others_with_it(string first, string second)
    {
        var (_, editor, sessionId) = await ArrangeAsync(null, Harbor, Meadow);
        using var _1 = editor;
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "single_cover", PhoneRead(first), Read(title: second, kind: "game", format: "game_cartridge"));
        var rows = await RowsAsync(sessionId);
        var rejected = rows[0];
        var other = rows[1];
        // Two reads of one release in one place are a repeat; put it back so both are live, as two reads in two places would be.
        if (other.Decision == CandidateDecision.Rejected)
        {
            (await DecideAsync(editor, sessionId, other.Id, new { decision = "undecided" })).StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        (await DecideAsync(editor, sessionId, rejected.Id, new { decision = "rejected" })).StatusCode.ShouldBe(HttpStatusCode.OK);
        Reader.Cover = _ => Cover(Harbor);

        (await ReadShelfAsync(editor, sessionId, snap)).StatusCode.ShouldBe(HttpStatusCode.OK);

        Cards(await RowsAsync(sessionId)).ShouldHaveSingleItem().Id.ShouldBe(other.Id);
    }

    [Fact]
    public async Task The_later_of_two_rows_of_one_release_the_person_accepted_is_the_card()
    {
        var (_, editor, sessionId) = await ArrangeAsync(null, Harbor);
        using var _1 = editor;
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "single_cover", PhoneRead(Harbor), PhoneRead(Harbor));
        var later = (await RowsAsync(sessionId))[^1];
        (await DecideAsync(editor, sessionId, later.Id, new { decision = "accepted" })).StatusCode.ShouldBe(HttpStatusCode.OK);
        Reader.Cover = _ => Cover(Harbor);

        (await ReadShelfAsync(editor, sessionId, snap)).StatusCode.ShouldBe(HttpStatusCode.OK);

        Cards(await RowsAsync(sessionId)).ShouldHaveSingleItem().Id.ShouldBe(later.Id);
    }

    [Fact]
    public async Task A_phone_misread_the_library_owns_gives_way_to_the_servers_release()
    {
        var (library, editor, sessionId) = await ArrangeAsync(null, Harbor);
        using var _1 = editor;
        await OwnAsync(library, Meadow, code: null);
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "single_cover", PhoneRead(Meadow));
        Reader.Cover = _ => Cover(Harbor);

        (await ReadShelfAsync(editor, sessionId, snap)).StatusCode.ShouldBe(HttpStatusCode.OK);

        var rows = await RowsAsync(sessionId);
        Cards(rows).ShouldHaveSingleItem().Source.ShouldBe(CandidateSource.PictureServerModel);
    }

    [Fact]
    public async Task A_phone_row_moved_to_another_cover_shot_before_the_read_leaves_no_second_card()
    {
        var (_, editor, sessionId) = await ArrangeAsync(null, Harbor, Meadow);
        using var _1 = editor;
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "single_cover", PhoneRead(Meadow));
        var row = (await RowsAsync(sessionId)).Single();
        var body = Body(Guid.NewGuid(), [PhoneRead(Harbor)]);
        body["kind"] = "cover";
        body["shotKind"] = "single_cover";
        body["candidateId"] = row.Id;
        (await editor.PostAsync(IdentifyUrl(sessionId), Json(body))).StatusCode.ShouldBe(HttpStatusCode.OK);
        Reader.Cover = _ => Cover(Harbor);

        (await ReadShelfAsync(editor, sessionId, snap)).StatusCode.ShouldBe(HttpStatusCode.OK);

        Cards(await RowsAsync(sessionId)).ShouldHaveSingleItem().Id.ShouldBe(row.Id);
    }

    [Fact]
    public async Task A_shelf_snap_with_a_bound_row_is_not_refused_as_a_cover()
    {
        var (_, editor, sessionId) = await ArrangeAsync(null, Harbor, Meadow);
        using var _1 = editor;
        await IdentifyShelfSnapAsync(editor, sessionId, "shelf_segment", PhoneRead(Meadow));
        var row = (await RowsAsync(sessionId)).Single();
        var bound = Guid.NewGuid();
        var body = Body(bound, [PhoneRead(Harbor)]);
        body["kind"] = "cover";
        body["shotKind"] = "shelf_segment";
        body["candidateId"] = row.Id;
        (await editor.PostAsync(IdentifyUrl(sessionId), Json(body))).StatusCode.ShouldBe(HttpStatusCode.OK);

        (await ReadShelfAsync(editor, sessionId, bound)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Sending_a_cover_again_reads_nothing_more_and_answers_the_same_rows()
    {
        var (_, editor, sessionId) = await ArrangeAsync(null, Harbor);
        using var _1 = editor;
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "single_cover", PhoneRead("Ninten"));
        Reader.Cover = _ => Cover(Harbor);

        var first = await CandidatesOfAsync(await ReadShelfAsync(editor, sessionId, snap));
        var second = await CandidatesOfAsync(await ReadShelfAsync(editor, sessionId, snap));

        Reader.Calls.ShouldBe(1);
        second.Select(Id).ShouldBe(first.Select(Id));
    }

    [Fact]
    public async Task A_cover_shot_for_an_item_already_scanned_is_refused_and_nothing_changes()
    {
        var (_, editor, sessionId) = await ArrangeAsync(null, Harbor, Meadow);
        using var _1 = editor;
        await IdentifyShelfSnapAsync(editor, sessionId, "shelf_segment", PhoneRead(Meadow));
        var row = (await RowsAsync(sessionId)).Single();
        var bound = Guid.NewGuid();
        var body = Body(bound, [PhoneRead(Harbor)]);
        body["kind"] = "cover";
        body["shotKind"] = "single_cover";
        body["candidateId"] = row.Id;
        var identified = await editor.PostAsync(IdentifyUrl(sessionId), Json(body));
        identified.StatusCode.ShouldBe(HttpStatusCode.OK, await identified.Content.ReadAsStringAsync());
        Reader.Cover = _ => Cover(Meadow);

        var response = await ReadShelfAsync(editor, sessionId, bound);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await ProblemCodeAsync(response)).ShouldBe("scan.bound_cover");
        Reader.Calls.ShouldBe(0);
        (await RowsAsync(sessionId)).Count.ShouldBe(1);
    }
}
