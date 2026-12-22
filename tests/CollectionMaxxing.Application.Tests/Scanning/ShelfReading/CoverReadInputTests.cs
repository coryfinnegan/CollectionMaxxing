using CollectionMaxxing.Application.Evals;
using CollectionMaxxing.Application.Scanning.ShelfReading;
using CollectionMaxxing.Application.ShelfReading;
using CollectionMaxxing.Domain.Catalog;
using CollectionMaxxing.Domain.Items;
using Shouldly;
using Xunit;

namespace CollectionMaxxing.Application.Tests.Scanning.ShelfReading;

public sealed class CoverReadInputTests
{
    [Theory]
    [InlineData(ReleaseFormat.GameCartridge, ItemCompleteness.CartOnly)]
    [InlineData(ReleaseFormat.Vhs, ItemCompleteness.CartOnly)]
    [InlineData(ReleaseFormat.Dvd, ItemCompleteness.DiscOnly)]
    [InlineData(ReleaseFormat.Bluray, ItemCompleteness.DiscOnly)]
    [InlineData(ReleaseFormat.UhdBluray, ItemCompleteness.DiscOnly)]
    [InlineData(ReleaseFormat.GameDisc, ItemCompleteness.DiscOnly)]
    [InlineData(ReleaseFormat.Paperback, null)]
    [InlineData(null, null)]
    public void A_bare_item_says_how_complete_it_is_by_its_format(ReleaseFormat? format, ItemCompleteness? expected)
    {
        var read = ServerReadInput.ReadOf(new ShelfReadItem("Dune", "", ShelfItemKind.Film, Format: format, Loose: true));

        read.Completeness.ShouldBe(expected);
    }

    [Fact]
    public void A_packaged_item_claims_no_completeness_and_its_platform_is_named_the_apps_way()
    {
        var read = ServerReadInput.ReadOf(new ShelfReadItem(
            "Halo", "", ShelfItemKind.Game, Format: ReleaseFormat.GameDisc, Platform: "Microsoft Xbox 360", Edition: "Limited Edition"));

        read.Completeness.ShouldBeNull();
        read.Platform.ShouldBe("Xbox 360");
        read.Edition.ShouldBe("Limited Edition");
        read.Format.ShouldBe(ReleaseFormat.GameDisc);
        read.ServerRead.ShouldBeTrue();
    }

    [Fact]
    public void A_shelf_item_is_the_same_read_it_always_was()
    {
        var read = ServerReadInput.ReadOf(new ShelfReadItem("Dune", "", ShelfItemKind.Book));

        read.ShouldBe(new(null, null, null, "Dune", null, null, null, WorkKind.Book, null, null, null, null, ServerRead: true));
    }

    private static PcShelfUpgrade.ShelfRead Row(string? release) => new("x", WorkKind.Film, release, release is null ? null : 1999, WorkKind.Film);

    [Fact]
    public void A_cover_the_server_found_keeps_no_phone_read_and_is_confirmed_only_by_one_naming_the_same_release()
    {
        var alone = PcShelfUpgrade.DecideCover(Row("Harbor"), [Row("Lantern"), Row(null)]);
        var agreed = PcShelfUpgrade.DecideCover(Row("Harbor"), [Row("Lantern"), Row("Harbor")]);

        alone.PhoneStands.ShouldBeFalse();
        alone.ServerConfirmed.ShouldBe([false]);
        alone.VisionKept.ShouldBe([false, false]);
        agreed.ServerConfirmed.ShouldBe([true]);
    }

    [Fact]
    public void A_cover_the_server_found_nothing_for_leaves_the_phones_reads_standing()
    {
        var decision = PcShelfUpgrade.DecideCover(Row(null), [Row("Lantern")]);

        decision.PhoneStands.ShouldBeTrue();
        decision.VisionKept.ShouldBe([true]);
    }
}
