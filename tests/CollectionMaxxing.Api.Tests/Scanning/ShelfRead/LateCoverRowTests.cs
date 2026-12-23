using System.Net;
using CollectionMaxxing.Api.Tests.Support;
using CollectionMaxxing.Application.Catalog.Providers;
using CollectionMaxxing.Application.Jobs;
using CollectionMaxxing.Application.Scanning.Identify;
using CollectionMaxxing.Application.ShelfReading;
using CollectionMaxxing.Domain.Catalog;
using CollectionMaxxing.Domain.Libraries;
using CollectionMaxxing.Domain.Scanning;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CollectionMaxxing.Api.Tests.Scanning.ShelfRead;

// A row of a cover snap the catalogue answers later, in the resolve job, ends as it would have had it been answered inside the request.
// Made-up titles; real Postgres; a fake reader and a scripted catalogue.
public class LateCoverRowTests(ApiFixture api) : LateShelfRowTestBase(api)
{
    private const string Harbor = "Quill Harbor Tides";
    private const string Lantern = "Ashen Lantern Row";
    private const string Smudge = "QUIL HRBR";

    /// <summary>The title read whole, as the cover prints it: a sure match, where <see cref="Smudge"/> names the release but cannot settle on it.</summary>
    private const string Near = "QUILL HARBOR TIDES";

    private static readonly ProviderRelease HarborFilm = Film(Harbor, "f-harbor");
    private static readonly ProviderRelease LanternFilm = Film(Lantern, "f-lantern");

    private async Task<(HttpClient Editor, Guid SessionId)> ReadCoverAsync(string serverTitle, params Dictionary<string, object?>[] phoneReads)
    {
        var (editor, sessionId) = await ArrangeAsync();
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "single_cover", [.. phoneReads]);
        Reader.Cover = _ => new([new ShelfReadItem(serverTitle, string.Empty, ShelfItemKind.Film)], ShelfReadStatus.Ok);
        (await ReadShelfAsync(editor, sessionId, snap)).StatusCode.ShouldBe(HttpStatusCode.OK);
        return (editor, sessionId);
    }

    /// <summary>The rows that show as cards: none the server skipped and none the person rejected.</summary>
    private static List<ScanCandidate> Cards(List<ScanCandidate> rows) => [.. rows.Where(r => SkippedBy(r) is null && r.Decision != CandidateDecision.Rejected)];

    private static ScanCandidate Server(List<ScanCandidate> rows) => rows.Single(r => r.Source == CandidateSource.PictureServerModel);

    [Fact]
    public async Task A_phone_row_pending_at_the_read_that_answers_with_another_release_becomes_a_server_skip()
    {
        Catalog.Answer(Harbor, HarborFilm);
        Catalog.Answer(Lantern, LanternFilm, held: true);
        var (editor, sessionId) = await ReadCoverAsync(Harbor, Read(title: Lantern, kind: "film"));
        using var _ = editor;

        Catalog.Release();
        await RunJobsAsync();

        var rows = await RowsAsync(sessionId);
        SkippedBy(ReadAs(rows, Lantern)).ShouldBe("server_read");
        SkippedBy(Server(rows)).ShouldBeNull();
    }

    [Fact]
    public async Task A_server_row_that_answers_late_with_a_release_skips_the_phones_weaker_row()
    {
        Catalog.Answer(Harbor, HarborFilm, held: true);
        Catalog.Answer(Lantern, LanternFilm);
        var (editor, sessionId) = await ReadCoverAsync(Harbor, Read(title: Lantern, kind: "film"));
        using var _ = editor;
        Server(await RowsAsync(sessionId)).Resolution.ShouldBe(CandidateResolution.Pending);

        Catalog.Release();
        await RunJobsAsync();

        var rows = await RowsAsync(sessionId);
        SkippedBy(ReadAs(rows, Lantern)).ShouldBe("server_read");
        var server = Server(rows);
        SkippedBy(server).ShouldBeNull();
        server.Tier.ShouldBe(ScanTier.T2);
        server.CreatedItemId.ShouldBeNull();
    }

    [Fact]
    public async Task A_server_row_that_answers_late_with_a_release_one_phone_row_shows_still_skips_the_others()
    {
        Catalog.Answer(Harbor, HarborFilm, held: true);
        Catalog.Answer(Lantern, LanternFilm);
        Catalog.Answer(Near, HarborFilm, held: true);
        var (editor, sessionId) = await ReadCoverAsync(Harbor, Read(title: Near, kind: "film"), Read(title: Lantern, kind: "film"));
        using var _ = editor;

        // The phone's row answers first, while the server's row is still being looked up.
        var rows = await RowsAsync(sessionId);
        var server = Server(rows).Id;
        var near = ReadAs(rows, Near).Id;
        await SetRunAfterAsync(server, "2100-01-01");
        Catalog.Open(Near);
        await RunJobsAsync();
        Server(await RowsAsync(sessionId)).Resolution.ShouldBe(CandidateResolution.Pending);
        ReadAs(await RowsAsync(sessionId), Near).Id.ShouldBe(near);

        Catalog.Release();
        await SetRunAfterAsync(server, "2000-01-01");
        await RunJobsAsync();

        rows = await RowsAsync(sessionId);
        SkippedBy(ReadAs(rows, Near)).ShouldBeNull("it shows the server's release, so it is the card");
        SkippedBy(ReadAs(rows, Lantern)).ShouldBe("server_read");
        SkippedBy(Server(rows)).ShouldBe("repeat");
    }

    private static readonly ProviderRelease CodedGame = new()
    {
        Provider = "tmdb",
        ExternalId = "g-clay-fighter",
        Title = "Clay Fighter",
        Kind = WorkKind.Game,
        Year = 1993,
    };

    private static Dictionary<string, object?> CodedRead()
    {
        var read = Read(title: "Wrangler's 2", platform: "SUPER NINTENDO");
        read["productCode"] = "SNS-8C-USA"; // Clay Fighter in the bundled serial table
        return read;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_code_identified_row_keeps_the_card_when_it_or_the_server_row_answers_late(bool codeRowIsLate)
    {
        Catalog.Answer("Clay Fighter", CodedGame, held: codeRowIsLate);
        Catalog.Answer(Harbor, HarborFilm, held: !codeRowIsLate);
        var (editor, sessionId) = await ReadCoverAsync(Harbor, CodedRead());
        using var _ = editor;

        Catalog.Release();
        await RunJobsAsync();

        var rows = await RowsAsync(sessionId);
        var coded = rows.Single(r => r.Source != CandidateSource.PictureServerModel);
        coded.Resolution.ShouldBe(CandidateResolution.Matched);
        SkippedBy(coded).ShouldBeNull();
        SkippedBy(Server(rows)).ShouldBe("repeat");
    }

    [Fact]
    public async Task A_person_who_accepts_the_server_row_before_the_coded_row_answers_gets_one_item_never_two()
    {
        Catalog.Answer("Clay Fighter", CodedGame, held: true);
        Catalog.Answer(Harbor, HarborFilm);
        var library = await CreateLibraryAsync();
        using var editor = As(library, LibraryRole.Editor);
        var sessionId = await StartSessionAsync(editor, library.Id, new { autoCommitTiers = new[] { "T0", "T1" } });
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "single_cover", CodedRead());
        Reader.Cover = _ => new([new ShelfReadItem(Harbor, string.Empty, ShelfItemKind.Film)], ShelfReadStatus.Ok);
        (await ReadShelfAsync(editor, sessionId, snap)).StatusCode.ShouldBe(HttpStatusCode.OK);
        var server = Server(await RowsAsync(sessionId));
        (await DecideAsync(editor, sessionId, server.Id, new { decision = "accepted" })).StatusCode.ShouldBe(HttpStatusCode.OK);

        Catalog.Release();
        await RunJobsAsync();

        var rows = await RowsAsync(sessionId);
        Cards(rows).ShouldHaveSingleItem().Id.ShouldBe(server.Id);
        rows.Count(r => r.CreatedItemId is not null).ShouldBe(0, "the coded row is not added beside the person's row");
    }

    [Fact]
    public async Task An_owned_server_release_and_a_phone_row_that_answers_late_with_it_are_one_card()
    {
        var library = await CreateLibraryAsync();
        await OwnAsync(library, Harbor, code: null, format: ReleaseFormat.Vhs, kind: WorkKind.Film, year: 1995);
        Catalog.Answer(Smudge, HarborFilm, held: true);
        using var editor = As(library, LibraryRole.Editor);
        var sessionId = await StartSessionWithoutAutoCommitAsync(editor, library.Id);
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "single_cover", Read(title: Smudge, kind: "film"));
        Reader.Cover = _ => new([new ShelfReadItem(Harbor, string.Empty, ShelfItemKind.Film)], ShelfReadStatus.Ok);
        (await ReadShelfAsync(editor, sessionId, snap)).StatusCode.ShouldBe(HttpStatusCode.OK);

        Catalog.Release();
        await RunJobsAsync();

        var rows = await RowsAsync(sessionId);
        SkippedBy(ReadAs(rows, Smudge)).ShouldBe("server_read", "an unsure read does not turn the owned card into an undecided one");
        var server = Server(rows);
        SkippedBy(server).ShouldBeNull();
        server.AlreadyOwnedCount.ShouldBe(1);
        Cards(rows).ShouldBeEmpty("the one card says the library has it");
    }

    [Fact]
    public async Task A_server_row_that_gives_up_beside_a_matched_phone_row_is_one_card()
    {
        Catalog.Answer(Lantern, LanternFilm);
        Catalog.Hold(Harbor); // never let go: the job gives up
        var (editor, sessionId) = await ReadCoverAsync(Harbor, Read(title: Lantern, kind: "film"));
        using var _ = editor;

        await RunJobsAsync();

        var rows = await RowsAsync(sessionId);
        Cards(rows).ShouldHaveSingleItem().Source.ShouldNotBe(CandidateSource.PictureServerModel);
    }

    [Fact]
    public async Task A_phone_row_that_gives_up_after_the_server_named_a_release_is_one_card()
    {
        Catalog.Answer(Harbor, HarborFilm);
        Catalog.Hold(Lantern); // never let go: the job gives up
        var (editor, sessionId) = await ReadCoverAsync(Harbor, Read(title: Lantern, kind: "film"));
        using var _ = editor;

        await RunJobsAsync();

        var rows = await RowsAsync(sessionId);
        Cards(rows).ShouldHaveSingleItem().Source.ShouldBe(CandidateSource.PictureServerModel);
    }

    [Fact]
    public async Task A_cover_row_whose_job_fails_for_good_leaves_one_card()
    {
        Catalog.Answer(Harbor, HarborFilm);
        Catalog.Hold(Lantern);
        var (editor, sessionId) = await ReadCoverAsync(Harbor, Read(title: Lantern, kind: "film"));
        using var _ = editor;
        var phone = ReadAs(await RowsAsync(sessionId), Lantern);
        phone.Resolution.ShouldBe(CandidateResolution.Pending);

        using (var scope = Factory.Services.CreateScope())
        {
            var job = new IdentifyItems.ResolveJob(phone.LibraryId, sessionId, phone.Id, Guid.NewGuid());
            var handler = scope.ServiceProvider.GetRequiredService<ResolvePendingIdentify>();
            await handler.OnFailedForGoodAsync(job, "boom", CancellationToken.None);
        }

        var rows = await RowsAsync(sessionId);
        ReadAs(rows, Lantern).Resolution.ShouldBe(CandidateResolution.Error);
        Cards(rows).ShouldHaveSingleItem().Source.ShouldBe(CandidateSource.PictureServerModel);
    }

    [Fact]
    public async Task Four_unfound_phone_reads_leave_the_servers_title_as_the_card()
    {
        var reads = new[] { "Vrel One", "Vrel Two", "Vrel Three", "Vrel Four" };
        foreach (var read in reads)
        {
            Catalog.Hold(read);
        }

        var (editor, sessionId) = await ReadCoverAsync("Zzz Unknown", [.. reads.Select(r => Read(title: r, kind: "film"))]);
        using var _ = editor;

        Catalog.Release();
        await RunJobsAsync();

        var rows = await RowsAsync(sessionId);
        Cards(rows).ShouldHaveSingleItem().Source.ShouldBe(CandidateSource.PictureServerModel);
    }

    private async Task SetRunAfterAsync(Guid candidateId, string day)
    {
        await using var context = Db.CreateContext();
        var like = $"%{candidateId}%";
        var when = DateTimeOffset.Parse(day + "T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        await context.Database.ExecuteSqlInterpolatedAsync($"UPDATE jobs SET run_after = {when} WHERE status = 'pending' AND payload::text ILIKE {like}");
    }

    [Theory]
    [InlineData(Near, Lantern, Harbor)]
    [InlineData(Harbor, Near, Lantern)]
    [InlineData(Lantern, Harbor, Near)]
    public async Task The_cards_do_not_depend_on_which_lookup_answers_first(string first, string second, string last)
    {
        Catalog.Answer(Harbor, HarborFilm, held: true);
        Catalog.Answer(Lantern, LanternFilm, held: true);
        Catalog.Answer(Near, HarborFilm, held: true);
        var (editor, sessionId) = await ReadCoverAsync(Harbor, Read(title: Near, kind: "film"), Read(title: Lantern, kind: "film"));
        using var _ = editor;

        // One lookup at a time: only the job of the title just let go is due (a job whose title is still held would give up).
        var rows = await RowsAsync(sessionId);
        var ids = new Dictionary<string, Guid>
        {
            [Harbor] = Server(rows).Id,
            [Lantern] = ReadAs(rows, Lantern).Id,
            [Near] = ReadAs(rows, Near).Id,
        };
        foreach (var id in ids.Values)
        {
            await SetRunAfterAsync(id, "2100-01-01");
        }

        foreach (var title in new[] { first, second, last })
        {
            Catalog.Open(title);
            await SetRunAfterAsync(ids[title], "2000-01-01");
            await RunJobsAsync();
        }

        rows = await RowsAsync(sessionId);
        rows.ShouldAllBe(r => r.Resolution != CandidateResolution.Pending);
        Cards(rows).ShouldHaveSingleItem().VisibleText.ShouldBe(Near, "the phone row of the server's release is the card");
    }

    [Fact]
    public async Task A_server_row_that_answers_late_with_nothing_is_put_away_and_the_phones_row_stands()
    {
        Catalog.Hold(Harbor);
        Catalog.Answer(Lantern, LanternFilm);
        var (editor, sessionId) = await ReadCoverAsync(Harbor, Read(title: Lantern, kind: "film"));
        using var _ = editor;

        Catalog.Release();
        await RunJobsAsync();

        var rows = await RowsAsync(sessionId);
        SkippedBy(ReadAs(rows, Lantern)).ShouldBeNull();
        SkippedBy(Server(rows)).ShouldBe("repeat");
    }

    [Fact]
    public async Task A_phone_row_pending_at_a_read_that_found_nothing_stands_when_it_answers()
    {
        Catalog.Answer(Smudge, HarborFilm, held: true);
        var (editor, sessionId) = await ReadCoverAsync("Zzz Unknown", Read(title: Smudge, kind: "film"));
        using var _ = editor;

        Catalog.Release();
        await RunJobsAsync();

        var rows = await RowsAsync(sessionId);
        SkippedBy(ReadAs(rows, Smudge)).ShouldBeNull();
        SkippedBy(Server(rows)).ShouldBe("repeat");
    }
}
