using System.Buffers.Binary;
using System.Text.RegularExpressions;

namespace CollectionMaxxing.Application.Scanning.Artwork;

/// <summary>The width and height of a picture, and which format says so.</summary>
public sealed record PictureSize(string Format, int Width, int Height);

/// <summary>
/// Which picture of a cover is compared (#961). The addresses the catalogue keeps are sized for a list: IGDB's are
/// 264 px wide and Google Books' about 128, both under <see cref="CoverVerification.MinCoverWidth"/>. Comparing asks
/// for the larger picture as well and takes it only when it is visibly the same cover made larger; what is shown and
/// stored does not change. TMDB's (500 px) is wide enough, and Open Library has no size above the -L it already gives.
/// </summary>
public static partial class ComparisonCover
{
    /// <summary>How far the larger picture's width-to-height may be from the stored one's.</summary>
    private const double ShapeTolerance = 0.1;

    /// <summary>A PNG of one of the notice's sizes and no bigger than this has no art in it (measured: 1.3 to 9.1 KB).</summary>
    private const int PlaceholderMaxBytes = 12_000;

    /// <summary>The address to compare with: the larger one where the host has it, else <paramref name="address"/> itself.</summary>
    public static string AddressFor(string address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length > 0)
        {
            return address;
        }

        return uri.Host switch
        {
            "images.igdb.com" when IgdbSmall().IsMatch(uri.AbsolutePath) => IgdbSmall().Replace(address, "/igdb/image/upload/t_cover_big_2x/", 1),
            "books.google.com" or "books.googleusercontent.com" when uri.AbsolutePath == "/books/content" => GoogleSmall().Replace(address, "${1}0", 1),
            _ => address,
        };
    }

    /// <summary>
    /// What picture an address names, whatever size it asks for: two alternatives with one key show the same cover,
    /// so no comparison can tell them apart.
    /// </summary>
    public static string PictureKey(string address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri))
        {
            return address;
        }

        var (host, path, query) = (uri.Host, uri.AbsolutePath, uri.Query);
        switch (host)
        {
            case "images.igdb.com":
                path = IgdbSize().Replace(path, "/upload/");
                break;
            case "image.tmdb.org":
                path = TmdbSize().Replace(path, "/t/p/");
                break;
            case "covers.openlibrary.org":
                path = OpenLibrarySize().Replace(path, ".jpg");
                break;
            case "books.google.com" or "books.googleusercontent.com" when path == "/books/content":
                // One book under either host; zoom is the size and edge=curl a decoration.
                host = "books.google.com";
                query = string.Join('&', query.TrimStart('?').Split('&')
                    .Where(p => !p.StartsWith("zoom=", StringComparison.Ordinal) && !p.StartsWith("edge=", StringComparison.Ordinal))
                    .Order(StringComparer.Ordinal));
                break;
        }

        return $"{host}{path}?{query.TrimStart('?')}";
    }

    /// <summary>
    /// Whether this is the "image not available" notice books.google.com answers, with a 200, for a scan it does not
    /// have. Judged by format, size and weight rather than its exact bytes, so a re-compressed one is still caught.
    /// </summary>
    public static bool IsPlaceholder(ReadOnlySpan<byte> picture) =>
        picture.Length <= PlaceholderMaxBytes
        && SizeOf(picture) is { Format: "png", Width: var width, Height: var height }
        && (width, height) is (128, 170) or (575, 750) or (57, 80);

    /// <summary>
    /// Whether <paramref name="larger"/> can stand in for <paramref name="stored"/>: wider, the same format and shape,
    /// and not the notice. books.google.com also answers a strip of a title page for a scan it has only small.
    /// </summary>
    public static bool IsBetter(ReadOnlySpan<byte> stored, ReadOnlySpan<byte> larger) =>
        SizeOf(stored) is { } small
        && SizeOf(larger) is { } big
        && big.Format == small.Format
        && big.Width > small.Width
        && Math.Abs(((double)big.Width * small.Height / ((double)big.Height * small.Width)) - 1) <= ShapeTolerance
        && !IsPlaceholder(larger);

    /// <summary>The size a JPEG, PNG or WebP states in its header; null for anything else.</summary>
    public static PictureSize? SizeOf(ReadOnlySpan<byte> picture)
    {
        var size = picture switch
        {
            [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, ..] => PngSize(picture),
            [0xFF, 0xD8, ..] => JpegSize(picture),
            [(byte)'R', (byte)'I', (byte)'F', (byte)'F', _, _, _, _, (byte)'W', (byte)'E', (byte)'B', (byte)'P', ..] => WebpSize(picture),
            _ => null,
        };
        return size is { Width: > 0, Height: > 0 } ? size : null;
    }

    private static PictureSize? PngSize(ReadOnlySpan<byte> b) =>
        b.Length < 24 ? null : new("png", BinaryPrimitives.ReadInt32BigEndian(b[16..]), BinaryPrimitives.ReadInt32BigEndian(b[20..]));

    private static PictureSize? JpegSize(ReadOnlySpan<byte> b)
    {
        var at = 2;
        while (at + 3 < b.Length && b[at] == 0xFF)
        {
            var marker = b[at + 1];
            if (marker == 0xFF)
            {
                at++; // fill byte
            }
            else if (marker is 0x01 or (>= 0xD0 and <= 0xD9))
            {
                at += 2; // no payload
            }
            else if (marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC))
            {
                return at + 9 > b.Length
                    ? null
                    : new("jpeg", BinaryPrimitives.ReadUInt16BigEndian(b[(at + 7)..]), BinaryPrimitives.ReadUInt16BigEndian(b[(at + 5)..]));
            }
            else
            {
                at += 2 + BinaryPrimitives.ReadUInt16BigEndian(b[(at + 2)..]);
            }
        }

        return null;
    }

    private static PictureSize? WebpSize(ReadOnlySpan<byte> b)
    {
        if (b.Length < 30)
        {
            return null;
        }

        if (b[12..16].SequenceEqual("VP8 "u8))
        {
            return new("webp", BinaryPrimitives.ReadUInt16LittleEndian(b[26..]) & 0x3FFF, BinaryPrimitives.ReadUInt16LittleEndian(b[28..]) & 0x3FFF);
        }

        if (b[12..16].SequenceEqual("VP8L"u8))
        {
            var bits = BinaryPrimitives.ReadUInt32LittleEndian(b[21..]);
            return new("webp", (int)(bits & 0x3FFF) + 1, (int)((bits >> 14) & 0x3FFF) + 1);
        }

        return b[12..16].SequenceEqual("VP8X"u8)
            ? new("webp", 1 + (b[24] | (b[25] << 8) | (b[26] << 16)), 1 + (b[27] | (b[28] << 8) | (b[29] << 16)))
            : null;
    }

    [GeneratedRegex("/igdb/image/upload/t_cover_(?:big|small)/")]
    private static partial Regex IgdbSmall();

    [GeneratedRegex("([?&]zoom=)[15](?=&|$)")]
    private static partial Regex GoogleSmall();

    [GeneratedRegex("/upload/t_[a-z0-9_]+/")]
    private static partial Regex IgdbSize();

    [GeneratedRegex("^/t/p/(?:w[0-9]+|original)/")]
    private static partial Regex TmdbSize();

    [GeneratedRegex("-[SML][.]jpg$")]
    private static partial Regex OpenLibrarySize();
}
