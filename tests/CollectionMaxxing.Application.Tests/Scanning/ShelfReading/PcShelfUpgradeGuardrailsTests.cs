using CollectionMaxxing.Application.Scanning.Identify;
using CollectionMaxxing.Domain.Catalog;
using static CollectionMaxxing.Application.Scanning.ShelfReading.PcShelfUpgrade;

namespace CollectionMaxxing.Application.Tests.Scanning.ShelfReading;

// The guardrails on the phone's reads that stand beside the server's read (#877): G1 the photo's leading family, G2a banner words, G4a a
// creator's name, G4b part of a server release, G4c numbers are not title words. Each is a further condition of the per-read test, so a kept
// copy (R2) and a server read are never touched. Titles are the ones on the owner's real VHS shelf and in the eval's measured rows.
public class PcShelfUpgradeGuardrailsTests
{
    private static ShelfRead Read(
        string readAs,
        string? best,
        WorkKind kind = WorkKind.Film,
        string[]? lines = null,
        string? creator = null,
        string[]? creators = null,
        ReadBox? box = null) =>
        new(readAs, null, best, best is null ? null : 2001, best is null ? null : kind, box, lines, creator, creators);

    private static ShelfRead Found(string title, WorkKind kind = WorkKind.Film, string[]? lines = null, ReadBox? box = null) =>
        Read(title, title, kind, lines, box: box);

    private static ReadBox Spine(int index) => new(0.05 * index, 0.1, 0.04, 0.8);

    private static readonly string[] Films = ["Plagemaster", "The Lion King", "Pocahontas", "The Little Mermaid"];

    private static ShelfRead[] FilmShelf(params ShelfRead[] extra) => [.. Films.Select(title => Found(title)), .. extra];

    // ---- G1: the photo's leading family

    [Fact]
    public void A_book_row_does_not_stand_on_a_shelf_where_films_lead_even_when_two_server_reads_matched_book_records()
    {
        var server = FilmShelf(Found("Fievel goes west", WorkKind.Book), Found("The Return of Jafar", WorkKind.Book));

        var decision = Decide(server, [Read("CAlS &DOGS", "Kids & Dogs", WorkKind.Book), Read("Aladdin Rising", "Aladdin Rising", WorkKind.Film)]);

        decision.VisionKept.ShouldBe([false, true], "six films lead two books: the book row is left out, the film row stands");
    }

    [Fact]
    public void Families_tied_for_most_server_reads_all_count()
    {
        var server = new[] { Found("Plagemaster"), Found("Pocahontas"), Found("The Lion King"), Found("Belle's Magical World", WorkKind.Book), Found("Quill Harbor Tides", WorkKind.Book), Found("Copper Meadow Song", WorkKind.Book) };

        var decision = Decide(server, [Found("Velvet Orchard Road", WorkKind.Book), Found("Ashen Lantern Row", WorkKind.Film), Found("Pebble Kart Rally", WorkKind.Game)]);

        decision.VisionKept.ShouldBe([true, true, false], "three books and three films both count; no server read names a game");
    }

    // ---- G2a: banner words

    private static ShelfRead[] DisneySpines(int count) =>
        [.. Enumerable.Range(0, count).Select(i => Read($"VALT DiSNEY HOME VIDEO {i}", null, lines: ["WALT DISNEY", "HOME VIDEO"], box: Spine(i)))];

    [Fact]
    public void A_read_made_only_of_words_printed_on_three_spines_does_not_stand()
    {
        var banner = Read("WALT DiSNEp", "Walt Disney", WorkKind.Film, ["WALT DiSNEp"], box: Spine(9));

        Decide(FilmShelf(), [.. DisneySpines(3), banner]).VisionKept[^1].ShouldBeFalse("walt and disney are on four spines");
    }

    [Fact]
    public void A_read_with_one_word_that_is_not_a_banner_word_stands()
    {
        var read = Read("WALT DISNEY PINOCCHIO", "Walt Disney Pinocchio", WorkKind.Film, ["WALT DISNEY", "PINOCCHIO"], box: Spine(9));

        Decide(FilmShelf(), [.. DisneySpines(3), read]).VisionKept[^1].ShouldBeTrue();
    }

    [Fact]
    public void A_word_printed_on_only_two_spines_is_not_a_banner_word()
    {
        var banner = Read("WALT DiSNEp", "Walt Disney", WorkKind.Film, ["WALT DiSNEp"], box: Spine(9));

        Decide(FilmShelf(), [.. DisneySpines(1), banner]).VisionKept[^1].ShouldBeTrue("two spines say it, the third is the read itself: with three spines it would not");
    }

    [Fact]
    public void Two_reads_of_one_spine_count_as_one_spine()
    {
        var banner = Read("WALT DiSNEp", "Walt Disney", WorkKind.Film, ["WALT DiSNEp"], box: new ReadBox(0.9, 0.1, 0.04, 0.8));
        var sameSpine = Read("WALT DISNEY", null, box: new ReadBox(0.9, 0.12, 0.04, 0.4));

        Decide(FilmShelf(), [.. DisneySpines(1), banner, sameSpine]).VisionKept[1].ShouldBeTrue("the read and the read at its place are one spine: two spines in all");
    }

    [Fact]
    public void A_read_with_no_box_is_its_own_spine_and_words_under_three_letters_are_never_banner_words()
    {
        var spines = Enumerable.Range(0, 4).Select(i => Read($"TV GUIDE {i}", null, lines: ["TV"], box: null)).ToArray();

        Decide(FilmShelf(), [.. spines, Read("TV Copper", "TV Copper", WorkKind.Film)]).VisionKept[^1].ShouldBeTrue();
    }

    // ---- G4a: a creator's name

    private static ShelfRead[] BackmanShelf(string creator) =>
        [.. FilmShelf(), Read("A MAN CALLED OVE", "A Man Called Ove", WorkKind.Film, creator: creator, creators: [creator])];

    [Fact]
    public void A_read_of_a_creators_name_whose_match_is_a_book_about_them_does_not_stand_when_a_server_read_has_that_creator()
    {
        var server = BackmanShelf("Fredrik Backman");
        var author = Read("FREDRIK BACKMAN", "Fredrik Backman", WorkKind.Film);

        Decide(server, [author]).VisionKept.ShouldBe([false]);
        Decide(BackmanShelf("Someone Else"), [author]).VisionKept.ShouldBe([true], "no server read names them");
    }

    [Fact]
    public void A_creator_of_the_best_release_counts_and_two_thirds_of_the_words_are_enough()
    {
        var server = new[]
        {
            Read("Quill Harbor Tides", "Quill Harbor Tides", WorkKind.Film, creators: ["Madeline Miller"]), Found("Plagemaster"), Found("Pocahontas"),
        };

        Decide(server, [Read("RCE MADELINE MILLER", "Madeline", WorkKind.Film)]).VisionKept.ShouldBe([false], "two of three words are the name and the release shares one");
        Decide(server, [Read("RCE MADELINE", "Madeline Cooper", WorkKind.Film)]).VisionKept.ShouldBe([true], "one word of two is not two thirds");
        Decide(server, [Read("RCE MADELINE ROAD", "Copper Meadow", WorkKind.Film)]).VisionKept.ShouldBe([true], "the release shares no word with the name");
        Decide(server, [Read("MADELINE ROAD HOUSE", "Madeline", WorkKind.Film)]).VisionKept.ShouldBe([true], "one word of three is not two thirds");
    }

    [Fact]
    public void A_read_with_the_authors_name_printed_beside_a_real_title_stands_when_its_release_shares_no_word_with_the_name()
    {
        var server = new[]
        {
            Read("Quill Harbor Tides", "Quill Harbor Tides", WorkKind.Book, creator: "Lana Ferguson", creators: ["Lana Ferguson"]),
        };

        // two of its three words are the name (two thirds), but the match is the book itself: the name is not the title
        Decide(server, [Read("LANA FERGUSON NOVEL", "Hard Rain", WorkKind.Book)]).VisionKept.ShouldBe([true]);
        Decide(server, [Read("LANA FERGUSON NOVEL", "Ferguson Rain", WorkKind.Book)]).VisionKept.ShouldBe([false], "the same read, once its release shares a word with the name");
    }

    // ---- G4b: part of a server release

    [Fact]
    public void A_read_whose_release_is_part_of_a_server_reads_release_does_not_stand()
    {
        var server = FilmShelf(Found("The Stone Diaries"));

        Decide(server, [Read("IHE STONE ROMANGING", "Stone", WorkKind.Film)]).VisionKept.ShouldBe([false], "stone is a strict subset of stone and diaries");
        Decide(server, [Read("IHE STONE ROMANGING", "Stone Cold Harbor", WorkKind.Film)]).VisionKept.ShouldBe([true], "not a subset");
        Decide(server, [Read("IHE STONE ROMANGING", "The Stone Diaries", WorkKind.Film)]).VisionKept.ShouldBe([false], "the same release is the same item");
    }

    [Fact]
    public void A_read_whose_release_has_words_a_server_release_lacks_and_the_read_does_not_show_does_not_stand()
    {
        var server = FilmShelf(Found("Contact"));

        Decide(server, [Read("COPPER MEADOW CONTACT", "Contact Emergency Services", WorkKind.Film)]).VisionKept.ShouldBe([false], "emergency and services are nowhere in the read");
    }

    [Fact]
    public void A_read_whose_release_has_extra_words_that_are_in_its_title_or_lines_stands()
    {
        var server = FilmShelf(Found("Contact"));

        Decide(server, [Read("COPPER MEADOW CONTACT", "Contact Emergency", WorkKind.Film, ["EMERGENCY"])]).VisionKept.ShouldBe([true], "the extra word is in the lines");
        Decide(server, [Read("EMERGENCY CONTACT ROAD", "Contact Emergency", WorkKind.Film)]).VisionKept.ShouldBe([true], "and in the title");
        Decide(server, [Read("COPPER MEADOW CONTACT", "Contact Emergency Services", WorkKind.Film, ["EMERGENCY"])]).VisionKept.ShouldBe([true], "one extra word shown is enough: only when none shows is it left out");
    }

    // ---- G4c: numbers are not title words

    [Fact]
    public void A_read_of_numbers_alone_does_not_stand_and_a_number_does_not_count_as_a_title_word()
    {
        var server = FilmShelf();

        Decide(server, [Read("+1 10 56", "10+1", WorkKind.Film)]).VisionKept.ShouldBe([false]);
        Decide(server, [Read("Catch 22", "Catch-22 Yossarian", WorkKind.Film)]).VisionKept.ShouldBe([false], "catch is one word");
        Decide(server, [Read("Catch 22 Yossarian", "Catch-22 Yossarian", WorkKind.Film)]).VisionKept.ShouldBe([true], "catch and yossarian");
    }

    [Fact]
    public void A_title_run_together_is_still_read_as_before_numbers_or_not()
    {
        Decide(FilmShelf(), [Read("nextotKin", "Next of Kin", WorkKind.Film)]).VisionKept.ShouldBe([true]);
    }

    // ---- copies and server reads are untouched

    [Fact]
    public void A_second_copy_of_a_release_the_server_read_is_kept_whatever_the_guardrails_say_of_its_words()
    {
        var flames = "Silver Flames Court";
        var server = new[] { Found(flames), Found("Plagemaster"), Found("Pocahontas") };
        var flamesLines = new[] { "SILVER FLAMES COURT" };
        var banner = Enumerable.Range(0, 3).Select(i => Read($"x{i}", null, lines: flamesLines, box: Spine(i + 5)));
        var vision = new[]
        {
            Found(flames, WorkKind.Film, flamesLines, Spine(0)),
            Found(flames, WorkKind.Film, flamesLines, Spine(2)),
        }.Concat(banner).ToArray();

        var decision = Decide(server, vision);

        decision.VisionKept.Take(2).ShouldBe([true, false], "the first of Vision's reads is the copy, kept though every word is a banner word");
        decision.ServerConfirmed.Count.ShouldBe(3);
    }

    // ---- the owner's shelf of VHS tapes (2026-11-29, #871)

    [Fact]
    public void On_the_real_tape_shelf_only_the_two_right_phone_reads_and_S_Y_Joy_stand_beside_the_servers_reads()
    {
        string[] disney = ["WALT DISNEY", "HOME VIDEO", "MASTERPIECE COLLECTION"]; // lines made up: Disney is printed on most of the spines
        var server = new[]
        {
            Found("Plagemaster"), Found("Walt Disney's FANTASIA"), Found("Cats & Dogs"), Found("THE LION KING"), Found("POCAHONTAS"),
            Found("THE LITTLE MERMAID"), Found("HONEY I SHRUNK THE KIDS"), Found("AN AMERICAN TAIL"), Found("Belle's Magical World"),
            Found("The Rescuers Down Under"), Found("Adventures in Slumberland"),
            Found("Fievel goes west: an American tail [video].", WorkKind.Book), Found("The Return of Jafar", WorkKind.Book),
        };
        var vision = new[]
        {
            Read("CAlS &DOGS", "Kids & Dogs", WorkKind.Book, ["CATS", "DOGS"], box: Spine(0)),
            Read("HÜNCHBACK® NOTRE DAME", "The Hunchback of Notre Dame", WorkKind.Film, ["HUNCHBACK", "NOTRE DAME", .. disney], box: Spine(1)),
            Read("VALT DiSNEY HOME VIDEOP", "Walt Disney: Conversations", WorkKind.Book, disney, box: Spine(2)),
            Read("A AMDRICAN IAIT,", "The American", WorkKind.Book, ["AN AMERICAN TAIL"], box: Spine(3)),
            Read("Cals Don't Dance", "Cats Don't Dance", WorkKind.Film, ["CATS DON'T DANCE", .. disney], box: Spine(4)),
            Read("(ALT DiSNEY", "Walt Disney: Conversations", WorkKind.Book, disney, box: Spine(5)),
            Read("Saan S y oye", "S/Y Joy", WorkKind.Film, ["SAAN"], box: Spine(6)),
            Read("WALT DiSNEp", "Walt Disney", WorkKind.Book, disney, box: Spine(7)),
            Read("WALI DISNERS FANTASIA", "Walt Disney: Conversations", WorkKind.Book, disney, box: Spine(8)),
            Read("+1 10 56", "10+1", WorkKind.Film, ["10", "56"], box: Spine(9)),
        };

        var decision = Decide(server, vision);

        decision.VisionKept.ShouldBe([false, true, false, false, true, false, true, false, false, false]);
    }
}
