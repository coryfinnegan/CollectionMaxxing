using CollectionMaxxing.Api.Tests.Scanning.Events;
using CollectionMaxxing.Api.Tests.Support;
using CollectionMaxxing.Application.Catalog.Providers;
using CollectionMaxxing.Application.ShelfReading;
using CollectionMaxxing.Domain.Catalog;
using CollectionMaxxing.Domain.Libraries;
using CollectionMaxxing.Domain.Scanning;
using Microsoft.EntityFrameworkCore;

namespace CollectionMaxxing.Api.Tests.Scanning.ShelfRead;

// The server's whole read is kept on the snap (a read a phone row stands in for is saved skipped as a repeat of that row), so a phone row that
// answers late is settled against all of it: a row that stands in for a server read is never left out for want of that read (#871 review), a
// stronger late read never leaves two cards or two items for one spine, auto-add follows the settle, and the kind pass is made for a late row.
public class LateShelfRowFoldedTests(ApiFixture api) : LateShelfRowTestBase(api)
{
    private const string Harbor = "Quill Harbor Tides";
    private const string Ember = "Ember Copper Letters";
    private const string Zinnia = "ZINNIA COAST ALMANAC";
    private const string Lantern = "Ashen Lantern Row";

    private static readonly ProviderRelease HarborFilm = Film(Harbor, "f-harbor");
    private static readonly ProviderRelease EmberBook = Book(Ember, "b-ember");
    private static readonly ProviderRelease ZinniaFilm = Film("Zinnia Coast Almanac", "f-zinnia");
    private static readonly ProviderRelease ZinniaBook = Book("Zinnia Coast Almanac", "b-zinnia");

    private static Dictionary<string, object?> Full(string title, string? kind, string format, int year, double x)
    {
        var read = Boxed(Read(title: title, kind: kind, format: format, year: year), x);
        return read;
    }

    private async Task<(HttpClient Editor, Guid SessionId, Guid LibraryId)> StartAsync(bool autoAdd)
    {
        var library = await CreateLibraryAsync();
        var editor = As(library, LibraryRole.Editor);
        var sessionId = autoAdd
            ? await StartSessionAsync(editor, library.Id, new { autoCommitTiers = new[] { "T0", "T1" } })
            : await StartSessionWithoutAutoCommitAsync(editor, library.Id);
        return (editor, sessionId, library.Id);
    }

    private async Task ServerReadsAsync(HttpClient editor, Guid sessionId, Guid snap, params (string Title, ShelfItemKind Kind)[] items)
    {
        Reader.Answer = _ => Found(items);
        (await ReadShelfAsync(editor, sessionId, snap)).StatusCode.ShouldBe(System.Net.HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_phone_row_that_stands_in_for_a_server_read_is_not_left_out_when_another_row_answers_late()
    {
        Catalog.Answer(Harbor, HarborFilm);
        Catalog.Answer(Ember, EmberBook);
        Catalog.Answer(Zinnia, ZinniaFilm, held: true);
        var (editor, sessionId, _) = await StartAsync(autoAdd: false);
        using var _1 = editor;
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "shelf_segment", Boxed(Read(title: "EMBER COPPER LETTERS"), 0.1), Boxed(Read(title: Zinnia), 0.4));
        var before = await RowsAsync(sessionId);
        ReadAs(before, "EMBER COPPER LETTERS").Resolution.ShouldNotBe(CandidateResolution.Pending);
        ReadAs(before, Zinnia).Resolution.ShouldBe(CandidateResolution.Pending);
        await ServerReadsAsync(editor, sessionId, snap, (Harbor, ShelfItemKind.Film), (Ember, ShelfItemKind.Book));

        Catalog.Release();
        await RunJobsAsync();

        var rows = await RowsAsync(sessionId);
        SkippedBy(ReadAs(rows, "EMBER COPPER LETTERS")).ShouldBeNull("it stands in for the server's read of Ember: its tape keeps its card");
        SkippedBy(ReadAs(rows, Zinnia)).ShouldBeNull("a film beside the server's film and book");
        SkippedBy(rows.Single(r => r.Source == CandidateSource.PictureServerModel && r.VisibleText == Ember)).ShouldBe("repeat");
    }

    [Fact]
    public async Task A_late_row_is_judged_against_the_whole_server_read_when_every_server_read_was_folded_into_a_phone_row()
    {
        Catalog.Answer(Ember, EmberBook);
        Catalog.Answer(Zinnia, ZinniaFilm, held: true);
        var (editor, sessionId, _) = await StartAsync(autoAdd: false);
        using var _1 = editor;
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "shelf_segment", Boxed(Read(title: "EMBER COPPER LETTERS"), 0.1), Boxed(Read(title: Zinnia), 0.4));
        await ServerReadsAsync(editor, sessionId, snap, (Ember, ShelfItemKind.Book));

        Catalog.Release();
        await RunJobsAsync();

        var rows = await RowsAsync(sessionId);
        SkippedBy(ReadAs(rows, "EMBER COPPER LETTERS")).ShouldBeNull();
        SkippedBy(ReadAs(rows, Zinnia)).ShouldBe("server_read", "the server read books only: a film is left out, not kept for want of a read");
    }

    [Fact]
    public async Task A_model_row_that_stood_in_for_a_server_read_stays_when_another_row_answers_late()
    {
        const string CatsAndDogs = "Cats & Dogs";
        Catalog.Answer(Harbor, HarborFilm);
        Catalog.Answer(CatsAndDogs, Film(CatsAndDogs, "f-cats"));
        Catalog.Answer(Zinnia, ZinniaFilm, held: true);
        var (editor, sessionId, _) = await StartAsync(autoAdd: false);
        using var _1 = editor;
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "shelf_segment", ModelRead(CatsAndDogs, 0.1), Boxed(Read(title: Zinnia), 0.4));
        await ServerReadsAsync(editor, sessionId, snap, (Harbor, ShelfItemKind.Film), (CatsAndDogs, ShelfItemKind.Film));

        Catalog.Release();
        await RunJobsAsync();

        var rows = await RowsAsync(sessionId);
        SkippedBy(rows.Single(r => r.Source != CandidateSource.PictureServerModel && r.VisibleText == CatsAndDogs)).ShouldBeNull("the model row stands in for the server's read of its release");
        SkippedBy(ReadAs(rows, Zinnia)).ShouldBeNull();
    }

    [Fact]
    public async Task A_stronger_late_read_does_not_skip_an_in_time_row_the_person_edited_the_late_read_is_the_repeat()
    {
        Catalog.Answer("ASHEN LANTRN ROW", Film(Lantern, "f-lantern"));
        Catalog.Answer("ASHEN LANTERN ROW", Film(Lantern, "f-lantern"), held: true);
        var (editor, sessionId, _) = await StartAsync(autoAdd: false);
        using var _1 = editor;
        await IdentifyShelfSnapAsync(editor, sessionId, "shelf_segment", Boxed(Read(title: "ASHEN LANTRN ROW"), 0.3), Boxed(Read(title: "ASHEN LANTERN ROW"), 0.3));
        var inTime = ReadAs(await RowsAsync(sessionId), "ASHEN LANTRN ROW");
        (await DecideAsync(editor, sessionId, inTime.Id, new { edition = "Collector's Edition" })).StatusCode.ShouldBe(System.Net.HttpStatusCode.OK);

        Catalog.Release();
        await RunJobsAsync();

        var rows = await RowsAsync(sessionId);
        SkippedBy(ReadAs(rows, "ASHEN LANTRN ROW")).ShouldBeNull("the person's row is the card");
        SkippedBy(ReadAs(rows, "ASHEN LANTERN ROW")).ShouldBe("repeat");
        rows.Count(r => SkippedBy(r) is null).ShouldBe(1, "one card for one spine");
    }

    [Fact]
    public async Task A_stronger_late_read_does_not_skip_an_in_time_row_that_was_added_and_one_item_is_added()
    {
        Catalog.Answer("ASHEN LANTRN ROW", Film(Lantern, "f-lantern"));
        Catalog.Answer("ASHEN LANTERN ROW", Film(Lantern, "f-lantern"), held: true);
        var (editor, sessionId, libraryId) = await StartAsync(autoAdd: true);
        using var _1 = editor;
        await IdentifyShelfSnapAsync(editor, sessionId, "shelf_segment", Full("ASHEN LANTRN ROW", "film", "vhs", 1995, 0.3), Full("ASHEN LANTERN ROW", "film", "vhs", 1995, 0.3));
        var inTime = ReadAs(await RowsAsync(sessionId), "ASHEN LANTRN ROW");
        inTime.CreatedItemId.ShouldNotBeNull("the in-time row qualified and was added by itself");

        Catalog.Release();
        await RunJobsAsync();

        var rows = await RowsAsync(sessionId);
        SkippedBy(ReadAs(rows, "ASHEN LANTRN ROW")).ShouldBeNull();
        ReadAs(rows, "ASHEN LANTERN ROW").Decision.ShouldBe(CandidateDecision.Rejected, "the late read is skipped (the release is owned now): one card, one item");
        (await CountItemsAsync(libraryId)).ShouldBe(1, "the item is added once");
    }

    [Fact]
    public async Task With_auto_add_on_a_late_row_the_settle_leaves_out_is_not_added()
    {
        Catalog.Answer(Harbor, HarborFilm);
        Catalog.Answer("ASHEN LANTERN ROW", Book(Lantern, "b-lantern"), held: true);
        var (editor, sessionId, libraryId) = await StartAsync(autoAdd: true);
        using var _1 = editor;
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "shelf_segment", Full("ASHEN LANTERN ROW", "book", "paperback", 2001, 0.3));
        await ServerReadsAsync(editor, sessionId, snap, (Harbor, ShelfItemKind.Film));

        Catalog.Release();
        await RunJobsAsync();

        var row = ReadAs(await RowsAsync(sessionId), "ASHEN LANTERN ROW");
        row.Resolution.ShouldBe(CandidateResolution.Matched, "it would qualify to be added by itself");
        SkippedBy(row).ShouldBe("server_read");
        row.CreatedItemId.ShouldBeNull();
        (await CountItemsAsync(libraryId)).ShouldBe(0);
    }

    [Fact]
    public async Task With_auto_add_on_a_late_row_that_repeats_a_server_row_is_not_added()
    {
        Catalog.Answer(Harbor, HarborFilm);
        Catalog.Answer("QUILL HARBOR TIDS", HarborFilm, held: true);
        var (editor, sessionId, libraryId) = await StartAsync(autoAdd: true);
        using var _1 = editor;
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "shelf_segment", Full("QUILL HARBOR TIDS", "film", "vhs", 1995, 0.3));
        await ServerReadsAsync(editor, sessionId, snap, (Harbor, ShelfItemKind.Film));

        Catalog.Release();
        await RunJobsAsync();

        var rows = await RowsAsync(sessionId);
        var row = ReadAs(rows, "QUILL HARBOR TIDS");
        row.Resolution.ShouldBe(CandidateResolution.Matched);
        SkippedBy(row).ShouldBe("repeat");
        rows.ShouldAllBe(r => r.CreatedItemId == null);
        (await CountItemsAsync(libraryId)).ShouldBe(0);
    }

    [Fact]
    public async Task With_auto_add_on_a_late_row_that_stands_and_qualifies_is_added_once()
    {
        Catalog.Answer(Harbor, HarborFilm);
        Catalog.Answer("ASHEN LANTERN ROW", Film(Lantern, "f-lantern"), held: true);
        var (editor, sessionId, libraryId) = await StartAsync(autoAdd: true);
        using var _1 = editor;
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "shelf_segment", Full("ASHEN LANTERN ROW", "film", "vhs", 1995, 0.3));
        await ServerReadsAsync(editor, sessionId, snap, (Harbor, ShelfItemKind.Film));

        Catalog.Release();
        await RunJobsAsync();

        var row = ReadAs(await RowsAsync(sessionId), "ASHEN LANTERN ROW");
        SkippedBy(row).ShouldBeNull();
        row.CreatedItemId.ShouldNotBeNull();
        (await CountItemsAsync(libraryId)).ShouldBe(1);
    }

    [Fact]
    public async Task A_late_row_on_a_film_snap_whose_first_answer_is_a_book_is_asked_again_as_a_film()
    {
        // Three reads of the snap matched films; the late read names no kind and its first answer is a book.
        string[] others = ["BRASS KEY HARBOR", "SILVER MOTH PARADE", "COPPER LAMP GARDEN"];
        for (var i = 0; i < others.Length; i++)
        {
            Catalog.Answer(others[i], Film(others[i], $"f-other-{i}"));
        }

        Catalog.Answer(Zinnia, ZinniaBook, held: true);
        Catalog.Answer(Zinnia, ZinniaFilm, held: true, whenKind: WorkKind.Film);
        var (editor, sessionId, _) = await StartAsync(autoAdd: false);
        using var _1 = editor;
        object[] reads = [.. others.Select((t, i) => Full(t, null, "vhs", 1995, 0.1 + (i * 0.1))), Boxed(Read(title: Zinnia), 0.8)];
        await IdentifyShelfSnapAsync(editor, sessionId, "shelf_segment", reads);
        var before = await RowsAsync(sessionId);
        before.Where(r => others.Contains(r.VisibleText)).ShouldAllBe(r => r.Resolution == CandidateResolution.Matched, "the film snap's other reads matched");

        Catalog.Release();
        await RunJobsAsync();

        var row = ReadAs(await RowsAsync(sessionId), Zinnia);
        await using var context = Db.CreateContext();
        var best = System.Text.Json.JsonDocument.Parse(row.AlternativesJson!).RootElement[0].GetProperty("releaseId").GetGuid();
        var kind = await (from release in context.Releases.IgnoreQueryFilters()
                          join work in context.Works.IgnoreQueryFilters() on release.WorkId equals work.Id
                          where release.Id == best
                          select work.Kind).SingleAsync();
        kind.ShouldBe(WorkKind.Film, "asked again as a film, as identify would have asked it");
        Catalog.Asked.Count(a => a.Title.StartsWith("zinnia", StringComparison.Ordinal) && a.Kind == WorkKind.Film).ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task A_late_row_leaves_the_rows_it_does_not_change_exactly_as_they_were()
    {
        Catalog.Answer(Harbor, HarborFilm);
        Catalog.Answer("ASHEN LANTERN ROW", Film(Lantern, "f-lantern"), held: true);
        Catalog.Answer(Zinnia, ZinniaFilm, held: true);
        Catalog.Answer(Ember, EmberBook);
        var (editor, sessionId, _) = await StartAsync(autoAdd: false);
        using var _1 = editor;
        var snap = await IdentifyShelfSnapAsync(
            editor, sessionId, "shelf_segment", Boxed(Read(title: "ASHEN LANTERN ROW"), 0.1), Boxed(Read(title: Zinnia), 0.4), Boxed(Read(title: Ember), 0.7));
        await ServerReadsAsync(editor, sessionId, snap, (Harbor, ShelfItemKind.Film));
        Catalog.Release();
        var before = await RowsAsync(sessionId);

        await RunNextJobAsync(); // the first late row only

        var after = await RowsAsync(sessionId);
        ReadAs(after, "ASHEN LANTERN ROW").Resolution.ShouldNotBe(CandidateResolution.Pending);
        ReadAs(after, Zinnia).Resolution.ShouldBe(CandidateResolution.Pending, "its own job has not run");
        foreach (var untouched in new[] { Zinnia, Ember }.Select(t => ReadAs(before, t)))
        {
            ReadAs(after, untouched.VisibleText!).Version.ShouldBe(untouched.Version, $"{untouched.VisibleText} was written");
        }
    }

    [Fact]
    public async Task A_spine_whose_stand_in_row_loses_its_place_to_a_late_read_the_server_left_out_shows_the_servers_read()
    {
        Catalog.Answer("EMBER COPPER LETTRS", EmberBook);
        Catalog.Answer(Ember, EmberBook);
        Catalog.Answer("Quartz Meridian Tales", Film("Quartz Meridian Tales", "f-quartz"), held: true);
        var (editor, sessionId, _) = await StartAsync(autoAdd: false);
        using var _1 = editor;
        var model = Full("Quartz Meridian Tales", "film", "vhs", 1995, 0.3);
        model["unconfirmed"] = true;
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "shelf_segment", Boxed(Read(title: "EMBER COPPER LETTRS"), 0.3), model);
        await ServerReadsAsync(editor, sessionId, snap, (Ember, ShelfItemKind.Book));

        Catalog.Release();
        await RunJobsAsync();

        var rows = await RowsAsync(sessionId);
        SkippedBy(ReadAs(rows, "EMBER COPPER LETTRS")).ShouldBe("place", "the late model read is the stronger of the two at that place");
        SkippedBy(ReadAs(rows, "Quartz Meridian Tales")).ShouldBe("server_read", "a film where the server read only books");
        var server = rows.Single(r => r.Source == CandidateSource.PictureServerModel);
        SkippedBy(server).ShouldBeNull("nothing else stands at that spine: the server's read is the card");
        server.Decision.ShouldBe(CandidateDecision.Undecided);
        server.BoxX.ShouldBe(0.3, "it takes the place of the row it stood behind");
        AssertEveryServerReadIsStoodFor(rows);
    }

    [Fact]
    public async Task A_folded_read_of_an_owned_release_is_counted_once()
    {
        Catalog.Answer(Harbor, HarborFilm);
        Catalog.Answer("QUILL HARBOR TIDS", HarborFilm);
        var (editor, sessionId, libraryId) = await StartAsync(autoAdd: true);
        using var _1 = editor;
        await IdentifyShelfSnapAsync(editor, sessionId, "shelf_segment", Full("QUILL HARBOR TIDS", "film", "vhs", 1995, 0.3)); // added by itself: the library owns it now
        (await CountItemsAsync(libraryId)).ShouldBe(1);
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "shelf_segment", Full("QUILL HARBOR TIDS", "film", "vhs", 1995, 0.3));
        await ServerReadsAsync(editor, sessionId, snap, (Harbor, ShelfItemKind.Film));
        var rows = await RowsAsync(sessionId);
        SkippedBy(rows.Single(r => r.Source == CandidateSource.PictureServerModel)).ShouldBe("repeat", "the server's read is folded into the phone row of the second snap");

        var counters = (await GetSessionAsync(editor, sessionId)).GetProperty("counters");

        counters.GetProperty("captured").GetInt32().ShouldBe(2, "the two phone rows; the folded read is no candidate of its own");
        counters.GetProperty("owned").GetInt32().ShouldBe(1);
        counters.GetProperty("skipped").GetInt32().ShouldBe(0);
    }

    [Fact]
    public async Task A_stronger_late_read_of_another_release_at_the_place_of_an_added_row_is_the_one_skipped()
    {
        Catalog.Answer("ASHEN LANTRN ROW", Film(Lantern, "f-lantern"));
        Catalog.Answer("Quartz Meridian Tales", Film("Quartz Meridian Tales", "f-quartz"), held: true);
        var (editor, sessionId, libraryId) = await StartAsync(autoAdd: true);
        using var _1 = editor;
        var model = Full("Quartz Meridian Tales", "film", "vhs", 1995, 0.3);
        model["unconfirmed"] = true;
        await IdentifyShelfSnapAsync(editor, sessionId, "shelf_segment", Full("ASHEN LANTRN ROW", "film", "vhs", 1995, 0.3), model);
        ReadAs(await RowsAsync(sessionId), "ASHEN LANTRN ROW").CreatedItemId.ShouldNotBeNull("the in-time row was added by itself");

        Catalog.Release();
        await RunJobsAsync();

        var rows = await RowsAsync(sessionId);
        SkippedBy(ReadAs(rows, "ASHEN LANTRN ROW")).ShouldBeNull("the row that became an item is the card");
        SkippedBy(ReadAs(rows, "Quartz Meridian Tales")).ShouldBe("place", "the late read cannot take the place of a row that was added");
        (await CountItemsAsync(libraryId)).ShouldBe(1);
    }

    [Fact]
    public async Task A_late_read_stands_when_the_person_rejected_the_row_that_held_its_place_while_it_was_pending()
    {
        Catalog.Answer("ASHEN LANTRN ROW", Film(Lantern, "f-lantern"));
        Catalog.Answer("ASHEN LANTERN ROW", Film(Lantern, "f-lantern"), held: true);
        var (editor, sessionId, _) = await StartAsync(autoAdd: false);
        using var _1 = editor;
        await IdentifyShelfSnapAsync(editor, sessionId, "shelf_segment", Boxed(Read(title: "ASHEN LANTRN ROW"), 0.3), Boxed(Read(title: "ASHEN LANTERN ROW"), 0.3));
        var inTime = ReadAs(await RowsAsync(sessionId), "ASHEN LANTRN ROW");
        (await DecideAsync(editor, sessionId, inTime.Id, new { decision = "rejected" })).StatusCode.ShouldBe(System.Net.HttpStatusCode.OK);

        Catalog.Release();
        await RunJobsAsync();

        var rows = await RowsAsync(sessionId);
        SkippedBy(ReadAs(rows, "ASHEN LANTERN ROW")).ShouldBeNull("a row the person rejected holds no place: the late read is the card");
        ReadAs(rows, "ASHEN LANTRN ROW").Decision.ShouldBe(CandidateDecision.Rejected, "the person's rejection stays");
        SkippedBy(ReadAs(rows, "ASHEN LANTRN ROW")).ShouldBeNull("it is still the person's rejection, not the server's skip");
    }

    [Fact]
    public async Task A_folded_server_read_restored_by_a_late_row_does_not_take_a_box_a_standing_row_holds()
    {
        Catalog.Answer("EMBER COPPER LETTRS", EmberBook);
        Catalog.Answer(Ember, EmberBook);
        Catalog.Answer("Quartz Meridian Tales", Film("Quartz Meridian Tales", "f-quartz"), held: true);
        var (editor, sessionId, _) = await StartAsync(autoAdd: false);
        using var _1 = editor;
        var model = Full("Quartz Meridian Tales", "film", "vhs", 1995, 0.3);
        model["unconfirmed"] = true;
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "shelf_segment", Boxed(Read(title: "EMBER COPPER LETTRS"), 0.3), model);
        await ServerReadsAsync(editor, sessionId, snap, (Ember, ShelfItemKind.Book));
        var pending = ReadAs(await RowsAsync(sessionId), "Quartz Meridian Tales");
        (await DecideAsync(editor, sessionId, pending.Id, new { edition = "Collector's Edition" })).StatusCode.ShouldBe(System.Net.HttpStatusCode.OK);

        Catalog.Release();
        await RunJobsAsync();

        var rows = await RowsAsync(sessionId);
        SkippedBy(ReadAs(rows, "Quartz Meridian Tales")).ShouldBeNull("the person's edit keeps the model read, and it wins the place");
        SkippedBy(ReadAs(rows, "EMBER COPPER LETTRS")).ShouldBe("place");
        var server = rows.Single(r => r.Source == CandidateSource.PictureServerModel);
        SkippedBy(server).ShouldBeNull("the server's read is still stood for");
        server.BoxX.ShouldBeNull("the box is held by a row that stands: two cards never light one spine");
        AssertEveryServerReadIsStoodFor(rows);
    }

    [Fact]
    public async Task A_folded_server_read_the_person_put_back_and_rejected_again_stays_rejected_after_a_late_settle()
    {
        Catalog.Answer("EMBER COPPER LETTRS", EmberBook);
        Catalog.Answer(Ember, EmberBook);
        Catalog.Answer("Quartz Meridian Tales", Film("Quartz Meridian Tales", "f-quartz"), held: true);
        var (editor, sessionId, _) = await StartAsync(autoAdd: false);
        using var _1 = editor;
        var model = Full("Quartz Meridian Tales", "film", "vhs", 1995, 0.3);
        model["unconfirmed"] = true;
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "shelf_segment", Boxed(Read(title: "EMBER COPPER LETTRS"), 0.3), model);
        await ServerReadsAsync(editor, sessionId, snap, (Ember, ShelfItemKind.Book));
        var folded = (await RowsAsync(sessionId)).Single(r => r.Source == CandidateSource.PictureServerModel);
        SkippedBy(folded).ShouldBe("repeat", "the server's read is folded into the phone row that stands in for it");
        (await DecideAsync(editor, sessionId, folded.Id, new { decision = "undecided" })).StatusCode.ShouldBe(System.Net.HttpStatusCode.OK);
        (await DecideAsync(editor, sessionId, folded.Id, new { decision = "rejected" })).StatusCode.ShouldBe(System.Net.HttpStatusCode.OK);

        Catalog.Release();
        await RunJobsAsync();

        var rows = await RowsAsync(sessionId);
        SkippedBy(ReadAs(rows, "EMBER COPPER LETTRS")).ShouldBe("place", "the late model read took the place of the row that stood in");
        var after = rows.Single(r => r.Source == CandidateSource.PictureServerModel);
        after.Decision.ShouldBe(CandidateDecision.Rejected, "the person rejected it: a late settle never puts it back");
        after.BoxX.ShouldBeNull();
    }

    [Fact]
    public async Task The_event_feeds_counters_leave_a_folded_server_read_out_like_the_session_does()
    {
        Catalog.Answer(Harbor, HarborFilm);
        Catalog.Answer("QUILL HARBOR TIDS", HarborFilm);
        var (editor, sessionId, libraryId) = await StartAsync(autoAdd: true);
        using var _1 = editor;
        await IdentifyShelfSnapAsync(editor, sessionId, "shelf_segment", Full("QUILL HARBOR TIDS", "film", "vhs", 1995, 0.3)); // added by itself: the library owns it now
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "shelf_segment", Full("QUILL HARBOR TIDS", "film", "vhs", 1995, 0.3));
        await ServerReadsAsync(editor, sessionId, snap, (Harbor, ShelfItemKind.Film));
        SkippedBy((await RowsAsync(sessionId)).Single(r => r.Source == CandidateSource.PictureServerModel)).ShouldBe("repeat");

        await using var events = await SseClient.ConnectAsync(editor, SessionUrl(sessionId) + "/events");
        var counters = (await events.ReadUntilAsync("session.counters")).Last().Data!.Value.GetProperty("counters");

        counters.GetProperty("captured").GetInt32().ShouldBe(2, "the two phone rows; the folded read is no candidate of its own");
        counters.GetProperty("owned").GetInt32().ShouldBe(1);
        counters.GetProperty("skipped").GetInt32().ShouldBe(0, "a folded read is not a skip the person sees");
        (await CountItemsAsync(libraryId)).ShouldBe(1);
    }

    /// <summary>The most provider requests the job makes for one late row, worst case: a kindless read whose first answer is of another kind than its snap's, asked again as the snap's kind.</summary>
    private const int ProviderRequestCeilingPerLateRow = 2; // the read as it is, then once more as the snap's kind

    [Fact]
    public async Task One_late_row_makes_no_more_provider_requests_than_the_ceiling_in_the_worst_case()
    {
        string[] others = ["BRASS KEY HARBOR", "SILVER MOTH PARADE", "COPPER LAMP GARDEN"];
        for (var i = 0; i < others.Length; i++)
        {
            Catalog.Answer(others[i], Film(others[i], $"f-other-{i}"));
        }

        Catalog.Answer(Zinnia, ZinniaBook, held: true);
        Catalog.Answer(Zinnia, ZinniaFilm, held: true, whenKind: WorkKind.Film);
        var (editor, sessionId, _) = await StartAsync(autoAdd: false);
        using var _1 = editor;
        object[] reads = [.. others.Select((t, i) => Full(t, null, "vhs", 1995, 0.1 + (i * 0.1))), Boxed(Read(title: Zinnia), 0.8)];
        await IdentifyShelfSnapAsync(editor, sessionId, "shelf_segment", reads);
        var before = Catalog.Asked.Count;

        Catalog.Release();
        await RunJobsAsync();

        var asks = Catalog.Asked.Skip(before).Count(a => a.Title.StartsWith("zinnia", StringComparison.Ordinal));
        asks.ShouldBeLessThanOrEqualTo(ProviderRequestCeilingPerLateRow, "provider requests one late row's job made: " + string.Join(", ", Catalog.Asked.Skip(before).Select(a => a.Title + "/" + a.Kind)));
    }

    private async Task<List<ScanCandidate>> TwoCopiesOfOneTapeAsync(bool lateAnswers)
    {
        // Two spines, far apart, both read as the same film; the server read the film once: one card is the server's read, the other a second copy.
        Catalog.Answer(Harbor, HarborFilm, held: lateAnswers);
        Catalog.Answer("QUILL HARBOR TIDS", HarborFilm, held: lateAnswers);
        var (editor, sessionId, _) = await StartAsync(autoAdd: false);
        using var _1 = editor;
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "shelf_segment", Boxed(Read(title: Harbor), 0.2), Boxed(Read(title: "QUILL HARBOR TIDS"), 0.6));
        await ServerReadsAsync(editor, sessionId, snap, (Harbor, ShelfItemKind.Film));
        // One answer at a time: the first row to answer is judged before the second has answered.
        Catalog.Open(Harbor);
        await RunJobsAsync();
        Catalog.Open("QUILL HARBOR TIDS");
        await RunJobsAsync();
        return await RowsAsync(sessionId);
    }

    private static List<double?> Cards(List<ScanCandidate> rows) =>
        [.. rows.Where(r => SkippedBy(r) is null).Select(r => r.BoxX).OrderBy(x => x)];

    [Fact]
    public async Task Two_copies_of_one_tape_read_late_end_as_two_cards_like_two_copies_read_in_time()
    {
        var inTime = await TwoCopiesOfOneTapeAsync(lateAnswers: false);
        var late = await TwoCopiesOfOneTapeAsync(lateAnswers: true);

        Cards(inTime).ShouldBe([0.2, 0.6], "two spines, two cards, one box each");
        Cards(late).ShouldBe(Cards(inTime), "the order the answers came in makes no difference: the second copy is not lost");
    }
}
