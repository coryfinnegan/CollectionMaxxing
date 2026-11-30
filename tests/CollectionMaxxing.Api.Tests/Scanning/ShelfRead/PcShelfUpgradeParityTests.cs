using CollectionMaxxing.Api.Tests.Catalog;
using CollectionMaxxing.Api.Tests.Support;
using CollectionMaxxing.Application.Evals;
using CollectionMaxxing.Application.ShelfReading;
using CollectionMaxxing.Domain.Catalog;
using CollectionMaxxing.Domain.Libraries;
using CollectionMaxxing.Domain.Scanning;
using CollectionMaxxing.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace CollectionMaxxing.Api.Tests.Scanning.ShelfRead;

// The rule that settles a shelf once the server has read it (PcShelfUpgrade, #814) is the one the eval's server_vision row is built with, so the
// eval measures what the app shows. One shelf goes through both: the eval's EvalCombination.OfServerRead over grounded rows, and the :read-shelf
// endpoint over the rows identify stored for the same reads. Both show the same releases and leave out the same phone reads, the phone model's own
// reads among them: the endpoint skips those, and the eval row never had them (F5 of #812's review: both compare against the same rows now).
// Made-up titles; real Postgres; a fake reader.
public class PcShelfUpgradeParityTests(ApiFixture api) : ShelfReadTest(api)
{
    private const string Harbor = "Quill Harbor Tides"; // the server and Vision both read it
    private const string Delta = "Quiet Delta Run"; // only the server read it
    private const string Orchard = "Velvet Orchard Road"; // a Vision read the rule keeps
    private const string Meadow = "Copper Meadow Song"; // Vision read one word of it ("Copper"), and the phone's model read it whole
    private const string Lantern = "Ashen Lantern Row"; // a book, where the server read only games

    private static GroundedItem Game(string title, string? readAs = null, string kind = "game") => new(
        readAs ?? title, null, "model", "matched", [new GroundedCandidate(title, kind, "game_cartridge", null, 1996, 0.95)], "T1");

    /// <summary>What the eval row shows (each item's release) and the phone reads it leaves out (Vision's and the model's whose release it does not show).</summary>
    private static (List<string> Shown, HashSet<string> LeftOut) ByTheEval()
    {
        GroundedItem[] vision = [Game(Harbor), Game(Meadow, readAs: "Copper"), Game(Lantern, kind: "book"), Game(Orchard)];
        GroundedItem[] model = [Game(Meadow) with { Unconfirmed = true }];
        GroundedItem[] server = [Game(Harbor), Game(Delta)];
        var truths = new Dictionary<string, TruthEntry> { ["s1"] = new("s1", GoldenSets.Shelf, null, null, "shelf_segment") };
        GroundedPhoto Row(string engine, GroundedItem[] items) => new("s1", engine, null, "ok", items, 0, 1000, null, "nominal");

        var row = EvalCombination.OfServerRead(
            [Row(M3Gate.Engine, model), Row(M3Gate.VisionEngine, vision), Row(ServerEngines.Model, server)], truths).Single();

        var shown = row.Items.Select(i => i.Best!.Title).ToList();
        var leftOut = vision.Concat(model).Where(read => !shown.Contains(read.Best!.Title)).Select(read => read.ReadTitle!).ToHashSet();
        return (shown, leftOut);
    }

    [Fact]
    public async Task The_eval_row_and_the_endpoint_show_the_same_releases_and_leave_out_the_same_phone_reads()
    {
        var library = await CreateLibraryAsync();
        await CatalogAsync(Harbor, ScanData.Upc(9801));
        await CatalogAsync(Delta, ScanData.Upc(9802));
        await CatalogAsync(Orchard, ScanData.Upc(9803));
        await CatalogAsync(Meadow, ScanData.Upc(9804));
        await CatalogAsync(Lantern, ScanData.Upc(9805), ReleaseFormat.Paperback, WorkKind.Book);
        using var editor = As(library, LibraryRole.Editor);
        var sessionId = await StartSessionWithoutAutoCommitAsync(editor, library.Id);
        var modelOnly = Read(title: Meadow, kind: "game", year: 1996);
        modelOnly["unconfirmed"] = true;
        var snap = await IdentifyShelfSnapAsync(
            editor,
            sessionId,
            "shelf_segment",
            Read(title: Harbor, kind: "game", year: 1996),
            Read(title: "Copper", kind: "game", year: 1996),
            Read(title: Lantern, kind: "book", year: 1996),
            Read(title: Orchard, kind: "game", year: 1996),
            modelOnly);
        Reader.Answer = _ => ScriptedReader.Found(Harbor, Delta);

        (await ReadShelfAsync(editor, sessionId, snap)).StatusCode.ShouldBe(System.Net.HttpStatusCode.OK);

        await using var context = Db.CreateContext();
        var rows = await context.ScanCandidates.IgnoreQueryFilters().AsNoTracking().Where(c => c.SessionId == sessionId).OrderBy(c => c.Seq).ToListAsync();
        var standing = rows.Where(r => r.Decision != CandidateDecision.Rejected).ToList(); // the server's read of Harbor, saved skipped as a repeat of Vision's row, is not shown
        var skipped = rows.Where(r => r.Decision == CandidateDecision.Rejected && r.Source != CandidateSource.PictureServerModel).Select(r => r.VisibleText!).ToHashSet();
        var (shown, leftOut) = ByTheEval();

        shown.ShouldBe([Harbor, Delta, Orchard], "the server's two, in order, then the Vision read the rule keeps");
        leftOut.ShouldBe(new HashSet<string> { "Copper", Lantern, Meadow }, ignoreOrder: true);
        standing.Select(r => ReleaseTitleOf(r)).Order().ShouldBe(shown.Order(), "the endpoint shows the same releases");
        skipped.ShouldBe(leftOut, ignoreOrder: true, "and skips the same phone reads, the model's own among them");
    }

    private const string Flames = "Silver Flames Court"; // two copies on the shelf: the server read one, Vision read both, apart

    private static Dictionary<string, object?> BoxedBook(string readAs, double x)
    {
        var read = Read(title: readAs, kind: "book", format: "paperback", year: 2001);
        read["box"] = new { x, y = 0.1, width = 0.05, height = 0.8 };
        return read;
    }

    private static GroundedItem Book(string title, string readAs, double x) => new(
        readAs, null, "model", "matched", [new GroundedCandidate(title, "book", "paperback", null, 2001, 0.95)], "T1", Box: new Application.Scanning.Identify.ReadBox(x, 0.1, 0.05, 0.8));

    [Fact]
    public async Task A_second_copy_vision_read_apart_is_kept_unconfirmed_by_the_eval_and_stays_as_identify_made_it_on_the_endpoint()
    {
        // The eval: the server's read, then the copy Vision read apart, unconfirmed.
        var truths = new Dictionary<string, TruthEntry> { ["s1"] = new("s1", GoldenSets.Shelf, null, null, "shelf_segment") };
        GroundedPhoto Row(string engine, GroundedItem[] items) => new("s1", engine, null, "ok", items, 0, 1000, null, "nominal");
        var evalRow = EvalCombination.OfServerRead(
            [Row(M3Gate.VisionEngine, [Book(Flames, Flames, 0.1), Book(Flames, "SILVER FLAMS COURT", 0.6)]), Row(ServerEngines.Model, [Book(Flames, Flames, 0.1)])], truths).Single();

        evalRow.Items.Select(i => i.Best!.Title).ShouldBe([Flames, Flames]);
        evalRow.Items.Select(i => i.Unconfirmed).ShouldBe([false, true], "the copy is unconfirmed: never an automatic add");

        // The endpoint: the same two phone rows, at the same two boxes, both stand; neither is accepted by itself, and the server adds no third.
        var library = await CreateLibraryAsync();
        await CatalogAsync(Flames, ScanData.Upc(9811), ReleaseFormat.Paperback, WorkKind.Book);
        using var editor = As(library, LibraryRole.Editor);
        var sessionId = await StartSessionWithoutAutoCommitAsync(editor, library.Id);
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "shelf_segment", BoxedBook(Flames, 0.1), BoxedBook("SILVER FLAMS COURT", 0.6));
        await using var context = Db.CreateContext();
        var before = await context.ScanCandidates.IgnoreQueryFilters().AsNoTracking().Where(c => c.SessionId == sessionId).OrderBy(c => c.Seq).ToListAsync();
        Reader.Answer = _ => ScriptedReader.Found(Flames);

        (await ReadShelfAsync(editor, sessionId, snap)).StatusCode.ShouldBe(System.Net.HttpStatusCode.OK);

        var rows = await context.ScanCandidates.IgnoreQueryFilters().AsNoTracking().Where(c => c.SessionId == sessionId).OrderBy(c => c.Seq).ToListAsync();
        rows.Count.ShouldBe(3, "the server's find is one of the two phone rows, not a third shown: its read is saved skipped as a repeat");
        var shown = rows.Where(r => r.Decision != CandidateDecision.Rejected || r.Source != CandidateSource.PictureServerModel).ToList();
        shown.Select(ReleaseTitleOf).ShouldBe(evalRow.Items.Select(i => i.Best!.Title), "the live path shows the releases the eval row shows, from the same inputs");
        shown.Select(r => (r.Id, r.Decision)).ShouldBe(before.Select(r => (r.Id, r.Decision)), "neither copy is skipped, accepted or changed by the server's read");
    }

    private const string Banner = "VELVET ORCHARD ROAD"; // printed on three spines (lines), and read as the title of a fourth: a banner

    private static readonly string[] BannerShelf = ["Tidal Beacon Hill", "Amber Fox Lane", "Marble Owl Cove"];

    [Fact]
    public async Task A_read_of_a_banner_printed_on_other_spines_lines_is_left_out_by_the_eval_and_the_endpoint_alike()
    {
        var truths = new Dictionary<string, TruthEntry> { ["s1"] = new("s1", GoldenSets.Shelf, null, null, "shelf_segment") };
        GroundedPhoto Row(string engine, GroundedItem[] items) => new("s1", engine, null, "ok", items, 0, 1000, null, "nominal");
        GroundedItem Spine(string title, string readAs, double x, params string[] lines) => Game(title, readAs) with
        {
            Box = new Application.Scanning.Identify.ReadBox(x, 0.1, 0.05, 0.8),
            Read = new GroundedRead(null, "game", null, null, null, null, "shelf_spine", Lines: lines),
        };
        GroundedItem[] vision = [.. BannerShelf.Select((title, i) => Spine(title, title, 0.1 * i, Banner)), Spine(Orchard, Banner, 0.9, Banner)];
        var evalRow = EvalCombination.OfServerRead([Row(M3Gate.VisionEngine, vision), Row(ServerEngines.Model, [Game(Harbor)])], truths).Single();

        evalRow.Items.Select(i => i.Best!.Title).ShouldBe([Harbor, .. BannerShelf], "the read of the banner is left out");

        var library = await CreateLibraryAsync();
        await CatalogAsync(Harbor, ScanData.Upc(9821));
        await CatalogAsync(Orchard, ScanData.Upc(9822));
        for (var i = 0; i < BannerShelf.Length; i++)
        {
            await CatalogAsync(BannerShelf[i], ScanData.Upc(9823 + i));
        }

        using var editor = As(library, LibraryRole.Editor);
        var sessionId = await StartSessionWithoutAutoCommitAsync(editor, library.Id);
        Dictionary<string, object?> Phone(string title, string readAs, double x)
        {
            var read = Read(title: readAs, kind: "game", year: 1996);
            read["box"] = new { x, y = 0.1, width = 0.05, height = 0.8 };
            read["lines"] = new[] { Banner };
            return read;
        }

        var snap = await IdentifyShelfSnapAsync(
            editor, sessionId, "shelf_segment", [.. BannerShelf.Select((title, i) => Phone(title, title, 0.1 * i)), Phone(Orchard, Banner, 0.9)]);
        Reader.Answer = _ => ScriptedReader.Found(Harbor);

        (await ReadShelfAsync(editor, sessionId, snap)).StatusCode.ShouldBe(System.Net.HttpStatusCode.OK);

        await using var context = Db.CreateContext();
        var rows = await context.ScanCandidates.IgnoreQueryFilters().AsNoTracking().Where(c => c.SessionId == sessionId).OrderBy(c => c.Seq).ToListAsync();
        var shown = rows.Where(r => r.Decision != CandidateDecision.Rejected).Select(r => ReleaseTitleOf(r)).Order().ToList();
        shown.ShouldBe(evalRow.Items.Select(i => i.Best!.Title).Order(), ignoreOrder: true, "the endpoint shows what the eval shows, the lines counted the same way");
    }

    [Fact]
    public async Task A_read_of_a_creators_name_is_left_out_by_the_eval_and_the_endpoint_alike_whether_the_server_read_or_its_release_names_the_creator()
    {
        const string ReleaseCreator = "Lana Ferguson"; // the best release of a server read has this creator
        const string ReadCreator = "Marco Bellini"; // the server read itself named this creator; its release has none
        var truths = new Dictionary<string, TruthEntry> { ["s1"] = new("s1", GoldenSets.Shelf, null, null, "shelf_segment") };
        GroundedPhoto Row(string engine, GroundedItem[] items) => new("s1", engine, null, "ok", items, 0, 1000, null, "nominal");
        GroundedItem[] server =
        [
            Game(Harbor) with { Candidates = [new GroundedCandidate(Harbor, "game", "game_cartridge", null, 1996, 0.95, [ReleaseCreator])] },
            Game(Delta) with { Read = new GroundedRead(ReadCreator, "game", null, null, null, null, "shelf_spine") },
        ];
        GroundedItem[] vision = [Game("Ferguson Chronicles", "LANA FERGUSON"), Game("Bellini Tales", "MARCO BELLINI"), Game(Orchard)];
        var evalRow = EvalCombination.OfServerRead([Row(M3Gate.VisionEngine, vision), Row(ServerEngines.Model, server)], truths).Single();

        evalRow.Items.Select(i => i.Best!.Title).ShouldBe([Harbor, Delta, Orchard], "the two names are left out, the real read stands");

        var library = await CreateLibraryAsync();
        await CatalogSeed.AddAsync(Db, Harbor, WorkKind.Game, 1996, barcode: ScanData.Upc(9831), format: ReleaseFormat.GameCartridge, creators: [ReleaseCreator]);
        await CatalogAsync(Delta, ScanData.Upc(9832));
        await CatalogAsync("Ferguson Chronicles", ScanData.Upc(9833));
        await CatalogAsync("Bellini Tales", ScanData.Upc(9834));
        await CatalogAsync(Orchard, ScanData.Upc(9835));
        using var editor = As(library, LibraryRole.Editor);
        var sessionId = await StartSessionWithoutAutoCommitAsync(editor, library.Id);
        var snap = await IdentifyShelfSnapAsync(
            editor,
            sessionId,
            "shelf_segment",
            Read(title: "LANA FERGUSON", kind: "game", year: 1996),
            Read(title: "MARCO BELLINI", kind: "game", year: 1996),
            Read(title: Orchard, kind: "game", year: 1996));
        Reader.Answer = _ => new ShelfReadResult(
            [new ShelfReadItem(Harbor, string.Empty, ShelfItemKind.Game), new ShelfReadItem(Delta, ReadCreator, ShelfItemKind.Game)],
            ShelfReadStatus.Ok);

        (await ReadShelfAsync(editor, sessionId, snap)).StatusCode.ShouldBe(System.Net.HttpStatusCode.OK);

        await using var context = Db.CreateContext();
        var rows = await context.ScanCandidates.IgnoreQueryFilters().AsNoTracking().Where(c => c.SessionId == sessionId).OrderBy(c => c.Seq).ToListAsync();
        var shown = rows.Where(r => r.Decision != CandidateDecision.Rejected).Select(r => ReleaseTitleOf(r)).ToList();
        shown.ShouldBe([Harbor, Delta, Orchard], ignoreOrder: true, "the endpoint shows what the eval shows: the creator reaches the rule the same way");
    }

    [Fact]
    public async Task A_misread_title_and_a_title_with_a_subtitle_of_a_server_read_are_left_out_by_the_eval_and_the_endpoint_alike()
    {
        // #899: "Che Southern Living Cookbok" is the server's "The Southern Living Cookbook" with two letters misread (D1); "RARE BAT" names
        // "Rare Bits: Unusual Origins of Popular Recipes", the subtitled title of the server's "Rare bits", of one year (D2).
        const string Cookbook = "The Southern Living Cookbook";
        const string Annual = "Southern Living Annual Recipes";
        const string RareBits = "Rare bits";
        const string RareBitsSubtitled = "Rare Bits: Unusual Origins of Popular Recipes";
        var truths = new Dictionary<string, TruthEntry> { ["s1"] = new("s1", GoldenSets.Shelf, null, null, "shelf_segment") };
        GroundedPhoto Row(string engine, GroundedItem[] items) => new("s1", engine, null, "ok", items, 0, 1000, null, "nominal");
        GroundedItem Paper(string title, string readAs, int year) => new(
            readAs, null, "model", "matched", [new GroundedCandidate(title, "book", "paperback", null, year, 0.95)], "T1");
        GroundedItem[] server = [Paper(Cookbook, Cookbook, 2007), Paper(RareBits, "RARE BITS", 1998)];
        // The lines of the spine show "UNUSUAL ORIGINS" (words of the subtitled release), so the part-of-a-release guard does not take "RARE BAT": only D2 does.
        string[] spineLines = ["RARE BAT", "UNUSUAL ORIGINS"];
        GroundedItem[] vision =
        [
            Paper(Annual, "Che Southern Living Cookbok", 2019),
            Paper(RareBitsSubtitled, "RARE BAT", 1998) with { Read = new GroundedRead(null, "book", null, null, null, null, "shelf_spine", Lines: spineLines) },
            Paper("Velvet Orchard Road", "Velvet Orchard Road", 2003),
        ];
        var evalRow = EvalCombination.OfServerRead([Row(M3Gate.VisionEngine, vision), Row(ServerEngines.Model, server)], truths).Single();

        evalRow.Items.Select(i => i.Best!.Title).ShouldBe([Cookbook, RareBits, "Velvet Orchard Road"], "the two near misses are left out, the real read stands");

        var library = await CreateLibraryAsync();
        await CatalogAsync(Cookbook, ScanData.Upc(9841), ReleaseFormat.Paperback, WorkKind.Book, 2007);
        await CatalogAsync(RareBits, ScanData.Upc(9842), ReleaseFormat.Paperback, WorkKind.Book, 1998);
        var annual = await CatalogAsync(Annual, ScanData.Upc(9843), ReleaseFormat.Paperback, WorkKind.Book, 2019);
        var subtitled = await CatalogAsync(RareBitsSubtitled, ScanData.Upc(9844), ReleaseFormat.Paperback, WorkKind.Book, 1998);
        await CatalogAsync("Velvet Orchard Road", ScanData.Upc(9845), ReleaseFormat.Paperback, WorkKind.Book, 2003);
        using var editor = As(library, LibraryRole.Editor);
        var sessionId = await StartSessionWithoutAutoCommitAsync(editor, library.Id);
        var snap = await IdentifyShelfSnapAsync(
            editor,
            sessionId,
            "shelf_segment",
            Read(title: "Che Southern Living Cookbok", kind: "book", year: 2019, localMatchReleaseId: annual),
            RareBatRead(subtitled),
            Read(title: "Velvet Orchard Road", kind: "book", year: 2003));
        Reader.Answer = _ => new ShelfReadResult(
            [new ShelfReadItem(Cookbook, string.Empty, ShelfItemKind.Book), new ShelfReadItem("RARE BITS", string.Empty, ShelfItemKind.Book)], ShelfReadStatus.Ok);

        (await ReadShelfAsync(editor, sessionId, snap)).StatusCode.ShouldBe(System.Net.HttpStatusCode.OK);

        await using var context = Db.CreateContext();
        var rows = await context.ScanCandidates.IgnoreQueryFilters().AsNoTracking().Where(c => c.SessionId == sessionId).OrderBy(c => c.Seq).ToListAsync();
        var shown = rows.Where(r => r.Decision != CandidateDecision.Rejected).Select(r => ReleaseTitleOf(r)!.ToUpperInvariant()).ToList(); // the catalogue folds the case of a title it already has
        shown.ShouldBe([Cookbook.ToUpperInvariant(), RareBits.ToUpperInvariant(), "VELVET ORCHARD ROAD"], ignoreOrder: true, "the endpoint shows what the eval shows: the same two near misses are left out");
    }

    private static Dictionary<string, object?> RareBatRead(Guid releaseId)
    {
        var read = Read(title: "RARE BAT", kind: "book", year: 1998, localMatchReleaseId: releaseId);
        read["lines"] = new[] { "RARE BAT", "UNUSUAL ORIGINS" };
        return read;
    }

    /// <summary>The title of the release a row shows first.</summary>
    private static string? ReleaseTitleOf(ScanCandidate row)
    {
        using var json = System.Text.Json.JsonDocument.Parse(row.AlternativesJson ?? "[]");
        return json.RootElement.EnumerateArray().FirstOrDefault() is { ValueKind: System.Text.Json.JsonValueKind.Object } best
            ? best.EnumerateObject().First(p => p.Name.Equals("title", StringComparison.OrdinalIgnoreCase)).Value.GetString()
            : null;
    }
}
