using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using CollectionMaxxing.Api.Tests.Support;
using CollectionMaxxing.Application.Catalog.Providers;
using CollectionMaxxing.Application.ShelfReading;
using CollectionMaxxing.Domain.Catalog;
using CollectionMaxxing.Domain.Libraries;
using CollectionMaxxing.Domain.Scanning;
using CollectionMaxxing.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace CollectionMaxxing.Api.Tests.Scanning.ShelfRead;

// The one card of a cover snap after the person decides (#941): the rule runs again with every decision, put-back and search.
// Made-up titles; real Postgres; a fake reader and a scripted catalogue.
public class CoverDecisionTests(ApiFixture api) : LateShelfRowTestBase(api)
{
    private const string Harbor = "Quill Harbor Tides";
    private const string Lantern = "Ashen Lantern Row";
    private const string Smudge = "QUIL HRBR";
    private const string Coded = "Clay Fighter";

    private static readonly ProviderRelease HarborFilm = Film(Harbor, "f-harbor");
    private static readonly ProviderRelease LanternFilm = Film(Lantern, "f-lantern");

    private static readonly ProviderRelease CodedGame = new()
    {
        Provider = "tmdb",
        ExternalId = "g-clay-fighter",
        Title = Coded,
        Kind = WorkKind.Game,
        Year = 1993,
    };

    private static Dictionary<string, object?> CodedRead()
    {
        var read = Read(title: "Wrangler's 2", platform: "SUPER NINTENDO");
        read["productCode"] = "SNS-8C-USA"; // Clay Fighter in the bundled serial table
        return read;
    }

    private static Dictionary<string, object?> FilmRead(string title) => Read(title: title, kind: "film");

    private sealed record Scan(TestLibrary Library, HttpClient Editor, Guid SessionId, Guid SnapId) : IDisposable
    {
        public void Dispose() => Editor.Dispose();
    }

    private async Task<Scan> ReadCoverAsync(
        string serverTitle, Dictionary<string, object?>[] phoneReads, bool autoAdd = false, Func<TestLibrary, Task>? before = null, Func<Guid, Task>? beforeRead = null)
    {
        Catalog.Answer(Harbor, HarborFilm);
        Catalog.Answer(Lantern, LanternFilm);
        Catalog.Answer(Coded, CodedGame);
        var library = await CreateLibraryAsync();
        if (before is not null)
        {
            await before(library);
        }

        var editor = As(library, LibraryRole.Editor);
        var sessionId = autoAdd
            ? await StartSessionAsync(editor, library.Id, new { autoCommitTiers = new[] { "T0", "T1" } })
            : await StartSessionWithoutAutoCommitAsync(editor, library.Id);
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "single_cover", [.. phoneReads]);
        if (beforeRead is not null)
        {
            await beforeRead(sessionId);
        }

        Reader.Cover = _ => new([new ShelfReadItem(serverTitle, string.Empty, ShelfItemKind.Film)], ShelfReadStatus.Ok);
        (await ReadShelfAsync(editor, sessionId, snap)).StatusCode.ShouldBe(HttpStatusCode.OK);
        return new Scan(library, editor, sessionId, snap);
    }

    private static List<ScanCandidate> Cards(List<ScanCandidate> rows) => [.. rows.Where(r => r.Decision != CandidateDecision.Rejected)];

    private static ScanCandidate Server(List<ScanCandidate> rows) => rows.Single(r => r.Source == CandidateSource.PictureServerModel);

    private static ScanCandidate Phone(List<ScanCandidate> rows) => rows.Single(r => r.Source != CandidateSource.PictureServerModel);

    private static async Task DecideOkAsync(Scan scan, Guid candidateId, object body)
    {
        var response = await DecideAsync(scan.Editor, scan.SessionId, candidateId, body);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    private static Task RejectAsync(Scan scan, Guid candidateId) => DecideOkAsync(scan, candidateId, new { decision = "rejected" });

    private static Task AcceptAsync(Scan scan, Guid candidateId) => DecideOkAsync(scan, candidateId, new { decision = "accepted" });

    private static Task PutBackAsync(Scan scan, Guid candidateId) => DecideOkAsync(scan, candidateId, new { decision = "undecided" });

    private static async Task SearchOkAsync(Scan scan, Guid candidateId, string text)
    {
        var response = await scan.Editor.PostAsync($"{CandidateUrl(scan.SessionId, candidateId)}:search", Json(new { text }));
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    private static async Task<HttpResponseMessage> UndoAsync(Scan scan, string what, object? body = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"{SessionUrl(scan.SessionId)}/{what}:undo") { Content = body is null ? null : Json(body) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return await scan.Editor.SendAsync(request);
    }

    [Fact]
    public async Task Rejecting_a_wrong_coded_card_brings_up_the_servers_title()
    {
        using var scan = await ReadCoverAsync(Harbor, [CodedRead()]);
        var coded = Phone(await RowsAsync(scan.SessionId));

        await RejectAsync(scan, coded.Id);

        var rows = await RowsAsync(scan.SessionId);
        Cards(rows).ShouldHaveSingleItem().Id.ShouldBe(Server(rows).Id);
    }

    [Fact]
    public async Task Rejecting_the_servers_card_brings_up_the_phones_row_as_one_the_person_has_to_tick()
    {
        using var scan = await ReadCoverAsync(Harbor, [FilmRead(Lantern)]);
        var server = Server(await RowsAsync(scan.SessionId));

        await RejectAsync(scan, server.Id);

        var rows = await RowsAsync(scan.SessionId);
        var card = Cards(rows).ShouldHaveSingleItem();
        card.Id.ShouldBe(Phone(rows).Id);
        card.Decision.ShouldBe(CandidateDecision.Undecided, "a commit adds every accepted row, seen by the person or not");
        (await CommitAsync(scan.Editor, scan.SessionId)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await CountItemsAsync(scan.Library.Id)).ShouldBe(0);
    }

    [Fact]
    public async Task A_row_put_back_is_the_one_card()
    {
        using var scan = await ReadCoverAsync(Harbor, [FilmRead(Lantern)]);
        var phone = Phone(await RowsAsync(scan.SessionId));

        await PutBackAsync(scan, phone.Id);

        Cards(await RowsAsync(scan.SessionId)).ShouldHaveSingleItem().Id.ShouldBe(phone.Id);
    }

    [Fact]
    public async Task A_row_put_back_after_another_came_up_by_itself_is_the_one_card()
    {
        using var scan = await ReadCoverAsync(Harbor, [FilmRead(Lantern)]);
        var server = Server(await RowsAsync(scan.SessionId));
        await RejectAsync(scan, server.Id);

        await PutBackAsync(scan, server.Id);

        Cards(await RowsAsync(scan.SessionId)).ShouldHaveSingleItem().Id.ShouldBe(server.Id);
    }

    [Fact]
    public async Task A_row_of_an_owned_release_put_back_stays_the_one_card()
    {
        using var scan = await ReadCoverAsync(
            Harbor, [FilmRead(Lantern)], before: library => OwnAsync(library, Lantern, code: null, format: ReleaseFormat.Vhs, kind: WorkKind.Film, year: 1995));
        var phone = Phone(await RowsAsync(scan.SessionId));

        await PutBackAsync(scan, phone.Id);

        Cards(await RowsAsync(scan.SessionId)).ShouldHaveSingleItem().Id.ShouldBe(phone.Id);
    }

    [Fact]
    public async Task Accepting_one_of_two_cards_leaves_that_card()
    {
        using var scan = await ReadCoverAsync("Zzz Unknown", [FilmRead(Harbor), FilmRead(Lantern)]);
        var lantern = ReadAs(await RowsAsync(scan.SessionId), Lantern);

        await AcceptAsync(scan, lantern.Id);

        Cards(await RowsAsync(scan.SessionId)).ShouldHaveSingleItem().Id.ShouldBe(lantern.Id);
    }

    [Fact]
    public async Task Picking_the_release_on_one_of_two_cards_leaves_that_card()
    {
        Catalog.Answer(Smudge, HarborFilm);
        using var scan = await ReadCoverAsync("Zzz Unknown", [FilmRead(Smudge), FilmRead(Lantern)]);
        var unsure = ReadAs(await RowsAsync(scan.SessionId), Smudge);
        unsure.Resolution.ShouldBe(CandidateResolution.Ambiguous);
        Cards(await RowsAsync(scan.SessionId)).Count.ShouldBe(2);
        Guid release;
        using (var json = JsonDocument.Parse(unsure.AlternativesJson!))
        {
            release = json.RootElement[0].GetProperty("releaseId").GetGuid();
        }

        await DecideOkAsync(scan, unsure.Id, new { releaseId = release });

        Cards(await RowsAsync(scan.SessionId)).ShouldHaveSingleItem().Id.ShouldBe(unsure.Id);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(1)]
    public async Task A_change_of_copies_keeps_that_card_alone(int copies)
    {
        using var scan = await ReadCoverAsync("Zzz Unknown", [FilmRead(Harbor), FilmRead(Lantern)]);
        var lantern = ReadAs(await RowsAsync(scan.SessionId), Lantern);

        await DecideOkAsync(scan, lantern.Id, new { copies });

        Cards(await RowsAsync(scan.SessionId)).ShouldHaveSingleItem().Id.ShouldBe(lantern.Id);
    }

    [Fact]
    public async Task Taking_an_accept_back_keeps_the_same_one_card()
    {
        using var scan = await ReadCoverAsync(Harbor, [FilmRead(Lantern)]);
        var server = Server(await RowsAsync(scan.SessionId));

        await AcceptAsync(scan, server.Id);
        await PutBackAsync(scan, server.Id);

        Cards(await RowsAsync(scan.SessionId)).ShouldHaveSingleItem().Id.ShouldBe(server.Id);
    }

    [Fact]
    public async Task Taking_a_reject_back_gives_that_card_alone()
    {
        using var scan = await ReadCoverAsync(Harbor, [CodedRead()]);
        var coded = Phone(await RowsAsync(scan.SessionId));

        await RejectAsync(scan, coded.Id);
        await PutBackAsync(scan, coded.Id);

        Cards(await RowsAsync(scan.SessionId)).ShouldHaveSingleItem().Id.ShouldBe(coded.Id);
    }

    [Fact]
    public async Task Rejecting_every_card_in_turn_ends_with_none_and_loses_no_row_and_adds_nothing()
    {
        using var scan = await ReadCoverAsync(Harbor, [FilmRead(Lantern)]);
        var before = (await RowsAsync(scan.SessionId)).Count;

        for (var i = 0; i < before; i++)
        {
            var card = Cards(await RowsAsync(scan.SessionId)).ShouldHaveSingleItem();
            await RejectAsync(scan, card.Id);
        }

        var rows = await RowsAsync(scan.SessionId);
        Cards(rows).ShouldBeEmpty();
        rows.Count.ShouldBe(before);
        (await CountItemsAsync(scan.Library.Id)).ShouldBe(0);
    }

    [Fact]
    public async Task A_search_on_a_row_the_rule_hid_makes_it_the_card_and_is_no_rejection()
    {
        using var scan = await ReadCoverAsync(Harbor, [FilmRead(Lantern)]);
        var phone = Phone(await RowsAsync(scan.SessionId));

        await SearchOkAsync(scan, phone.Id, Lantern);

        var card = Cards(await RowsAsync(scan.SessionId)).ShouldHaveSingleItem();
        card.Id.ShouldBe(phone.Id);
        card.Decision.ShouldBe(CandidateDecision.Undecided);
    }

    [Fact]
    public async Task A_search_on_a_row_ownership_had_skipped_is_no_rejection()
    {
        using var scan = await ReadCoverAsync(
            Harbor, [FilmRead(Harbor)], before: library => OwnAsync(library, Harbor, code: null, format: ReleaseFormat.Vhs, kind: WorkKind.Film, year: 1995));
        var phone = Phone(await RowsAsync(scan.SessionId));
        phone.Decision.ShouldBe(CandidateDecision.Rejected);

        await SearchOkAsync(scan, phone.Id, Lantern);

        var card = Cards(await RowsAsync(scan.SessionId)).ShouldHaveSingleItem();
        card.Id.ShouldBe(phone.Id);
    }

    [Fact]
    public async Task A_late_lookup_does_not_take_the_card_from_a_row_put_back_while_it_was_pending()
    {
        Catalog.Answer(Smudge, LanternFilm, held: true);
        using var scan = await ReadCoverAsync(Harbor, [FilmRead(Smudge)]);
        var phone = Phone(await RowsAsync(scan.SessionId));
        phone.Resolution.ShouldBe(CandidateResolution.Pending);
        await PutBackAsync(scan, phone.Id);

        Catalog.Release();
        await RunJobsAsync();

        Cards(await RowsAsync(scan.SessionId)).ShouldHaveSingleItem().Id.ShouldBe(phone.Id);
    }

    [Fact]
    public async Task Artwork_is_not_compared_for_a_row_the_rule_hid()
    {
        using var scan = await ReadCoverAsync(Harbor, [FilmRead(Lantern)]);
        var hidden = Phone(await RowsAsync(scan.SessionId));
        hidden.Decision.ShouldBe(CandidateDecision.Rejected);
        await AskForArtAsync(hidden.Id);

        var response = await scan.Editor.PostAsync(
            $"{CandidateUrl(scan.SessionId, hidden.Id)}:art", Json(new { distances = new[] { new { releaseId = hidden.MatchedReleaseId, distance = 0.05 } } }));

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await ProblemCodeAsync(response)).ShouldBe("scan.art_not_needed");
        Cards(await RowsAsync(scan.SessionId)).ShouldHaveSingleItem().Source.ShouldBe(CandidateSource.PictureServerModel);
    }

    [Fact]
    public async Task An_unsure_phone_row_does_not_take_the_card_from_the_servers_sure_match_of_the_same_release()
    {
        Catalog.Answer(Smudge, HarborFilm);
        using var scan = await ReadCoverAsync(Harbor, [FilmRead(Smudge)]);

        var rows = await RowsAsync(scan.SessionId);

        Phone(rows).Resolution.ShouldBe(CandidateResolution.Ambiguous);
        Server(rows).Resolution.ShouldBe(CandidateResolution.Matched);
        Cards(rows).ShouldHaveSingleItem().Id.ShouldBe(Server(rows).Id);
    }

    [Fact]
    public async Task A_phone_row_that_answers_late_is_not_added_after_the_person_rejected_the_servers_card()
    {
        Catalog.Answer(Lantern, LanternFilm);
        var library = await CreateLibraryAsync();
        using var editor = As(library, LibraryRole.Editor);
        Catalog.Answer(Harbor, HarborFilm);
        Catalog.Answer(Coded, CodedGame, held: true);
        var sessionId = await StartSessionAsync(editor, library.Id, new { autoCommitTiers = new[] { "T0", "T1" } });
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "single_cover", CodedRead());
        Reader.Cover = _ => new([new ShelfReadItem(Harbor, string.Empty, ShelfItemKind.Film)], ShelfReadStatus.Ok);
        (await ReadShelfAsync(editor, sessionId, snap)).StatusCode.ShouldBe(HttpStatusCode.OK);
        var server = Server(await RowsAsync(sessionId));
        (await DecideAsync(editor, sessionId, server.Id, new { decision = "rejected" })).StatusCode.ShouldBe(HttpStatusCode.OK);

        Catalog.Release();
        await RunJobsAsync();

        var rows = await RowsAsync(sessionId);
        Cards(rows).ShouldHaveSingleItem().Id.ShouldBe(Phone(rows).Id);
        rows.ShouldAllBe(r => r.CreatedItemId == null);
        (await CountItemsAsync(library.Id)).ShouldBe(0);
    }

    [Fact]
    public async Task A_row_brought_back_has_the_tier_it_had()
    {
        ScanTier? tier = null;
        using var scan = await ReadCoverAsync(Harbor, [FilmRead(Lantern)], beforeRead: async sessionId => tier = (await RowsAsync(sessionId)).Single().Tier);
        var rows = await RowsAsync(scan.SessionId);
        tier.ShouldNotBeNull();
        tier.ShouldNotBe(ScanTier.T2);
        Phone(rows).Tier.ShouldBe(ScanTier.T2, "hidden");

        await RejectAsync(scan, Server(rows).Id);

        Phone(await RowsAsync(scan.SessionId)).Tier.ShouldBe(tier);
    }

    [Fact]
    public async Task An_automatic_add_taken_back_leaves_the_same_one_card()
    {
        using var scan = await ReadCoverAsync(Harbor, [CodedRead()], autoAdd: true);
        var coded = Phone(await RowsAsync(scan.SessionId));
        coded.CreatedItemId.ShouldNotBeNull("added by itself at identify");

        (await UndoAsync(scan, "auto-commit", new { candidateId = coded.Id })).StatusCode.ShouldBe(HttpStatusCode.OK);

        Cards(await RowsAsync(scan.SessionId)).ShouldHaveSingleItem().Id.ShouldBe(coded.Id);
    }

    [Fact]
    public async Task A_commit_taken_back_leaves_the_same_one_card()
    {
        using var scan = await ReadCoverAsync(Harbor, [FilmRead(Lantern)]);
        var server = Server(await RowsAsync(scan.SessionId));
        await AcceptAsync(scan, server.Id);
        (await CommitAsync(scan.Editor, scan.SessionId)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await CountItemsAsync(scan.Library.Id)).ShouldBe(1);

        (await UndoAsync(scan, "commit")).StatusCode.ShouldBe(HttpStatusCode.OK);

        Cards(await RowsAsync(scan.SessionId)).ShouldHaveSingleItem().Id.ShouldBe(server.Id);
    }

    [Fact]
    public async Task A_decision_on_a_shelf_row_touches_no_other_row()
    {
        Catalog.Answer(Harbor, HarborFilm);
        Catalog.Answer(Lantern, LanternFilm);
        var (editor, sessionId) = await ArrangeAsync();
        using var _ = editor;
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "shelf_segment", FilmRead(Lantern));
        Reader.Answer = _ => Found((Harbor, ShelfItemKind.Film));
        (await ReadShelfAsync(editor, sessionId, snap)).StatusCode.ShouldBe(HttpStatusCode.OK);
        var before = await RowsAsync(sessionId);
        var server = Server(before);

        (await DecideAsync(editor, sessionId, server.Id, new { decision = "rejected" })).StatusCode.ShouldBe(HttpStatusCode.OK);

        var after = await RowsAsync(sessionId);
        var other = after.Single(r => r.Id != server.Id);
        other.ChangeSeq.ShouldBe(before.Single(r => r.Id == other.Id).ChangeSeq);
        StepsOf(after.Single(r => r.Id == server.Id)).ShouldAllBe(s => !s.Provider.StartsWith("cover_"));
    }

    /// <summary>Marks a row as the close call the phone is asked to compare the artwork of.</summary>
    private async Task AskForArtAsync(Guid candidateId)
    {
        await using var context = Db.CreateContext();
        var row = await context.ScanCandidates.IgnoreQueryFilters().SingleAsync(c => c.Id == candidateId);
        var trace = JsonNode.Parse(row.TraceJson!)!.AsObject();
        trace["needsArt"] = true;
        row.TraceJson = trace.ToJsonString();
        await context.SaveChangesAsync();
    }
}
