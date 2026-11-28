using CollectionMaxxing.Application.Catalog;
using CollectionMaxxing.Application.Scanning;
using CollectionMaxxing.Application.Scanning.Identify;
using CollectionMaxxing.Domain.Catalog;
using CollectionMaxxing.Domain.Catalog.Matching;
using Microsoft.Extensions.Logging.Abstractions;
using static CollectionMaxxing.Application.Tests.Scanning.Identify.TrimmedRetryHarness;

namespace CollectionMaxxing.Application.Tests.Scanning.Identify;

// The server's own reader always names a kind, so for its reads the kind says nothing about a swapped field: a read whose title is
// its best release's own creator is asked again with its creator as the title, as a kindless phone read is. A phone read that names a
// kind is left alone. Names are neutral.
public class IdentifyGroundingServerSwapTests
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);

    private static IdentifyGrounding Grounding(Catalogue catalogue) => new(
        new TextSearchResolver(null!, catalogue, [new Providers()], new ScanningOptions(), NullLogger<TextSearchResolver>.Instance),
        new FixedScoring());

    private static ReadFacts NameRead(WorkKind? kind, bool serverRead) => new(
        "TESS HARROWGATE", "TESS HARROWGATE", null, null, null, kind, null, null, null, CreatorAsRead: "COPPER LANTERN", ServerRead: serverRead);

    private static Catalogue Shelf(LocalHit real) =>
        new(BookBy("Tess Harrowgate", "Tess Harrowgate"), BookBy("Tess Harrowgate", "Tess Harrowgate"), real);

    private static Task<BarcodeResolution> GroundAsync(IdentifyGrounding grounding, ReadFacts facts) =>
        grounding.GroundAsync(facts, ScoringProfileKind.ShelfSpine, Budget, CancellationToken.None);

    [Fact]
    public async Task A_server_read_whose_title_is_its_own_creator_is_asked_again_with_its_creator_as_the_title()
    {
        var real = BookBy("Copper Lantern", "Tess Harrowgate");
        var catalogue = Shelf(real);

        var answer = await GroundAsync(Grounding(catalogue), NameRead(WorkKind.Book, serverRead: true));

        catalogue.Lookups.ShouldContain("copper lantern");
        answer.Options[0].LocalReleaseId.ShouldBe(real.Release.Id);
        answer.Steps.ShouldContain(s => s.Provider == "swapped");
    }

    [Fact]
    public async Task A_phone_read_that_names_a_kind_is_not_swapped_as_before()
    {
        var catalogue = Shelf(BookBy("Copper Lantern", "Tess Harrowgate"));

        var answer = await GroundAsync(Grounding(catalogue), NameRead(WorkKind.Book, serverRead: false));

        catalogue.Lookups.ShouldNotContain("copper lantern");
        answer.Steps.ShouldNotContain(s => s.Provider == "swapped");
    }

    [Fact]
    public async Task A_phone_read_with_no_kind_is_swapped_as_before()
    {
        var real = BookBy("Copper Lantern", "Tess Harrowgate");
        var catalogue = Shelf(real);

        var answer = await GroundAsync(Grounding(catalogue), NameRead(null, serverRead: false));

        catalogue.Lookups.ShouldContain("copper lantern");
        answer.Options[0].LocalReleaseId.ShouldBe(real.Release.Id);
        answer.Steps.ShouldContain(s => s.Provider == "swapped");
    }

    [Fact]
    public async Task A_server_read_that_matched_is_not_asked_again()
    {
        var first = BookBy("Tess Harrowgate", "Tess Harrowgate");
        var catalogue = new Catalogue(first, BookBy("Copper Lantern", "Tess Harrowgate"));

        var answer = await GroundAsync(Grounding(catalogue), NameRead(WorkKind.Book, serverRead: true));

        answer.Verdict.ShouldBe(ResolutionVerdict.Matched);
        catalogue.Lookups.ShouldBe(["tess harrowgate"]);
        answer.Options[0].LocalReleaseId.ShouldBe(first.Release.Id);
        answer.Steps.ShouldNotContain(s => s.Provider == "swapped");
    }
}
