using CollectionMaxxing.Application.ShelfReading;
using ImageMagick;
using Microsoft.Extensions.Options;

namespace CollectionMaxxing.Infrastructure.ShelfReading;

/// <summary>
/// Makes the picture the reader is sent: an upright JPEG of at most <see cref="ShelfReaderOptions.MaxLongEdge"/> on its long
/// edge (a cover's: <see cref="ShelfReaderOptions.CoverMaxLongEdge"/>), with no metadata, from a HEIC or JPEG (Magick.NET reads HEIC through its bundled libheif). A smaller picture is not
/// enlarged. <c>JpegSanitizer</c> cannot do this: it does not decode and it drops the EXIF orientation. Used by the eval path.
/// </summary>
public sealed class ShelfStillMaker(IOptions<ShelfReaderOptions> options) : IShelfStillMaker
{
    private const int JpegQuality = 90;

    public byte[]? Make(byte[] picture) => Make(picture, settings => settings.MaxLongEdge);

    public byte[]? MakeCover(byte[] picture) => Make(picture, settings => settings.CoverMaxLongEdge);

    private byte[]? Make(byte[] picture, Func<ShelfReaderOptions, int> edge)
    {
        if (picture is not { Length: > 0 })
        {
            return null;
        }

        ShelfReaderOptions settings;
        try
        {
            settings = options.Value;
        }
        catch (OptionsValidationException)
        {
            return null; // a bad setting refuses the picture, as the reader reports "unavailable"
        }

        try
        {
            // Only the formats a phone or a golden photo set holds. The header is read first: Magick would also decode SVG, PDF and more.
            if (new MagickImageInfo(picture).Format is not (MagickFormat.Jpeg or MagickFormat.Jpg or MagickFormat.Heic or MagickFormat.Heif or MagickFormat.Png))
            {
                return null;
            }

            using var image = new MagickImage(picture);
            image.AutoOrient(); // turn the pixels upright, then the flag means nothing
            var longEdge = (uint)Math.Max(1, edge(settings));
            if (Math.Max(image.Width, image.Height) > longEdge)
            {
                image.Resize(new MagickGeometry(longEdge, longEdge) { IgnoreAspectRatio = false });
            }

            image.Strip(); // no EXIF, no ICC, no XMP: nothing about the owner's camera or place goes further
            if (image.HasAlpha)
            {
                image.ColorAlpha(MagickColors.White); // a JPEG has no transparency
            }

            image.Format = MagickFormat.Jpeg;
            image.Quality = JpegQuality;
            return image.ToByteArray();
        }
        catch (MagickException)
        {
            return null; // not a picture (or one we cannot decode)
        }
    }
}
