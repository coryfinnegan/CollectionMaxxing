using CollectionMaxxing.Application.Scanning.ShelfReading;

namespace CollectionMaxxing.Application.Tests.Scanning.ShelfReading;

// Which row or rows of a cover snap show, over every combination of up to two phone reads and one server read.
public class CoverCardTests
{
    public enum Answer
    {
        A,
        B,
        None,
        Pending,
        GaveUp,
    }

    public enum Mark
    {
        Undecided,
        Accepted,
        Rejected,
        OwnedByDefault, // the server's own default for an owned release: not the person's, so it reads as undecided
    }

    private static readonly PcShelfUpgrade.ReleaseKey KeyA = new("harbor", 1990);
    private static readonly PcShelfUpgrade.ReleaseKey KeyB = new("lantern", 1991);

    private static CoverRow Row(bool server, Answer answer, bool coded = false, Mark mark = Mark.Undecided) => new(
        server,
        answer switch
        {
            Answer.Pending => CoverLookup.Pending,
            Answer.None => CoverLookup.Nothing,
            Answer.GaveUp => CoverLookup.GaveUp,
            _ => CoverLookup.Named,
        },
        answer switch { Answer.A => KeyA, Answer.B => KeyB, _ => null },
        Coded: coded,
        Hand: mark switch { Mark.Accepted => CoverHand.Kept, Mark.Rejected => CoverHand.Rejected, _ => CoverHand.Untouched });

    private static IEnumerable<CoverRow> PhoneRows() =>
        from answer in Enum.GetValues<Answer>()
        from coded in new[] { false, true }
        from mark in Enum.GetValues<Mark>()
        select Row(server: false, answer, coded, mark);

    private static IEnumerable<CoverRow> ServerRows() =>
        from answer in Enum.GetValues<Answer>()
        from mark in Enum.GetValues<Mark>()
        select Row(server: true, answer, mark: mark);

    private static IEnumerable<List<CoverRow>> Snaps()
    {
        var phones = PhoneRows().ToList();
        var servers = ServerRows().Cast<CoverRow?>().Prepend(null).ToList();
        foreach (var server in servers)
        {
            List<CoverRow> tail = server is null ? [] : [server];
            yield return tail;
            foreach (var first in phones)
            {
                yield return [first, .. tail];
                foreach (var second in phones)
                {
                    yield return [first, second, .. tail];
                }
            }
        }
    }

    [Fact]
    public void Every_combination_keeps_the_promises()
    {
        var broken = new List<string>();
        foreach (var rows in Snaps())
        {
            var verdict = CoverCard.Pick(rows);
            var shown = rows.Where((_, i) => verdict.Shown[i]).ToList();
            var person = rows.Where(r => r.Hand == CoverHand.Kept).ToList();
            var server = rows.SingleOrDefault(r => r.Server);
            var phoneOnly = rows.Where(r => !r.Server && r.Hand != CoverHand.Rejected).ToList();
            var refused = server?.Release is { } key && rows.Any(r => r.Hand == CoverHand.Rejected && r.Release == key);

            void Require(bool holds, string promise)
            {
                if (!holds && broken.Count < 10)
                {
                    broken.Add($"{promise}: {string.Join(" | ", rows)} => {string.Join(",", verdict.Shown)}");
                }
            }

            Require(shown.All(r => r.Hand != CoverHand.Rejected), "a rejected row is never a card");
            Require(person.Count == 0 || shown.SequenceEqual(person), "the person's rows stand alone");
            Require(person.Count == 0 || !verdict.MayAdd, "nothing is added beside the person's row");
            Require(shown.Count <= 1 || person.Count > 1 || (shown.All(r => !r.Server) && phoneOnly.Count > 1), "one card");
            var refusedOnly = refused && phoneOnly.Count == 0;
            Require(shown.Count > 0 || refusedOnly || rows.All(r => r.Hand == CoverHand.Rejected), "never no card");

            // The verdict is a function of the rows as they are: where they stand in the list breaks only a tie between two coded reads
            // (the earlier row was made first; no answer moves a row).
            var turned = Enumerable.Reverse(rows).ToList();
            var other = CoverCard.Pick(turned);
            var shownTurned = turned.Where((_, i) => other.Shown[i]).ToList();
            var tie = rows.Count(r => !r.Server && r.Coded && r.Release is not null) > 1;
            var same = shown.Count == shownTurned.Count && (tie || shown.All(shownTurned.Contains));
            Require(same, "the order of the rows does not matter");
        }

        broken.ShouldBeEmpty();
    }

    [Fact]
    public void A_printed_code_beats_the_servers_title_and_a_rejected_coded_row_protects_nothing()
    {
        CoverCard.Pick([Row(false, Answer.B, coded: true), Row(true, Answer.A)]).Shown.ShouldBe([true, false]);
        CoverCard.Pick([Row(false, Answer.B, coded: true, Mark.Rejected), Row(true, Answer.A)]).Shown.ShouldBe([false, true]);
    }

    [Fact]
    public void A_server_release_the_person_rejected_is_not_shown_again()
    {
        CoverCard.Pick([Row(false, Answer.A, mark: Mark.Rejected), Row(false, Answer.A), Row(true, Answer.A)]).Shown.ShouldBe([false, true, false]);
        CoverCard.Pick([Row(false, Answer.A, mark: Mark.Rejected), Row(false, Answer.B), Row(true, Answer.A)]).Shown.ShouldBe([false, true, false]);
        CoverCard.Pick([Row(false, Answer.A, mark: Mark.Rejected), Row(true, Answer.A)]).Shown.ShouldBe([false, false]);
    }

    [Fact]
    public void Unfound_spine_reads_give_way_to_the_servers_title_and_stand_when_there_is_none()
    {
        var unfound = Row(false, Answer.None) with { Unfound = true };
        CoverCard.Pick([unfound, unfound, Row(true, Answer.None)]).Shown.ShouldBe([false, false, true]);
        CoverCard.Pick([unfound, unfound]).Shown.ShouldBe([true, true]);
    }

    [Fact]
    public void A_row_that_gave_up_never_sits_beside_one_that_names_a_release()
    {
        CoverCard.Pick([Row(false, Answer.GaveUp), Row(false, Answer.A), Row(true, Answer.None)]).Shown.ShouldBe([false, true, false]);
    }
}
