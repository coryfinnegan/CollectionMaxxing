using CollectionMaxxing.Application.Evals;
using CollectionMaxxing.Domain.Catalog;
using CollectionMaxxing.Domain.Scanning;
using CollectionMaxxing.TestSupport.Evals;
using static CollectionMaxxing.Recognition.Evals.EvalFixtures;

namespace CollectionMaxxing.Recognition.Evals;

/// <summary>
/// The scanner shows a shelf's Vision items first and the picture model adds what Vision missed. The eval scores that as a
/// report-only engine, <c>apple_vision</c>, built on the server from the two rows the phone uploaded. Two reads are the same item
/// when their boxes overlap (so the same title on two spines is two items); with no boxes, when their best release is the same.
/// </summary>
public sealed class CombinedEngineTests : IDisposable
{
    private const string Combined = EvalCombination.Engine;

    private readonly SyntheticGolden _golden = new();

    public void Dispose() => _golden.Dispose();

    private IReadOnlyDictionary<string, TruthEntry> ArrangeShelf(params string[] titles)
    {
        _golden.AddShelf("s1", titles.Select(t => ShelfItem(t)));
        return TruthsOf(_golden);
    }

    /// <summary>What the Vision text engine sends: a low-confidence read, kept as a guess for a person.</summary>
    private static GroundedItem GuessedByVision(string title) => Kept(Matched(title, resolvedBy: "vision_text"));

    /// <summary>A matched read whose best release scored <paramref name="score"/>, for the place ladder's score step.</summary>
    private static GroundedItem MatchedAt(string title, double score, string resolvedBy = "model") =>
        new(title, null, resolvedBy, "matched", [Release(title, score: score)]);

    /// <summary>What the Vision text engine sends when it only narrowed a place down to several releases.</summary>
    private static GroundedItem NarrowedByVision(params GroundedCandidate[] releases) => Ambiguous(releases) with { ResolvedBy = "vision_text" };

    /// <summary>What the Vision text engine sends for a piece it read (an author's name, a sticker) that names no release.</summary>
    private static GroundedItem ReadByVisionButNotFound(string readAs = "unknown words") => NotFound(readAs) with { ResolvedBy = "vision_text" };

    private static GroundedPhoto ModelRead(params GroundedItem[] items) => Photo("s1", Apple, items, latencyMs: 4000, firstItemMs: 900);

    private static GroundedPhoto VisionRead(params GroundedItem[] items) => Photo("s1", Vision, items, latencyMs: 700, firstItemMs: null);

    private static ScoredEngines Score(IReadOnlyDictionary<string, TruthEntry> truths, params GroundedPhoto[] photos) => EvalScorer.Score(photos, truths);

    // ---- what the combination counts -------------------------------------------------------------------------------------

    [Fact]
    public void A_book_only_Vision_found_counts_for_the_combination()
    {
        var scored = Score(
            ArrangeShelf("Star Fox 64", "Mario Kart 64", "Banjo-Kazooie"),
            ModelRead(T1(Matched("Star Fox 64"))),
            VisionRead(GuessedByVision("Mario Kart 64")));

        scored.ShelfOf(Apple).Top1Hits.ShouldBe(1);
        scored.ShelfOf(Vision).Top1Hits.ShouldBe(1);
        var both = scored.ShelfOf(Combined);
        both.TruthItems.ShouldBe(3);
        both.Top1Hits.ShouldBe(2);
        both.CorrectItems.ShouldBe(2);
        both.PredictedItems.ShouldBe(2);
        both.RecallPct.ShouldBe(66.67);
    }

    [Fact]
    public void A_book_both_engines_found_counts_once()
    {
        var scored = Score(
            ArrangeShelf("Star Fox 64", "Mario Kart 64"),
            ModelRead(T1(Matched("Star Fox 64")), T1(Matched("Mario Kart 64"))),
            VisionRead(GuessedByVision("Star Fox 64"), GuessedByVision("Mario Kart 64")));

        var both = scored.ShelfOf(Combined);
        both.Top1Hits.ShouldBe(2);
        both.CorrectItems.ShouldBe(2);
        both.PredictedItems.ShouldBe(2);
        both.ProvisionalItems.ShouldBe(2); // Vision's reads stand where both found it, and Vision's are guesses
        both.PrecisionPct.ShouldBe(100);
    }

    [Fact]
    public void The_same_book_is_found_by_its_normalised_title_however_each_engine_spelled_it()
    {
        var scored = Score(
            ArrangeShelf("The Legend of Zelda"),
            ModelRead(T1(Matched("The Legend of Zelda"))),
            VisionRead(GuessedByVision("Legend of Zelda, The")));

        scored.ShelfOf(Combined).PredictedItems.ShouldBe(1);
    }

    [Fact]
    public void The_same_title_in_another_year_is_another_release_and_is_added()
    {
        var model = T1(Matched("Star Fox 64"));
        var visionRelease = Kept(new GroundedItem("star fox", null, "vision_text", "matched", [Release("Star Fox 64") with { Year = 2011 }]));

        var scored = Score(ArrangeShelf("Star Fox 64"), ModelRead(model), VisionRead(visionRelease));

        scored.ShelfOf(Combined).PredictedItems.ShouldBe(2);
        scored.ShelfOf(Combined).Top1Hits.ShouldBe(1);
    }

    [Fact]
    public void Every_Vision_item_is_kept_and_a_model_item_with_no_release_is_added_because_nothing_shows_Vision_read_it()
    {
        var scored = Score(
            ArrangeShelf("Star Fox 64"),
            ModelRead(T1(Matched("Star Fox 64")), NotFound("smudged")),
            VisionRead(Kept(NotFound("also smudged")), GuessedByVision("Star Fox 64")));

        scored.ShelfOf(Combined).PredictedItems.ShouldBe(3); // Vision's two, and the model's smudged one; its Star Fox is Vision's
        scored.ShelfOf(Combined).Top1Hits.ShouldBe(1);
        scored.ShelfOf(Vision).PredictedItems.ShouldBe(2);
    }

    [Fact]
    public void A_book_found_only_by_Vision_stays_a_provisional_guess_and_is_never_an_auto_add()
    {
        var scored = Score(
            ArrangeShelf("Star Fox 64", "Mario Kart 64"),
            ModelRead(T1(Matched("Star Fox 64"))),
            VisionRead(GuessedByVision("Mario Kart 64")));

        var both = scored.ShelfOf(Combined);
        both.ProvisionalItems.ShouldBe(1);
        both.AutoAdds.ShouldBe(0, "the model's book is one Vision did not see, so it is unconfirmed: review, not an auto-add");
        both.CorrectAutoAdds.ShouldBe(0);
        both.T1Auto.ShouldBe(0);
        both.T2Review.ShouldBe(1);
        both.ResolvedBy["vision_text"].ShouldBe(1);
        both.ResolvedBy["model"].ShouldBe(1);
        both.ReviewRatePct.ShouldBe(100); // the Vision book and the model-only book both need a person's touch
    }

    [Fact]
    public void A_wrong_Vision_guess_is_counted_against_the_combination_but_not_the_model()
    {
        var scored = Score(
            ArrangeShelf("Star Fox 64"),
            ModelRead(T1(Matched("Star Fox 64"))),
            VisionRead(GuessedByVision("Zorblax Quest")));

        scored.ShelfOf(Apple).InventedTitles.ShouldBe(0);
        var both = scored.ShelfOf(Combined);
        both.InventedTitles.ShouldBe(1);
        both.PrecisionPct.ShouldBe(50);
    }

    // ---- time, outcome and the rows it needs -----------------------------------------------------------------------------

    [Fact]
    public void The_combined_read_takes_Visions_time_plus_the_models_and_shows_its_first_item_when_Vision_does()
    {
        var scored = Score(
            ArrangeShelf("Star Fox 64"),
            ModelRead(T1(Matched("Star Fox 64"))),
            Photo("s1", Vision, [GuessedByVision("Star Fox 64")], latencyMs: 700, firstItemMs: 300));

        var both = scored.ShelfOf(Combined);
        both.LatencyP50Ms.ShouldBe(4700, "Vision reads and then the model does, so the total is both");
        both.FirstItemP50Ms.ShouldBe(300, "Vision's items show first, so the first item is Vision's");
        scored.ShelfOf(Apple).LatencyP50Ms.ShouldBe(4000);
        scored.ShelfOf(Apple).FirstItemP50Ms.ShouldBe(900);
    }

    [Fact]
    public void When_Vision_sent_no_first_item_time_the_first_item_is_the_end_of_its_whole_read()
    {
        var scored = Score(
            ArrangeShelf("Star Fox 64"),
            ModelRead(T1(Matched("Star Fox 64"))),
            VisionRead(GuessedByVision("Star Fox 64")));

        scored.ShelfOf(Combined).FirstItemP50Ms.ShouldBe(700);
    }

    [Fact]
    public void When_Vision_found_nothing_the_first_item_is_the_models_after_Visions_whole_read()
    {
        var scored = Score(ArrangeShelf("Star Fox 64"), ModelRead(T1(Matched("Star Fox 64"))), VisionRead());

        var both = scored.ShelfOf(Combined);
        both.FirstItemP50Ms.ShouldBe(1600); // Vision's 700 and then the model's first item at 900
        both.LatencyP50Ms.ShouldBe(4700);
        both.PredictedItems.ShouldBe(1);
    }

    [Fact]
    public void When_Vision_failed_the_first_item_time_is_the_models_own()
    {
        var scored = Score(
            ArrangeShelf("Star Fox 64"),
            ModelRead(T1(Matched("Star Fox 64"))),
            Photo("s1", Vision, [], latencyMs: 300, firstItemMs: 100, outcome: "error"));

        scored.ShelfOf(Combined).FirstItemP50Ms.ShouldBe(900);
    }

    [Fact]
    public void The_outcome_is_the_models_when_both_engines_failed_or_found_nothing_and_the_row_is_empty()
    {
        var scored = Score(
            ArrangeShelf("Star Fox 64"),
            Photo("s1", Apple, [], latencyMs: 8200, firstItemMs: null, outcome: "timeout", fellBackFrom: "timeout"),
            Photo("s1", Vision, [], latencyMs: 300, firstItemMs: null, outcome: "error"));

        var both = scored.ShelfOf(Combined);
        both.Timeouts.ShouldBe(1);
        both.Fallbacks.ShouldBe(1);
        both.PredictedItems.ShouldBe(0);
        both.Top1Hits.ShouldBe(0);
    }

    [Fact]
    public void A_Vision_read_that_failed_leaves_the_models_reading_as_it_was()
    {
        var scored = Score(
            ArrangeShelf("Star Fox 64"),
            ModelRead(T1(Matched("Star Fox 64"))),
            Photo("s1", Vision, [], latencyMs: 300, outcome: "error"));

        var both = scored.ShelfOf(Combined);
        both.PredictedItems.ShouldBe(1);
        both.Top1Hits.ShouldBe(1);
        both.Failures.ShouldBe(0);
    }

    [Fact]
    public void Segments_the_phone_counted_still_reconcile_when_Vision_adds_items()
    {
        var capturedAt = new DateTimeOffset(2026, 10, 17, 9, 0, 0, TimeSpan.Zero);
        var model = Photo("s1", Apple, [T1(Matched("Star Fox 64")) with { SegmentId = "m" }], capturedCount: 1, capturedAt: capturedAt);
        var vision = Photo("s1", Vision, [GuessedByVision("Mario Kart 64") with { SegmentId = "v" }], capturedCount: 1, capturedAt: capturedAt);

        var scored = Score(ArrangeShelf("Star Fox 64", "Mario Kart 64"), model, vision);

        scored.ShelfOf(Combined).UnreconciledPhotos.ShouldBe(0);
        scored.ShelfOf(Combined).Top1Hits.ShouldBe(2);
    }

    // ---- the segments the shelf shows are the ones a read of them stands for -----------------------------------------------

    private static readonly DateTimeOffset CapturedAt = new(2026, 10, 17, 9, 0, 0, TimeSpan.Zero);

    private static GroundedItem InSegment(GroundedItem item, string segment) => item with { SegmentId = segment };

    private static GroundedPhoto ModelSegment(int captured, params GroundedItem[] items) =>
        Photo("s1", Apple, items.Select(i => InSegment(i, "m")), capturedCount: captured, capturedAt: CapturedAt);

    private static GroundedPhoto VisionSegment(params GroundedItem[] items) =>
        Photo("s1", Vision, items.Select(i => InSegment(i, "v")), capturedCount: 1, capturedAt: CapturedAt);

    [Fact]
    public void A_shelf_where_the_print_dropped_every_model_only_read_has_no_model_segment_left_to_account_for()
    {
        var truths = ArrangeShelf("Star Fox 64", "Mario Kart 64");
        var model = ModelSegment(1, T1(Matched("Star Fox 64")).At(0.10), T1(Matched("The Matrix", readAs: "The Matrix")).At(0.60));
        var vision = Printing(VisionSegment(GuessedByVision("Star Fox 64").At(0.10), GuessedByVision("Mario Kart 64").At(0.30)), "STAR FOX 64", "MARIO KART 64");

        var built = EvalCombination.Of([model, vision], truths).Single();
        var scored = Score(truths, model, vision);

        built.Items.Select(i => i.SegmentId).Distinct().ShouldBe(["v"], "the model's invented title is not shown and nothing else of the model's is");
        built.CapturedCount.ShouldBe(1, "the shot was captured once and Vision's reads account for it");
        scored.ShelfOf(Combined).UnreconciledPhotos.ShouldBe(0);
        scored.ShelfOf(Combined).InventedTitles.ShouldBe(0);
    }

    [Fact]
    public void A_shelf_where_a_model_only_read_stands_counts_the_model_segment_and_Visions_both()
    {
        var truths = ArrangeShelf("Star Fox 64", "Mario Kart 64", "Banjo-Kazooie");
        var model = ModelSegment(1, T1(Matched("Star Fox 64")).At(0.10), T1(Matched("Mario Kart 64")).At(0.30));
        var vision = Printing(VisionSegment(GuessedByVision("Star Fox 64").At(0.10), GuessedByVision("Banjo-Kazooie").At(0.50)), "STAR FOX 64", "MARIO KART 64", "BANJO KAZOOIE");

        var built = EvalCombination.Of([model, vision], truths).Single();
        var scored = Score(truths, model, vision);

        built.Items.Select(i => i.SegmentId).Distinct().OrderBy(s => s).ShouldBe(["m", "v"]);
        built.CapturedCount.ShouldBe(2);
        scored.ShelfOf(Combined).UnreconciledPhotos.ShouldBe(0);
    }

    [Fact]
    public void A_shelf_where_each_engine_won_a_place_counts_both_segments_though_Vision_read_nothing_the_model_did_not()
    {
        var truths = ArrangeShelf("Star Fox 64", "Mario Kart 64");
        var model = ModelSegment(1, T1(Matched("Star Fox 64")).At(0.10), T1(Matched("Mario Kart 64")).At(0.30));
        var vision = VisionSegment(GuessedByVision("Star Fox 64").At(0.10), ReadByVisionButNotFound().At(0.30));

        var built = EvalCombination.Of([model, vision], truths).Single();
        var scored = Score(truths, model, vision);

        built.Items.Select(i => i.SegmentId).ShouldBe(["v", "m"], "Vision's read stands at the first place, and the model's better one at the second");
        built.CapturedCount.ShouldBe(2);
        scored.ShelfOf(Combined).UnreconciledPhotos.ShouldBe(0);
    }

    [Fact]
    public void A_shelf_where_the_model_won_every_place_counts_only_the_model_segment()
    {
        var truths = ArrangeShelf("Star Fox 64");
        var model = ModelSegment(1, T1(Matched("Star Fox 64")).At(0.10));
        var vision = VisionSegment(ReadByVisionButNotFound().At(0.10));

        var built = EvalCombination.Of([model, vision], truths).Single();

        built.Items.Select(i => i.SegmentId).ShouldBe(["m"]);
        built.CapturedCount.ShouldBe(1);
        Score(truths, model, vision).ShelfOf(Combined).UnreconciledPhotos.ShouldBe(0);
    }

    [Fact]
    public void A_segment_the_phone_counted_that_carries_no_read_is_still_reported_as_unaccounted_for()
    {
        var truths = ArrangeShelf("Star Fox 64", "Mario Kart 64");
        var model = ModelSegment(2, T1(Matched("Star Fox 64")).At(0.10), T1(Matched("Mario Kart 64")).At(0.30)); // two segments counted, one carried
        var vision = Printing(VisionSegment(GuessedByVision("Star Fox 64").At(0.10)), "STAR FOX 64", "MARIO KART 64");

        var scored = Score(truths, model, vision);

        var both = scored.ShelfOf(Combined);
        both.UnreconciledPhotos.ShouldBe(1);
        scored.Misses.Single(m => m.Engine == Combined && m.Kind == "unreconciled").Read.ShouldBe("1 of 3 captured segments unaccounted for");
    }

    [Fact]
    public void A_Vision_row_whose_only_read_was_skipped_as_a_fragment_reports_no_invented_gap()
    {
        var truths = ArrangeShelf("Star Fox 64");
        var vision = VisionSegment() with { SkippedSegments = 1 }; // the one segment it captured was read, and the read was a fragment

        var scored = Score(truths, vision);

        scored.ShelfOf(Vision).UnreconciledPhotos.ShouldBe(0);
        scored.Misses.ShouldNotContain(m => m.Kind == "unreconciled");
    }

    [Fact]
    public void A_snap_where_every_read_was_an_unfound_spine_reports_no_invented_gap_on_either_row()
    {
        var truths = ArrangeShelf("Star Fox 64");
        var model = ModelSegment(1) with { SkippedSegments = 1 }; // its one segment was read, and the read found nothing
        var vision = VisionSegment() with { SkippedSegments = 1 };

        var built = EvalCombination.Of([model, vision], truths).Single();
        var scored = Score(truths, model, vision);

        built.Items.ShouldBeEmpty();
        scored.ShelfOf(Vision).UnreconciledPhotos.ShouldBe(0);
        scored.ShelfOf(Combined).UnreconciledPhotos.ShouldBe(0);
        scored.Misses.ShouldNotContain(m => m.Kind == "unreconciled");
    }

    [Fact]
    public void A_combined_row_where_Vision_stands_and_the_models_only_segment_was_skipped_reports_no_invented_gap()
    {
        var truths = ArrangeShelf("Star Fox 64");
        var model = ModelSegment(1) with { SkippedSegments = 1 };
        var vision = Printing(VisionSegment(GuessedByVision("Star Fox 64").At(0.10)), "STAR FOX 64");

        var scored = Score(truths, model, vision);

        scored.ShelfOf(Combined).UnreconciledPhotos.ShouldBe(0);
    }

    [Fact]
    public void A_combined_row_that_uses_the_lent_grounding_carries_that_groundings_skip_count_not_the_model_rows_own()
    {
        var truths = ArrangeShelf("Star Fox 64", "Midnight Reel");
        var lent = InSegment(T1(Matched("Midnight Reel")).At(0.6), "m");
        var model = ModelSegment(1) with { SkippedSegments = 1, ItemsLentPrint = [lent] }; // its own grounding skipped every read; the lent grounding has one standing
        var vision = Printing(VisionSegment(GuessedByVision("Star Fox 64").At(0.10)), "STAR FOX 64", "MIDNIGHT REEL") with { PrintKind = "film" };

        var scored = Score(truths, model, vision);

        scored.ShelfOf(Combined).UnreconciledPhotos.ShouldBe(0);
    }

    [Fact]
    public void A_Vision_row_that_captured_a_segment_with_no_read_at_all_is_still_reported_as_a_gap()
    {
        var truths = ArrangeShelf("Star Fox 64");
        var vision = VisionSegment();

        var scored = Score(truths, vision);

        scored.ShelfOf(Vision).UnreconciledPhotos.ShouldBe(1);
        scored.ShelfOf(Combined).UnreconciledPhotos.ShouldBe(1); // with no model row the combined row is Vision's, gap and all
        scored.Misses.Where(m => m.Kind == "unreconciled").Select(m => m.Read).Distinct().ShouldBe(["1 of 1 captured segments unaccounted for"]);
    }

    [Fact]
    public void A_shelf_photo_without_a_Vision_row_gets_no_combined_row()
    {
        var truths = ArrangeShelf("Star Fox 64");

        Score(truths, ModelRead(T1(Matched("Star Fox 64")))).Engines.Keys.ShouldBe([Apple]);
    }

    [Fact]
    public void A_photo_with_no_truth_file_is_not_scored_for_the_combination_either()
    {
        _golden.AddShelf("s1", null);

        var scored = Score(TruthsOf(_golden), ModelRead(T1(Matched("Star Fox 64"))), VisionRead(GuessedByVision("Star Fox 64")));

        scored.Engines.ShouldBeEmpty();
    }

    // ---- when the model fails, Vision's reading stands (as it does in the scanner) --------------------------------------------

    // The twelfth-run photo accept-shelf-04: the model timed out with no items, Vision found 41 and scored 23 of 46, and the
    // combined row scored 0 of 46. The scanner keeps Vision's reading when the model fails on a shelf; so must the combination.
    private static GroundedPhoto ModelFailed(string outcome = "timeout", string? fellBackFrom = "timeout") =>
        Photo("s1", Apple, [], latencyMs: 8200, firstItemMs: null, outcome: outcome, fellBackFrom: fellBackFrom);

    [Fact]
    public void A_model_timeout_leaves_Visions_items_as_the_combined_read_and_they_are_scored()
    {
        var scored = Score(
            ArrangeShelf("Star Fox 64", "Mario Kart 64", "Banjo-Kazooie"),
            ModelFailed(),
            Photo("s1", Vision, [GuessedByVision("Star Fox 64"), GuessedByVision("Mario Kart 64")], latencyMs: 700, firstItemMs: 300));

        scored.ShelfOf(Apple).PredictedItems.ShouldBe(0);
        scored.ShelfOf(Vision).Top1Hits.ShouldBe(2);
        var both = scored.ShelfOf(Combined);
        both.TruthItems.ShouldBe(3);
        both.PredictedItems.ShouldBe(2);
        both.Top1Hits.ShouldBe(2);
        both.CorrectItems.ShouldBe(2);
        both.RecallPct.ShouldBe(66.67);
    }

    [Fact]
    public void The_combined_read_after_a_model_failure_says_so_with_a_fallback_and_is_not_a_timeout_or_a_failure_of_its_own()
    {
        var scored = Score(
            ArrangeShelf("Star Fox 64"),
            ModelFailed(),
            VisionRead(GuessedByVision("Star Fox 64")));

        var both = scored.ShelfOf(Combined);
        both.Fallbacks.ShouldBe(1);
        both.Timeouts.ShouldBe(0, "Vision's reading is the snap and it answered; the timeout is the model row's to report");
        both.Failures.ShouldBe(0);
        both.Refusals.ShouldBe(0);
        scored.ShelfOf(Apple).Timeouts.ShouldBe(1);
    }

    [Fact]
    public void The_combined_read_after_a_model_failure_takes_Visions_time_plus_the_wait_for_the_model_and_shows_its_first_item_when_Vision_does()
    {
        var scored = Score(
            ArrangeShelf("Star Fox 64"),
            ModelFailed(),
            Photo("s1", Vision, [GuessedByVision("Star Fox 64")], latencyMs: 700, firstItemMs: 300));

        var both = scored.ShelfOf(Combined);
        both.LatencyP50Ms.ShouldBe(8900, "the snap is not finished until the model gives up: Vision's 700 and the model's 8200");
        both.FirstItemP50Ms.ShouldBe(300);
    }

    [Fact]
    public void When_Vision_sent_no_first_item_time_after_a_model_failure_the_first_item_is_the_end_of_its_whole_read()
    {
        var scored = Score(ArrangeShelf("Star Fox 64"), ModelFailed(), VisionRead(GuessedByVision("Star Fox 64")));

        scored.ShelfOf(Combined).FirstItemP50Ms.ShouldBe(700);
    }

    [Theory]
    [InlineData("timeout", null, "timeout")]
    [InlineData("refused", null, "declined")]
    [InlineData("error", null, "unavailable")]
    [InlineData("error", "context", "context")]
    [InlineData("refused", "declined", "declined")]
    [InlineData("timeout", "unavailable", "unavailable")]
    public void The_reason_the_model_failed_is_the_one_the_phone_sent_else_what_its_outcome_says(string outcome, string? sent, string expected)
    {
        var built = EvalCombination.Of(
            [ModelFailed(outcome, sent), VisionRead(GuessedByVision("Star Fox 64"))],
            ArrangeShelf("Star Fox 64")).Single();

        built.Engine.ShouldBe(Combined);
        built.Outcome.ShouldBe("ok");
        built.FellBackFrom.ShouldBe(expected);
        built.Items.Select(i => i.ResolvedBy).ShouldBe(["vision_text"]);
        built.Items[0].Provisional.ShouldBeTrue();
    }

    [Fact]
    public void After_a_model_failure_Visions_own_counts_stand_so_its_segments_still_reconcile()
    {
        var capturedAt = new DateTimeOffset(2026, 10, 17, 9, 0, 0, TimeSpan.Zero);
        var vision = Photo(
            "s1", Vision,
            [GuessedByVision("Star Fox 64") with { SegmentId = "a" }, GuessedByVision("Mario Kart 64") with { SegmentId = "b" }],
            capturedCount: 3, unreadable: 1, capturedAt: capturedAt);

        var scored = Score(ArrangeShelf("Star Fox 64", "Mario Kart 64", "Banjo-Kazooie"), ModelFailed(), vision);

        var both = scored.ShelfOf(Combined);
        both.UnreconciledPhotos.ShouldBe(0, "Vision's two segments and its one unreadable are the three it captured");
        both.Top1Hits.ShouldBe(2);
    }

    [Fact]
    public void A_model_that_answered_with_nothing_leaves_Visions_items_and_no_fallback()
    {
        var built = EvalCombination.Of(
            [Photo("s1", Apple, [], latencyMs: 4000), VisionRead(GuessedByVision("Star Fox 64"))],
            ArrangeShelf("Star Fox 64")).Single();

        built.Outcome.ShouldBe("ok");
        built.FellBackFrom.ShouldBeNull("the model answered; it just found nothing");
        built.Items.Select(i => i.ResolvedBy).ShouldBe(["vision_text"]);
    }

    [Fact]
    public void A_Vision_failure_with_a_model_that_has_items_gives_the_models_items()
    {
        var built = EvalCombination.Of(
            [ModelRead(T1(Matched("Star Fox 64"))), Photo("s1", Vision, [], latencyMs: 300, outcome: "error")],
            ArrangeShelf("Star Fox 64")).Single();

        built.Engine.ShouldBe(Combined);
        built.Outcome.ShouldBe("ok");
        built.FellBackFrom.ShouldBeNull();
        built.Items.Select(i => i.Best!.Title).ShouldBe(["Star Fox 64"]);
        built.Items.Select(i => i.ResolvedBy).ShouldBe(["model"]);
    }

    [Fact]
    public void Both_engines_failing_gives_an_empty_row_that_is_the_models_failure()
    {
        var built = EvalCombination.Of(
            [ModelFailed(), Photo("s1", Vision, [], latencyMs: 300, outcome: "error")],
            ArrangeShelf("Star Fox 64")).Single();

        built.Engine.ShouldBe(Combined);
        built.Items.ShouldBeEmpty();
        built.Outcome.ShouldBe("timeout");
    }

    [Fact]
    public void A_model_failure_where_Vision_found_nothing_is_still_the_models_failure_and_an_empty_row()
    {
        var built = EvalCombination.Of([ModelFailed(), VisionRead()], ArrangeShelf("Star Fox 64")).Single();

        built.Items.ShouldBeEmpty();
        built.Outcome.ShouldBe("timeout");
        built.FellBackFrom.ShouldBe("timeout");
    }

    // ---- a cover shot is not combined ------------------------------------------------------------------------------------

    // ---- a single cover the model failed on falls back the way the scanner does ------------------------------------------

    private const string Text = "fm_text";

    private void ArrangeCover() =>
        _golden.AddSingle("c1", new SyntheticGolden.SingleItem("Star Fox 64", "game_cartridge", "cart_only", EvalKinds.LooseCartridge, "Nintendo 64"));

    /// <summary>A cover the model gave up on after its 12 s budget: no items, and the reason the phone recorded.</summary>
    private static GroundedPhoto CoverModelTimedOut() => Photo("c1", Apple, [], latencyMs: 12000, outcome: "timeout", fellBackFrom: "timeout");

    private static GroundedPhoto CoverText(params GroundedItem[] items) => Photo("c1", Text, items, latencyMs: 2000, firstItemMs: 900);

    private static GroundedPhoto CoverVision(params GroundedItem[] items) => Photo("c1", Vision, items, latencyMs: 700, firstItemMs: null);

    [Fact]
    public void A_single_cover_the_model_failed_on_is_Visions_reading_whatever_the_text_tier_read()
    {
        ArrangeCover();

        var built = EvalCombination.Of(
            [CoverModelTimedOut(), CoverText(T1(Matched("Star Fox 64"))), CoverVision(GuessedByVision("Zorblax Quest"))],
            TruthsOf(_golden)).Single();

        built.Engine.ShouldBe(Combined);
        built.Outcome.ShouldBe("ok");
        built.FellBackFrom.ShouldBe("timeout");
        built.Items.Select(i => i.Best!.Title).ShouldBe(["Zorblax Quest"], "the scanner never reads with the text tier, so its row is not used");
        built.Items.Select(i => i.ResolvedBy).ShouldBe(["vision_text"]);
        built.LatencyMs.ShouldBe(12000, "the phone timed the model's read, which ran Vision inside it, so that time is the whole wait");
        built.FirstItemMs.ShouldBe(12000, "an item is shown by the time the read ends, and no earlier is known");
    }

    [Theory]
    [InlineData("timeout", null, "timeout")]
    [InlineData("refused", null, "declined")]
    [InlineData("error", null, "unavailable")]
    [InlineData("error", "context", "context")]
    [InlineData("refused", "declined", "declined")]
    public void The_reason_a_single_covers_model_failed_is_the_one_the_phone_sent_else_what_its_outcome_says(string outcome, string? sent, string expected)
    {
        ArrangeCover();
        var model = Photo("c1", Apple, [], latencyMs: 12000, outcome: outcome, fellBackFrom: sent);

        var built = EvalCombination.Of([model, CoverVision(GuessedByVision("Star Fox 64"))], TruthsOf(_golden)).Single();

        built.Outcome.ShouldBe("ok");
        built.FellBackFrom.ShouldBe(expected);
    }

    [Fact]
    public void A_single_cover_the_model_timed_out_on_scores_as_Vision_read_it_while_the_models_own_row_still_reports_the_timeout()
    {
        ArrangeCover();
        GroundedPhoto[] photos = [CoverModelTimedOut(), CoverText(T1(Matched("Mario Kart 64"))), CoverVision(GuessedByVision("Star Fox 64"))];

        var scored = EvalScorer.Score(photos, TruthsOf(_golden));

        scored.SoloOf(Combined).Top1Hits.ShouldBe(1);
        scored.SoloOf(Combined).Timeouts.ShouldBe(0, "the combined row is Vision's reading, which answered");
        scored.SoloOf(Apple).Timeouts.ShouldBe(1);
        var gate = EvalReport.Evaluate(RunOf(photos), TruthsOf(_golden), null, "abc1234", []).Summary.Gate;
        gate.Measures.Single(m => m.Name == "model_timeouts").Actual.ShouldBe("100%", "the timeouts measure reads the model's own row");
    }

    [Fact]
    public void A_single_cover_the_model_timed_out_on_with_no_text_tier_row_is_Visions_reading()
    {
        ArrangeCover();

        var scored = EvalScorer.Score([CoverModelTimedOut(), CoverVision(GuessedByVision("Star Fox 64"))], TruthsOf(_golden));

        scored.SoloOf(Combined).PredictedItems.ShouldBe(1);
        scored.SoloOf(Combined).Timeouts.ShouldBe(0);
    }

    [Fact]
    public void A_single_cover_Vision_could_not_read_either_stays_the_models_failure_whatever_the_text_tier_read()
    {
        ArrangeCover();
        var model = CoverModelTimedOut();

        var built = EvalCombination.Of(
            [model, CoverText(T1(Matched("Star Fox 64"))), Photo("c1", Vision, [], outcome: "error")],
            TruthsOf(_golden)).Single();

        built.ShouldBe(model with { Engine = Combined });
        built.Outcome.ShouldBe("timeout");
    }

    [Fact]
    public void A_single_cover_the_text_tier_read_nothing_on_does_not_empty_the_row_because_the_scanner_never_asks_it()
    {
        ArrangeCover();

        var built = EvalCombination.Of(
            [CoverModelTimedOut(), CoverText(), CoverVision(GuessedByVision("Star Fox 64"))],
            TruthsOf(_golden)).Single();

        built.Outcome.ShouldBe("ok");
        built.FellBackFrom.ShouldBe("timeout");
        built.Items.Select(i => i.ResolvedBy).ShouldBe(["vision_text"]);
    }

    [Fact]
    public void A_single_cover_the_model_answered_is_the_models_row_whole_whatever_the_other_rows_read()
    {
        ArrangeCover();
        var model = Photo("c1", Apple, [T1(Matched("Star Fox 64"))], latencyMs: 2000);

        var built = EvalCombination.Of([model, CoverText(T1(Matched("Mario Kart 64"))), CoverVision(GuessedByVision("Zorblax Quest"))], TruthsOf(_golden)).Single();

        built.ShouldBe(model with { Engine = Combined });
    }

    [Fact]
    public void A_single_cover_the_model_answered_with_nothing_on_is_not_a_failure_so_the_scanner_does_not_fall_back()
    {
        ArrangeCover();
        var model = Photo("c1", Apple, [], latencyMs: 2000);

        var built = EvalCombination.Of([model, CoverText(T1(Matched("Star Fox 64"))), CoverVision(GuessedByVision("Star Fox 64"))], TruthsOf(_golden)).Single();

        built.ShouldBe(model with { Engine = Combined });
        built.FellBackFrom.ShouldBeNull();
    }

    [Fact]
    public void A_single_item_picture_is_the_models_own_reading_because_the_scanner_does_not_combine_a_cover_shot()
    {
        _golden.AddSingle("c1", new SyntheticGolden.SingleItem("Star Fox 64", "game_cartridge", "cart_only", EvalKinds.LooseCartridge, "Nintendo 64"));
        var model = Photo("c1", Apple, [T1(Matched("Star Fox 64"))], latencyMs: 2000);
        var vision = Photo("c1", Vision, [GuessedByVision("Zorblax Quest")], latencyMs: 700);

        var scored = EvalScorer.Score([model, vision], TruthsOf(_golden));

        var both = scored.SoloOf(Combined);
        both.PredictedItems.ShouldBe(1);
        both.InventedTitles.ShouldBe(0);
        both.LatencyP50Ms.ShouldBe(2000);
    }

    [Fact]
    public void A_shelf_picture_labelled_a_single_cover_is_not_combined_either()
    {
        _golden.AddShelf("s1", [ShelfItem("Star Fox 64"), ShelfItem("Mario Kart 64")], shotKind: "single_cover");

        var scored = Score(
            TruthsOf(_golden),
            ModelRead(T1(Matched("Star Fox 64"))),
            VisionRead(GuessedByVision("Mario Kart 64")));

        scored.ShelfOf(Combined).Top1Hits.ShouldBe(1);
        scored.ShelfOf(Combined).LatencyP50Ms.ShouldBe(4000);
    }

    // ---- what it must not move -------------------------------------------------------------------------------------------

    private static List<GroundedPhoto> ARunWhereVisionFindsWhatTheModelMissed() =>
    [
        Photo("s1", Apple, [T1(Matched("Star Fox 64"))], latencyMs: 6000, firstItemMs: 1500),
        Photo("s1", Vision, [GuessedByVision("Mario Kart 64")], latencyMs: 700, firstItemMs: null),
    ];

    private EvaluatedRun Evaluate(IEnumerable<GroundedPhoto> photos, IReadOnlyDictionary<string, double>? baseline = null)
    {
        var truths = ArrangeShelf("Star Fox 64", "Mario Kart 64");
        return EvalReport.Evaluate(RunOf([.. photos]), truths, baseline, "abc1234", []);
    }

    [Fact]
    public void The_combined_engine_appears_in_the_summary_next_to_the_others_and_in_the_report()
    {
        var run = Evaluate(ARunWhereVisionFindsWhatTheModelMissed());

        run.Summary.Engines.Keys.ShouldBe([Apple, Combined, Vision]);
        run.Summary.Metrics.Keys.ShouldContain($"{Combined}.shelf.top1");
        run.Summary.Metrics[$"{Combined}.shelf.top1"].ShouldBe(100);
        run.ReportMarkdown.ShouldContain($"## {Combined}");
        run.ReportMarkdown.ShouldContain("the row the M3 gate measures");
        run.ReportMarkdown.ShouldNotContain("Report only");
        run.ReportMarkdown.ShouldContain("the Vision text items first, then the Apple model's items Vision did not read");
        run.ReportMarkdown.ShouldContain("the first item is Vision's");
        run.Summary.ScoredPhotos.ShouldBe(2); // the rows the phone uploaded, not the one built from them
    }

    [Fact]
    public void The_gate_measures_the_combined_row_and_names_it_so_a_title_only_the_model_saw_is_review_there_not_an_auto_add()
    {
        var run = Evaluate(ARunWhereVisionFindsWhatTheModelMissed());

        run.Summary.Gate.Engine.ShouldBe(Combined);
        run.Summary.Gate.Verdict.ShouldBe(M3Gate.Incomplete); // one shelf photo cannot cover every measure
        run.Summary.Engines[Apple].Shelf!.AutoAdds.ShouldBe(1); // the model alone auto-adds its match
        run.Summary.Engines[Combined].Shelf!.AutoAdds.ShouldBe(0); // Vision found nothing there, so the app reviews it
        run.Summary.Gate.Measures.Single(m => m.Name == "auto_add_precision").Actual.ShouldBeNull();
    }

    [Fact]
    public void A_single_pictures_combined_row_is_the_models_row_whole_including_its_cover_cue_and_thermal_state()
    {
        _golden.AddSingle("c1", new SyntheticGolden.SingleItem("Star Fox 64", "game_cartridge", "cart_only", EvalKinds.LooseCartridge, "Nintendo 64"));
        var model = Photo("c1", Apple, [T1(Matched("Star Fox 64"))], latencyMs: 2000, thermal: "fair") with { CoverCue = "rects 1; format game_cartridge" };
        var vision = Photo("c1", Vision, [GuessedByVision("Zorblax Quest")], latencyMs: 700, thermal: "serious");

        var built = EvalCombination.Of([model, vision], TruthsOf(_golden)).Single();

        built.ShouldBe(model with { Engine = Combined });
    }

    [Fact]
    public void The_measure_comparing_the_model_with_Vision_text_is_information_so_what_Vision_reads_alone_never_moves_the_verdict()
    {
        var truths = ArrangeShelf("Star Fox 64", "Mario Kart 64");
        GroundedPhoto[] visionAddsNothing = [ModelRead(T1(Matched("Star Fox 64"))), VisionRead(GuessedByVision("Star Fox 64"))];
        GroundedPhoto[] visionAddsABook = [ModelRead(T1(Matched("Star Fox 64"))), VisionRead(GuessedByVision("Mario Kart 64"))];

        var plain = EvalReport.Evaluate(RunOf(visionAddsNothing), truths, null, "abc1234", []).Summary.Gate;
        var richer = EvalReport.Evaluate(RunOf(visionAddsABook), truths, null, "abc1234", []).Summary.Gate;

        // The two runs differ in the Vision engine's own row, and so in how the model compares with it; that comparison is information only.
        richer.Measures.Select(m => m.Name).ShouldBe(plain.Measures.Select(m => m.Name));
        richer.Measures.Where(m => m.Name != "top1.beats_vision_text").ShouldBe(plain.Measures.Where(m => m.Name != "top1.beats_vision_text"));
        richer.Measures.Single(m => m.Name == "top1.beats_vision_text").Status.ShouldBe(M3Gate.Info);
        plain.Measures.Single(m => m.Name == "top1.beats_vision_text").Status.ShouldBe(M3Gate.Info);
        richer.Verdict.ShouldBe(plain.Verdict);
    }

    [Fact]
    public void The_metrics_of_the_three_real_engines_are_what_they_were_without_the_combination()
    {
        var run = Evaluate(ARunWhereVisionFindsWhatTheModelMissed());

        var real = run.Summary.Engines.Where(e => e.Key != Combined).ToDictionary(e => e.Key, e => e.Value);
        var expected = EvalRegression.Flatten(real);
        var actual = run.Summary.Metrics.Where(m => !m.Key.StartsWith(Combined + ".", StringComparison.Ordinal)).ToDictionary(m => m.Key, m => m.Value);

        actual.ShouldBe(expected);
        run.Summary.Metrics.Keys.Where(k => k.StartsWith(Combined + ".", StringComparison.Ordinal)).ShouldNotBeEmpty();
    }

    [Fact]
    public void A_baseline_that_knows_nothing_of_the_combination_does_not_flag_it_as_a_regression()
    {
        var first = Evaluate(ARunWhereVisionFindsWhatTheModelMissed());
        var baseline = first.Summary.Metrics.Where(m => !m.Key.StartsWith(Combined + ".", StringComparison.Ordinal)).ToDictionary(m => m.Key, m => m.Value);

        var run = Evaluate(ARunWhereVisionFindsWhatTheModelMissed(), baseline);

        run.Summary.Regression.Status.ShouldBe("ok");
        run.Summary.Regression.Compared.ShouldBe(baseline.Keys.Count(EvalRegression.IsJudged)); // the raw counts are not judged
    }

    [Fact]
    public void The_rows_the_phone_uploaded_are_not_changed_by_building_the_combination()
    {
        var photos = ARunWhereVisionFindsWhatTheModelMissed();
        var before = photos.Select(p => (p.Engine, p.Items.Count, p.LatencyMs)).ToList();

        var built = EvalCombination.Of(photos, ArrangeShelf("Star Fox 64", "Mario Kart 64"));

        photos.Select(p => (p.Engine, p.Items.Count, p.LatencyMs)).ShouldBe(before);
        built.Count.ShouldBe(1);
        built[0].Engine.ShouldBe(Combined);
        built[0].Items.Count.ShouldBe(2);
        built[0].Items.Select(i => i.ResolvedBy).ShouldBe(["vision_text", "model"]); // Vision's items first
        built[0].Items[0].IsGuess.ShouldBe(true);
        built[0].Items[0].Provisional.ShouldBeTrue();
    }

    [Fact]
    public void Vision_wins_where_both_found_a_book_so_its_read_is_the_one_shown()
    {
        var built = EvalCombination.Of(
            [ModelRead(T2(Matched("Star Fox 64"))), VisionRead(GuessedByVision("Star Fox 64"))],
            ArrangeShelf("Star Fox 64"));

        var item = built.Single().Items.Single();
        item.ResolvedBy.ShouldBe("vision_text");
        item.Provisional.ShouldBeTrue();
        item.Tier.ShouldBeNull();
    }

    // ---- one place, one item: the read that grounds better is the row shown (issue #614) -----------------------------------

    [Fact]
    public void The_models_read_stands_where_Vision_only_narrowed_the_same_place_down()
    {
        var built = EvalCombination.Of(
            [
                ModelRead(T1(Matched("Mario Kart 64")).At(0.31)),
                VisionRead(NarrowedByVision(Release("Star Fox 64"), Release("Star Fox Adventures")).At(0.30)),
            ],
            ArrangeShelf("Mario Kart 64"));

        var item = built.Single().Items.ShouldHaveSingleItem();
        item.Best!.Title.ShouldBe("Mario Kart 64");
        item.ResolvedBy.ShouldBe("model");
        item.Unconfirmed.ShouldBeTrue("only the model read that title, so it is reviewed, never added by itself");
    }

    [Fact]
    public void Visions_read_stands_where_the_model_only_narrowed_the_same_place_down()
    {
        var built = EvalCombination.Of(
            [
                ModelRead(T1(Ambiguous(Release("Mario Kart 64"), Release("Mario Kart 8"))).At(0.31)),
                VisionRead(GuessedByVision("Star Fox 64").At(0.30)),
            ],
            ArrangeShelf("Star Fox 64"));

        built.Single().Items.Select(i => (i.Best!.Title, i.ResolvedBy)).ShouldBe([("Star Fox 64", "vision_text")]);
    }

    [Fact]
    public void Between_two_matched_reads_of_one_place_the_one_whose_release_scored_higher_stands()
    {
        var built = EvalCombination.Of(
            [ModelRead(MatchedAt("Mario Kart 64", 0.99).At(0.31)), VisionRead(MatchedAt("Star Fox 64", 0.80, "vision_text").At(0.30))],
            ArrangeShelf("Mario Kart 64"));

        built.Single().Items.Select(i => i.Best!.Title).ShouldBe(["Mario Kart 64"]);
    }

    [Fact]
    public void Visions_read_stands_where_the_model_read_the_place_no_better()
    {
        var built = EvalCombination.Of(
            [ModelRead(MatchedAt("Mario Kart 64", 0.95).At(0.31)), VisionRead(MatchedAt("Star Fox 64", 0.95, "vision_text").At(0.30))],
            ArrangeShelf("Star Fox 64"));

        built.Single().Items.Select(i => i.Best!.Title).ShouldBe(["Star Fox 64"]);
    }

    [Fact]
    public void A_spine_revived_by_a_line_never_takes_the_place_of_a_model_read_at_the_same_place()
    {
        var revived = Ambiguous(Release("Star Fox 64", score: 1.0)).At(0.30) with { ResolvedBy = "vision_text", FoundByLine = true };
        var model = Ambiguous(Release("Mario Kart 64", score: 0.90)).At(0.31);

        var built = EvalCombination.Of([ModelRead(model), VisionRead(revived)], ArrangeShelf("Mario Kart 64"));

        built.Single().Items.Select(i => i.Best!.Title).ShouldBe(["Mario Kart 64"]);
    }

    [Fact]
    public void A_Vision_read_found_by_a_trimmed_span_still_takes_the_place_by_its_score()
    {
        var offered = Ambiguous(Release("Star Fox 64", score: 1.0)).At(0.30) with { ResolvedBy = "vision_text" };
        var model = Ambiguous(Release("Mario Kart 64", score: 0.90)).At(0.31);

        var built = EvalCombination.Of([ModelRead(model), VisionRead(offered)], ArrangeShelf("Star Fox 64"));

        built.Single().Items.Select(i => i.Best!.Title).ShouldBe(["Star Fox 64"]);
    }

    [Fact]
    public void A_Vision_read_that_found_nothing_loses_its_place_to_the_models_match()
    {
        var built = EvalCombination.Of(
            [ModelRead(T1(Matched("Mario Kart 64")).At(0.31)), VisionRead(ReadByVisionButNotFound().At(0.30))],
            ArrangeShelf("Mario Kart 64"));

        built.Single().Items.Select(i => i.Best!.Title).ShouldBe(["Mario Kart 64"]);
    }

    [Fact]
    public void A_model_read_that_took_a_place_is_still_reviewed_and_never_an_auto_add()
    {
        var scored = Score(
            ArrangeShelf("Mario Kart 64"),
            ModelRead(T1(Matched("Mario Kart 64")).At(0.31)),
            VisionRead(ReadByVisionButNotFound().At(0.30)));

        var both = scored.ShelfOf(Combined);
        both.Top1Hits.ShouldBe(1, "the right read the model made is no longer thrown away because Vision read something else there");
        both.AutoAdds.ShouldBe(0);
        both.T2Review.ShouldBe(1);
    }

    [Fact]
    public void A_Vision_piece_covering_several_spines_keeps_every_model_read_inside_it_as_its_own_item()
    {
        var built = EvalCombination.Of(
            [
                ModelRead(T1(Matched("Star Fox 64")).At(0.12), T1(Matched("Mario Kart 64")).At(0.30), T1(Matched("Banjo-Kazooie")).At(0.50)),
                VisionRead(GuessedByVision("Star Fox 64").At(0.10, width: 0.50)),
            ],
            ArrangeShelf("Star Fox 64", "Mario Kart 64", "Banjo-Kazooie"));

        var items = built.Single().Items;
        items.Select(i => i.Best!.Title).ShouldBe(["Star Fox 64", "Mario Kart 64", "Banjo-Kazooie"]);
        items.ShouldAllBe(i => i.ResolvedBy == "model" && i.Unconfirmed);
    }

    [Fact]
    public void A_model_read_of_the_same_release_in_the_same_place_is_one_item_however_either_engine_scored_it()
    {
        var built = EvalCombination.Of(
            [ModelRead(MatchedAt("Star Fox 64", 0.99).At(0.31)), VisionRead(MatchedAt("Star Fox 64", 0.80, "vision_text").At(0.30))],
            ArrangeShelf("Star Fox 64"));

        built.Single().Items.Select(i => i.Best!.Title).ShouldBe(["Star Fox 64"]);
    }

    // ---- a model read that stands against a same-release Vision read is not model-only (#622) ---------------------------

    [Fact]
    public void A_model_read_that_outscores_Visions_read_of_the_same_release_in_the_same_place_is_not_model_only()
    {
        var built = EvalCombination.Of(
            [ModelRead(MatchedAt("Star Fox 64", 0.99).At(0.31)), VisionRead(MatchedAt("Star Fox 64", 0.80, "vision_text").At(0.30))],
            ArrangeShelf("Star Fox 64"));

        var item = built.Single().Items.ShouldHaveSingleItem();
        item.ResolvedBy.ShouldBe("model");
        item.Unconfirmed.ShouldBeFalse("Vision read the same release there, so the two engines already agree on it");
    }

    [Fact]
    public void Visions_read_of_the_same_release_needs_no_confirming_when_it_is_the_one_that_stands()
    {
        var built = EvalCombination.Of(
            [ModelRead(MatchedAt("Star Fox 64", 0.80).At(0.31)), VisionRead(MatchedAt("Star Fox 64", 0.99, "vision_text").At(0.30))],
            ArrangeShelf("Star Fox 64"));

        var item = built.Single().Items.ShouldHaveSingleItem();
        item.ResolvedBy.ShouldBe("vision_text");
        item.Unconfirmed.ShouldBeFalse();
    }

    [Fact]
    public void A_model_read_that_took_a_place_from_a_different_release_Vision_read_there_is_still_model_only()
    {
        var built = EvalCombination.Of(
            [ModelRead(MatchedAt("Mario Kart 64", 0.99).At(0.31)), VisionRead(MatchedAt("Star Fox 64", 0.80, "vision_text").At(0.30))],
            ArrangeShelf("Mario Kart 64", "Star Fox 64"));

        var item = built.Single().Items.ShouldHaveSingleItem();
        item.Best!.Title.ShouldBe("Mario Kart 64");
        item.Unconfirmed.ShouldBeTrue("Vision read a different release there, so the two engines never agreed on this one");
    }

    [Fact]
    public void A_model_read_that_took_a_place_where_Vision_found_nothing_is_still_model_only()
    {
        var built = EvalCombination.Of(
            [ModelRead(T1(Matched("Mario Kart 64")).At(0.31)), VisionRead(ReadByVisionButNotFound().At(0.30))],
            ArrangeShelf("Mario Kart 64"));

        var item = built.Single().Items.ShouldHaveSingleItem();
        item.Unconfirmed.ShouldBeTrue("Vision read nothing there, so the two engines never agreed on a release");
    }

    // ---- where a read sits decides what the same item is -----------------------------------------------------------------

    [Fact]
    public void Vision_items_come_first_and_a_model_item_at_a_new_position_is_added_after_them()
    {
        var built = EvalCombination.Of(
            [
                ModelRead(T1(Matched("Mario Kart 64")).At(0.60)),
                VisionRead(GuessedByVision("Star Fox 64").At(0.10)),
            ],
            ArrangeShelf("Star Fox 64", "Mario Kart 64"));

        built.Single().Items.Select(i => i.Best!.Title).ShouldBe(["Star Fox 64", "Mario Kart 64"]);
        built.Single().Items.Select(i => i.ResolvedBy).ShouldBe(["vision_text", "model"]);
    }

    [Fact]
    public void A_model_item_whose_box_overlaps_a_Vision_item_contests_that_place_and_Visions_read_stands_when_it_reads_as_well()
    {
        var built = EvalCombination.Of(
            [
                ModelRead(T1(Matched("Mario Kart 64")).At(0.31)),
                VisionRead(GuessedByVision("Star Fox 64").At(0.30)),
            ],
            ArrangeShelf("Star Fox 64"));

        built.Single().Items.Select(i => i.Best!.Title).ShouldBe(["Star Fox 64"]);
    }

    [Fact]
    public void The_same_title_on_two_spines_is_two_items_when_both_engines_report_where_each_sat()
    {
        var scored = Score(
            ArrangeShelf("Star Fox 64", "Star Fox 64"),
            ModelRead(T1(Matched("Star Fox 64")).At(0.60)),
            VisionRead(GuessedByVision("Star Fox 64").At(0.10)));

        var both = scored.ShelfOf(Combined);
        both.PredictedItems.ShouldBe(2);
        both.Top1Hits.ShouldBe(2);
    }

    [Fact]
    public void The_same_title_in_the_same_place_is_one_item()
    {
        var scored = Score(
            ArrangeShelf("Star Fox 64"),
            ModelRead(T1(Matched("Star Fox 64")).At(0.30)),
            VisionRead(GuessedByVision("Star Fox 64").At(0.31)));

        scored.ShelfOf(Combined).PredictedItems.ShouldBe(1);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void With_a_box_missing_on_either_side_the_title_rule_decides(bool modelHasBox, bool visionHasBox)
    {
        var model = T1(Matched("Star Fox 64"));
        var vision = GuessedByVision("Star Fox 64");
        var otherModel = T1(Matched("Mario Kart 64"));

        var sameTitle = EvalCombination.Of(
            [ModelRead(modelHasBox ? model.At(0.60) : model), VisionRead(visionHasBox ? vision.At(0.10) : vision)],
            ArrangeShelf("Star Fox 64"));
        var differentTitle = EvalCombination.Of(
            [ModelRead(modelHasBox ? otherModel.At(0.60) : otherModel), VisionRead(visionHasBox ? vision.At(0.10) : vision)],
            ArrangeShelf("Star Fox 64", "Mario Kart 64"));

        sameTitle.Single().Items.Count.ShouldBe(1, "the same release with a box missing is one item, as it was before boxes");
        differentTitle.Single().Items.Count.ShouldBe(2);
    }

    [Fact]
    public void Captured_segments_still_reconcile_when_two_spines_share_a_title()
    {
        var capturedAt = new DateTimeOffset(2026, 10, 17, 9, 0, 0, TimeSpan.Zero);
        var model = Photo("s1", Apple, [T1(Matched("Star Fox 64")).At(0.60) with { SegmentId = "m" }], capturedCount: 1, capturedAt: capturedAt);
        var vision = Photo("s1", Vision, [GuessedByVision("Star Fox 64").At(0.10) with { SegmentId = "v" }], capturedCount: 1, capturedAt: capturedAt);

        var scored = Score(ArrangeShelf("Star Fox 64", "Star Fox 64"), model, vision);

        scored.ShelfOf(Combined).UnreconciledPhotos.ShouldBe(0);
    }

    // ---- an item only the model read is unconfirmed: review, never an auto-add -------------------------------------------------

    [Fact]
    public void A_model_only_matched_item_is_not_an_auto_add_in_the_combined_row_though_it_is_in_the_models_own()
    {
        var scored = Score(
            ArrangeShelf("Star Fox 64", "Mario Kart 64"),
            ModelRead(T1(Matched("Star Fox 64")).At(0.10), T1(Matched("Mario Kart 64")).At(0.60)),
            VisionRead(GuessedByVision("Star Fox 64").At(0.10)));

        var model = scored.ShelfOf(Apple);
        model.AutoAdds.ShouldBe(2);
        model.T1Auto.ShouldBe(2);
        var both = scored.ShelfOf(Combined);
        both.PredictedItems.ShouldBe(2);
        both.CorrectItems.ShouldBe(2);
        both.AutoAdds.ShouldBe(0, "Vision's item is a kept guess and the model's is unconfirmed");
        both.T1Auto.ShouldBe(0);
        both.T2Review.ShouldBe(1);
        both.AutoAddPrecisionPct.ShouldBeNull();
    }

    [Fact]
    public void A_wrong_model_only_title_that_matched_cannot_lower_the_combined_auto_add_precision()
    {
        var scored = Score(
            ArrangeShelf("Star Fox 64", "Mario Kart 64"),
            ModelRead(T1(Matched("Star Fox 64")).At(0.10), T1(Matched("Banjo-Kazooie")).At(0.60)),
            VisionRead(GuessedByVision("Star Fox 64").At(0.10)));

        var both = scored.ShelfOf(Combined);
        both.AutoAdds.ShouldBe(0);
        both.AutoAddPrecisionPct.ShouldBeNull();
        scored.ShelfOf(Apple).AutoAddPrecisionPct.ShouldBe(50);
    }

    [Fact]
    public void Only_the_items_the_model_added_beside_Visions_are_marked_unconfirmed()
    {
        var built = EvalCombination.Of(
            [
                ModelRead(T1(Matched("Star Fox 64")).At(0.11), T1(Matched("Mario Kart 64")).At(0.60)),
                VisionRead(GuessedByVision("Star Fox 64").At(0.10)),
            ],
            ArrangeShelf("Star Fox 64", "Mario Kart 64")).Single();

        built.Items.Select(i => (i.Best!.Title, i.Unconfirmed)).ShouldBe([("Star Fox 64", false), ("Mario Kart 64", true)]);
    }

    [Fact]
    public void Every_model_item_is_unconfirmed_when_Vision_answered_with_nothing()
    {
        var built = EvalCombination.Of(
            [ModelRead(T1(Matched("Star Fox 64")).At(0.10), T1(Matched("Mario Kart 64")).At(0.60)), VisionRead()],
            ArrangeShelf("Star Fox 64", "Mario Kart 64")).Single();

        built.Items.ShouldAllBe(i => i.Unconfirmed);
    }

    [Fact]
    public void Nothing_is_marked_in_a_row_that_is_not_the_normal_combination()
    {
        var truths = ArrangeShelf("Star Fox 64", "Mario Kart 64");
        var visionFailed = EvalCombination.Of([ModelRead(T1(Matched("Star Fox 64")).At(0.10)), Photo("s1", Vision, [], outcome: "error")], truths).Single();
        var modelFailed = EvalCombination.Of([Photo("s1", Apple, [], outcome: "timeout"), VisionRead(GuessedByVision("Mario Kart 64").At(0.60))], truths).Single();

        visionFailed.Items.ShouldNotBeEmpty();
        visionFailed.Items.ShouldAllBe(i => !i.Unconfirmed);
        modelFailed.Items.ShouldNotBeEmpty();
        modelFailed.Items.ShouldAllBe(i => !i.Unconfirmed);
    }

    [Fact]
    public void A_single_picture_row_is_the_models_own_reading_and_nothing_in_it_is_unconfirmed()
    {
        _golden.AddSingle("c1", new SyntheticGolden.SingleItem("Star Fox 64", "game_cartridge", "cart_only", EvalKinds.LooseCartridge, "Nintendo 64"));
        var built = EvalCombination.Of(
            [Photo("c1", Apple, [T1(Matched("Star Fox 64"))]), Photo("c1", Vision, [GuessedByVision("Zorblax Quest")])], TruthsOf(_golden)).Single();

        built.Items.ShouldAllBe(i => !i.Unconfirmed);
        EvalScorer.Score([Photo("c1", Apple, [T1(Matched("Star Fox 64"))]), Photo("c1", Vision, [GuessedByVision("Zorblax Quest")])], TruthsOf(_golden))
            .SoloOf(Combined).AutoAdds.ShouldBe(1);
    }

    // ---- the kind the model lends the Vision read -------------------------------------------------------------------------

    /// <summary>
    /// What the scanner does with the two readings of one spine (<c>filledFrom</c>): the Vision read keeps its own title, box and id
    /// and takes the kind it has none of, so the combined row says what the app would have searched with.
    /// </summary>
    [Fact]
    public void A_vision_read_takes_the_kind_the_model_read_at_the_same_place()
    {
        var built = EvalCombination.Of(
            [
                ModelRead(T1(Matched("Star Fox 64")).At(0.1).ReadKind(WorkKind.Game)),
                VisionRead(GuessedByVision("Star Fox 64").At(0.1).ReadKind(null)),
            ],
            ArrangeShelf("Star Fox 64")).Single();

        built.Items.Single().Read!.Kind.ShouldBe("game");
    }

    [Fact]
    public void A_vision_read_that_named_a_kind_of_its_own_keeps_it()
    {
        var built = EvalCombination.Of(
            [
                ModelRead(T1(Matched("Star Fox 64")).At(0.1).ReadKind(WorkKind.Game)),
                VisionRead(GuessedByVision("Star Fox 64").At(0.1).ReadKind(WorkKind.Book)),
            ],
            ArrangeShelf("Star Fox 64")).Single();

        built.Items.Single().Read!.Kind.ShouldBe("book");
    }

    [Fact]
    public void A_vision_read_somewhere_the_model_read_nothing_is_lent_no_kind()
    {
        var built = EvalCombination.Of(
            [
                ModelRead(T1(Matched("Star Fox 64")).At(0.1).ReadKind(WorkKind.Game)),
                VisionRead(GuessedByVision("Mario Kart 64").At(0.6).ReadKind(null)),
            ],
            ArrangeShelf("Star Fox 64", "Mario Kart 64")).Single();

        built.Items.Where(i => !i.Unconfirmed).Single().Read!.Kind.ShouldBeNull();
    }

    [Fact]
    public void One_wide_model_read_over_two_spines_lends_its_kind_to_the_one_it_covers_most()
    {
        // The phone lends a model read's kind to the one item its box overlaps the most (`placeOf`), so a single wide box never
        // stamps its kind on every spine under it. The model's box runs from 0.2 to 0.4: it covers three quarters of the first spine
        // (0.19 to 0.23) and all of the second (0.3 to 0.36), so both are one place with it and the second is the place it reads.
        var built = EvalCombination.Of(
            [
                ModelRead(T1(Matched("Star Fox 64")).At(0.2, 0.2).ReadKind(WorkKind.Game)),
                VisionRead(
                    GuessedByVision("Mario Kart 64").At(0.19, 0.04).ReadKind(null),
                    GuessedByVision("Star Fox 64").At(0.3, 0.06).ReadKind(null)),
            ],
            ArrangeShelf("Star Fox 64", "Mario Kart 64")).Single();

        built.Items.Where(i => !i.Unconfirmed).Select(i => i.Read!.Kind).ShouldBe([null, "game"]);
    }

    [Fact]
    public void A_model_read_that_names_no_kind_lends_none()
    {
        var built = EvalCombination.Of(
            [
                ModelRead(T1(Matched("Star Fox 64")).At(0.1).ReadKind(WorkKind.Other)),
                VisionRead(GuessedByVision("Star Fox 64").At(0.1).ReadKind(null)),
            ],
            ArrangeShelf("Star Fox 64")).Single();

        built.Items.Single().Read!.Kind.ShouldBeNull();
    }

    // ---- the shelf's print denies a kind, so lending it is never shown ----------------------------------------------------

    [Fact]
    public void A_vision_read_does_not_take_a_kind_the_shelfs_print_denies()
    {
        var built = EvalCombination.Of(
            [
                ModelRead(T1(Matched("Star Fox 64")).At(0.1).ReadKind(WorkKind.Book)),
                VisionRead(GuessedByVision("Star Fox 64").At(0.1).ReadKind(null)) with { PrintKind = "film" },
            ],
            ArrangeShelf("Star Fox 64")).Single();

        built.Items.Single().Read!.Kind.ShouldBeNull("a book on this shelf is a kind the print denies, so /identify would have taken it off the read too");
    }

    [Fact]
    public void A_vision_read_still_takes_a_kind_the_shelfs_print_allows()
    {
        var built = EvalCombination.Of(
            [
                ModelRead(T1(Matched("Star Fox 64")).At(0.1).ReadKind(WorkKind.Game)),
                VisionRead(GuessedByVision("Star Fox 64").At(0.1).ReadKind(null)) with { PrintKind = "game" },
            ],
            ArrangeShelf("Star Fox 64")).Single();

        built.Items.Single().Read!.Kind.ShouldBe("game");
    }

    // ---- a model-only place is grounded with the shelf's printed kind lent, as /identify grounds it ---------------------

    [Fact]
    public void A_model_only_place_takes_the_item_grounded_with_the_prints_kind_lent_not_the_models_own_ungrounded_item()
    {
        var ungrounded = NotFound("a tape").At(0.6); // the model's own row, grounded without the print: nothing found
        var lent = T1(Matched("Midnight Reel")).At(0.6); // the same read, grounded again with the print lent: matched
        var model = ModelRead(ungrounded) with { ItemsLentPrint = [lent] };
        var vision = VisionRead() with { PrintKind = "film" };

        var built = EvalCombination.Of([model, vision], ArrangeShelf("Midnight Reel")).Single();

        built.Items.Single().Best!.Title.ShouldBe("Midnight Reel");
    }

    [Fact]
    public void The_models_own_row_is_not_touched_by_building_the_combination_with_a_lent_print()
    {
        var ungrounded = NotFound("a tape").At(0.6);
        var lent = T1(Matched("Midnight Reel")).At(0.6);
        var model = ModelRead(ungrounded) with { ItemsLentPrint = [lent] };
        var vision = VisionRead() with { PrintKind = "film" };

        EvalCombination.Of([model, vision], ArrangeShelf("Midnight Reel"));

        model.Items.Single().ShouldBe(ungrounded); // the apple_model row the phone uploaded still measures the model alone
    }

    // ---- a model-only read is shown only when the shelf's print has its words --------------------------------------------

    /// <summary>The lines Vision read on the shelf, as the phone uploads them: only their text matters to the print.</summary>
    private static List<GroundedOcrLine> Print(params string[] lines) => [.. lines.Select((text, i) => new GroundedOcrLine(text, 0.05 * i, 0.1, 0.04, 0.02))];

    private static GroundedPhoto Printing(GroundedPhoto vision, params string[] lines) => vision with { OcrLines = Print(lines) };

    [Fact]
    public void A_model_only_read_whose_words_the_shelf_did_not_print_is_not_in_the_combined_row()
    {
        var built = EvalCombination.Of(
            [
                ModelRead(T1(Matched("Star Fox 64")).At(0.10), T1(Matched("The Matrix", readAs: "The Matrix"))),
                Printing(VisionRead(GuessedByVision("Star Fox 64").At(0.10)), "STAR FOX 64", "NINTENDO"),
            ],
            ArrangeShelf("Star Fox 64")).Single();

        built.Items.Select(i => i.Best!.Title).ShouldBe(["Star Fox 64"], "nothing on the shelf says Matrix, so the model made that title up");
    }

    [Fact]
    public void A_model_only_read_the_shelf_printed_stays_in_the_row_unconfirmed_as_it_always_was()
    {
        var built = EvalCombination.Of(
            [
                ModelRead(T1(Matched("Star Fox 64")).At(0.10), T1(Matched("Mario Kart 64"))),
                Printing(VisionRead(GuessedByVision("Star Fox 64").At(0.10)), "STAR FOX 64", "MARIO KART"),
            ],
            ArrangeShelf("Star Fox 64", "Mario Kart 64")).Single();

        built.Items.Select(i => i.Best!.Title).ShouldBe(["Star Fox 64", "Mario Kart 64"]);
        built.Items[1].Unconfirmed.ShouldBeTrue();
        built.Items[1].ResolvedBy.ShouldBe("model");
    }

    [Fact]
    public void A_model_only_read_with_a_box_in_a_place_Vision_read_nothing_is_checked_too()
    {
        var built = EvalCombination.Of(
            [
                ModelRead(T1(Matched("Star Fox 64")).At(0.10), T1(Matched("The Matrix", readAs: "The Matrix")).At(0.60), T1(Matched("Mario Kart 64")).At(0.80)),
                Printing(VisionRead(GuessedByVision("Star Fox 64").At(0.10)), "STAR FOX 64", "MARIO KART 64"),
            ],
            ArrangeShelf("Star Fox 64", "Mario Kart 64")).Single();

        built.Items.Select(i => i.Best!.Title).ShouldBe(["Star Fox 64", "Mario Kart 64"]);
    }

    [Fact]
    public void A_model_read_with_two_thirds_of_its_words_printed_stays_and_one_with_less_goes()
    {
        var built = EvalCombination.Of(
            [
                ModelRead(
                    T1(Matched("The Hunt for Red October", readAs: "THE FIRST FOR A RED OCTOBER")),
                    T1(Matched("The Lion, the Witch and the Wardrobe", readAs: "The Lion, the Witch and the Wardrobe"))),
                Printing(VisionRead(GuessedByVision("Star Fox 64").At(0.10)), "RED", "OCTOBER", "KIMBA THE LION"),
            ],
            ArrangeShelf("Star Fox 64")).Single();

        built.Items.Select(i => i.ReadTitle).ShouldBe(["Star Fox 64", "THE FIRST FOR A RED OCTOBER"]);
    }

    [Fact]
    public void A_vision_row_that_sent_no_lines_keeps_every_model_read_as_before()
    {
        var model = ModelRead(T1(Matched("Star Fox 64")).At(0.10), T1(Matched("The Matrix", readAs: "The Matrix")));

        var older = EvalCombination.Of([model, VisionRead(GuessedByVision("Star Fox 64").At(0.10))], ArrangeShelf("Star Fox 64")).Single();
        var noText = EvalCombination.Of([model, VisionRead(GuessedByVision("Star Fox 64").At(0.10)) with { OcrLines = [] }], ArrangeShelf("Star Fox 64")).Single();

        older.Items.Select(i => i.Best!.Title).ShouldBe(["Star Fox 64", "The Matrix"]);
        noText.Items.Select(i => i.Best!.Title).ShouldBe(["Star Fox 64", "The Matrix"]);
    }

    [Fact]
    public void A_model_read_in_a_Vision_items_place_is_the_contest_it_always_was_whatever_the_print_says()
    {
        var built = EvalCombination.Of(
            [
                ModelRead(MatchedAt("Mario Kart 64", 0.99).At(0.31)),
                Printing(VisionRead(MatchedAt("Star Fox 64", 0.80, "vision_text").At(0.30)), "STAR FOX 64"),
            ],
            ArrangeShelf("Mario Kart 64")).Single();

        var item = built.Items.ShouldHaveSingleItem();
        item.Best!.Title.ShouldBe("Mario Kart 64");
        item.Unconfirmed.ShouldBeTrue();
    }

    [Fact]
    public void A_model_read_the_same_release_as_a_Vision_read_with_no_place_is_still_dropped_as_the_same_item()
    {
        var built = EvalCombination.Of(
            [ModelRead(T1(Matched("Star Fox 64"))), Printing(VisionRead(GuessedByVision("Star Fox 64")), "SOMETHING ELSE")],
            ArrangeShelf("Star Fox 64")).Single();

        built.Items.Select(i => i.ResolvedBy).ShouldBe(["vision_text"]);
    }

    [Fact]
    public void When_Vision_failed_every_model_read_stands_whatever_lines_it_sent()
    {
        var model = ModelRead(T1(Matched("The Matrix", readAs: "The Matrix")));
        var vision = Printing(Photo("s1", Vision, [], outcome: "error"), "STAR FOX 64");

        var built = EvalCombination.Of([model, vision], ArrangeShelf("Star Fox 64")).Single();

        built.Items.Select(i => i.Best!.Title).ShouldBe(["The Matrix"]);
    }

    [Fact]
    public void The_apple_model_row_and_the_vision_row_are_not_touched_by_the_check()
    {
        var model = ModelRead(T1(Matched("Star Fox 64")).At(0.10), T1(Matched("The Matrix", readAs: "The Matrix")));
        var vision = Printing(VisionRead(GuessedByVision("Star Fox 64").At(0.10)), "STAR FOX 64");

        var scored = Score(ArrangeShelf("Star Fox 64"), model, vision);

        scored.ShelfOf(Apple).PredictedItems.ShouldBe(2);
        scored.ShelfOf(Vision).PredictedItems.ShouldBe(1);
        scored.ShelfOf(Combined).PredictedItems.ShouldBe(1);
        scored.ShelfOf(Combined).InventedTitles.ShouldBe(0);
    }

    private static string EnumTextOf(ScanTier tier) => CollectionMaxxing.Domain.Common.EnumText.ToText(tier);
}
