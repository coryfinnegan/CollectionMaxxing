using System.Net;
using CollectionMaxxing.Api.Tests.Support;
using CollectionMaxxing.Application.Catalog.Providers;
using CollectionMaxxing.Application.ShelfReading;
using CollectionMaxxing.Domain.Catalog;
using CollectionMaxxing.Domain.Scanning;

namespace CollectionMaxxing.Api.Tests.Scanning.ShelfRead;

// A row of a cover snap the catalogue answers later, in the resolve job, ends as it would have had it been answered inside the request.
// Made-up titles; real Postgres; a fake reader and a scripted catalogue.
public class LateCoverRowTests(ApiFixture api) : LateShelfRowTestBase(api)
{
    private const string Harbor = "Quill Harbor Tides";
    private const string Lantern = "Ashen Lantern Row";
    private const string Smudge = "QUIL HRBR";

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
        Catalog.Answer(Smudge, HarborFilm);
        var (editor, sessionId) = await ReadCoverAsync(Harbor, Read(title: Smudge, kind: "film"), Read(title: Lantern, kind: "film"));
        using var _ = editor;

        Catalog.Release();
        await RunJobsAsync();

        var rows = await RowsAsync(sessionId);
        SkippedBy(ReadAs(rows, Smudge)).ShouldBeNull("it shows the server's release, so it is the card");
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
