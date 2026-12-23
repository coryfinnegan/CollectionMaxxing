using CollectionMaxxing.Application.Scanning.Artwork;
using CollectionMaxxing.Domain.Catalog.Matching;
using Microsoft.Extensions.Options;
using OpenCvSharp;

namespace CollectionMaxxing.Infrastructure.Scanning;

/// <summary>
/// Proves that covers can be compared here (#957): draws two pictures, photographs one at a tilt, and runs
/// <see cref="SiftCoverVerifier"/> on them with the default thresholds. The capture is a JPEG and the covers are JPEG, PNG
/// and WebP, the formats the app accepts. The API runs this and exits for <see cref="Switch"/>; the release workflow does
/// that inside the built image, because the test runners have system libraries the image does not.
/// </summary>
public static class CoverSelfCheck
{
    /// <summary>The command-line switch. Not a route: only whoever starts the process can use it.</summary>
    public const string Switch = "--self-check-covers";

    private const int Width = 480;
    private const int Height = 720;
    private const int CaptureWidth = 900;
    private const int CaptureHeight = 1200;

    private static readonly Point2f[] Tilted = [new(190, 170), new(700, 210), new(680, 1010), new(215, 970)];

    /// <summary>
    /// The exit code when <paramref name="args"/> is <see cref="Switch"/> alone: 0 when the check passes, 1 when it does not.
    /// Null for any other arguments, which are the app's.
    /// </summary>
    public static async Task<int?> TryRunAsync(string[] args, TextWriter output, ICoverVerifier? verifier = null)
    {
        if (args is not [Switch])
        {
            return null;
        }

        return await RunAsync(output, verifier) ? 0 : 1;
    }

    /// <summary>Writes one line saying how it went. True when every comparison behaved.</summary>
    public static async Task<bool> RunAsync(TextWriter output, ICoverVerifier? verifier = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(output);
        try
        {
            var scoring = new ScoringOptions();
            var thresholds = scoring.CoverVerify;
            verifier ??= new SiftCoverVerifier(new DefaultScoring(scoring));

            using var picture = Draw(seed: 1);
            using var other = Draw(seed: 2);
            var capture = Photograph(picture);
            var quad = new CoverQuad(Corner(Tilted[0]), Corner(Tilted[1]), Corner(Tilted[2]), Corner(Tilted[3]));

            var scores = new List<string>();
            var passed = true;
            foreach (var (name, cover, same) in new[]
            {
                ("same-jpeg", Encode(picture, ".jpg"), true),
                ("same-png", Encode(picture, ".png"), true),
                ("same-webp", Encode(picture, ".webp"), true),
                ("other-png", Encode(other, ".png"), false),
            })
            {
                var comparison = await verifier.CompareAsync(capture, cover, quad, cancellationToken);
                scores.Add($"{name}={comparison.Inliers}");
                passed &= same ? comparison.Inliers >= thresholds.StrongInliers : comparison.Inliers <= thresholds.WeakInliers;
            }

            await output.WriteLineAsync($"cover comparison self-check {(passed ? "passed" : "failed")}: inliers {string.Join(' ', scores)}");
            return passed;
        }
#pragma warning disable CA1031 // Whatever went wrong, the answer is "failed" and the reason; the process exits 1.
        catch (Exception exception) when (exception is not OperationCanceledException)
#pragma warning restore CA1031
        {
            await output.WriteLineAsync($"cover comparison self-check failed: {exception}");
            return false;
        }
    }

    private static CoverPoint Corner(Point2f pixel) => new((double)pixel.X / CaptureWidth, (double)pixel.Y / CaptureHeight);

    /// <summary>A busy, repeatable picture: many shapes of different greys give SIFT plenty of distinct corners.</summary>
    private static Mat Draw(uint seed)
    {
        var state = seed * 2654435761u;
        int Next(int below)
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            return (int)(state % (uint)below);
        }

        var picture = new Mat(Height, Width, MatType.CV_8UC1, Scalar.All(128));
        for (var i = 0; i < 220; i++)
        {
            var at = new Point(Next(Width), Next(Height));
            var grey = Scalar.All(Next(256));
            if (i % 2 == 0)
            {
                Cv2.Rectangle(picture, new Rect(at.X, at.Y, 8 + Next(60), 8 + Next(60)), grey, -1);
            }
            else
            {
                Cv2.Circle(picture, at, 4 + Next(30), grey, -1);
            }
        }

        return picture;
    }

    /// <summary>The picture seen at a tilt on a plain table, as a JPEG.</summary>
    private static byte[] Photograph(Mat picture)
    {
        Point2f[] flat = [new(0, 0), new(picture.Cols, 0), new(picture.Cols, picture.Rows), new(0, picture.Rows)];
        using var transform = Cv2.GetPerspectiveTransform(flat, Tilted);
        using var photo = new Mat();
        Cv2.WarpPerspective(
            picture, photo, transform, new Size(CaptureWidth, CaptureHeight), InterpolationFlags.Linear, BorderTypes.Constant, Scalar.All(40));
        return Encode(photo, ".jpg");
    }

    private static byte[] Encode(Mat image, string extension) =>
        Cv2.ImEncode(extension, image, out var bytes)
            ? bytes
            : throw new InvalidOperationException($"OpenCV could not encode {extension}.");

    private sealed class DefaultScoring(ScoringOptions value) : IOptionsMonitor<ScoringOptions>
    {
        public ScoringOptions CurrentValue => value;

        public ScoringOptions Get(string? name) => value;

        public IDisposable? OnChange(Action<ScoringOptions, string?> listener) => null;
    }
}
