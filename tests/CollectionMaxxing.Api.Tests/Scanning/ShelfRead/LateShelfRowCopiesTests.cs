using CollectionMaxxing.Api.Tests.Support;
using CollectionMaxxing.Application.ShelfReading;
using CollectionMaxxing.Domain.Scanning;

namespace CollectionMaxxing.Api.Tests.Scanning.ShelfRead;

// #894 item 1, part 6 of #899. Two copies of one release stand apart on a shelf and the server read it once, under a third title. Answered in time, the
// server's read is folded into the phone row of the second copy and the first stands as a copy: two cards. Answered late, the first row to answer is
// judged alone and the server's row takes its place, so when the second answers the first copy must stand again. Whatever order the answers come in,
// the end is the same: two cards, one box each.
public class LateShelfRowCopiesTests(ApiFixture api) : LateShelfRowTestBase(api)
{
    private const string ServerTitle = "Quill Harbor Tides";
    private const string FirstCopy = "QUILL HARBOR TIDS";
    private const string SecondCopy = "QUILL HARBOUR TIDES";

    /// <summary>The boxes of the cards: the rows that stand and have an answer, in order of position. A row still Pending is no card.</summary>
    private static List<double?> Cards(List<ScanCandidate> rows) =>
        [.. rows.Where(r => SkippedBy(r) is null && r.Resolution != CandidateResolution.Pending).Select(r => r.BoxX).OrderBy(x => x)];

    private async Task<List<ScanCandidate>> TwoCopiesAsync(bool phoneLate, bool firstAnswersFirst)
    {
        var film = Film(ServerTitle, "f-harbor");
        Catalog.Answer(ServerTitle, film);
        Catalog.Answer(FirstCopy, film, held: phoneLate);
        Catalog.Answer(SecondCopy, film, held: phoneLate);
        var (editor, sessionId) = await ArrangeAsync();
        using var _1 = editor;
        var snap = await IdentifyShelfSnapAsync(editor, sessionId, "shelf_segment", Boxed(Read(title: FirstCopy), 0.2), Boxed(Read(title: SecondCopy), 0.6));
        Reader.Answer = _ => Found((ServerTitle, ShelfItemKind.Film));
        (await ReadShelfAsync(editor, sessionId, snap)).StatusCode.ShouldBe(System.Net.HttpStatusCode.OK);
        if (phoneLate)
        {
            string[] order = firstAnswersFirst ? [FirstCopy, SecondCopy] : [SecondCopy, FirstCopy];
            foreach (var title in order)
            {
                Catalog.Open(title);
                await RunJobsAsync();
            }
        }

        return await RowsAsync(sessionId);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task Two_copies_of_one_release_read_under_a_third_title_by_the_server_end_as_two_cards_whenever_they_answer(bool phoneLate, bool firstAnswersFirst)
    {
        var rows = await TwoCopiesAsync(phoneLate, firstAnswersFirst);

        rows.ShouldAllBe(r => r.Resolution != CandidateResolution.Pending);
        Cards(rows).ShouldBe([0.2, 0.6], "two spines, two cards, one box each: the second copy is not lost");
        AssertEveryServerReadIsStoodFor(rows, copies: 1);
    }
}
