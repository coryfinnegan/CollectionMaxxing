using CollectionMaxxing.Application.GameSerials;
using CollectionMaxxing.Application.Scanning.Identify;
using CollectionMaxxing.Infrastructure.GameSerials;

namespace CollectionMaxxing.Infrastructure.Tests.GameSerials;

// The build-175 eval run: one golden cartridge's code read two ways on the same photo. The bundled table names a game for one
// of them only, so a read that carries both is that game.
public class ProductCodeAlternativesTableTests
{
    private static readonly GameSerialTable Table = new();

    [Fact]
    public void A_misread_code_and_the_real_one_together_name_the_game_the_real_one_names()
    {
        var expected = Table.Find("SNS-8C").ShouldHaveSingleItem();
        Table.Find("SNS-BC-USA").ShouldBeEmpty();
        var read = new ReadFacts("Wrangler's 2", "WRANGLER'S 2", null, null, null, null, null, null, "Super Nintendo");

        var resolved = ProductCodeReads.Resolve(read, null, Table, ["SNS-BC-USA", "SNS-8C-USA"]);

        resolved.Title.ShouldBe(expected.Title);
        resolved.Platform.ShouldBe(expected.Platform);
        resolved.ProductCode.ShouldBe("SNS-8C-USA");
    }
}
