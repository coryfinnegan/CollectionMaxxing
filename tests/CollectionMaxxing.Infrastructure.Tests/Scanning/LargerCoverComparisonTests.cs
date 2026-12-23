using System.Text.Json;
using CollectionMaxxing.Application.Catalog;
using CollectionMaxxing.Application.Scanning;
using CollectionMaxxing.Application.Scanning.Artwork;
using CollectionMaxxing.Domain.Catalog;
using CollectionMaxxing.Domain.Catalog.Matching;
using CollectionMaxxing.Domain.Common;
using CollectionMaxxing.Domain.Libraries;
using CollectionMaxxing.Domain.Scanning;
using CollectionMaxxing.Infrastructure.Catalog;
using CollectionMaxxing.Infrastructure.Providers;
using CollectionMaxxing.Infrastructure.Providers.Fetching;
using CollectionMaxxing.Infrastructure.Scanning;
using CollectionMaxxing.TestSupport;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using OpenCvSharp;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace CollectionMaxxing.Infrastructure.Tests.Scanning;

/// <summary>
/// A close call between covers IGDB serves at 264 px (#961), with the real fetcher, the real SIFT comparison and a
/// loopback fake in the picture host's place: the 528 px picture settles it, and without it nothing is picked.
/// </summary>
public class LargerCoverComparisonTests(PostgresFixture db) : DatabaseTest(db)
{
    private const string Host = "https://images.igdb.com";

    private readonly WireMockServer _pictures = Providers.LoopbackWireMock.Start();

    public override ValueTask DisposeAsync()
    {
        _pictures.Dispose();
        GC.SuppressFinalize(this);
        return base.DisposeAsync();
    }

    /// <summary>The real guarded fetcher, with the picture host's origin swapped for the fake's.</summary>
    private sealed class FakedHost(HttpCoverFetcher inner, string origin, Action<string> asked) : ICoverFetcher
    {
        public Task<CoverFetchResult> FetchAsync(string url, CancellationToken cancellationToken)
        {
            var fetching = inner.FetchAsync(url.Replace(Host, origin, StringComparison.Ordinal), cancellationToken);
            asked(url);
            return fetching;
        }
    }

    private sealed class OneBlob(byte[]? file) : ICoverStore
    {
        public Task<Stream?> OpenReadAsync(string blobPath, CancellationToken cancellationToken) =>
            Task.FromResult<Stream?>(file is null ? null : new MemoryStream(file));
    }

    private sealed class Scoring : IOptionsMonitor<ScoringOptions>
    {
        public ScoringOptions CurrentValue { get; } = new();

        public ScoringOptions Get(string? name) => CurrentValue;

        public IDisposable? OnChange(Action<ScoringOptions, string?> listener) => null;
    }

    private Uri Named => new(_pictures.Url!);

    private static string Address(string size, string id) => $"{Host}/igdb/image/upload/{size}/{id}.jpg";

    private static byte[] JpegOf(Mat art, int width)
    {
        using var sized = new Mat();
        Cv2.Resize(art, sized, new Size(width, width * art.Rows / art.Cols), 0, 0, InterpolationFlags.Area);
        Cv2.ImEncode(".jpg", sized, out var bytes, new ImageEncodingParam(ImwriteFlags.JpegQuality, 90));
        return bytes;
    }

    private void Serve(string size, string id, byte[] picture) =>
        _pictures.Given(Request.Create().WithPath($"/igdb/image/upload/{size}/{id}.jpg").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithHeader("Content-Type", "image/jpeg").WithBody(picture));

    private async Task<(Guid? Pick, string? Error, Guid Matching)> VerifyAsync(TimeProvider? clock = null, Action<string>? asked = null)
    {
        var library = await TestData.CreateLibraryAsync(Db);
        var (sessionId, candidateId) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var (matching, other) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var now = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        string Entry(Guid release, string id) =>
            $$"""{"releaseId":"{{release}}","title":"Suddenly You","format":"other","year":2001,"score":0.78125,"creators":[],"coverUrl":"{{Address("t_cover_big", id)}}","alreadyOwnedCount":0}""";
        await using (var seed = Db.CreateContext())
        {
            seed.ScanSessions.Add(new ScanSession { Id = sessionId, LibraryId = library.Id, UserId = library.ViewerId, Status = ScanSessionStatus.Open, CreatedAt = now });
            seed.ScanCandidates.Add(new ScanCandidate
            {
                Id = candidateId,
                LibraryId = library.Id,
                SessionId = sessionId,
                Seq = 1,
                Source = CandidateSource.PictureText,
                ShotKind = ShotKind.SingleCover,
                Resolution = CandidateResolution.Ambiguous,
                AlternativesJson = $"[{Entry(other, "co2003")},{Entry(matching, "co2001")}]",
                TraceJson = """{"steps":[],"ownedAt":[],"needsArt":true}""",
                CreatedAt = now,
            });
            await seed.SaveChangesAsync();
        }

        using var art = CoverFixtures.Edition2001();
        var corners = CoverFixtures.GentleCorners();
        var quad = new CoverQuad(Point(corners.TopLeft), Point(corners.TopRight), Point(corners.BottomRight), Point(corners.BottomLeft));
        var loopback = new FetchPolicy { AllowHost = host => host == Named.Host, AllowHttp = true, AddressAllowed = _ => true };
        using var fetcher = new HttpCoverFetcher(loopback);
        var acting = library.ActingAs(LibraryRole.Viewer);
        await using var context = Db.CreateContext(acting);
        var handler = new VerifyCoverArtwork.Handler(
            context, acting, new PostgresSessionLock(context), new FakedHost(fetcher, _pictures.Url!, asked ?? (_ => { })), new OneBlob(null),
            new SiftCoverVerifier(new Scoring()), new Scoring(), clock ?? TimeProvider.System);

        var result = await handler.HandleAsync(
            new VerifyCoverArtwork.Command(sessionId, candidateId, CoverFixtures.CaptureOf(art, corners), quad), TestContext.Current.CancellationToken);

        return (result.IsSuccess ? result.Value.CoverPick?.ReleaseId : null, result.Error?.Code, matching);
    }

    private static CoverPoint Point(Point2f corner) => new(corner.X / CoverFixtures.CaptureWidth, corner.Y / CoverFixtures.CaptureHeight);

    private void ServeSmall()
    {
        using var art2001 = CoverFixtures.Edition2001();
        using var art2003 = CoverFixtures.Edition2003();
        Serve("t_cover_big", "co2001", JpegOf(art2001, 264));
        Serve("t_cover_big", "co2003", JpegOf(art2003, 264));
    }

    [Fact]
    public async Task The_larger_pictures_settle_a_call_the_stored_addresses_cannot()
    {
        ServeSmall();
        using var art2001 = CoverFixtures.Edition2001();
        using var art2003 = CoverFixtures.Edition2003();
        Serve("t_cover_big_2x", "co2001", JpegOf(art2001, 528));
        Serve("t_cover_big_2x", "co2003", JpegOf(art2003, 528));

        var (pick, error, matching) = await VerifyAsync();

        error.ShouldBeNull();
        pick.ShouldBe(matching);
    }

    [Fact]
    public async Task A_larger_address_that_redirects_off_the_allow_list_is_not_followed()
    {
        ServeSmall();
        using var art2001 = CoverFixtures.Edition2001();
        Serve("elsewhere", "co2001", JpegOf(art2001, 528));
        // The same fake under a name the policy refuses.
        var elsewhere = $"http://{(Named.Host == "localhost" ? "127.0.0.1" : "localhost")}:{Named.Port}";
        foreach (var id in new[] { "co2001", "co2003" })
        {
            _pictures.Given(Request.Create().WithPath($"/igdb/image/upload/t_cover_big_2x/{id}.jpg").UsingGet())
                .RespondWith(Response.Create().WithStatusCode(302).WithHeader("Location", $"{elsewhere}/igdb/image/upload/elsewhere/co2001.jpg"));
        }

        var (pick, error, _) = await VerifyAsync();

        pick.ShouldBeNull();
        error.ShouldBe("scan.cover_no_covers");
        _pictures.LogEntries.ShouldNotContain(e => e.RequestMessage!.Path.Contains("elsewhere", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_larger_picture_that_is_slow_is_given_up_after_four_seconds()
    {
        using var art2001 = CoverFixtures.Edition2001();
        using var art2003 = CoverFixtures.Edition2003();
        Serve("t_cover_big", "co2001", JpegOf(art2001, 400));
        Serve("t_cover_big", "co2003", JpegOf(art2003, 400));
        foreach (var id in new[] { "co2001", "co2003" })
        {
            _pictures.Given(Request.Create().WithPath($"/igdb/image/upload/t_cover_big_2x/{id}.jpg").UsingGet())
                .RespondWith(Response.Create().WithStatusCode(200).WithDelay(TimeSpan.FromSeconds(60)).WithBody(JpegOf(art2001, 528)));
        }

        var clock = new FakeTimeProvider();
        var askedForBoth = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = 0;
        var running = VerifyAsync(clock, _ =>
        {
            if (Interlocked.Increment(ref asked) == 4)
            {
                askedForBoth.SetResult();
            }
        });
        await askedForBoth.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        clock.Advance(TimeSpan.FromSeconds(3));
        await Task.Delay(TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken);
        running.IsCompleted.ShouldBeFalse();
        clock.Advance(TimeSpan.FromSeconds(1));
        // Well inside the fetcher's own 15 seconds: it is the handler that gave up.
        var (pick, error, matching) = await running.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        error.ShouldBeNull();
        pick.ShouldBe(matching);
    }

    /// <summary>
    /// The handler over the real fetcher and SIFT, on alternatives named by address and text score; a null address is
    /// a catalogue release whose cover file was saved from <paramref name="source"/>.
    /// </summary>
    private async Task<(Result<CandidateDto> Result, Guid[] Releases)> VerifyEntriesAsync(
        (string? Url, double Score)[] entries, byte[] capture, CoverQuad quad, byte[]? file = null, string? source = null,
        TimeProvider? clock = null, Action<string>? asked = null)
    {
        var library = await TestData.CreateLibraryAsync(Db);
        var (sessionId, candidateId) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var releases = entries.Select(_ => Guid.CreateVersion7()).ToArray();
        var now = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var alternatives = entries.Select((e, i) => new
        {
            releaseId = releases[i],
            title = "Suddenly You",
            format = "other",
            year = 2001,
            score = e.Score,
            creators = Array.Empty<string>(),
            coverUrl = e.Url,
            alreadyOwnedCount = 0,
        });
        await using (var seed = Db.CreateContext())
        {
            seed.ScanSessions.Add(new ScanSession { Id = sessionId, LibraryId = library.Id, UserId = library.ViewerId, Status = ScanSessionStatus.Open, CreatedAt = now });
            seed.ScanCandidates.Add(new ScanCandidate
            {
                Id = candidateId,
                LibraryId = library.Id,
                SessionId = sessionId,
                Seq = 1,
                Source = CandidateSource.PictureText,
                ShotKind = ShotKind.SingleCover,
                Resolution = CandidateResolution.Ambiguous,
                AlternativesJson = JsonSerializer.Serialize(alternatives),
                TraceJson = """{"steps":[],"ownedAt":[],"needsArt":true}""",
                CreatedAt = now,
            });
            foreach (var (release, _) in releases.Zip(entries).Where(p => p.Second.Url is null))
            {
                var (workId, assetId) = (Guid.CreateVersion7(), Guid.CreateVersion7());
                seed.Works.Add(new Work { Id = workId, Kind = WorkKind.Book, Title = "Suddenly You", CreatedAt = now });
                seed.Assets.Add(new Asset { Id = assetId, Kind = AssetKind.Cover, BlobPath = "a/b.jpg", ContentType = "image/jpeg", SourceUrl = source });
                seed.Releases.Add(new Release { Id = release, WorkId = workId, Format = ReleaseFormat.Paperback, Source = ReleaseSource.Provider, CoverAssetId = assetId, CreatedAt = now });
            }

            await seed.SaveChangesAsync();
        }

        var loopback = new FetchPolicy { AllowHost = host => host == Named.Host, AllowHttp = true, AddressAllowed = _ => true };
        using var fetcher = new HttpCoverFetcher(loopback);
        var acting = library.ActingAs(LibraryRole.Viewer);
        await using var context = Db.CreateContext(acting);
        var handler = new VerifyCoverArtwork.Handler(
            context, acting, new PostgresSessionLock(context), new FakedHost(fetcher, _pictures.Url!, asked ?? (_ => { })), new OneBlob(file),
            new SiftCoverVerifier(new Scoring()), new Scoring(), clock ?? TimeProvider.System);

        var result = await handler.HandleAsync(
            new VerifyCoverArtwork.Command(sessionId, candidateId, capture, quad), TestContext.Current.CancellationToken);
        return (result, releases);
    }

    private static Mat Banner(Mat art, string text, Scalar color)
    {
        var banner = art.Clone();
        var height = banner.Rows / 12;
        Cv2.Rectangle(banner, new Rect(0, 0, banner.Cols, height), color, -1);
        Cv2.PutText(banner, text, new Point(banner.Cols / 20, height * 3 / 4), HersheyFonts.HersheyDuplex, height / 40.0, new Scalar(255, 255, 255), 2);
        return banner;
    }

    /// <summary>A sharp, nearly flat photo of the cover, filling a phone-sized frame.</summary>
    private static (byte[] Capture, CoverQuad Quad) CleanPhotoOf(Mat art)
    {
        Point2f[] corners = [new(96, 96), new(1104, 112), new(1092, 1520), new(108, 1504)];
        using var transform = Cv2.GetPerspectiveTransform(
            [new(0, 0), new(art.Cols, 0), new(art.Cols, art.Rows), new(0, art.Rows)], corners);
        using var photo = new Mat(new Size(1200, 1600), MatType.CV_8UC3, new Scalar(70, 80, 95));
        Cv2.WarpPerspective(art, photo, transform, photo.Size(), InterpolationFlags.Area, BorderTypes.Transparent);
        using var soft = new Mat();
        Cv2.GaussianBlur(photo, soft, new Size(0, 0), 0.6);
        Cv2.ImEncode(".jpg", soft, out var bytes, new ImageEncodingParam(ImwriteFlags.JpegQuality, 80));
        CoverPoint At(Point2f p) => new(p.X / 1200, p.Y / 1600);
        return (bytes, new CoverQuad(At(corners[0]), At(corners[1]), At(corners[2]), At(corners[3])));
    }

    /// <summary>
    /// A cover full of fine print, as a painted or photographed one is full of fine detail: much of it is lost at
    /// 300 px, so the number of features found grows with the width. Seeded, so it is the same picture every run.
    /// </summary>
    private static Mat FinePrint()
    {
        var random = new Random(961);
        var art = new Mat(new Size(800, 1200), MatType.CV_8UC3, new Scalar(225, 232, 238));
        for (var i = 0; i < 2600; i++)
        {
            var letter = ((char)random.Next('A', 'Z' + 1)).ToString();
            var at = new Point(random.Next(0, 790), random.Next(10, 1200));
            var ink = new Scalar(random.Next(0, 170), random.Next(0, 170), random.Next(0, 170));
            Cv2.PutText(art, letter, at, HersheyFonts.HersheySimplex, 0.3 + (random.NextDouble() * 0.35), ink, 1, LineTypes.AntiAlias);
        }

        return art;
    }

    // The same art under another banner, four times the pixels: its extra inliers come from its width alone.
    [Fact]
    public async Task A_wide_wrong_cover_is_not_picked_over_a_narrow_right_one()
    {
        using var art = FinePrint();
        using var right = Banner(art, "PlayStation 5", new Scalar(200, 90, 20));
        using var wrong = Banner(art, "XBOX SERIES X", new Scalar(30, 130, 20));
        Serve("t_cover_big", "right", JpegOf(right, 300));
        Serve("t_cover_big", "wrong", JpegOf(wrong, 264));
        Serve("t_cover_big_2x", "wrong", JpegOf(wrong, 800));
        var (capture, quad) = CleanPhotoOf(right);

        var (result, _) = await VerifyEntriesAsync(
            [(Address("t_cover_big", "wrong"), 0.88), (Address("t_cover_big", "right"), 0.65)], capture, quad);

        result.Value.CoverPick.ShouldBeNull();
    }

    [Fact]
    public async Task A_stored_cover_is_not_held_up_by_a_slow_larger_picture_either()
    {
        using var art = CoverFixtures.Edition2001();
        _pictures.Given(Request.Create().WithPath("/igdb/image/upload/t_cover_big_2x/held.jpg").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithDelay(TimeSpan.FromSeconds(60)).WithBody(JpegOf(art, 528)));
        var clock = new FakeTimeProvider();
        var askedForIt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (capture, quad) = CleanPhotoOf(art);
        var running = VerifyEntriesAsync(
            [(null, 0.8)], capture, quad, file: JpegOf(art, 264), source: Address("t_cover_big", "held"),
            clock: clock, asked: _ => askedForIt.SetResult());
        await askedForIt.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        clock.Advance(TimeSpan.FromSeconds(4));
        var (result, _) = await running.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        result.Error!.Code.ShouldBe("scan.cover_no_covers");
    }

    [Theory]
    [InlineData(400, 600, 400)]
    [InlineData(1200, 1800, 682)] // scaled down to the longest side SIFT runs at
    public async Task The_comparison_says_how_wide_the_cover_it_compared_was(int width, int height, int compared)
    {
        using var art = CoverFixtures.Edition2001();
        var picture = JpegOf(art, width);
        ComparisonCover.SizeOf(picture)!.Height.ShouldBe(height);
        var (capture, quad) = CleanPhotoOf(art);

        var comparison = await new SiftCoverVerifier(new Scoring()).CompareAsync(capture, picture, quad, TestContext.Current.CancellationToken);

        comparison.CoverWidth.ShouldBe(compared);
    }
}
