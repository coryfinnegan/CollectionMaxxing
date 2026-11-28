using CollectionMaxxing.Domain.Catalog.Matching;

namespace CollectionMaxxing.Domain.Tests.Matching;

// The book providers append a genre label to a title the cover and the catalogue carry alone, and comparing the whole of
// it with a spine read costs the match. A release is stored and offered under its title alone; a real subtitle stays.
public class GenreSubtitleTests
{
    [Theory]
    [InlineData("A Novel")]
    [InlineData("a novel")]
    [InlineData("A NOVEL")]
    [InlineData("  A  Novel  ")]
    [InlineData("A Novel.")]
    [InlineData("Novel")]
    [InlineData("A Novella")]
    [InlineData("Roman")]
    [InlineData("Ein Roman")]
    public void A_genre_label_is_dropped_from_a_providers_subtitle(string subtitle)
    {
        GenreSubtitle.Join("Dune", subtitle).ShouldBe("Dune");
    }

    [Theory]
    [InlineData("Echoes")]
    [InlineData("Adventures in the Culinary Underbelly")]
    [InlineData("Stories")]
    [InlineData("A Memoir")]
    [InlineData("A Novel Approach to Baking")]
    public void A_real_subtitle_stays(string subtitle)
    {
        GenreSubtitle.Join("Metroid Prime 2", subtitle).ShouldBe($"Metroid Prime 2: {subtitle}");
    }

    [Fact]
    public void No_subtitle_leaves_the_title_alone()
    {
        GenreSubtitle.Join("Dune", null).ShouldBe("Dune");
        GenreSubtitle.Join("Dune", "   ").ShouldBe("Dune");
    }

    [Theory]
    [InlineData("Dune: A Novel", "Dune")]
    [InlineData("Dune (A Novel)", "Dune")]
    [InlineData("Der Vorleser - Roman", "Der Vorleser")]
    [InlineData("Kitchen Confidential: Adventures: A Novel", "Kitchen Confidential: Adventures")]
    public void A_title_that_already_carries_a_genre_label_loses_it(string title, string expected)
    {
        GenreSubtitle.WithoutLabel(title).ShouldBe(expected);
    }

    [Theory]
    [InlineData("A Novel")]
    [InlineData("Novel")]
    [InlineData("Metroid Prime 2: Echoes")]
    [InlineData(": A Novel")]
    public void A_title_that_is_only_a_label_or_has_no_label_is_left_alone(string title)
    {
        GenreSubtitle.WithoutLabel(title).ShouldBe(title);
    }

    [Fact]
    public void A_read_of_the_title_alone_matches_a_release_the_provider_labelled()
    {
        TitleNormalizer.TitleSimilarity("DUNE", "Dune: A Novel").ShouldBe(1.0);
    }

    [Fact]
    public void A_release_with_a_real_subtitle_still_keeps_only_its_main_title_credit()
    {
        TitleNormalizer.TitleSimilarity("METROID PRIME 2", "Metroid Prime 2: Echoes").ShouldBe(TitleNormalizer.MainTitleCredit);
    }

    [Theory]
    [InlineData("Prince's Tide: A Mythical Desires Universe Series", "Prince's Tide")]
    [InlineData("Prince's Tide (A Mythical Desires Universe Series)", "Prince's Tide")]
    [InlineData("Prince's Tide - An Example Series", "Prince's Tide")]
    public void A_series_tag_subtitle_is_a_label(string title, string expected)
    {
        GenreSubtitle.WithoutLabel(title).ShouldBe(expected);
        GenreSubtitle.Join("Prince's Tide", "A Mythical Desires Universe Series").ShouldBe(expected);
    }

    [Fact]
    public void The_series_is_a_real_subtitle()
    {
        GenreSubtitle.WithoutLabel("Highlander: The Series").ShouldBe("Highlander: The Series");
        GenreSubtitle.WithoutLabel("Example Tales: Book 1 of the Example Series").ShouldBe("Example Tales: Book 1 of the Example Series");
    }

    [Fact]
    public void A_subtitle_that_only_starts_with_a_series_is_kept()
    {
        GenreSubtitle.WithoutLabel("Lemony Snicket: A Series of Unfortunate Events").ShouldBe("Lemony Snicket: A Series of Unfortunate Events");
    }

    [Fact]
    public void A_bare_a_series_is_not_a_label()
    {
        GenreSubtitle.IsOnlyALabel("A Series").ShouldBeFalse();
        GenreSubtitle.WithoutLabel("Example: A Series").ShouldBe("Example: A Series");
    }

    [Fact]
    public void A_title_that_is_only_the_tag_is_kept()
    {
        GenreSubtitle.WithoutLabel("A Mythical Desires Universe Series").ShouldBe("A Mythical Desires Universe Series");
    }

    [Fact]
    public void A_the_series_subtitle_of_three_words_or_more_is_kept()
    {
        GenreSubtitle.WithoutLabel("Star Trek: The Original Series").ShouldBe("Star Trek: The Original Series");
        TitleNormalizer.Normalize("Star Trek: The Original Series").ShouldBe(TitleNormalizer.Normalize("Star Trek The Original Series"));
        TitleNormalizer.Normalize("Star Trek: The Original Series").ShouldNotBe(TitleNormalizer.Normalize("Star Trek"));
    }

    [Fact]
    public void A_series_tag_with_a_trailing_period_is_a_label()
    {
        GenreSubtitle.WithoutLabel("Prince's Tide: A Mythical Desires Universe Series.").ShouldBe("Prince's Tide");
    }
}
