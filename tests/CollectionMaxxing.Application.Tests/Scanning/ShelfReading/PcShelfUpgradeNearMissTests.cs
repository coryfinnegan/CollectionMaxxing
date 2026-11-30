using CollectionMaxxing.Application.Scanning.Identify;
using CollectionMaxxing.Application.Scanning.ShelfReading;
using CollectionMaxxing.Domain.Catalog;
using static CollectionMaxxing.Application.Scanning.ShelfReading.PcShelfUpgrade;

namespace CollectionMaxxing.Application.Tests.Scanning.ShelfReading;

// #899: the near misses the owner's cookbook scan showed. D1: a Vision word that is a misreading of a server word counts as shared. D2: a title and the
// same title with a subtitle, of one year, are one item. D5: a server read with no box takes the box of the one piece that reads its creator's name.
public class PcShelfUpgradeNearMissTests
{
    private static ShelfRead Read(
        string readAs, string? best = null, int? year = 2001, WorkKind? kind = WorkKind.Book, string? creator = null, string[]? creators = null, ReadBox? box = null) =>
        new(readAs, null, best, best is null ? null : year, best is null ? null : kind, box, null, creator, creators);

    private static IReadOnlyList<int?> Places(ShelfRead[] server, ShelfRead[] donors, ShelfRead[]? photo = null) =>
        PlacesOf(server, [.. donors.Select(read => new PlaceDonor(read, []))], photo);

    private static ReadBox Box(double x) => new(x, 0.1, 0.05, 0.8);

    [Fact]
    public void A_vision_word_that_is_a_misreading_of_a_server_word_counts_as_shared()
    {
        var server = Read("THE SOUTHERN LIVING COOKBOOK", "The Southern Living Cookbook", 2007);
        var vision = Read("Che Southern Living Cookbok", "Southern Living Annual Recipes", 2019);

        SameItem(server, vision).ShouldBeTrue("three of its four words are the server's, one of them a letter short");
    }

    [Fact]
    public void Two_different_short_titles_one_edit_apart_are_not_the_same_item()
    {
        SameItem(Read("Heat", "Heat", 1995, WorkKind.Film), Read("Beat", "Beat", 1996, WorkKind.Film)).ShouldBeFalse("words under five letters must be equal");
    }

    [Fact]
    public void A_title_and_the_same_title_with_a_subtitle_of_one_year_are_the_same_item_and_the_server_read_takes_the_box()
    {
        var server = Read("RARE BITS", "Rare bits", 1998);
        var vision = Read("RARE BAT", "Rare Bits: Unusual Origins of Popular Recipes", 1998);

        SameItem(server, vision).ShouldBeTrue();
        SameItem(vision, server).ShouldBeTrue("whichever of the two the server read");
        PlaceShare(server, vision).ShouldBe(1.0, "a base title of two words is a title");
    }

    [Fact]
    public void A_subtitle_the_vision_read_shows_and_the_server_read_does_not_is_another_item()
    {
        var server = Read("Highlander", "Highlander", 1986, WorkKind.Film);
        var vision = Read("Highlander: Counterfeit", "Highlander: Counterfeit", 1986, WorkKind.Film);

        SameItem(server, vision).ShouldBeFalse("the measured loss: the read title names the subtitle");
    }

    [Fact]
    public void A_title_and_the_same_title_with_a_subtitle_of_another_or_an_unknown_year_are_not_the_same_item()
    {
        var server = Read("RARE BITS", "Rare bits", 1998);

        SameItem(server, Read("RARE BAT", "Rare Bits: Unusual Origins of Popular Recipes", 2005)).ShouldBeFalse("another year");
        SameItem(server, Read("RARE BAT", "Rare Bits: Unusual Origins of Popular Recipes", null)).ShouldBeFalse("no year");
        SameItem(Read("RARE BITS", "Rare bits", null), Read("RARE BAT", "Rare Bits: Unusual Origins of Popular Recipes", null)).ShouldBeFalse("neither year known");
    }

    [Fact]
    public void A_base_title_of_one_word_is_the_same_item_but_never_a_place()
    {
        var server = Read("DUNE", "Dune", 1965);
        var vision = Read("DNE", "Dune: Special Edition Notes", 1965);

        SameItem(server, vision).ShouldBeTrue();
        PlaceShare(server, vision).ShouldBeNull("one word is too little to place a box by");
    }

    [Fact]
    public void A_subtitle_after_a_spaced_dash_is_a_subtitle_too()
    {
        var server = Read("QUIET DELTA RUN", "Quiet Delta Run", 2003);
        var vision = Read("QUIET DLTA", "Quiet Delta Run - The Long Way Home", 2003);

        SameItem(server, vision).ShouldBeTrue();
    }

    [Fact]
    public void A_server_read_with_no_box_takes_the_box_of_the_one_piece_that_reads_its_creators_name()
    {
        var ratio = Read("RATIO", "Ratio", creators: ["Michael Ruhlman"]);
        var author = Read("MICHAEL RUHLMAN", "Charcuterie", box: Box(0.4));

        Places([ratio], [author]).ShouldBe([0]);
    }

    [Fact]
    public void A_creator_read_by_the_server_names_the_donor_too_and_a_misread_name_still_counts()
    {
        var ratio = Read("RATIO", "Ratio", creator: "Michael Ruhlman");
        var author = Read("MICHAEL RUHLMAN", "Charcuterie", box: Box(0.4));
        var misread = Read("MICHAEL RUHLMAM", "Charcuterie", box: Box(0.4));

        Places([ratio], [author]).ShouldBe([0]);
        Places([ratio], [misread]).ShouldBe([0], "one edit in a seven letter name");
    }

    [Fact]
    public void An_author_with_two_books_on_the_photo_lends_to_neither()
    {
        var ratio = Read("RATIO", "Ratio", creators: ["Michael Ruhlman"]);
        var twenty = Read("TWENTY", "Twenty", creators: ["Michael Ruhlman"]);
        var author = Read("MICHAEL RUHLMAN", "Charcuterie", box: Box(0.4));

        Places([ratio, twenty], [author]).ShouldBe([null, null]);
    }

    [Fact]
    public void An_author_with_a_second_book_the_server_read_that_a_phone_row_stands_for_lends_to_neither()
    {
        var ratio = Read("RATIO", "Ratio", creators: ["Michael Ruhlman"]);
        var folded = Read("TWENTY", "Twenty", creators: ["Michael Ruhlman"]); // folded into a phone row: not in the reads still to place
        var author = Read("MICHAEL RUHLMAN", "Charcuterie", box: Box(0.4));

        Places([ratio], [author], [ratio, folded]).ShouldBe([null]);
    }

    [Fact]
    public void A_first_name_alone_lends_nothing()
    {
        var ratio = Read("RATIO", "Ratio", creators: ["Michael Ruhlman"]);

        Places([ratio], [Read("MICHAEL", "Michael", box: Box(0.4))]).ShouldBe([null]);
        Places([ratio], [Read("RUHLMAN", "Ruhlman", box: Box(0.4))]).ShouldBe([0], "the last name of four or more letters is the name's last word: it is enough");
    }

    [Fact]
    public void A_last_name_of_fewer_than_four_letters_is_not_enough()
    {
        var read = Read("MISE", "Mise", creators: ["Kim Lee"]);

        Places([read], [Read("KIM LEE", "Kim Lee", box: Box(0.4))]).ShouldBe([null]);
    }

    [Fact]
    public void A_read_with_two_pieces_that_read_its_creator_takes_neither()
    {
        var ratio = Read("RATIO", "Ratio", creators: ["Michael Ruhlman"]);

        Places([ratio], [Read("MICHAEL RUHLMAN", "Charcuterie", box: Box(0.4)), Read("RUHLMAN MICHAEL", "Egg", box: Box(0.7))]).ShouldBe([null]);
    }

    [Fact]
    public void A_piece_that_already_lent_its_box_by_title_does_not_lend_it_again_by_name()
    {
        var ratio = Read("RATIO", "Ratio", creators: ["Michael Ruhlman"]);
        var other = Read("QUILL HARBOR TIDES", "Quill Harbor Tides", creators: ["Michael Ruhlman"]);
        var piece = Read("QUILL HARBOR TIDES MICHAEL RUHLMAN", "Quill Harbor Tides", box: Box(0.4));

        var places = Places([other, ratio], [piece]);

        places.ShouldBe([0, null], "the title pairing goes first, and the piece is used");
    }

    [Fact]
    public void A_piece_at_whose_place_a_longer_read_names_another_book_does_not_lend_by_name()
    {
        var ratio = Read("RATIO", "Ratio", creators: ["Michael Ruhlman"]);
        var author = Read("MICHAEL RUHLMAN", "Charcuterie", box: Box(0.4));
        var title = Read("QUILL HARBOR TIDES", "Quill Harbor Tides", box: Box(0.4));

        PlacesOf([ratio], [new PlaceDonor(author, [title])]).ShouldBe([null]);
    }

    [Fact]
    public void A_server_read_that_has_a_box_is_not_given_another()
    {
        var ratio = Read("RATIO", "Ratio", creators: ["Michael Ruhlman"], box: Box(0.1));

        Places([ratio], [Read("MICHAEL RUHLMAN", "Charcuterie", box: Box(0.4))]).ShouldBe([null]);
    }

    [Fact]
    public void A_donor_the_title_pairing_used_does_not_lend_again_by_a_creators_name()
    {
        var memoir = Read("MICHAEL RUHLMAN COOKBOOK", "Michael Ruhlman Cookbook"); // the donor's words are its title
        var ratio = Read("RATIO", "Ratio", creators: ["Michael Ruhlman"]); // and also its creator's name
        var donor = Read("MICHAEL RUHLMAN", "Charcuterie", box: Box(0.4));

        Places([memoir, ratio], [donor]).ShouldBe([0, null], "one donor, one place");
    }
}
