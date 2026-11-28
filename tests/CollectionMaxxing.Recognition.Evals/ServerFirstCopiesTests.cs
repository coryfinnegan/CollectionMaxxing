using CollectionMaxxing.Application.Evals;
using CollectionMaxxing.TestSupport.Evals;
using static CollectionMaxxing.Recognition.Evals.EvalFixtures;

namespace CollectionMaxxing.Recognition.Evals;

/// <summary>
/// The <c>server_vision</c> row keeps a second copy Vision read apart (<see cref="PcShelfUpgrade"/> R2): the copy is an unconfirmed item, never
/// an automatic add. Made-up titles.
/// </summary>
public sealed class ServerFirstCopiesTests : IDisposable
{
    private const string Flames = "Silver Flames Court";

    private readonly SyntheticGolden _golden = new();

    public void Dispose() => _golden.Dispose();

    private static GroundedItem Book(string title, string readAs) => T1(Matched(title, platform: null, readAs: readAs, kind: "book", format: "paperback"));

    private GroundedPhoto ServerVision(GroundedItem[] server, GroundedItem[] vision)
    {
        _golden.AddShelf("s1", new[] { Flames, "Quill Harbor Tides" }.Select(t => ShelfItem(t, "book", null)));
        return EvalCombination.OfServerRead(
            [Photo("s1", ServerEngines.Model, server), Photo("s1", Vision, vision)], TruthsOf(_golden)).Single();
    }

    [Fact]
    public void A_kept_copy_is_unconfirmed_and_never_auto_added()
    {
        var row = ServerVision(
            [Book(Flames, Flames)],
            [Book(Flames, "Silver Flames Court").At(0.1), Book(Flames, "Y SILVER ILVER COURT").At(0.6)]);

        row.Items.Count.ShouldBe(2, "the server's read, and the second copy Vision read apart");
        row.Items.Select(i => i.Best!.Title).ShouldBe([Flames, Flames]);
        row.Items[0].Unconfirmed.ShouldBeFalse("the server's read is confirmed: Vision names the same release");
        row.Items[1].Unconfirmed.ShouldBeTrue("the copy is only a Vision read: it waits for the person");
        row.Items[1].ReadTitle.ShouldBe("Silver Flames Court", "the first of Vision's reads is the one kept");
    }

    [Fact]
    public void Vision_reads_of_one_release_with_no_box_add_no_copy()
    {
        var row = ServerVision([Book(Flames, Flames)], [Book(Flames, "Silver Flames Court"), Book(Flames, "Y SILVER ILVER COURT")]);

        row.Items.Count.ShouldBe(1);
    }
}
