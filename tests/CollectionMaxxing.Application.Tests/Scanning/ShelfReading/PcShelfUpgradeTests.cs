using CollectionMaxxing.Application.Scanning.Identify;
using CollectionMaxxing.Application.Scanning.ShelfReading;
using CollectionMaxxing.Application.ShelfReading;
using CollectionMaxxing.Domain.Catalog;
using static CollectionMaxxing.Application.Scanning.ShelfReading.PcShelfUpgrade;

namespace CollectionMaxxing.Application.Tests.Scanning.ShelfReading;

// The server-first rule (#814): the server's reads all stand, and a Vision read stands beside them only when it found a release, has two
// title words, is of a kind the server read on the shelf, and is not the same item as a server read. Made-up titles throughout.
public class PcShelfUpgradeTests
{
    private static ShelfRead Read(string readAs, string? best = null, int? year = 2001, WorkKind? kind = WorkKind.Book, WorkKind? readKind = null) =>
        new(readAs, readKind, best, best is null ? null : year, best is null ? null : kind);

    private static ShelfRead Found(string title, WorkKind kind = WorkKind.Book, int? year = 2001) => Read(title, title, year, kind);

    private static ShelfRead[] Server(params ShelfRead[] reads) => reads;

    /// <summary>The places for donors that have nothing else at their place.</summary>
    private static IReadOnlyList<int?> Places(ShelfRead[] server, ShelfRead[] donors) => PlacesOf(server, [.. donors.Select(read => new PlaceDonor(read, []))]);

    [Fact]
    public void Every_server_read_stands_whatever_it_found()
    {
        var decision = Decide(Server(Found("Quill Harbor Tides"), Read("Zebra"), Read("Ashen Lantern Row")), []);

        decision.ServerConfirmed.Count.ShouldBe(3, "one answer per server read: none is dropped");
        decision.VisionKept.ShouldBeEmpty();
    }

    [Fact]
    public void A_vision_read_of_another_book_with_two_words_stands()
    {
        var decision = Decide(Server(Found("Quill Harbor Tides")), [Found("Copper Meadow Song")]);

        decision.VisionKept.ShouldBe([true]);
    }

    [Fact]
    public void A_vision_read_that_found_no_release_is_left_out()
    {
        var decision = Decide(Server(Found("Quill Harbor Tides")), [Read("Copper Meadow Song"), Found("Velvet Orchard Road")]);

        decision.VisionKept.ShouldBe([false, true]);
    }

    [Fact]
    public void A_vision_read_of_one_title_word_is_left_out_and_stop_words_and_single_letters_do_not_count()
    {
        var decision = Decide(
            Server(Found("Quill Harbor Tides")),
            [Read("Copper", "Copper Meadow Song"), Read("The Copper A", "Copper Meadow Song"), Read("Copper Meadow", "Copper Meadow Song")]);

        decision.VisionKept.ShouldBe([false, false, true]);
    }

    [Fact]
    public void A_vision_read_of_a_kind_no_server_read_names_is_left_out()
    {
        var decision = Decide(Server(Found("Quill Harbor Tides")), [Found("Copper Meadow Song", WorkKind.Game), Found("Velvet Orchard Road", WorkKind.Book)]);

        decision.VisionKept.ShouldBe([false, true]);
    }

    [Fact]
    public void A_film_and_a_tv_show_are_one_family_and_a_server_read_names_its_family_by_the_kind_it_was_read_as_when_it_found_nothing()
    {
        var decision = Decide(
            Server(Read("Signal Over Marsh", readKind: WorkKind.Film), Found("Pebble Kart Rally", WorkKind.Game)),
            [Found("Copper Meadow Song", WorkKind.Tv), Found("Velvet Orchard Road", WorkKind.Film), Found("Ashen Lantern Row", WorkKind.Book)]);

        decision.VisionKept.ShouldBe([true, true, false]);
    }

    [Fact]
    public void A_server_read_names_its_family_by_its_release_before_the_kind_it_was_read_as()
    {
        var decision = Decide(
            Server(Read("Quill Harbor Tides", "Quill Harbor Tides", kind: WorkKind.Game, readKind: WorkKind.Book)),
            [Found("Copper Meadow Song", WorkKind.Book), Found("Velvet Orchard Road", WorkKind.Game)]);

        decision.VisionKept.ShouldBe([false, true]);
    }

    [Fact]
    public void A_vision_read_whose_release_has_the_title_of_a_server_reads_release_is_the_same_item_in_any_year()
    {
        var decision = Decide(Server(Found("Quill Harbor Tides", year: 2001)), [Read("Harbor Tidings Quarterly", "Quill Harbor Tides", year: 1987)]);

        decision.VisionKept.ShouldBe([false]);
    }

    [Fact]
    public void Two_thirds_of_a_vision_reads_words_among_a_server_reads_words_is_the_same_item()
    {
        var decision = Decide(
            Server(Read("Quill Harbor", "Tides of Quill")),
            [
                Read("Quill Harbor Lantern", "Lantern Shelf Almanac"), // 2 of 3 words: quill, harbor
                Read("Tides Copper", "Copper Bay Almanac"), // 1 of 2: tides is the server's best title, copper is not
                Read("Harbor Tides Quill", "Bay Atlas Volume"), // 3 of 3, from the read title and the best title together
            ]);

        decision.VisionKept.ShouldBe([false, true, false]);
    }

    [Fact]
    public void A_vision_read_whose_words_are_only_in_a_server_reads_best_title_is_the_same_item()
    {
        var decision = Decide(Server(Read("Tidings", "Quill Harbor Tides")), [Read("Quill Harbor", "Lantern Shelf Almanac")]);

        decision.VisionKept.ShouldBe([false], "quill and harbor are words of the server read's release, not of what it read");
    }

    [Fact]
    public void A_server_read_with_no_reads_leaves_the_phone_as_it_is()
    {
        var decision = Decide([], [Read("Copper"), Found("Velvet Orchard Road")]);

        decision.PhoneStands.ShouldBeTrue();
        decision.VisionKept.ShouldBe([true, true]);
    }

    [Fact]
    public void A_server_read_that_named_no_release_leaves_the_phone_as_it_is_and_its_reads_still_stand()
    {
        var decision = Decide(Server(Read("Zebra Opus"), Read("Ashen Lantern Row")), [Read("Copper", "Copper Meadow Song"), Found("Velvet Orchard Road", WorkKind.Game)]);

        decision.PhoneStands.ShouldBeTrue();
        decision.ServerConfirmed.ShouldBe([false, false]);
        decision.VisionKept.ShouldBe([true, true]);
    }

    [Fact]
    public void One_server_read_that_named_a_release_is_evidence_enough()
    {
        var decision = Decide(Server(Read("Zebra Opus"), Found("Quill Harbor Tides")), [Read("Copper", "Copper Meadow Song")]);

        decision.PhoneStands.ShouldBeFalse();
        decision.VisionKept.ShouldBe([false]);
    }

    [Fact]
    public void A_server_read_is_confirmed_only_when_a_vision_read_names_the_same_release_title_and_year()
    {
        var decision = Decide(
            Server(Found("Quill Harbor Tides", year: 2001), Found("Copper Meadow Song", year: 2001), Found("Velvet Orchard Road")),
            [Found("Quill Harbor Tides", year: 2001), Found("Copper Meadow Song", year: 1999)]);

        decision.ServerConfirmed.ShouldBe([true, false, false]);
    }

    [Fact]
    public void A_server_read_that_found_nothing_is_never_confirmed()
    {
        var decision = Decide(Server(Read("Quill Harbor Tides")), [Read("Quill Harbor Tides")]);

        decision.ServerConfirmed.ShouldBe([false]);
    }

    [Fact]
    public void A_server_read_is_placed_at_the_phone_read_of_the_same_title()
    {
        Places([Found("Quill Harbor Tides")], [Found("Copper Meadow Song"), Found("Quill Harbor Tides")]).ShouldBe([1]);
    }

    [Fact]
    public void A_server_read_is_placed_at_a_fragment_that_shares_two_of_its_words()
    {
        Places([Found("Quill Harbor Tides")], [Read("Quill Harbor")]).ShouldBe([0]);
    }

    [Fact]
    public void The_donor_sharing_the_most_words_wins_and_a_tie_goes_to_the_earlier_donor()
    {
        var server = Found("Quill Harbor Tides Almanac");

        Places([server], [Read("Quill Harbor Tides"), Read("Quill Harbor Tides Almanac")]).ShouldBe([1], "all of its words are the server's");
        Places([server], [Read("Harbor Tides Almanac"), Read("Quill Harbor Tides")]).ShouldBe([0], "equal shares: the earlier donor");
    }

    [Fact]
    public void A_donor_is_used_once_and_goes_to_the_server_read_it_shares_most_with_even_when_that_read_comes_later()
    {
        // Share with "Philosopher's Stone" is lower than with "Chamber Of Secrets": the best pair goes first, not the first server read.
        var places = Places([Found("Harry Potter Philosopher Stone Saga"), Found("Harry Potter Chamber")], [Read("Harry Potter Chamber")]);

        places.ShouldBe([null, 0]);
    }

    [Fact]
    public void A_donor_whose_two_best_server_reads_are_close_lends_to_neither()
    {
        // Shares 0.8 and 0.8 (a tie) lend to neither; shares 1.0 and 0.67 are far enough apart for the closer one to take it.
        Places([Found("Quill Harbor Tides"), Found("Quill Harbor Redux")], [Read("Quill Harbor")]).ShouldBe([null, null]);
        Places([Found("Quill Harbor"), Found("Quill Harbor Tides Redux")], [Read("Quill Harbor")]).ShouldBe([0, null]);
    }

    [Fact]
    public void A_server_read_of_one_word_or_one_shared_word_has_no_place()
    {
        Places([Read("Zebra")], [Read("Zebra")]).ShouldBe([null], "a one-word title");
        Places([Found("Quill Harbor Tides")], [Read("Tides")]).ShouldBe([null], "one word in common");
        Places([Found("Quill Harbor Tides")], [Read("Copper Meadow Song")]).ShouldBe([null], "no word in common");
        Places([Found("Quill Harbor Tides")], []).ShouldBe([null], "nothing to place it at");
    }

    [Fact]
    public void A_fragment_does_not_lend_to_a_server_read_when_a_longer_read_at_its_place_names_another_book()
    {
        var full = Read("Lord Rings Two Towers", "Lord Rings Two Towers");
        var fragment = Read("Lord Rings");
        var returnOfTheKing = Found("Lord Rings Return King");

        PlacesOf([returnOfTheKing], [new PlaceDonor(fragment, [full])]).ShouldBe([null], "the longer read at that place is another book");
        PlacesOf([returnOfTheKing], [new PlaceDonor(fragment, [])]).ShouldBe([0], "alone at its place, the fragment is the place of the title that replaces it");
        PlacesOf([returnOfTheKing], [new PlaceDonor(fragment, [Read("Lord")])]).ShouldBe([0], "a one-word read at the place is no evidence");
        PlacesOf([returnOfTheKing], [new PlaceDonor(fragment, [Read("Lord Rings Return King")])]).ShouldBe([0], "a read at the place that agrees does not block");
    }

    [Fact]
    public void A_one_word_title_named_by_both_best_releases_has_no_place()
    {
        Places([Found("Dune")], [Found("Dune")]).ShouldBe([null], "equal best titles of one word are not a place");
        Places([Found("Dune Messiah")], [Found("Dune Messiah")]).ShouldBe([0], "equal best titles of two words are");
    }

    private static ShelfRead At(ShelfRead read, double x, double y = 0.1, double width = 0.1, double height = 0.8) => read with { Box = new ReadBox(x, y, width, height) };

    private const string Flames = "A Court of Silver Flames";

    [Fact]
    public void Two_vision_reads_of_one_release_apart_keep_the_copy_the_server_did_not_read()
    {
        var server = Server(Read("A Court of Silver Flames", Flames));
        var vision = new[] { At(Read("ACourt of Silver Flames", Flames), 0.1), At(Read("Y COURT OF ILVER FLAMES", Flames), 0.6) };

        var decision = Decide(server, vision);

        decision.VisionKept.ShouldBe([true, false], "two copies, one read by the server: the first of Vision's is the second copy, in Vision's order");
    }

    [Fact]
    public void Vision_reads_of_one_release_that_overlap_are_one_spine_not_copies()
    {
        // One spine's two lines: they share part of the smaller box (not half, so not "the same place", but not apart either).
        var server = Server(Found("The Staub Cookbook"));
        var vision = new[]
        {
            At(Read("THE Staub COOKBOOK", "The Staub Cookbook"), 0.10, 0.1, 0.10, 0.50),
            At(Read("MODERN RECIPES FOR CLASSIC CAST IRON", "The Staub Cookbook"), 0.10, 0.4, 0.10, 0.50),
        };
        vision[0].Box!.Value.OverlapShare(vision[1].Box!.Value).ShouldBeGreaterThan(0);

        Decide(server, vision).VisionKept.ShouldBe([false, false]);
    }

    [Fact]
    public void Two_whole_title_reads_that_share_part_of_a_box_are_one_spine_not_copies()
    {
        // The real case: two readings of one spine that partly overlap. They share 0.4 of the smaller box: more than nothing, less than the
        // half SamePlaceAs needs, so only the shares-nothing test keeps them from becoming a wrong extra copy.
        var server = Server(Found(Flames));
        var vision = new[]
        {
            At(Read("ACourt of Silver Flames", Flames), 0.1, 0.1, 0.1, 0.5),
            At(Read("Y COURT OF ILVER FLAMES", Flames), 0.1, 0.4, 0.1, 0.5),
        };
        vision[0].Box!.Value.OverlapShare(vision[1].Box!.Value).ShouldBe(0.4, 1e-9);
        vision[0].Box!.Value.SamePlaceAs(vision[1].Box!.Value).ShouldBeFalse();

        Decide(server, vision).VisionKept.ShouldBe([false, false]);
    }

    [Fact]
    public void A_vision_read_with_no_box_is_never_a_copy()
    {
        var server = Server(Found(Flames));

        Decide(server, [At(Read("ACourt of Silver Flames", Flames), 0.1), Read("Y COURT OF ILVER FLAMES", Flames)]).VisionKept.ShouldBe([false, false]);
        Decide(server, [Read("ACourt of Silver Flames", Flames), Read("Y COURT OF ILVER FLAMES", Flames)]).VisionKept.ShouldBe([false, false]);
    }

    [Fact]
    public void As_many_copies_as_vision_saw_and_no_more()
    {
        var vision = new[] { At(Read("ACourt of Silver Flames", Flames), 0.1), At(Read("Y COURT OF ILVER FLAMES", Flames), 0.6) };

        Decide(Server(Found(Flames), Found(Flames)), vision).VisionKept.ShouldBe([false, false], "the server read both copies: nothing extra");
        Decide(Server(Found(Flames)), vision).VisionKept.ShouldBe([true, false], "the server read one: one extra");
    }

    [Fact]
    public void A_copy_still_needs_the_family_the_server_read()
    {
        var film = Read("Court Silver Flames", Flames, kind: WorkKind.Film);

        Decide(Server(Found(Flames, WorkKind.Book)), [At(film, 0.1), At(film, 0.6)]).VisionKept.ShouldBe([false, false]);
    }

    [Fact]
    public void Shuffling_vision_reads_of_other_releases_does_not_change_which_copies_are_kept()
    {
        var first = At(Read("ACourt of Silver Flames", Flames), 0.1);
        var second = At(Read("Y COURT OF ILVER FLAMES", Flames), 0.6);
        ShelfRead[] others =
        [
            At(Found("Velvet Orchard Road"), 0.3), At(Found("Copper Meadow Song"), 0.4), At(Read("Copper", "Copper Meadow Song"), 0.45), At(Found("Quill Harbor Tides"), 0.8),
        ];
        var server = Server(Found(Flames), Found("Quill Harbor Tides"));

        foreach (var order in new[] { others, [.. others.Reverse()], [others[2], others[0], others[3], others[1]] })
        {
            ShelfRead[] reads = [first, .. order, second];
            var decision = Decide(server, reads);
            reads.Where((read, i) => decision.VisionKept[i] && read.Release == first.Release).ShouldBe([first], "the same copy is kept whatever the other releases' order");
            decision.VisionKept.Count(kept => kept).ShouldBe(3, "the copy, and the two other books the rule kept before");
        }
    }

    [Fact]
    public void A_one_word_read_that_is_a_title_run_together_stands()
    {
        var server = Server(Read("Next to Kin", "Next to You"));

        Decide(server, [Read("nextotKin", "Next of Kin")]).VisionKept.ShouldBe([true]);
    }

    [Theory]
    [InlineData("GID", "Kennedy")]
    [InlineData("WARNING", "Warning")]
    [InlineData("RAZORBILL", "Razorbill (A Caz Flood Mystery)")]
    [InlineData("RACHELD", "Man and the moon")]
    [InlineData("SCHWARZENEGGE", "Schwarzenegger: Total Rebuild")]
    public void Other_one_word_reads_are_still_dropped(string read, string best) =>
        Decide(Server(Found("Quill Harbor Tides")), [Read(read, best)]).VisionKept.ShouldBe([false]);

    [Fact]
    public void A_run_together_read_too_short_is_dropped()
    {
        Decide(Server(Found("Quill Harbor Tides")), [Read("abcde", "Ab Cde")]).VisionKept.ShouldBe([false], "five letters: under the six it needs");
        Decide(Server(Found("Quill Harbor Tides")), [Read("abcdef", "Ab Cdef")]).VisionKept.ShouldBe([true]);
    }

    [Fact]
    public void A_run_together_read_still_needs_its_kind_and_must_not_be_the_servers_item()
    {
        Decide(Server(Found("Quill Harbor Tides")), [Read("nextotKin", "Next of Kin", kind: WorkKind.Game)]).VisionKept.ShouldBe([false]);
        Decide(Server(Read("Next of Kin", "Next of Kin")), [Read("nextotKin", "Next of Kin")]).VisionKept.ShouldBe([false]);
    }

    [Fact]
    public void A_release_the_server_never_read_gets_no_copies_from_two_fragments_apart()
    {
        var server = Server(Found("Quill Harbor Tides"));

        Decide(server, [At(Read("GID", "Kennedy"), 0.1), At(Read("GID", "Kennedy"), 0.6)]).VisionKept.ShouldBe([false, false]);
        Decide(server, [At(Read("Copper", "Copper Meadow Song"), 0.1), At(Read("Copper", "Copper Meadow Song"), 0.6)]).VisionKept.ShouldBe([false, false]);
        Decide(server, [At(Read("HIGHLANDER", "Highlander"), 0.1), At(Read("HIGHLANDER", "Highlander"), 0.6)]).VisionKept
            .ShouldBe([false, false], "even whole-title reads: with no server read of the release, the per-read test alone decides");
    }

    [Fact]
    public void A_fragment_apart_from_a_full_read_of_a_release_the_server_read_once_is_not_a_copy()
    {
        var server = Server(Found(Flames));

        Decide(server, [At(Read("ACourt of Silver Flames", Flames), 0.1), At(Read("FLAMES", Flames), 0.6)]).VisionKept.ShouldBe([false, false]);
        Decide(server, [At(Read("FLAMES", Flames), 0.1), At(Read("ACourt of Silver Flames", Flames), 0.6), At(Read("Y COURT OF ILVER FLAMES", Flames), 0.8)]).VisionKept
            .ShouldBe([false, true, false], "two full reads and one server read: one copy, and not the fragment");
    }

    [Fact]
    public void Two_one_word_reads_of_a_one_word_title_apart_keep_one_copy_when_the_server_read_it_once()
    {
        var server = Server(Found("Highlander", WorkKind.Film));

        Decide(server, [At(Read("HIGHLANDER", "Highlander", kind: WorkKind.Film), 0.1), At(Read("HIGHLANDER", "Highlander", kind: WorkKind.Film), 0.6)]).VisionKept
            .ShouldBe([true, false]);
    }

    [Fact]
    public void A_sequel_number_does_not_make_a_one_word_read_a_title_run_together()
    {
        var server = Server(Found("Quill Harbor Tides"));

        Decide(server, [Read("HALLOWEEN", "Halloween II")]).VisionKept.ShouldBe([false]);
        Decide(server, [Read("HALLOWEEN", "Halloween 2")]).VisionKept.ShouldBe([false]);
        Decide(server, [Read("nextotKin", "Next of Kin")]).VisionKept.ShouldBe([true]);
    }

    [Fact]
    public void A_one_word_read_one_edit_over_the_budget_is_dropped()
    {
        var server = Server(Found("Quill Harbor Tides"));

        Decide(server, [Read("nextotkin", "Next of Kin")]).VisionKept.ShouldBe([true], "1 edit in 9 letters: allowed");
        Decide(server, [Read("nextotkon", "Next of Kin")]).VisionKept.ShouldBe([false], "2 edits in 9 letters: one allowed");
    }

    [Fact]
    public void Three_reads_of_one_release_where_two_overlap_and_one_is_apart_add_no_copy()
    {
        var server = Server(Found(Flames));
        var overlapping = new[]
        {
            At(Read("ACourt of Silver Flames", Flames), 0.10), At(Read("ACourt of Silver Flames", Flames), 0.15), At(Read("ACourt of Silver Flames", Flames), 0.60),
        };

        Decide(server, overlapping).VisionKept.ShouldBe([false, false, false]);
    }

    [Theory]
    [InlineData(ShelfReadStatus.Ok, true)]
    [InlineData(ShelfReadStatus.CutShort, true)]
    [InlineData(ShelfReadStatus.TimedOut, false)]
    [InlineData(ShelfReadStatus.Unavailable, false)]
    [InlineData(ShelfReadStatus.Off, false)]
    public void Only_a_read_that_answered_or_was_cut_short_is_used(ShelfReadStatus status, bool usable) =>
        IsUsable(status).ShouldBe(usable);
}
