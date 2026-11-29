using CollectionMaxxing.Api.Tests.Support;
using CollectionMaxxing.Application.Catalog.Providers;
using CollectionMaxxing.Application.ShelfReading;
using CollectionMaxxing.Domain.Scanning;
using Microsoft.EntityFrameworkCore;

namespace CollectionMaxxing.Api.Tests.Scanning.ShelfRead;

// Review of #904: a folded read is brought back by the restore unless the row the settle paired with it stands, and the guards of the late server path
// (what a person did is never changed, a held place is never lent) each have a test.
public class LateServerRowGuardsTests(ApiFixture api) : LateShelfRowTestBase(api)
{
    private const string Ember = "Ember Copper Letters";
    private const string Ladders = "Ember Copper Ladders";
    private const string Quartz = "Quartz Meridian Tales";

    private static ProviderRelease CookBook(string title, string id, int year, params string[] creators) =>
        Book(title, id) with { Year = year, Creators = creators };

    private static Dictionary<string, object?> VisionRead(string title, double x) => Boxed(Read(title: title, kind: "book"), x);

    private async Task<(HttpClient Editor, Guid SessionId)> ReadAsync(Dictionary<string, object?>[] phone, params string[] server)
    {
        var (editor, sessionId) = await ArrangeAsync();
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "shelf_segment", [.. phone]);
        Reader.Answer = _ => new([.. server.Select(title => new ShelfReadItem(title, string.Empty, ShelfItemKind.Book))], ShelfReadStatus.Ok);
        (await ReadShelfAsync(editor, sessionId, snap)).StatusCode.ShouldBe(System.Net.HttpStatusCode.OK);
        return (editor, sessionId);
    }

    private async Task SetRunAfterAsync(IEnumerable<Guid> candidateIds, string when)
    {
        await using var context = Db.CreateContext();
        foreach (var id in candidateIds)
        {
            var like = $"%{id}%";
            await context.Database.ExecuteSqlInterpolatedAsync($"UPDATE jobs SET run_after = {DateTimeOffset.Parse(when + "T00:00:00Z")} WHERE status = 'pending' AND payload::text ILIKE {like}");
        }
    }

    /// <summary>Lets these reads answer one at a time, in this order, running only the job of the one just let go.</summary>
    private async Task AnswerInOrderAsync(List<ScanCandidate> rows, params (string Title, CandidateSource Source)[] order)
    {
        Guid IdOf((string Title, CandidateSource Source) key) => rows.Single(r => r.VisibleText == key.Title && (r.Source == CandidateSource.PictureServerModel) == (key.Source == CandidateSource.PictureServerModel)).Id;
        await SetRunAfterAsync(order.Select(IdOf), "2100-01-01");
        foreach (var key in order)
        {
            Catalog.Open(key.Title);
            await SetRunAfterAsync([IdOf(key)], "2000-01-01");
            await RunJobsAsync();
        }
    }

    [Fact]
    public async Task A_folded_read_is_brought_back_when_the_row_that_stood_in_for_it_loses_its_place_even_beside_a_standing_row_that_looks_like_it()
    {
        // Two server reads, Ember and Ember's near namesake: each is folded into its own Vision row. A late, stronger model read then wins Ember's place.
        Catalog.Answer("EMBER COPPER LETTRS", CookBook(Ember, "b-ember", 2001));
        Catalog.Answer("EMBER COPPER LADDERS", CookBook(Ladders, "b-ladders", 2001));
        Catalog.Answer(Ember, CookBook(Ember, "b-ember", 2001));
        Catalog.Answer(Ladders, CookBook(Ladders, "b-ladders", 2001));
        Catalog.Answer(Quartz, Film(Quartz, "f-quartz"), held: true);
        var model = Boxed(Read(title: Quartz, kind: "film"), 0.1);
        model["unconfirmed"] = true;
        var (editor, sessionId) = await ReadAsync([VisionRead("EMBER COPPER LETTRS", 0.1), VisionRead("EMBER COPPER LADDERS", 0.5), model], Ember, Ladders);
        using var _1 = editor;

        Catalog.Release();
        await RunJobsAsync();

        var rows = await RowsAsync(sessionId);
        SkippedBy(ReadAs(rows, "EMBER COPPER LETTRS")).ShouldBe("place", "the late model read took Ember's place");
        var cards = rows.Where(r => SkippedBy(r) is null && r.Decision != CandidateDecision.Rejected && r.Resolution != CandidateResolution.Pending).ToList();
        cards.Count(r => r.VisibleText is Ember or "EMBER COPPER LETTRS").ShouldBe(1, "Ember keeps a card: its folded read is brought back");
        cards.Count(r => r.VisibleText is Ladders or "EMBER COPPER LADDERS").ShouldBe(1);
        AssertEveryServerReadIsStoodFor(rows);
    }
}
