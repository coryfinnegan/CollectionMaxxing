using CollectionMaxxing.Application.Scanning.Artwork;
using CollectionMaxxing.Domain.Catalog.Matching;

namespace CollectionMaxxing.Application.Tests.Scanning;

/// <summary>The stage-2 rules (#438): inliers to a visual score, the visual blended with the text, and when the top cover is preselected.</summary>
public class CoverVerificationTests
{
    private static readonly CoverVerifyOptions Options = new();

    [Theory]
    [InlineData(0, 0.0)]
    [InlineData(40, 0.0)]
    [InlineData(70, 0.5)]
    [InlineData(100, 1.0)]
    [InlineData(300, 1.0)]
    public void Inliers_map_to_a_visual_score_between_weak_and_strong(int inliers, double visual)
    {
        CoverVerification.VisualScore(inliers, Options).ShouldBe(visual);
    }

    [Fact]
    public void The_combined_score_blends_text_and_visual()
    {
        CoverVerification.CombinedScore(0.78, 1.0, Options).ShouldBe(0.89);
        CoverVerification.CombinedScore(0.78, 0.0, Options).ShouldBe(0.39);
    }

    [Fact]
    public void A_strong_cover_with_a_clear_margin_is_preselected()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();

        var (ranked, preselected) = CoverVerification.Rank(
            [(first, 0.78125, 120), (second, 0.78125, 4)], alternatives: 2, Options);

        ranked.Select(c => c.ReleaseId).ShouldBe([first, second]);
        preselected.ShouldBe(first);
    }

    [Fact]
    public void Without_a_margin_the_covers_rank_but_none_is_preselected()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();

        // Both covers match the capture (same art on two editions): ranked by combined score, no pick.
        var (ranked, preselected) = CoverVerification.Rank(
            [(first, 0.78125, 120), (second, 0.78125, 118)], alternatives: 2, Options);

        ranked.Select(c => c.ReleaseId).ShouldBe([first, second]);
        preselected.ShouldBeNull();
    }

    [Fact]
    public void A_relative_best_that_matches_nothing_is_never_preselected()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();

        var (_, preselected) = CoverVerification.Rank(
            [(first, 0.9, 9), (second, 0.6, 2)], alternatives: 2, Options);

        preselected.ShouldBeNull();
    }

    [Fact]
    public void The_strong_cover_of_the_only_alternative_is_preselected()
    {
        var only = Guid.NewGuid();

        var (_, preselected) = CoverVerification.Rank([(only, 0.7, 150)], alternatives: 1, Options);

        preselected.ShouldBe(only);
    }

    [Fact]
    public void A_strong_cover_is_not_preselected_while_another_alternative_went_uncompared()
    {
        var compared = Guid.NewGuid();

        var (ranked, preselected) = CoverVerification.Rank([(compared, 0.7, 150)], alternatives: 2, Options);

        ranked.ShouldHaveSingleItem().Visual.ShouldBe(1.0);
        preselected.ShouldBeNull();
    }

    // The text alone leads by 0.20, which is a whole combined margin: the covers must still tell the two apart.
    [Theory]
    [InlineData(200, 200)]
    [InlineData(645, 246)] // measured: the same art with another banner, 800 px against the right one's 300
    [InlineData(274, 100)]
    public void A_text_lead_picks_nothing_without_a_visual_lead(int top, int runnerUp)
    {
        var (_, preselected) = CoverVerification.Rank(
            [(Guid.NewGuid(), 0.85, top), (Guid.NewGuid(), 0.65, runnerUp)], alternatives: 2, Options);

        preselected.ShouldBeNull();
    }

    [Theory]
    [InlineData(275, 100)]
    [InlineData(550, 200)]
    public void Two_and_three_quarter_times_the_inliers_is_a_visual_lead(int top, int runnerUp)
    {
        var first = Guid.NewGuid();

        var (_, preselected) = CoverVerification.Rank(
            [(first, 0.85, top), (Guid.NewGuid(), 0.65, runnerUp)], alternatives: 2, Options);

        preselected.ShouldBe(first);
    }

    [Fact]
    public void The_runner_up_is_the_most_inliers_of_all_the_others_not_the_second_by_combined_score()
    {
        // Second by combined score has 50 inliers, a quarter of the top's; the third, held back by its text, has 100.
        var (ranked, preselected) = CoverVerification.Rank(
            [(Guid.NewGuid(), 0.9, 200), (Guid.NewGuid(), 0.95, 50), (Guid.NewGuid(), 0.0, 100)], alternatives: 3, Options);

        ranked[1].Inliers.ShouldBe(50);
        preselected.ShouldBeNull();
    }

    [Fact]
    public void A_cover_the_text_puts_first_is_not_picked_over_one_with_more_inliers()
    {
        var (_, preselected) = CoverVerification.Rank(
            [(Guid.NewGuid(), 0.9, 120), (Guid.NewGuid(), 0.5, 300)], alternatives: 2, Options);

        preselected.ShouldBeNull();
    }

    private static Guid? PickOfTwo(int top, int topWidth, int other, int otherWidth, out Guid first)
    {
        first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var widths = new Dictionary<Guid, int> { [first] = topWidth, [second] = otherWidth };
        return CoverVerification.Rank([(first, 0.85, top), (second, 0.65, other)], alternatives: 2, Options, widths).Preselected;
    }

    // A wider picture brings more inliers by itself, so the wider the picked one is beside another, the further ahead it must be.
    [Theory]
    [InlineData(275, 300, 800, true)] // narrower than the other: the plain lead is enough
    [InlineData(275, 528, 528, true)]
    [InlineData(274, 528, 528, false)]
    [InlineData(550, 600, 300, true)] // twice as wide: twice the lead
    [InlineData(549, 600, 300, false)]
    [InlineData(606, 662, 300, false)] // 6.07 times the other's 100 is what 662 beside 300 takes
    [InlineData(607, 662, 300, true)]
    public void The_lead_asked_for_grows_with_the_picked_covers_width(int top, int topWidth, int otherWidth, bool picked)
    {
        var pick = PickOfTwo(top, topWidth, 100, otherWidth, out var first);

        pick.ShouldBe(picked ? first : null);
    }

    [Fact]
    public void A_full_picture_quad_is_usable()
    {
        CoverQuad.Validate(new CoverQuad(new(0, 0), new(1, 0), new(1, 1), new(0, 1))).ShouldBeNull();
    }

    [Theory]
    [InlineData(-0.1, 0, 1, 0, 1, 1, 0, 1)] // outside the picture
    [InlineData(0, 0, 0, 0, 0, 0, 0, 0)] // no area
    [InlineData(0, 0, 1, 1, 0, 1, 1, 0)] // a bowtie, not a quad
    public void A_degenerate_quad_is_refused(
        double x1, double y1, double x2, double y2, double x3, double y3, double x4, double y4)
    {
        var quad = new CoverQuad(new(x1, y1), new(x2, y2), new(x3, y3), new(x4, y4));

        CoverQuad.Validate(quad).ShouldNotBeNull();
    }
}
