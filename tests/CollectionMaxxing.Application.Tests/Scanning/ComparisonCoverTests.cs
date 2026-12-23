using CollectionMaxxing.Application.Scanning.Artwork;
using CollectionMaxxing.TestSupport;
using OpenCvSharp;

namespace CollectionMaxxing.Application.Tests.Scanning;

/// <summary>Which picture a cover is compared with (#961): the larger address per host, and when the answer is worth taking.</summary>
public class ComparisonCoverTests
{
    [Theory]
    [InlineData(
        "https://images.igdb.com/igdb/image/upload/t_cover_big/co1xaz.jpg",
        "https://images.igdb.com/igdb/image/upload/t_cover_big_2x/co1xaz.jpg")]
    [InlineData(
        "https://books.google.com/books/content?id=x&printsec=frontcover&img=1&zoom=1&edge=curl",
        "https://books.google.com/books/content?id=x&printsec=frontcover&img=1&zoom=0&edge=curl")]
    [InlineData(
        "https://images.igdb.com/igdb/image/upload/t_cover_small/co1.jpg",
        "https://images.igdb.com/igdb/image/upload/t_cover_big_2x/co1.jpg")]
    [InlineData("https://books.google.com/books/content?id=x&zoom=5", "https://books.google.com/books/content?id=x&zoom=0")]
    [InlineData("https://books.googleusercontent.com/books/content?zoom=1&id=x", "https://books.googleusercontent.com/books/content?zoom=0&id=x")]
    public void A_small_address_is_asked_for_larger(string stored, string larger) =>
        ComparisonCover.AddressFor(stored).ShouldBe(larger);

    [Theory]
    [InlineData("https://images.igdb.com/igdb/image/upload/t_cover_big_2x/co1xaz.jpg")]
    [InlineData("https://images.igdb.com/igdb/image/upload/t_1080p/co1xaz.jpg")]
    [InlineData("https://images.igdb.com/x.jpg")]
    [InlineData("https://image.tmdb.org/t/p/w500/poster.jpg")]
    [InlineData("https://covers.openlibrary.org/b/id/42-L.jpg")]
    [InlineData("https://books.google.com/books/content?id=x&zoom=0")]
    [InlineData("https://books.google.com/books/content?id=x&zoom=10")]
    [InlineData("https://books.google.com/books/content?id=x")]
    [InlineData("https://books.google.com/other.jpg?zoom=1")]
    [InlineData("https://images.igdb.com.evil.example.net/igdb/image/upload/t_cover_big/co1.jpg")]
    [InlineData("https://example.net/books/content?id=x&zoom=1")]
    [InlineData("http://books.google.com/books/content?id=x&zoom=1")]
    [InlineData("https://someone@books.google.com/books/content?id=x&zoom=1")]
    [InlineData("https://books.google.com:8443/books/content?id=x&zoom=1")]
    [InlineData("/media/assets/1")]
    public void Any_other_address_is_left_as_it_is(string address) =>
        ComparisonCover.AddressFor(address).ShouldBe(address);

    [Theory]
    [InlineData(".png")]
    [InlineData(".jpg")]
    [InlineData(".webp")]
    public void The_size_of_an_encoded_picture_is_read_from_its_header(string extension)
    {
        using var picture = new Mat(new Size(317, 481), MatType.CV_8UC3, new Scalar(40, 90, 160));
        Cv2.ImEncode(extension, picture, out var bytes, Array.Empty<int>());

        var size = ComparisonCover.SizeOf(bytes);

        size.ShouldNotBeNull();
        (size.Width, size.Height).ShouldBe((317, 481));
    }

    [Fact]
    public void Bytes_that_are_no_picture_have_no_size()
    {
        ComparisonCover.SizeOf([]).ShouldBeNull();
        ComparisonCover.SizeOf([0xFF, 0xD8, 0xFF]).ShouldBeNull();
        ComparisonCover.SizeOf([1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12]).ShouldBeNull();
    }

    // What books.google.com answers for a scan it does not have, at the three sizes it draws the notice in (measured).
    [Theory]
    [InlineData(128, 170, 1269)]
    [InlineData(575, 750, 9103)]
    [InlineData(57, 80, 1782)]
    public void The_not_available_notice_is_a_placeholder(int width, int height, int length) =>
        ComparisonCover.IsPlaceholder(PictureHeaders.Png(width, height, length)).ShouldBeTrue();

    [Fact]
    public void A_picture_with_art_in_it_is_no_placeholder()
    {
        ComparisonCover.IsPlaceholder(PictureHeaders.Png(575, 750, 200_000)).ShouldBeFalse();
        ComparisonCover.IsPlaceholder(PictureHeaders.Png(600, 900, 9_000)).ShouldBeFalse();
        ComparisonCover.IsPlaceholder(PictureHeaders.Jpeg(128, 170)).ShouldBeFalse();
    }

    [Fact]
    public void A_wider_picture_of_the_same_shape_is_better() =>
        ComparisonCover.IsBetter(PictureHeaders.Jpeg(264, 352), PictureHeaders.Jpeg(528, 704)).ShouldBeTrue();

    // 200 x 300 stored: a tenth wider or narrower in shape is the same cover, more than that is not.
    [Theory]
    [InlineData(400, 600, true)]
    [InlineData(436, 600, true)] // 9% wider in shape
    [InlineData(364, 600, true)] // 9% narrower
    [InlineData(448, 600, false)] // 12% wider
    [InlineData(352, 600, false)] // 12% narrower
    public void The_shape_may_differ_by_a_tenth_either_way(int width, int height, bool better) =>
        ComparisonCover.IsBetter(PictureHeaders.Jpeg(200, 300), PictureHeaders.Jpeg(width, height)).ShouldBe(better);

    [Fact]
    public void The_notice_is_not_better_than_a_picture_of_its_own_format_and_shape() =>
        ComparisonCover.IsBetter(PictureHeaders.Png(128, 170), PictureHeaders.Png(575, 750, 9103)).ShouldBeFalse();

    [Theory]
    [InlineData(
        "https://images.igdb.com/igdb/image/upload/t_cover_big/co1.jpg",
        "https://images.igdb.com/igdb/image/upload/t_cover_small/co1.jpg")]
    [InlineData(
        "https://books.google.com/books/content?id=x&printsec=frontcover&img=1&zoom=1&edge=curl",
        "https://books.googleusercontent.com/books/content?id=x&img=1&printsec=frontcover&zoom=5")]
    [InlineData("https://image.tmdb.org/t/p/w500/a.jpg", "https://image.tmdb.org/t/p/original/a.jpg")]
    [InlineData("https://covers.openlibrary.org/b/id/42-L.jpg", "https://covers.openlibrary.org/b/id/42-M.jpg")]
    public void One_picture_at_two_sizes_has_one_key(string address, string other) =>
        ComparisonCover.PictureKey(address).ShouldBe(ComparisonCover.PictureKey(other));

    [Theory]
    [InlineData(
        "https://images.igdb.com/igdb/image/upload/t_cover_big/co1.jpg",
        "https://images.igdb.com/igdb/image/upload/t_cover_big/co2.jpg")]
    [InlineData("https://books.google.com/books/content?id=x&zoom=1", "https://books.google.com/books/content?id=y&zoom=1")]
    [InlineData("https://image.tmdb.org/t/p/w500/a.jpg", "https://image.tmdb.org/t/p/w500/b.jpg")]
    [InlineData("https://covers.openlibrary.org/b/id/42-L.jpg", "https://covers.openlibrary.org/b/id/43-L.jpg")]
    public void Two_pictures_have_two_keys(string address, string other) =>
        ComparisonCover.PictureKey(address).ShouldNotBe(ComparisonCover.PictureKey(other));

    [Fact]
    public void A_picture_that_is_not_the_same_cover_made_larger_is_not_better()
    {
        var stored = PictureHeaders.Jpeg(128, 198);

        ComparisonCover.IsBetter(stored, PictureHeaders.Jpeg(128, 198)).ShouldBeFalse("no wider");
        ComparisonCover.IsBetter(stored, PictureHeaders.Jpeg(100, 155)).ShouldBeFalse("smaller");
        ComparisonCover.IsBetter(stored, PictureHeaders.Jpeg(575, 92)).ShouldBeFalse("another shape");
        ComparisonCover.IsBetter(stored, PictureHeaders.Png(575, 890)).ShouldBeFalse("another format");
        ComparisonCover.IsBetter(stored, PictureHeaders.Png(575, 750, 9103)).ShouldBeFalse("the notice");
        ComparisonCover.IsBetter(stored, [1, 2, 3]).ShouldBeFalse("no picture");
        ComparisonCover.IsBetter([1, 2, 3], PictureHeaders.Jpeg(575, 890)).ShouldBeFalse("nothing to hold it against");
    }
}
