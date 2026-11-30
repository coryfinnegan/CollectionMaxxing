using CollectionMaxxing.Api.Tests.Support;
using CollectionMaxxing.Application.Catalog.Providers;
using CollectionMaxxing.Application.ShelfReading;
using CollectionMaxxing.Domain.Scanning;

namespace CollectionMaxxing.Api.Tests.Scanning.ShelfRead;

// The owner's scan of a shelf of 20 cookbooks (build 182, #899): 24 phone reads (Vision's and the phone model's) and the server's 20 reads, with the
// four reads the catalogue answered after the server's read (two Vision rows, two server rows) answered by the job, as they were. Review walked 23
// cards for 20 books, 5 of them with no lit spine. Every title below is a title of that scan; the boxes are its boxes.
public class LateShelfRowCookbookScanTests(ApiFixture api) : LateShelfRowTestBase(api)
{
    private sealed record Phone(string Title, string? Best, int? Year, double X = -1, double Y = 0.3, double W = 0.03, double H = 0.4, bool Model = false, string[]? Lines = null, string? Creator = null, string[]? Creators = null);

    private static readonly Phone[] PhoneReads =
    [
        new("Martha Stewart Living", "Martha Stewart Living", null, 0.709, 0.597, 0.07, 0.301, Lines: ["ONE POT Martha Stewart Living", "Martha Stewart Living", "FROM THE KITCHENS OF", "ABRAMS"], Creator: "FROM THE KITCHENS O"),
        new("Che Southern Living Cookbok", "The Best of Southern Living Cookbook: Over 500 Of Our All-time Favorite Recipes", 2017, 0.02, 0.304, 0.061, 0.42, Lines: ["Che Southem Living Cooklogk", "Che Southern Living Cookbo", "Che Southern Living Cookbok"], Creators: ["The Editors of Southern Living"]),
        new("BAKING with JULIA", "Baking with Julia", 1996, 0.202, 0.327, 0.024, 0.309, Lines: ["BAKING with JULIA"], Creators: ["Julia Child"]),
        new("BRAVETART", "Bravetart", 2017, 0.248, 0.291, 0.041, 0.453, Lines: ["BRAVETART", "ICONIC", "AMERICAN", "DESSERTE", "STELLA", "PARKS"], Creator: "ICONIC", Creators: ["Stella Parks"]),
        new("FLOUR WATER SALT YEAST", "Flour Water Salt Yeast", 2012, 0.289, 0.304, 0.036, 0.46, Lines: ["FORKISH", "FLOUR WATER SALT YEAST"], Creator: "FORKISH", Creators: ["Ken Forkish"]),
        new("BIG BOOK OF BAKING", "Big Book of Baking", 2011, 0.335, 0.341, 0.036, 0.437, Lines: ["BAKE OFF", "THE GREAT BRITISH", "BIG BOOK OF BAKING"], Creator: "BAKE OFF"),
        new("Dessert Person", "Dessert Person", 2020, 0.376, 0.297, 0.04, 0.365, Lines: ["Claire", "Saffitz", "Dessert Person"], Creator: "Claire", Creators: ["Claire Saffitz"]),
        new("What's for Dessert", "What's for Dessert", 2022, 0.426, 0.283, 0.04, 0.431, Lines: ["Claire", "Saffitz", "What's for Dessert"], Creator: "Claire", Creators: ["Claire Saffitz"]),
        new("HUCKLEBERRY", "Huckleberry", 2014, 0.484, 0.335, 0.04, 0.381, Lines: ["NATHAN", "HUCKLEBERRY"], Creator: "NATHAN", Creators: ["Zoe Nathan"]),
        new("COOKIE LOVE", "Cookie love", 2015, 0.53, 0.386, 0.038, 0.376, Lines: ["SEGAL", "COOKIE LOVE"], Creator: "SEGAL", Creators: ["Mindy Segal", "Kate Leahy"]),
        new("The COOKIE BOOK", "The Cookie Book", 2018, 0.57, 0.42, 0.027, 0.404, Lines: ["The COOKIE BOOK", "REBECCA FIRTH"], Creator: "REBECCA FIRTH", Creators: ["Rebecca Firth"]),
        new("The CAKE BOOK", "The Cake Book: Beautiful Sweet Treats for Every Craving", 2021, 0.597, 0.41, 0.027, 0.395, Lines: ["The CAKE BOOK", "REBECCA FIRTH"], Creator: "REBECCA FIRTH", Creators: ["Rebecca Firth"]),
        new("PIE FOR EVERYONE", "Pie for Everyone", 2020, 0.71, 0.337, 0.037, 0.501, Lines: ["PIE FOR EVERYONE", "PIE FOR EVERYONE Peteés Pie"], Creators: ["Petra Paredez"]),
        new("13×9 PAN CAN", "9 X 13, the Pan that Can", 2008, 0.785, 0.43, 0.03, 0.367, Lines: ["BefShes", "Betones", "Befohes", "13×9 PAN CAN"], Creator: "BefShes"),
        new("RARE BAT", "Rare Bits: Unusual Origins of Popular Recipes", 1998, 0.818, 0.521, 0.025, 0.2, Lines: ["UNUSUAL ORIGINS OF POPULAR RECIPES", "RARE BAT", "BAT'S"], Creator: "UNUSUAL ORIGINS OF POPULAR RECIPES", Creators: ["Patricia Bunning Stevens"]),
        new("MICHAEL RUHLMAN", null, null, 0.867, 0.482, 0.019, 0.295, Lines: ["RATIO", "MICHAEL RUHLMAN"], Creator: "RATIO"),
        new("TOSCAN COOKBOOK", "Tuscan Cookbook", 2020, 0.983, 0.421, 0.017, 0.368, Lines: ["TOSAN COONBOOK", "TOSCAN COOKBOOK", "Wilma Pezzini"], Creator: "TOSAN COONBOOK", Creators: ["Booksumo Press"]),
        new("Atheneu", "O Atheneu", 1900, 0.028, 0.884, 0.972, 0.116, Lines: ["Athene", "Atheneu", "bar", "bai", "BA", "th"], Creator: "bar", Creators: ["Raul Pompeia"]),
        new("The Southern Living Cookbook", "Southern Living Christmas Cookbook", 2008, Model: true, Creators: ["Oxmoor House"]),
        new("Everything", "Everything, Everything", 2015, 0.094, 0.437, 0.048, 0.253, Model: true, Creators: ["Nicola Yoon"]),
        new("How to Cook", "How to Grill", 2001, 0.135, 0.429, 0.035, 0.255, Model: true, Creators: ["Steven Raichlen"]),
        new("Bake", null, null, Model: true),
        new("One Pot", "One pot", 2011, 0.758, 0.476, 0.018, 0.161, Model: true),
        new("COOK", "Cooked", 2013, 0.904, 0.583, 0.047, 0.012, Model: true, Creators: ["Michael Pollan"]),
    ];

    /// <summary>The server's reads, in its order: what it read, the creator it read, and the release the catalogue gave it.</summary>
    private static readonly (string Read, string Creator, string Release, int Year, string[] Creators)[] ServerReads =
    [
        ("The Southern Living Cookbook", "Oxmoor House", "Southern Living Christmas Cookbook", 2008, ["Oxmoor House"]),
        ("How to Cook Everything", "Bittman", "How to Cook Everything", 1998, ["Mark Bittman"]),
        ("Baking with Julia", "Julia Child", "Baking with Julia", 1996, ["Julia Child"]),
        ("Bravetart", "Stella Parks", "Bravetart", 2017, ["Stella Parks"]),
        ("FLOUR WATER SALT YEAST", "Forkish", "Flour Water Salt Yeast", 2012, ["Ken Forkish"]),
        ("THE GREAT BRITISH BAKE OFF BIG BOOK OF BAKING", "BBC Books", "Great British Bake Off: Big Book of Baking", 2014, ["Linda Collister"]),
        ("Dessert Person", "Claire Saffitz", "Dessert Person", 2020, ["Claire Saffitz"]),
        ("What's for Dessert", "Claire Saffitz", "What's for Dessert", 2022, ["Claire Saffitz"]),
        ("HUCKLEBERRY", "Nathan", "Huckleberry", 2014, ["Zoe Nathan"]),
        ("COOKIE LOVE", "Segal with Leahy", "Cookie Love", 2015, ["Mindy Segal", "Kate Leahy"]),
        ("The COOKIE BOOK", "Rebecca Firth", "The Cookie Book", 2018, ["Rebecca Firth"]),
        ("The CAKE BOOK", "Rebecca Firth", "The Cake Book: Beautiful Sweet Treats for Every Craving", 2021, ["Rebecca Firth"]),
        ("the bread bible", "Rose Levy Beranbaum", "The Bread Bible", 2003, ["Rose Levy Beranbaum"]),
        ("PIE FOR EVERYONE", "Pete's Pie", "Pie for Everyone", 2020, ["Petra Paredez"]),
        ("ONE POT", "Martha Stewart Living", "One Pot", 2016, ["Martha Stewart Living Magazine"]),
        ("13x9 the PAN CAN", "Better Homes and Gardens", "13x9 The Pan That Can", 2017, ["Better Homes and Gardens"]),
        ("RARE BITS", "Stevens", "Rare bits", 1998, ["Patricia Bunning Stevens"]),
        ("RATIO", "Michael Ruhlman", "Ratio", 2009, ["Michael Ruhlman", "Michael Ruhlman"]),
        ("Essentials of CLASSIC ITALIAN COOKING", "Marcella Hazan", "The Essentials of Classic Italian Cooking", 1992, ["Marcella Hazan"]),
        ("THE LUSCAN COOKBOOK", "Wilma Pazzini", "The Tuscan Cookbook", 1978, ["Wilma Pezzini"]),
    ];

    /// <summary>The reads the catalogue did not answer inside the budget on the night, and the job answered after the server's read.</summary>
    private static readonly string[] Late = ["RARE BAT", "TOSCAN COOKBOOK", "RARE BITS", "THE LUSCAN COOKBOOK"];

    private static ProviderRelease ReleaseOf(string title, int? year, string[]? creators, string id) =>
        Book(title, id) with { Year = year, Creators = creators ?? [] };

    private void ScriptTheCatalogue()
    {
        var n = 0;
        foreach (var read in PhoneReads)
        {
            var late = Late.Contains(read.Title);
            if (read.Best is null)
            {
                Catalog.AnswerNothing(read.Title, held: late);
            }
            else
            {
                var release = ReleaseOf(read.Best, read.Year, read.Creators, "b-p" + n++);
                Catalog.Answer(read.Title, release, held: late);
                if (read.Title == "RARE BAT")
                {
                    // The spine's title was too short to find: the catalogue found it by the subtitle the phone read as the creator (the scan's "swapped" step).
                    Catalog.Answer("UNUSUAL ORIGINS OF POPULAR RECIPES", release, held: late);
                }
            }
        }

        foreach (var read in ServerReads)
        {
            Catalog.Answer(read.Read, ReleaseOf(read.Release, read.Year, read.Creators, "b-s" + n++), held: Late.Contains(read.Read));
        }
    }

    private static Dictionary<string, object?> PhoneRead(Phone phone)
    {
        var read = Read(title: phone.Title, kind: "book", creator: phone.Creator);
        if (phone.X >= 0)
        {
            read["box"] = new { x = phone.X, y = phone.Y, width = phone.W, height = phone.H };
        }

        if (phone.Lines is not null)
        {
            read["lines"] = phone.Lines;
        }

        if (phone.Model)
        {
            read["unconfirmed"] = true;
        }

        return read;
    }

    private async Task<(Guid SessionId, List<ScanCandidate> Rows)> ScanAsync()
    {
        ScriptTheCatalogue();
        var (editor, sessionId) = await ArrangeAsync();
        using var _1 = editor;
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "shelf_segment", [.. PhoneReads.Select(PhoneRead)]);
        Reader.Answer = _ => new([.. ServerReads.Select(read => new ShelfReadItem(read.Read, read.Creator, ShelfItemKind.Book))], ShelfReadStatus.Ok);
        (await ReadShelfAsync(editor, sessionId, snap)).StatusCode.ShouldBe(System.Net.HttpStatusCode.OK);
        Catalog.Release();
        await RunJobsAsync();
        return (sessionId, await RowsAsync(sessionId));
    }

    private static string Describe(List<ScanCandidate> rows) =>
        string.Join("\n", rows.Select(r => $"{r.Source}:{r.VisibleText}:{ReleaseOf(r)?.Title}:{SkippedBy(r) ?? (r.Decision == CandidateDecision.Rejected ? "rejected" : "-")}:{r.BoxX}:{r.Resolution}"));

    [Fact]
    public async Task The_cookbook_shelf_ends_as_twenty_cards_for_twenty_books_and_every_server_read_is_stood_for()
    {
        var (_, rows) = await ScanAsync();

        rows.ShouldAllBe(r => r.Resolution != CandidateResolution.Pending, Describe(rows));
        var cards = rows.Where(r => SkippedBy(r) is null && r.Decision != CandidateDecision.Rejected).ToList();
        cards.Count.ShouldBe(20, "one card for each of the 20 books on the shelf:\n" + Describe(rows));
        cards.Count(r => r.BoxX is null).ShouldBe(2, "only the bread bible and the Essentials have no spine lit:\n" + Describe(rows));
        AssertEveryServerReadIsStoodFor(rows, 0, ("Southern Living Christmas Cookbook", "Che Southern Living Cookbok"));
    }

    [Fact]
    public async Task The_pairs_the_scan_showed_are_each_one_card_with_the_spines_box()
    {
        var (_, rows) = await ScanAsync();
        var card = (string Source, string Text) => rows.Single(r => (Source == "server") == (r.Source == CandidateSource.PictureServerModel) && r.VisibleText == Text);

        // Vision's "TOSCAN COOKBOOK" and the server's "THE LUSCAN COOKBOOK": the server's row is the card, at the spine.
        var tuscan = card("server", "THE LUSCAN COOKBOOK");
        SkippedBy(tuscan).ShouldBeNull(Describe(rows));
        tuscan.BoxX.ShouldBe(0.983);
        SkippedBy(card("phone", "TOSCAN COOKBOOK")).ShouldNotBeNull();

        // "RARE BAT" and "RARE BITS": one card at the spine.
        var rare = card("server", "RARE BITS");
        SkippedBy(rare).ShouldBeNull();
        rare.BoxX.ShouldBe(0.818);
        SkippedBy(card("phone", "RARE BAT")).ShouldNotBeNull();

        // "Che Southern Living Cookbok" (boxed) stands in for the server's read, in place of the model's boxless row.
        SkippedBy(card("phone", "Che Southern Living Cookbok")).ShouldBeNull();
        card("phone", "Che Southern Living Cookbok").BoxX.ShouldBe(0.02);
        rows.Single(r => r.Source == CandidateSource.PictureAppleModel && r.VisibleText == "The Southern Living Cookbook" && r.BoxX is null).Decision.ShouldBe(CandidateDecision.Rejected);
        SkippedBy(rows.Single(r => r.Source == CandidateSource.PictureAppleModel && r.VisibleText == "The Southern Living Cookbook")).ShouldBe("server_read");

        // "RATIO" has no box of its own: the piece that read only its author lends the spine's.
        var ratio = card("server", "RATIO");
        SkippedBy(ratio).ShouldBeNull();
        ratio.BoxX.ShouldBe(0.867);
    }
}
