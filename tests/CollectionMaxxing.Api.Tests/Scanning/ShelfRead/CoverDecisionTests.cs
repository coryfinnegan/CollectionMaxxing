using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using CollectionMaxxing.Api.Tests.Scanning.Events;
using CollectionMaxxing.Api.Tests.Support;
using CollectionMaxxing.Application.Catalog.Providers;
using CollectionMaxxing.Application.Scanning;
using CollectionMaxxing.Application.ShelfReading;
using CollectionMaxxing.Domain.Catalog;
using CollectionMaxxing.Domain.Libraries;
using CollectionMaxxing.Domain.Scanning;
using CollectionMaxxing.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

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
        string serverTitle, Dictionary<string, object?>[] phoneReads, bool autoAdd = false, Func<TestLibrary, Task>? before = null, Func<Guid, Task>? beforeRead = null, bool holdCoded = false)
    {
        Catalog.Answer(Harbor, HarborFilm);
        Catalog.Answer(Lantern, LanternFilm);
        Catalog.Answer(Coded, CodedGame, held: holdCoded);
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
    public async Task Accepting_one_of_three_shelf_cards_leaves_the_other_two()
    {
        const string Meadow = "Copper Meadow Song";
        Catalog.Answer(Harbor, HarborFilm);
        Catalog.Answer(Lantern, LanternFilm);
        Catalog.Answer(Meadow, Film(Meadow, "f-meadow"));
        var (editor, sessionId) = await ArrangeAsync();
        using var _ = editor;
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "shelf_segment", FilmRead(Harbor));
        Reader.Answer = _ => Found((Harbor, ShelfItemKind.Film), (Lantern, ShelfItemKind.Film), (Meadow, ShelfItemKind.Film));
        (await ReadShelfAsync(editor, sessionId, snap)).StatusCode.ShouldBe(HttpStatusCode.OK);
        var before = Cards(await RowsAsync(sessionId));
        before.Count.ShouldBe(3);

        (await DecideAsync(editor, sessionId, before[1].Id, new { decision = "accepted" })).StatusCode.ShouldBe(HttpStatusCode.OK);

        Cards(await RowsAsync(sessionId)).Select(r => r.Id).ShouldBe(before.Select(r => r.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_change_that_waited_for_a_commit_is_refused(bool search)
    {
        using var scan = await ReadCoverAsync(Harbor, [FilmRead(Lantern)]);
        var server = Server(await RowsAsync(scan.SessionId));
        await AcceptAsync(scan, server.Id); // a commit that adds nothing leaves the session open
        Task<HttpResponseMessage> waiting;
        using (var scope = Factory.Services.CreateScope())
        {
            await using var held = await scope.ServiceProvider.GetRequiredService<ISessionLock>().AcquireAsync(scan.SessionId, CancellationToken.None);
            waiting = search
                ? scan.Editor.PostAsync($"{CandidateUrl(scan.SessionId, server.Id)}:search", Json(new { text = Lantern }))
                : DecideAsync(scan.Editor, scan.SessionId, server.Id, new { decision = "rejected" });
            await WaitForALockWaiterAsync();
            (await CommitAsync(scan.Editor, scan.SessionId)).StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        var response = await waiting;

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await RowsAsync(scan.SessionId)).Single(r => r.Id == server.Id).Decision.ShouldBe(CandidateDecision.Accepted);
    }

    /// <summary>A cover whose coded phone row is still being looked up, so the server's title is the card.</summary>
    private async Task<Scan> ReadCoverWithACodedRowPendingAsync()
    {
        var scan = await ReadCoverAsync(Harbor, [CodedRead()], beforeRead: null, holdCoded: true);
        Phone(await RowsAsync(scan.SessionId)).Resolution.ShouldBe(CandidateResolution.Pending);
        return scan;
    }

    [Theory]
    [InlineData("accepted")]
    [InlineData("rejected")]
    public async Task A_coded_row_answering_late_does_not_replace_a_card_the_person_took_a_decision_back_on(string decision)
    {
        using var scan = await ReadCoverWithACodedRowPendingAsync();
        var server = Server(await RowsAsync(scan.SessionId));
        await DecideOkAsync(scan, server.Id, new { decision });
        await PutBackAsync(scan, server.Id);

        Catalog.Release();
        await RunJobsAsync();

        Cards(await RowsAsync(scan.SessionId)).ShouldHaveSingleItem().Id.ShouldBe(server.Id);
    }

    [Fact]
    public async Task A_coded_row_answering_late_does_not_replace_a_row_with_a_barcode_bound_to_it()
    {
        var code = ScanData.Upc(9861);
        await CatalogAsync("Copper Meadow Song", code);
        using var scan = await ReadCoverWithACodedRowPendingAsync();
        var server = Server(await RowsAsync(scan.SessionId));
        var request = new HttpRequestMessage(HttpMethod.Post, $"{SessionUrl(scan.SessionId)}/barcodes")
        {
            Content = Json(new { codes = new[] { new { value = code, symbology = "ean-13" } }, candidateId = server.Id }),
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        (await scan.Editor.SendAsync(request)).StatusCode.ShouldBe(HttpStatusCode.OK);

        Catalog.Release();
        await RunJobsAsync();

        Cards(await RowsAsync(scan.SessionId)).ShouldHaveSingleItem().Id.ShouldBe(server.Id);
    }

    [Fact]
    public async Task A_coded_row_answering_late_does_not_replace_an_automatic_add_the_person_took_back()
    {
        Catalog.Answer(Lantern, LanternFilm);
        Catalog.Answer(Harbor, HarborFilm);
        Catalog.Answer(Coded, CodedGame, held: true);
        var library = await CreateLibraryAsync();
        using var editor = As(library, LibraryRole.Editor);
        var sessionId = await StartSessionAsync(editor, library.Id, new { autoCommitTiers = new[] { "T0", "T1" } });
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "single_cover", FilmRead(Lantern), CodedRead());
        Reader.Cover = _ => new([new ShelfReadItem(Harbor, string.Empty, ShelfItemKind.Film)], ShelfReadStatus.Ok);
        (await ReadShelfAsync(editor, sessionId, snap)).StatusCode.ShouldBe(HttpStatusCode.OK);
        var scan = new Scan(library, editor, sessionId, snap);
        var added = PhoneRowReadAs(await RowsAsync(sessionId), Lantern);
        added.CreatedItemId.ShouldNotBeNull("added by itself");
        (await UndoAsync(scan, "auto-commit", new { candidateId = added.Id })).StatusCode.ShouldBe(HttpStatusCode.OK);

        Catalog.Release();
        await RunJobsAsync();

        Cards(await RowsAsync(sessionId)).ShouldHaveSingleItem().Id.ShouldBe(added.Id);
    }

    [Fact]
    public async Task A_coded_row_answering_late_does_not_replace_an_add_the_person_took_back()
    {
        Catalog.Answer(Coded, CodedGame, held: true);
        using var scan = await ReadCoverAsync(Lantern, [FilmRead(Lantern), CodedRead()], holdCoded: true);
        var lantern = PhoneRowReadAs(await RowsAsync(scan.SessionId), Lantern);
        lantern.Decision.ShouldBe(CandidateDecision.Accepted, "the server's own default");
        (await CommitAsync(scan.Editor, scan.SessionId)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await UndoAsync(scan, "commit")).StatusCode.ShouldBe(HttpStatusCode.OK);

        Catalog.Release();
        await RunJobsAsync();

        Cards(await RowsAsync(scan.SessionId)).ShouldHaveSingleItem().Id.ShouldBe(lantern.Id);
    }

    // A row that comes back because the person rejected the cover's card says so (#940), however it reaches the app.

    private static async Task<List<JsonElement>> CandidatesAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.ShouldBe(HttpStatusCode.OK, body);
        using var json = JsonDocument.Parse(body);
        var root = json.RootElement;
        return root.TryGetProperty("candidates", out var list)
            ? [.. list.EnumerateArray().Select(c => c.Clone())]
            : [root.Clone()];
    }

    private static bool Replaces(List<JsonElement> candidates, Guid id) =>
        candidates.Single(c => c.GetProperty("id").GetGuid() == id).GetProperty("replacesRejected").GetBoolean();

    private static async Task<List<JsonElement>> SessionRowsAsync(Scan scan, int since = 0) =>
        await CandidatesAsync(await scan.Editor.GetAsync($"{SessionUrl(scan.SessionId)}?since={since}"));

    [Fact]
    public async Task The_row_that_comes_up_after_a_rejected_card_says_so_on_the_session_and_since()
    {
        using var scan = await ReadCoverAsync(Harbor, [FilmRead(Lantern)]);
        var rows = await RowsAsync(scan.SessionId);
        var (server, phone) = (Server(rows), Phone(rows));
        Replaces(await SessionRowsAsync(scan), server.Id).ShouldBeFalse("nothing is rejected yet");
        var before = rows.Max(r => r.ChangeSeq);

        var answer = await CandidatesAsync(await DecideAsync(scan.Editor, scan.SessionId, server.Id, new { decision = "rejected" }));

        Replaces(answer, server.Id).ShouldBeFalse();
        Replaces(await SessionRowsAsync(scan), phone.Id).ShouldBeTrue();
        Replaces(await SessionRowsAsync(scan), server.Id).ShouldBeFalse();
        Replaces(await SessionRowsAsync(scan, before), phone.Id).ShouldBeTrue();
    }

    [Fact]
    public async Task The_servers_row_that_replaces_a_rejected_coded_card_says_so_on_a_repeated_read()
    {
        using var scan = await ReadCoverAsync(Harbor, [CodedRead()]);
        var rows = await RowsAsync(scan.SessionId);

        await RejectAsync(scan, Phone(rows).Id);

        Replaces(await CandidatesAsync(await ReadShelfAsync(scan.Editor, scan.SessionId, scan.SnapId)), Server(rows).Id).ShouldBeTrue();
    }

    [Theory]
    [InlineData("accepted")]
    [InlineData("undecided")]
    public async Task A_row_that_replaced_a_card_stops_saying_so_once_the_person_decides_on_it(string decision)
    {
        using var scan = await ReadCoverAsync(Harbor, [FilmRead(Lantern)]);
        var rows = await RowsAsync(scan.SessionId);
        await RejectAsync(scan, Server(rows).Id);

        var answer = await CandidatesAsync(await DecideAsync(scan.Editor, scan.SessionId, Phone(rows).Id, new { decision }));

        Replaces(answer, Phone(rows).Id).ShouldBeFalse();
        Replaces(await SessionRowsAsync(scan), Phone(rows).Id).ShouldBeFalse();
    }

    [Fact]
    public async Task A_row_that_replaced_a_card_stops_saying_so_once_it_is_searched()
    {
        using var scan = await ReadCoverAsync(Harbor, [FilmRead(Lantern)]);
        var rows = await RowsAsync(scan.SessionId);
        await RejectAsync(scan, Server(rows).Id);

        var answer = await CandidatesAsync(await scan.Editor.PostAsync(
            $"{CandidateUrl(scan.SessionId, Phone(rows).Id)}:search", Json(new { text = Lantern })));

        Replaces(answer, Phone(rows).Id).ShouldBeFalse();
    }

    // Only a row that was not on screen before the rejection replaces anything: one already shown keeps what it had.

    private const string Junk = "Blotted Smear Words";
    private const string Meadow = "Copper Meadow Song";

    [Theory]
    [InlineData(Junk)]
    [InlineData(Lantern)]
    public async Task A_card_already_shown_beside_a_rejected_one_stays_accepted_and_is_added(string other)
    {
        using var scan = await ReadCoverAsync("Zzz Unknown", [FilmRead(Harbor), FilmRead(other)]);
        var rows = await RowsAsync(scan.SessionId);
        var harbor = ReadAs(rows, Harbor);
        harbor.Decision.ShouldBe(CandidateDecision.Accepted);

        await RejectAsync(scan, ReadAs(rows, other).Id);

        ReadAs(await RowsAsync(scan.SessionId), Harbor).Decision.ShouldBe(CandidateDecision.Accepted);
        Replaces(await SessionRowsAsync(scan), harbor.Id).ShouldBeFalse();
        (await CommitAsync(scan.Editor, scan.SessionId)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await CountItemsAsync(scan.Library.Id)).ShouldBe(1);
    }

    [Fact]
    public async Task A_row_hidden_again_by_a_put_back_is_sent_again_with_the_flag_when_it_comes_back()
    {
        using var scan = await ReadCoverAsync("Zzz Unknown", [FilmRead(Harbor), FilmRead(Lantern)]);
        var rows = await RowsAsync(scan.SessionId);
        var (harbor, lantern) = (ReadAs(rows, Harbor), ReadAs(rows, Lantern));
        await RejectAsync(scan, harbor.Id);
        await PutBackAsync(scan, harbor.Id);
        var before = (await RowsAsync(scan.SessionId)).Max(r => r.ChangeSeq);

        await RejectAsync(scan, harbor.Id);

        Replaces(await SessionRowsAsync(scan, before), lantern.Id).ShouldBeTrue();
    }

    [Fact]
    public async Task Every_row_that_comes_up_after_several_rejections_says_so_and_none_is_added()
    {
        Catalog.Answer(Meadow, Film(Meadow, "f-meadow"));
        using var scan = await ReadCoverAsync(Harbor, [FilmRead(Lantern), FilmRead(Meadow)]);
        var rows = await RowsAsync(scan.SessionId);

        await RejectAsync(scan, Server(rows).Id);
        await RejectAsync(scan, ReadAs(rows, Lantern).Id);

        Replaces(await SessionRowsAsync(scan), ReadAs(rows, Meadow).Id).ShouldBeTrue();
        (await CommitAsync(scan.Editor, scan.SessionId)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await CountItemsAsync(scan.Library.Id)).ShouldBe(0);
    }

    [Fact]
    public async Task A_rejected_card_of_one_cover_says_nothing_about_another_covers_rows()
    {
        Catalog.Answer(Meadow, Film(Meadow, "f-meadow"));
        using var scan = await ReadCoverAsync(Harbor, [FilmRead(Lantern)]);
        var first = await RowsAsync(scan.SessionId);
        var second = await IdentifyShelfSnapAsync(scan.Editor, scan.SessionId, "single_cover", FilmRead(Meadow));
        (await ReadShelfAsync(scan.Editor, scan.SessionId, second)).StatusCode.ShouldBe(HttpStatusCode.OK);
        var meadow = (await RowsAsync(scan.SessionId)).Single(r => r.SnapId == second && r.Decision != CandidateDecision.Rejected);
        await PlantMarkAsync(meadow.Id);

        await RejectAsync(scan, Server(first).Id);

        Replaces(await SessionRowsAsync(scan), Phone(first).Id).ShouldBeTrue();
        Replaces(await SessionRowsAsync(scan), meadow.Id).ShouldBeFalse();
    }

    [Fact]
    public async Task A_rejected_barcode_row_is_no_rejected_card()
    {
        using var scan = await ReadCoverAsync(Harbor, [FilmRead(Lantern)]);
        var server = Server(await RowsAsync(scan.SessionId));
        await PlantMarkAsync(server.Id);
        var code = ScanData.Upc(9877);
        await CatalogAsync("Barcode Thing", code);
        var barcode = (await ScanAsync(scan.Editor, scan.SessionId, code))[0].GetProperty("id").GetGuid();
        await RejectAsync(scan, barcode);
        await using (var context = Db.CreateContext())
        {
            await context.ScanCandidates.IgnoreQueryFilters().Where(c => c.Id == barcode)
                .ExecuteUpdateAsync(u => u.SetProperty(c => c.SnapId, scan.SnapId));
        }

        Replaces(await SessionRowsAsync(scan), server.Id).ShouldBeFalse();
    }

    [Fact]
    public async Task A_cover_the_server_has_not_read_never_says_a_row_replaced_another()
    {
        Catalog.Answer(Harbor, HarborFilm);
        Catalog.Answer(Lantern, LanternFilm);
        var library = await CreateLibraryAsync();
        using var editor = As(library, LibraryRole.Editor);
        var sessionId = await StartSessionWithoutAutoCommitAsync(editor, library.Id);
        await IdentifyShelfSnapAsync(editor, sessionId, "single_cover", FilmRead(Harbor), FilmRead(Lantern));
        var rows = await RowsAsync(sessionId);
        await PlantMarkAsync(ReadAs(rows, Lantern).Id);

        (await DecideAsync(editor, sessionId, ReadAs(rows, Harbor).Id, new { decision = "rejected" })).StatusCode.ShouldBe(HttpStatusCode.OK);

        Replaces(await CandidatesAsync(await editor.GetAsync(SessionUrl(sessionId))), ReadAs(rows, Lantern).Id).ShouldBeFalse();
    }

    [Fact]
    public async Task A_row_kept_as_unverified_is_no_rejection()
    {
        using var scan = await ReadCoverWithACodedRowPendingAsync();
        var server = Server(await RowsAsync(scan.SessionId));
        var kept = await scan.Editor.PostAsync($"{SessionUrl(scan.SessionId)}/provisionals", Json(new { candidateId = server.Id }));
        kept.IsSuccessStatusCode.ShouldBeTrue(await kept.Content.ReadAsStringAsync());

        Catalog.Release();
        await RunJobsAsync();

        var card = Cards(await RowsAsync(scan.SessionId)).ShouldHaveSingleItem();
        card.Decision.ShouldBe(CandidateDecision.Accepted);
        Replaces(await SessionRowsAsync(scan), card.Id).ShouldBeFalse();
    }

    [Fact]
    public async Task A_row_still_being_looked_up_at_the_rejection_is_one_the_person_has_to_tick()
    {
        Catalog.Answer(Meadow, Film(Meadow, "f-meadow"), held: true);
        using var scan = await ReadCoverAsync("Zzz Unknown", [FilmRead(Harbor), FilmRead(Junk), FilmRead(Meadow)]);
        await RejectAsync(scan, ReadAs(await RowsAsync(scan.SessionId), Junk).Id);

        Catalog.Release();
        await RunJobsAsync();

        var rows = await RowsAsync(scan.SessionId);
        var meadow = ReadAs(rows, Meadow);
        meadow.Decision.ShouldBe(CandidateDecision.Undecided);
        ReadAs(rows, Harbor).Decision.ShouldBe(CandidateDecision.Accepted);
        Replaces(await SessionRowsAsync(scan), meadow.Id).ShouldBeTrue();
    }

    [Fact]
    public async Task A_row_the_server_makes_after_a_rejection_says_so()
    {
        Catalog.Answer(Harbor, HarborFilm);
        Catalog.Answer(Lantern, LanternFilm);
        Catalog.Answer(Meadow, Film(Meadow, "f-meadow"));
        var library = await CreateLibraryAsync();
        var editor = As(library, LibraryRole.Editor);
        var sessionId = await StartSessionWithoutAutoCommitAsync(editor, library.Id);
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "single_cover", FilmRead(Harbor), FilmRead(Lantern));
        using var scan = new Scan(library, editor, sessionId, snap);
        await RejectAsync(scan, ReadAs(await RowsAsync(sessionId), Harbor).Id);
        Reader.Cover = _ => new([new ShelfReadItem(Meadow, string.Empty, ShelfItemKind.Film)], ShelfReadStatus.Ok);

        (await ReadShelfAsync(editor, sessionId, snap)).StatusCode.ShouldBe(HttpStatusCode.OK);

        var card = Server(await RowsAsync(sessionId));
        card.Decision.ShouldBe(CandidateDecision.Undecided);
        Replaces(await SessionRowsAsync(scan), card.Id).ShouldBeTrue();
    }

    [Fact]
    public async Task The_event_stream_carries_the_flag()
    {
        using var scan = await ReadCoverAsync(Harbor, [FilmRead(Lantern)]);
        var rows = await RowsAsync(scan.SessionId);
        await using var events = await SseClient.ConnectAsync(scan.Editor, SessionUrl(scan.SessionId) + "/events");
        await events.ReadUntilAsync("session.status");

        await RejectAsync(scan, Server(rows).Id);

        for (var i = 0; i < 4; i++)
        {
            var sent = (await events.ReadUntilAsync("candidate.updated"))
                .LastOrDefault(e => e.Name == "candidate.updated" && e.Data!.Value.GetProperty("id").GetGuid() == Phone(rows).Id);
            if (sent is not null)
            {
                sent.Data!.Value.GetProperty("replacesRejected").GetBoolean().ShouldBeTrue();
                return;
            }
        }

        Assert.Fail("the replacement row was not sent");
    }

    private async Task PlantMarkAsync(Guid candidateId)
    {
        await using var context = Db.CreateContext();
        var row = await context.ScanCandidates.IgnoreQueryFilters().SingleAsync(c => c.Id == candidateId);
        var trace = JsonNode.Parse(row.TraceJson!)!.AsObject();
        trace["steps"]!.AsArray().Add(new JsonObject { ["provider"] = "cover_replaces", ["outcome"] = "shown", ["ms"] = 0 });
        row.TraceJson = trace.ToJsonString();
        await context.SaveChangesAsync();
    }

    [Fact]
    public async Task A_row_that_answers_after_the_rejection_arrives_unticked_and_says_so()
    {
        using var scan = await ReadCoverWithACodedRowPendingAsync();
        await RejectAsync(scan, Server(await RowsAsync(scan.SessionId)).Id);

        Catalog.Release();
        await RunJobsAsync();

        var card = Cards(await RowsAsync(scan.SessionId)).ShouldHaveSingleItem();
        card.Decision.ShouldBe(CandidateDecision.Undecided, "a commit adds every accepted row, seen by the person or not");
        Replaces(await SessionRowsAsync(scan), card.Id).ShouldBeTrue();
    }

    [Fact]
    public async Task A_replacement_card_compared_by_its_artwork_is_not_accepted_by_it()
    {
        using var scan = await ReadCoverAsync(Lantern, [FilmRead(Harbor)]);
        var rows = await RowsAsync(scan.SessionId);
        var harbor = ReadAs(rows, Harbor);
        await RejectAsync(scan, Server(rows).Id);
        await AskForArtAsync(harbor.Id);

        Guid release;
        using (var json = JsonDocument.Parse(harbor.AlternativesJson!))
        {
            release = json.RootElement[0].GetProperty("releaseId").GetGuid();
        }

        var answer = await CandidatesAsync(await scan.Editor.PostAsync(
            $"{CandidateUrl(scan.SessionId, harbor.Id)}:art", Json(new { distances = new[] { new { releaseId = release, distance = 0.0 } } })));

        ReadAs(await RowsAsync(scan.SessionId), Harbor).Decision.ShouldBe(CandidateDecision.Undecided);
        Replaces(answer, harbor.Id).ShouldBeTrue();
    }

    [Fact]
    public async Task A_shelf_row_never_says_it_replaces_a_rejected_one()
    {
        Catalog.Answer(Harbor, HarborFilm);
        Catalog.Answer(Lantern, LanternFilm);
        var (editor, sessionId) = await ArrangeAsync();
        using var _ = editor;
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "shelf_segment", FilmRead(Harbor));
        Reader.Answer = _ => Found((Harbor, ShelfItemKind.Film), (Lantern, ShelfItemKind.Film));
        (await ReadShelfAsync(editor, sessionId, snap)).StatusCode.ShouldBe(HttpStatusCode.OK);
        var cards = Cards(await RowsAsync(sessionId));

        (await DecideAsync(editor, sessionId, cards[0].Id, new { decision = "rejected" })).StatusCode.ShouldBe(HttpStatusCode.OK);

        var sent = await CandidatesAsync(await editor.GetAsync(SessionUrl(sessionId)));
        sent.ShouldAllBe(c => !c.GetProperty("replacesRejected").GetBoolean());
    }

    private static ScanCandidate PhoneRowReadAs(List<ScanCandidate> rows, string readAs) =>
        rows.Single(r => r.Source != CandidateSource.PictureServerModel && r.VisibleText == readAs);

    private async Task WaitForALockWaiterAsync()
    {
        await using var context = Db.CreateContext();
        for (var i = 0; i < 400; i++)
        {
            var waiting = await context.Database
                .SqlQueryRaw<int>("SELECT count(*)::int AS \"Value\" FROM pg_locks WHERE locktype = 'advisory' AND NOT granted")
                .SingleAsync();
            if (waiting > 0)
            {
                return;
            }

            await Task.Delay(25);
        }

        Assert.Fail("nothing waited for the session's lock");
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
