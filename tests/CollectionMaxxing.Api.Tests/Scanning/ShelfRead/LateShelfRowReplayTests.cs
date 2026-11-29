using CollectionMaxxing.Api.Tests.Support;
using CollectionMaxxing.Application.Catalog.Providers;
using CollectionMaxxing.Application.Evals;
using CollectionMaxxing.Application.Scanning.Identify;
using CollectionMaxxing.Application.ShelfReading;
using CollectionMaxxing.Domain.Catalog;
using CollectionMaxxing.Domain.Catalog.Matching;
using CollectionMaxxing.Domain.Common;
using CollectionMaxxing.Domain.Scanning;
using Microsoft.EntityFrameworkCore;

namespace CollectionMaxxing.Api.Tests.Scanning.ShelfRead;

// The replay of #871: one real shelf of 16 VHS tapes (build 175, 2026-11-29), its reads and answers as the issue lists them, with the catalogue slower
// than identify's budget so that most phone rows are Pending when the server's read lands. Review used to walk 33 rows for it; the rule the eval scores
// (EvalCombination.OfServerRead) gives about 17. Once the job has answered every row the app must show what the eval shows for the same finished answers.
// Where the reads sat is not in the issue, so each tape is given a place of its own, and a read of the phone's model shares the place of the Vision
// read of its tape. The titles are the real ones from the issue (they are a shelf of films, not the owner's library).
public class LateShelfRowReplayTests(ApiFixture api) : LateShelfRowTestBase(api)
{
    private sealed record Tape(string ReadAs, string? Release, WorkKind Kind, double X);

    private int _next;

    private ProviderRelease MakeRelease(string title, WorkKind kind)
    {
        _next++;
        return kind == WorkKind.Book
            ? Book(title, $"b-{_next}-{title}")
            : Film(title, $"f-{_next}-{title}") with { Kind = kind };
    }

    private readonly Dictionary<(string Title, WorkKind Kind), ProviderRelease> _releases = [];

    private ProviderRelease Known(string title, WorkKind kind)
    {
        if (!_releases.TryGetValue((title, kind), out var release))
        {
            _releases[(title, kind)] = release = MakeRelease(title, kind);
        }

        return release;
    }

    [Fact]
    public async Task A_snap_whose_phone_rows_answer_after_the_server_read_shows_the_rows_the_eval_shows_for_the_same_answers()
    {
        // Vision's reads, in order, as read -> first match; four found nothing. Each has a place of its own, and tape 13 and tape 1 also carry a model read.
        (string ReadAs, string? Best, WorkKind Kind)[] vision =
        [
            ("CAlS &DOGS", "Kids & Dogs", WorkKind.Book),
            ("HÜNCHBACK® NOTRE DAME", "The Hunchback of Notre Dame", WorkKind.Film),
            ("VALT DiSNEY HOME VIDEOP", "Walt Disney: Conversations", WorkKind.Book),
            ("Aladdin", "Aladdin", WorkKind.Film),
            ("FIEVEL GOES WEST", "Fievel goes west: an American tail [video].", WorkKind.Book),
            ("A AMDRICAN IAIT,", "The American", WorkKind.Book),
            ("Cals Don't Dance", "Cats Don't Dance", WorkKind.Film),
            ("(ALT DiSNEY", "Walt Disney: Conversations", WorkKind.Book),
            ("WALT DiSNEp", "Walt Disney", WorkKind.Book),
            ("WALI DISNERS FANTASIA", "Walt Disney: Conversations", WorkKind.Book),
            ("DM RETURN & JAFAR", "The Return of Jafar", WorkKind.Book),
            ("LION KING", "The Lion King", WorkKind.Film),
            ("DOCAHONTAS", "Pocahontas", WorkKind.Film),
            ("WALT DiSNEY", "Walt Disney", WorkKind.Tv),
            ("Adventures in Slumberland", "Adventures In Slumberland", WorkKind.Book),
            ("VAIT DiSNEY Home Video", "HOME VIDEO", WorkKind.Film),
            ("XQZV KLMW", null, WorkKind.Other),
            ("PRTL BNDK", null, WorkKind.Other),
            ("ZZZK QRRV", null, WorkKind.Other),
            ("HJKL MNBV", null, WorkKind.Other),
        ];

        // The phone model's reads: at the place of the Vision read of their tape (tape index in `vision`).
        (string ReadAs, string Best, int Tape)[] model =
        [
            ("Fantasia", "Fantasia", 9),
            ("Cats & Dogs", "Cats & Dogs", 0),
            ("Pocahontas", "Pocahontas", 12),
            ("The Little Mermaid", "The Little Mermaid", 20),
        ];

        // The server's reads, in order, with the kind of what it found. The last five name a release a phone row already shows (the real read folded
        // them into those rows): they are the same release object, so they are the same release.
        (string ReadAs, string Best, WorkKind Kind)[] server =
        [
            ("Plagemaster", "The Pagemaster", WorkKind.Film),
            ("Walt Disney's FANTASIA", "Fantasia", WorkKind.Film),
            ("Cats & Dogs", "Cats & Dogs", WorkKind.Film),
            ("THE LION KING", "The Lion King", WorkKind.Film),
            ("POCAHONTAS", "Pocahontas", WorkKind.Film),
            ("THE LITTLE MERMAID", "The Little Mermaid", WorkKind.Film),
            ("HONEY I SHRUNK THE KIDS", "Honey, I Shrunk the Kids", WorkKind.Film),
            ("AN AMERICAN TAIL", "An American Tail", WorkKind.Film),
            ("Belle's Magical World", "Belle's Magical World", WorkKind.Film),
            ("The Rescuers Down Under", "The Rescuers Down Under", WorkKind.Film),
            ("Adventures in Slumberland", "Adventures in Slumberland", WorkKind.Film),
            ("Hunchback", "The Hunchback of Notre Dame", WorkKind.Film),
            ("Aladdin", "Aladdin", WorkKind.Film),
            ("Fievel Goes West", "Fievel goes west: an American tail [video].", WorkKind.Book),
            ("Cats Don't Dance", "Cats Don't Dance", WorkKind.Film),
            ("Return of Jafar", "The Return of Jafar", WorkKind.Book),
        ];

        // 15 of the 24 phone rows were answered before the server's read (the five the read folds in among them); the other nine are answered by the job after it.
        var late = new[] { "LION KING", "DOCAHONTAS", "WALT DiSNEY", "Adventures in Slumberland", "VAIT DiSNEY Home Video", "(ALT DiSNEY", "Cats & Dogs", "Pocahontas", "The Little Mermaid" };

        foreach (var (readAs, best, kind) in vision)
        {
            if (best is null)
            {
                Catalog.AnswerNothing(readAs);
            }
            else
            {
                Catalog.Answer(readAs, Known(best, kind));
            }
        }

        foreach (var (readAs, best, _) in model)
        {
            Catalog.Answer(readAs, Known(best, WorkKind.Film));
        }

        foreach (var (readAs, best, kind) in server)
        {
            Catalog.Answer(readAs, Known(best, kind)); // a title the phone also read: the same answer
        }

        var (editor, sessionId) = await ArrangeAsync();
        using var _ = editor;
        var reads = new List<Dictionary<string, object?>>();
        for (var i = 0; i < vision.Length; i++)
        {
            reads.Add(Boxed(Read(title: vision[i].ReadAs), 0.02 + (i * 0.045)));
        }

        foreach (var (readAs, _, tape) in model)
        {
            reads.Add(ModelRead(readAs, 0.02 + (tape * 0.045)));
        }

        Catalog.Hold(late); // the catalogue is down for these reads while identify asks, and up again for the server's read and the jobs
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "shelf_segment", [.. reads]);
        var phone = await RowsAsync(sessionId);
        var pending = phone.Where(r => r.Resolution == CandidateResolution.Pending).Select(r => r.VisibleText!).Order().ToList();
        pending.ShouldBe(late.Order().ToList(), "nine phone rows are Pending when the server reads the shelf, fifteen are answered");
        Catalog.Release();
        Reader.Answer = _ => Found([.. server.Select(s => (s.ReadAs, ShelfItemKind.Film))]);
        (await ReadShelfAsync(editor, sessionId, snap)).StatusCode.ShouldBe(System.Net.HttpStatusCode.OK);
        var atTheRead = await RowsAsync(sessionId);
        atTheRead.Count(r => r.Source == CandidateSource.PictureServerModel).ShouldBeGreaterThanOrEqualTo(15, "the whole read is saved (a read the catalogue found nothing for has nothing to review), the folded reads skipped as repeats");
        atTheRead.Count(r => r.Source == CandidateSource.PictureServerModel && SkippedBy(r) == "repeat").ShouldBeGreaterThanOrEqualTo(5);

        await RunJobsAsync();

        var rows = await RowsAsync(sessionId);
        rows.ShouldNotContain(r => r.Resolution == CandidateResolution.Pending, "the job answered every row");
        var shown = rows.Where(r => SkippedBy(r) is null).Select(r => TitleNormalizer.Normalize(ReleaseTitleOf(r)!)).Order().ToList();

        // What the eval shows for the same finished answers: the server's items, then the Vision items the rule keeps.
        var serverRows = rows.Where(r => r.Source == CandidateSource.PictureServerModel).ToList();
        var serverTitles = serverRows.Select(ReleaseTitleOf).ToHashSet();
        var visionRows = rows
            .Where(r => r.Source != CandidateSource.PictureServerModel && !StoredRead.IsUnconfirmed(r.InferredJson))
            .Where(r => SkippedBy(r) is not ("place" or "fragment" or "unfound_spine")
                && !(SkippedBy(r) == "repeat" && !serverTitles.Contains(ReleaseTitleOf(r)))) // a repeat of a server row is the rule's to judge
            .ToList();
        await using var context = Db.CreateContext();
        var kindOfRelease = await (from release in context.Releases.IgnoreQueryFilters().AsNoTracking()
                                   join work in context.Works.IgnoreQueryFilters().AsNoTracking() on release.WorkId equals work.Id
                                   select new { release.Id, work.Kind }).ToDictionaryAsync(r => r.Id, r => r.Kind);
        var truths = new Dictionary<string, TruthEntry> { ["s1"] = new("s1", GoldenSets.Shelf, null, null, "shelf_segment") };
        GroundedPhoto Photo(string engine, IEnumerable<ScanCandidate> items) =>
            new("s1", engine, null, "ok", [.. items.Select(row => GroundedOf(row, kindOfRelease))], 0, 1000, null, "nominal");
        var evalRow = EvalCombination.OfServerRead(
            [Photo(M3Gate.VisionEngine, visionRows), Photo(ServerEngines.Model, serverRows)], truths).Single();
        var expected = evalRow.Items.Select(i => i.Best?.Title).Where(t => t is not null).Select(t => TitleNormalizer.Normalize(t!)).Order().ToList();

        AssertEveryServerReadIsStoodFor(rows);
        shown.ShouldBe(expected, "the app shows the rows the eval shows\n" + string.Join("\n", rows.Select(r =>
            $"{r.Seq} {(r.Source == CandidateSource.PictureServerModel ? "S" : StoredRead.IsUnconfirmed(r.InferredJson) ? "M" : "V")} [{r.VisibleText}] -> {ReleaseTitleOf(r)} {r.Resolution} skip={SkippedBy(r)} why={ReasonOf(r)} box={r.BoxX}")));
        shown.Count.ShouldBeLessThan(phone.Count + serverRows.Count - 10, "far fewer than the 33 rows Review walked");

        // The server's rows that a phone row also read each took its place on the photo.
        var lent = new[] { "The Lion King", "Pocahontas", "The Little Mermaid" }; // the phone rows that answered late name them
        serverRows.Where(r => lent.Contains(ReleaseTitleOf(r))).ShouldAllBe(r => r.BoxX != null, "each lies where the phone read it: " + string.Join(", ", serverTitles));
    }

    private static string? ReleaseTitleOf(ScanCandidate row)
    {
        using var json = System.Text.Json.JsonDocument.Parse(row.AlternativesJson ?? "[]");
        return json.RootElement.EnumerateArray().FirstOrDefault() is { ValueKind: System.Text.Json.JsonValueKind.Object } best
            ? best.EnumerateObject().First(p => p.Name.Equals("title", StringComparison.OrdinalIgnoreCase)).Value.GetString()
            : null;
    }

    /// <summary>A finished row as the eval stores it: what it was read as, and the release it shows first, with the kind and year the catalogue holds for it.</summary>
    private static GroundedItem GroundedOf(ScanCandidate row, Dictionary<Guid, WorkKind> kindOfRelease)
    {
        using var json = System.Text.Json.JsonDocument.Parse(row.AlternativesJson ?? "[]");
        var candidates = new List<GroundedCandidate>();
        if (json.RootElement.EnumerateArray().FirstOrDefault() is { ValueKind: System.Text.Json.JsonValueKind.Object } best)
        {
            var releaseId = best.GetProperty("releaseId").GetGuid();
            var year = best.TryGetProperty("year", out var y) && y.ValueKind == System.Text.Json.JsonValueKind.Number ? y.GetInt32() : (int?)null;
            candidates.Add(new GroundedCandidate(best.GetProperty("title").GetString()!, EnumText.ToText(kindOfRelease[releaseId]), null, null, year, 0.9));
        }

        var read = row.Source == CandidateSource.PictureServerModel
            ? new GroundedRead(null, "film", null, null, null, null, "shelf_spine")
            : null;
        return new GroundedItem(
            row.VisibleText, null, "model", row.Resolution == CandidateResolution.Matched ? "matched" : "ambiguous", candidates,
            Read: read,
            Box: ShelfBox(row));
    }

    private static ReadBox? ShelfBox(ScanCandidate row) =>
        row.BoxX is { } x && row.BoxY is { } y && row.BoxW is { } w && row.BoxH is { } h ? new ReadBox(x, y, w, h) : null;
}
