using System.Text.Json;
using CollectionMaxxing.Application.Catalog;
using CollectionMaxxing.Application.Common;
using CollectionMaxxing.Application.Scanning;
using CollectionMaxxing.Application.Scanning.Artwork;
using CollectionMaxxing.Domain.Catalog;
using CollectionMaxxing.Domain.Catalog.Matching;
using CollectionMaxxing.Domain.Common;
using CollectionMaxxing.Domain.Libraries;
using CollectionMaxxing.Domain.Scanning;
using CollectionMaxxing.Infrastructure.Persistence;
using CollectionMaxxing.Infrastructure.Scanning;
using CollectionMaxxing.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CollectionMaxxing.Application.Tests.Scanning;

/// <summary>
/// Stage 2 (#438): a cover capture verified against the alternatives' covers re-ranks them by the combined score and
/// preselects a clear visual match for Review. The verifier and the cover downloads are fakes; the real SIFT comparison
/// is covered by the fixture tests once OpenCvSharp lands.
/// </summary>
public class VerifyCoverArtworkTests(PostgresFixture db) : DatabaseTest(db)
{
    private static readonly DateTimeOffset Now = new(2026, 10, 27, 0, 0, 0, TimeSpan.Zero);

    private sealed class StubCovers(Dictionary<string, byte[]> covers) : ICoverFetcher
    {
        public List<string> Fetched { get; } = [];

        public Task<CoverFetchResult> FetchAsync(string url, CancellationToken cancellationToken)
        {
            Fetched.Add(url);
            return Task.FromResult(covers.TryGetValue(url, out var bytes)
                ? new CoverFetchResult(new FetchedCover(bytes, "image/jpeg"), null)
                : new CoverFetchResult(null, CoverFailure.FetchFailed));
        }
    }

    private sealed class StubVerifier(Func<byte[], byte[], int> inliers) : ICoverVerifier
    {
        public CoverQuad? SeenQuad { get; private set; }

        public Task<CoverComparison> CompareAsync(ReadOnlyMemory<byte> capture, ReadOnlyMemory<byte> cover, CoverQuad? quad, CancellationToken ct)
        {
            SeenQuad = quad;
            var n = inliers(capture.ToArray(), cover.ToArray());
            return Task.FromResult(new CoverComparison(n, 200, 150, 12));
        }
    }

    private sealed class SizeAwareVerifier(byte tooSmall) : ICoverVerifier
    {
        public Task<CoverComparison> CompareAsync(ReadOnlyMemory<byte> capture, ReadOnlyMemory<byte> cover, CoverQuad? quad, CancellationToken ct) =>
            Task.FromResult(cover.Span[0] == tooSmall
                ? new CoverComparison(0, 0, 0, 1) { CoverTooSmall = true }
                : new CoverComparison(150, 200, 150, 12));
    }

    private sealed class StubCoverStore(Dictionary<string, byte[]> blobs) : ICoverStore
    {
        public Task<Stream?> OpenReadAsync(string blobPath, CancellationToken cancellationToken) =>
            Task.FromResult<Stream?>(blobs.TryGetValue(blobPath, out var bytes) ? new MemoryStream(bytes) : null);
    }

    private sealed class FixedScoring(ScoringOptions value) : IOptionsMonitor<ScoringOptions>
    {
        public ScoringOptions CurrentValue => value;

        public ScoringOptions Get(string? name) => value;

        public IDisposable OnChange(Action<ScoringOptions, string?> listener) => new Nop();

        private sealed class Nop : IDisposable
        {
            public void Dispose()
            {
            }
        }
    }

    private sealed record Seeded(TestLibrary Library, Guid SessionId, Guid CandidateId, Guid FirstId, Guid SecondId);

    private static string AlternativesJson(Guid firstId, Guid secondId, string? firstCover, string? secondCover) =>
        $$"""
        [
          {"releaseId":"{{firstId}}","title":"Suddenly You","format":"other","year":2003,"score":0.78125,"creators":["Lisa Kleypas"],"coverUrl":{{Cover(firstCover)}},"alreadyOwnedCount":0},
          {"releaseId":"{{secondId}}","title":"Suddenly You","format":"other","year":2001,"score":0.78125,"creators":["Lisa Kleypas"],"coverUrl":{{Cover(secondCover)}},"alreadyOwnedCount":0}
        ]
        """;

    /// <summary>An alternatives list naming the releases in the order given; the same one may appear more than once.</summary>
    private static string Listed(Guid[] releases, (int Release, string? Cover)[] listed) =>
        "[" + string.Join(',', listed.Select(entry =>
            $$"""{"releaseId":"{{releases[entry.Release]}}","title":"Suddenly You","format":"other","year":2003,"score":0.78125,"creators":["Lisa Kleypas"],"coverUrl":{{Cover(entry.Cover)}},"alreadyOwnedCount":0}""")) + "]";

    private static string OnlyTheFirst(string alternativesJson)
    {
        using var parsed = JsonDocument.Parse(alternativesJson);
        return $"[{parsed.RootElement[0].GetRawText()}]";
    }

    private static string Cover(string? url) => url is null ? "null" : $"\"{url}\"";

    private async Task<Seeded> SeedAsync(
        string? firstCover = "https://covers.test/2003.jpg",
        string? secondCover = "https://covers.test/2001.jpg",
        CandidateResolution resolution = CandidateResolution.Ambiguous,
        CandidateDecision decision = CandidateDecision.Undecided,
        bool needsArt = true,
        bool artCompared = false,
        bool single = false,
        (int Release, string? Cover)[]? listed = null)
    {
        var library = await TestData.CreateLibraryAsync(Db);
        var sessionId = Guid.CreateVersion7();
        var candidateId = Guid.CreateVersion7();
        var firstId = Guid.CreateVersion7();
        var secondId = Guid.CreateVersion7();

        // A recorded :art always comes back needsArt=false (CloseCall.NeedsArt with alreadyCompared=true).
        var steps = artCompared ? """[{"provider":"artwork","outcome":"ambiguous","ms":0,"score":0.7}]""" : "[]";
        var flag = artCompared ? false : needsArt;
        await using var context = Db.CreateContext();
        context.ScanSessions.Add(new ScanSession
        {
            Id = sessionId,
            LibraryId = library.Id,
            UserId = library.ViewerId,
            Status = ScanSessionStatus.Open,
            CreatedAt = Now,
        });
        context.ScanCandidates.Add(new ScanCandidate
        {
            Id = candidateId,
            LibraryId = library.Id,
            SessionId = sessionId,
            Seq = 1,
            Source = CandidateSource.PictureText,
            ShotKind = ShotKind.SingleCover,
            VisibleText = "Suddenly You",
            Resolution = resolution,
            Tier = ScanTier.T2,
            Score = 0.78125,
            AlternativesJson = listed is not null
                ? Listed([firstId, secondId, Guid.CreateVersion7()], listed)
                : single
                ? OnlyTheFirst(AlternativesJson(firstId, secondId, firstCover, secondCover))
                : AlternativesJson(firstId, secondId, firstCover, secondCover),
            TraceJson = $$"""{"steps":{{steps}},"ownedAt":[],"needsArt":{{(flag ? "true" : "false")}} }""",
            Decision = decision,
            CreatedAt = Now,
        });
        await context.SaveChangesAsync();
        return new Seeded(library, sessionId, candidateId, firstId, secondId);
    }

    private static VerifyCoverArtwork.Handler Handler(
        AppDbContext context, ICurrentUser acting, ICoverFetcher covers, ICoverVerifier verifier, ICoverStore? coverStore = null, TimeProvider? clock = null) =>
        new(context, acting, new PostgresSessionLock(context), covers, coverStore ?? new StubCoverStore([]), verifier,
            new FixedScoring(new ScoringOptions()), clock ?? TimeProvider.System);

    private static async Task<JsonElement> LastStepOfAsync(PostgresFixture db, ICurrentUser acting, Guid candidateId)
    {
        await using var context = db.CreateContext(acting);
        var trace = await context.ScanCandidates.Where(c => c.Id == candidateId).Select(c => c.TraceJson).SingleAsync();
        using var parsed = JsonDocument.Parse(trace!);
        return parsed.RootElement.GetProperty("steps")[parsed.RootElement.GetProperty("steps").GetArrayLength() - 1].Clone();
    }

    private static async Task<JsonDocument> TraceOfAsync(PostgresFixture db, ICurrentUser acting, Guid candidateId)
    {
        await using var context = db.CreateContext(acting);
        var trace = await context.ScanCandidates.Where(c => c.Id == candidateId).Select(c => c.TraceJson).SingleAsync();
        return JsonDocument.Parse(trace!);
    }

    [Fact]
    public async Task A_clear_cover_match_reorders_and_preselects()
    {
        // The Suddenly You tie: identical text scores, but the capture is the 2001 cover.
        var seeded = await SeedAsync();
        var covers = new StubCovers(new Dictionary<string, byte[]>
        {
            ["https://covers.test/2003.jpg"] = [0x03],
            ["https://covers.test/2001.jpg"] = [0x01],
        });
        var verifier = new StubVerifier((_, cover) => cover[0] == 0x01 ? 120 : 4);
        var acting = seeded.Library.ActingAs(LibraryRole.Viewer);
        await using var context = Db.CreateContext(acting);

        var result = await Handler(context, acting, covers, verifier).HandleAsync(
            new VerifyCoverArtwork.Command(seeded.SessionId, seeded.CandidateId, JpegFixtures.Plain(), null), default);

        result.IsSuccess.ShouldBeTrue();
        var dto = result.Value;
        dto.Resolution.ShouldBe(CandidateResolution.Ambiguous);
        dto.Alternatives!.Select(a => a.Year!.Value).ShouldBe([2001, 2003]);
        dto.CoverPick.ShouldNotBeNull();
        dto.CoverPick.ReleaseId.ShouldBe(seeded.SecondId);
        dto.CoverPick.Reason.ShouldBe("cover_match");

        var last = await LastStepOfAsync(Db, acting, seeded.CandidateId);
        last.GetProperty("provider").GetString().ShouldBe("cover_verify");
        last.GetProperty("outcome").GetString().ShouldBe("preselected");
        using var trace = await TraceOfAsync(Db, acting, seeded.CandidateId);
        trace.RootElement.GetProperty("coverScores").GetArrayLength().ShouldBe(2);
        trace.RootElement.GetProperty("coverPick").GetProperty("releaseId").GetString().ShouldBe(seeded.SecondId.ToString());
    }

    [Fact]
    public async Task An_art_comparison_that_could_not_settle_the_call_escalates_to_cover_verify()
    {
        // #486: the on-device :art ran (needsArt=false) but left the tie standing — a recorded artwork step on a
        // still-ambiguous row. The server compares the capture itself instead of refusing.
        var seeded = await SeedAsync(needsArt: false, artCompared: true);
        var covers = new StubCovers(new Dictionary<string, byte[]>
        {
            ["https://covers.test/2003.jpg"] = [0x03],
            ["https://covers.test/2001.jpg"] = [0x01],
        });
        var verifier = new StubVerifier((_, cover) => cover[0] == 0x01 ? 120 : 4);
        var acting = seeded.Library.ActingAs(LibraryRole.Viewer);
        await using var context = Db.CreateContext(acting);

        var result = await Handler(context, acting, covers, verifier).HandleAsync(
            new VerifyCoverArtwork.Command(seeded.SessionId, seeded.CandidateId, JpegFixtures.Plain(), null), default);

        result.IsSuccess.ShouldBeTrue();
        var dto = result.Value;
        dto.Resolution.ShouldBe(CandidateResolution.Ambiguous);
        dto.Alternatives!.Select(a => a.Year!.Value).ShouldBe([2001, 2003]);
        dto.CoverPick.ShouldNotBeNull();
        dto.CoverPick.ReleaseId.ShouldBe(seeded.SecondId);

        var last = await LastStepOfAsync(Db, acting, seeded.CandidateId);
        last.GetProperty("provider").GetString().ShouldBe("cover_verify");
    }

    [Fact]
    public async Task Close_visual_scores_rank_without_preselecting()
    {
        var seeded = await SeedAsync();
        var covers = new StubCovers(new Dictionary<string, byte[]>
        {
            ["https://covers.test/2003.jpg"] = [0x03],
            ["https://covers.test/2001.jpg"] = [0x01],
        });
        var verifier = new StubVerifier((_, cover) => cover[0] == 0x01 ? 85 : 55);
        var acting = seeded.Library.ActingAs(LibraryRole.Viewer);
        await using var context = Db.CreateContext(acting);

        var result = await Handler(context, acting, covers, verifier).HandleAsync(
            new VerifyCoverArtwork.Command(seeded.SessionId, seeded.CandidateId, JpegFixtures.Plain(), null), default);

        result.IsSuccess.ShouldBeTrue();
        result.Value.Alternatives!.Select(a => a.Year!.Value).ShouldBe([2001, 2003]);
        result.Value.CoverPick.ShouldBeNull();

        var last = await LastStepOfAsync(Db, acting, seeded.CandidateId);
        last.GetProperty("outcome").GetString().ShouldBe("ranked");
    }

    [Fact]
    public async Task The_capture_quad_reaches_the_verifier()
    {
        var seeded = await SeedAsync();
        var covers = new StubCovers(new Dictionary<string, byte[]> { ["https://covers.test/2003.jpg"] = [0x03] });
        var verifier = new StubVerifier((_, _) => 120);
        var quad = new CoverQuad(new CoverPoint(0.1, 0.1), new CoverPoint(0.9, 0.1), new CoverPoint(0.9, 0.9), new CoverPoint(0.1, 0.9));
        var acting = seeded.Library.ActingAs(LibraryRole.Viewer);
        await using var context = Db.CreateContext(acting);

        var result = await Handler(context, acting, covers, verifier).HandleAsync(
            new VerifyCoverArtwork.Command(seeded.SessionId, seeded.CandidateId, JpegFixtures.Plain(), quad), default);

        result.IsSuccess.ShouldBeTrue();
        verifier.SeenQuad.ShouldBe(quad);
    }

    [Fact]
    public async Task A_degenerate_quad_is_refused_before_any_cover_is_fetched()
    {
        var seeded = await SeedAsync();
        var covers = new StubCovers(new Dictionary<string, byte[]>());
        var verifier = new StubVerifier((_, _) => 120);
        var quad = new CoverQuad(new CoverPoint(0, 0), new CoverPoint(0, 0), new CoverPoint(0, 0), new CoverPoint(0, 0));
        var acting = seeded.Library.ActingAs(LibraryRole.Viewer);
        await using var context = Db.CreateContext(acting);

        var result = await Handler(context, acting, covers, verifier).HandleAsync(
            new VerifyCoverArtwork.Command(seeded.SessionId, seeded.CandidateId, JpegFixtures.Plain(), quad), default);

        result.IsSuccess.ShouldBeFalse();
        result.Error!.Code.ShouldBe("scan.cover_quad_invalid");
        covers.Fetched.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_settled_row_is_not_verified()
    {
        var seeded = await SeedAsync(resolution: CandidateResolution.Matched);
        var acting = seeded.Library.ActingAs(LibraryRole.Viewer);
        await using var context = Db.CreateContext(acting);
        var handler = Handler(context, acting, new StubCovers([]), new StubVerifier((_, _) => 120));

        var result = await handler.HandleAsync(
            new VerifyCoverArtwork.Command(seeded.SessionId, seeded.CandidateId, JpegFixtures.Plain(), null), default);

        result.IsSuccess.ShouldBeFalse();
        result.Error!.Code.ShouldBe("scan.cover_not_needed");
    }

    [Fact]
    public async Task A_close_call_nothing_compared_is_not_verified()
    {
        // Still refused after #486: ambiguous with needsArt=false and no recorded artwork step was never a close
        // call (a spine, a barcode) — there is no indecisive :art to escalate from.
        var seeded = await SeedAsync(needsArt: false);
        var acting = seeded.Library.ActingAs(LibraryRole.Viewer);
        await using var context = Db.CreateContext(acting);
        var handler = Handler(context, acting, new StubCovers([]), new StubVerifier((_, _) => 120));

        var result = await handler.HandleAsync(
            new VerifyCoverArtwork.Command(seeded.SessionId, seeded.CandidateId, JpegFixtures.Plain(), null), default);

        result.IsSuccess.ShouldBeFalse();
        result.Error!.Code.ShouldBe("scan.cover_not_needed");
    }

    [Fact]
    public async Task A_row_the_art_comparison_settled_is_not_verified()
    {
        // Still refused after #486: the recorded :art was decisive (Matched), so there is nothing to escalate.
        var seeded = await SeedAsync(resolution: CandidateResolution.Matched, needsArt: false, artCompared: true);
        var acting = seeded.Library.ActingAs(LibraryRole.Viewer);
        await using var context = Db.CreateContext(acting);
        var handler = Handler(context, acting, new StubCovers([]), new StubVerifier((_, _) => 120));

        var result = await handler.HandleAsync(
            new VerifyCoverArtwork.Command(seeded.SessionId, seeded.CandidateId, JpegFixtures.Plain(), null), default);

        result.IsSuccess.ShouldBeFalse();
        result.Error!.Code.ShouldBe("scan.cover_not_needed");
    }

    [Fact]
    public async Task A_row_the_person_decided_after_art_is_left_alone()
    {
        // Still refused after #486: the person's own decision stands even when an :art was recorded first.
        var seeded = await SeedAsync(decision: CandidateDecision.Accepted, needsArt: false, artCompared: true);
        var acting = seeded.Library.ActingAs(LibraryRole.Viewer);
        await using var context = Db.CreateContext(acting);
        var handler = Handler(context, acting, new StubCovers([]), new StubVerifier((_, _) => 120));

        var result = await handler.HandleAsync(
            new VerifyCoverArtwork.Command(seeded.SessionId, seeded.CandidateId, JpegFixtures.Plain(), null), default);

        result.IsSuccess.ShouldBeFalse();
        result.Error!.Code.ShouldBe("scan.art_candidate_decided");
    }

    [Fact]
    public async Task A_row_the_person_decided_is_left_alone()
    {
        var seeded = await SeedAsync(decision: CandidateDecision.Accepted);
        var acting = seeded.Library.ActingAs(LibraryRole.Viewer);
        await using var context = Db.CreateContext(acting);
        var handler = Handler(context, acting, new StubCovers([]), new StubVerifier((_, _) => 120));

        var result = await handler.HandleAsync(
            new VerifyCoverArtwork.Command(seeded.SessionId, seeded.CandidateId, JpegFixtures.Plain(), null), default);

        result.IsSuccess.ShouldBeFalse();
        result.Error!.Code.ShouldBe("scan.art_candidate_decided");
    }

    [Fact]
    public async Task A_catalogue_cover_is_read_from_the_store_by_release_id()
    {
        var seeded = await SeedAsync(firstCover: null, secondCover: null);
        var assetId = Guid.CreateVersion7();
        await using (var seed = Db.CreateContext())
        {
            var workId = Guid.CreateVersion7();
            seed.Works.Add(new Work { Id = workId, Kind = WorkKind.Book, Title = "Suddenly You", CreatedAt = Now });
            seed.Releases.Add(new Release
            {
                Id = seeded.SecondId,
                WorkId = workId,
                Format = ReleaseFormat.Paperback,
                Source = ReleaseSource.User,
                CoverAssetId = assetId,
                CreatedAt = Now,
            });
            seed.Assets.Add(new Asset { Id = assetId, Kind = AssetKind.Cover, BlobPath = "ab/2001.png", ContentType = "image/png" });
            var otherAssetId = Guid.CreateVersion7();
            seed.Releases.Add(new Release
            {
                Id = seeded.FirstId,
                WorkId = workId,
                Format = ReleaseFormat.Paperback,
                Source = ReleaseSource.User,
                CoverAssetId = otherAssetId,
                CreatedAt = Now,
            });
            seed.Assets.Add(new Asset { Id = otherAssetId, Kind = AssetKind.Cover, BlobPath = "ab/2003.png", ContentType = "image/png" });
            await seed.SaveChangesAsync();
        }

        var covers = new StubCovers(new Dictionary<string, byte[]>());
        var store = new StubCoverStore(new Dictionary<string, byte[]> { ["ab/2001.png"] = [0x01], ["ab/2003.png"] = [0x03] });
        var verifier = new StubVerifier((_, cover) => cover[0] == 0x01 ? 150 : 4);
        var acting = seeded.Library.ActingAs(LibraryRole.Viewer);
        await using var context = Db.CreateContext(acting);

        var result = await Handler(context, acting, covers, verifier, store).HandleAsync(
            new VerifyCoverArtwork.Command(seeded.SessionId, seeded.CandidateId, JpegFixtures.Plain(), null), default);

        result.IsSuccess.ShouldBeTrue();
        covers.Fetched.ShouldBeEmpty();
        result.Value.Alternatives!.Select(a => a.Year!.Value).ShouldBe([2001, 2003]);
        result.Value.CoverPick!.ReleaseId.ShouldBe(seeded.SecondId);
    }

    [Fact]
    public async Task A_row_without_covers_is_refused()
    {
        var seeded = await SeedAsync(firstCover: null, secondCover: null);
        var acting = seeded.Library.ActingAs(LibraryRole.Viewer);
        await using var context = Db.CreateContext(acting);
        var handler = Handler(context, acting, new StubCovers([]), new StubVerifier((_, _) => 120));

        var result = await handler.HandleAsync(
            new VerifyCoverArtwork.Command(seeded.SessionId, seeded.CandidateId, JpegFixtures.Plain(), null), default);

        result.IsSuccess.ShouldBeFalse();
        result.Error!.Code.ShouldBe("scan.cover_no_covers");
    }

    [Fact]
    public async Task A_comparison_library_that_cannot_load_answers_unavailable_and_records_no_miss()
    {
        var seeded = await SeedAsync();
        var covers = new StubCovers(new Dictionary<string, byte[]>
        {
            ["https://covers.test/2003.jpg"] = [0x03],
            ["https://covers.test/2001.jpg"] = [0x01],
        });
        var verifier = new StubVerifier((_, _) => throw new TypeInitializationException("OpenCvSharp", new DllNotFoundException("libfreetype.so.6")));
        var acting = seeded.Library.ActingAs(LibraryRole.Viewer);
        await using var context = Db.CreateContext(acting);

        var result = await Handler(context, acting, covers, verifier).HandleAsync(
            new VerifyCoverArtwork.Command(seeded.SessionId, seeded.CandidateId, JpegFixtures.Plain(), null), default);

        result.Error!.Code.ShouldBe("scan.cover_unavailable");
        using var trace = await TraceOfAsync(Db, acting, seeded.CandidateId);
        trace.RootElement.TryGetProperty("coverScores", out _).ShouldBeFalse();
    }

    [Theory]
    [InlineData(null, "https://covers.test/2001.jpg", "no-cover")] // the first listed has no cover
    [InlineData("https://covers.test/gone.jpg", "https://covers.test/2001.jpg", "fetch-failed")] // its download fails
    [InlineData("https://covers.test/2001.jpg", null, "no-cover")] // the runner-up has no cover
    public async Task A_strong_cover_is_scored_but_not_picked_while_another_alternative_went_uncompared(
        string? firstCover, string? secondCover, string failure)
    {
        var seeded = await SeedAsync(firstCover, secondCover);
        var covers = new StubCovers(new Dictionary<string, byte[]> { ["https://covers.test/2001.jpg"] = [0x01] });
        var acting = seeded.Library.ActingAs(LibraryRole.Viewer);
        await using var context = Db.CreateContext(acting);

        var result = await Handler(context, acting, covers, new StubVerifier((_, _) => 150)).HandleAsync(
            new VerifyCoverArtwork.Command(seeded.SessionId, seeded.CandidateId, JpegFixtures.Plain(), null), default);

        result.IsSuccess.ShouldBeTrue();
        result.Value.CoverPick.ShouldBeNull();
        using var trace = await TraceOfAsync(Db, acting, seeded.CandidateId);
        var scores = trace.RootElement.GetProperty("coverScores").EnumerateArray().ToList();
        scores.Count.ShouldBe(2);
        scores[0].GetProperty("inliers").GetInt32().ShouldBe(150);
        scores[1].GetProperty("failure").GetString().ShouldBe(failure);
        var last = await LastStepOfAsync(Db, acting, seeded.CandidateId);
        last.GetProperty("outcome").GetString().ShouldBe("ranked");
    }

    [Fact]
    public async Task A_single_alternative_with_a_strong_cover_is_picked()
    {
        var seeded = await SeedAsync(single: true);
        var covers = new StubCovers(new Dictionary<string, byte[]> { ["https://covers.test/2003.jpg"] = [0x03] });
        var acting = seeded.Library.ActingAs(LibraryRole.Viewer);
        await using var context = Db.CreateContext(acting);

        var result = await Handler(context, acting, covers, new StubVerifier((_, _) => 150)).HandleAsync(
            new VerifyCoverArtwork.Command(seeded.SessionId, seeded.CandidateId, JpegFixtures.Plain(), null), default);

        result.Value.CoverPick!.ReleaseId.ShouldBe(seeded.FirstId);
    }

    [Fact]
    public async Task A_cover_too_small_to_compare_blocks_the_pick()
    {
        var seeded = await SeedAsync();
        var covers = new StubCovers(new Dictionary<string, byte[]>
        {
            ["https://covers.test/2003.jpg"] = [0x03],
            ["https://covers.test/2001.jpg"] = [0x01],
        });
        var acting = seeded.Library.ActingAs(LibraryRole.Viewer);
        await using var context = Db.CreateContext(acting);

        var result = await Handler(context, acting, covers, new SizeAwareVerifier(tooSmall: 0x03)).HandleAsync(
            new VerifyCoverArtwork.Command(seeded.SessionId, seeded.CandidateId, JpegFixtures.Plain(), null), default);

        result.Value.CoverPick.ShouldBeNull();
        using var trace = await TraceOfAsync(Db, acting, seeded.CandidateId);
        var scores = trace.RootElement.GetProperty("coverScores").EnumerateArray().ToList();
        scores[1].GetProperty("failure").GetString().ShouldBe("cover-too-small");
    }

    [Fact]
    public async Task Covers_that_are_all_too_small_read_as_having_none_to_compare()
    {
        var seeded = await SeedAsync(single: true);
        var covers = new StubCovers(new Dictionary<string, byte[]> { ["https://covers.test/2003.jpg"] = [0x03] });
        var acting = seeded.Library.ActingAs(LibraryRole.Viewer);
        await using var context = Db.CreateContext(acting);

        var result = await Handler(context, acting, covers, new SizeAwareVerifier(tooSmall: 0x03)).HandleAsync(
            new VerifyCoverArtwork.Command(seeded.SessionId, seeded.CandidateId, JpegFixtures.Plain(), null), default);

        result.Error!.Code.ShouldBe("scan.cover_no_covers");
    }

    private const string FirstUrl = "https://covers.test/2003.jpg";
    private const string SecondUrl = "https://covers.test/2001.jpg";

    private async Task<(Result<CandidateDto> Result, StubCovers Covers, Seeded Seeded, CurrentUser Acting)> VerifyListedAsync(
        (int Release, string? Cover)[] listed, Func<byte[], int> inliers)
    {
        var seeded = await SeedAsync(listed: listed);
        var covers = new StubCovers(new Dictionary<string, byte[]> { [FirstUrl] = [0x03], [SecondUrl] = [0x01] });
        var acting = seeded.Library.ActingAs(LibraryRole.Viewer);
        await using var context = Db.CreateContext(acting);
        var result = await Handler(context, acting, covers, new StubVerifier((_, cover) => inliers(cover))).HandleAsync(
            new VerifyCoverArtwork.Command(seeded.SessionId, seeded.CandidateId, JpegFixtures.Plain(), null), default);
        return (result, covers, seeded, acting);
    }

    [Fact]
    public async Task A_release_listed_twice_is_compared_once_and_counts_as_a_single_alternative()
    {
        var (result, covers, seeded, acting) = await VerifyListedAsync([(0, FirstUrl), (0, FirstUrl)], _ => 150);

        result.IsSuccess.ShouldBeTrue();
        result.Value.CoverPick!.ReleaseId.ShouldBe(seeded.FirstId);
        result.Value.Alternatives!.Count.ShouldBe(2);
        covers.Fetched.ShouldBe([FirstUrl]);
        using var trace = await TraceOfAsync(Db, acting, seeded.CandidateId);
        trace.RootElement.GetProperty("coverScores").GetArrayLength().ShouldBe(1);
    }

    [Fact]
    public async Task A_release_listed_twice_without_a_cover_has_none_to_compare()
    {
        var (result, _, _, _) = await VerifyListedAsync([(0, null), (0, null)], _ => 150);

        result.Error!.Code.ShouldBe("scan.cover_no_covers");
    }

    [Fact]
    public async Task The_cover_of_a_release_listed_twice_is_found_on_whichever_entry_names_it()
    {
        var (result, covers, seeded, _) = await VerifyListedAsync([(0, null), (0, FirstUrl)], _ => 150);

        result.Value.CoverPick!.ReleaseId.ShouldBe(seeded.FirstId);
        covers.Fetched.ShouldBe([FirstUrl]);
    }

    [Fact]
    public async Task A_release_listed_twice_beside_another_edition_leaves_two_to_compare()
    {
        var (result, covers, seeded, _) = await VerifyListedAsync(
            [(0, FirstUrl), (0, FirstUrl), (1, SecondUrl)], cover => cover[0] == 0x01 ? 150 : 4);

        result.Value.CoverPick!.ReleaseId.ShouldBe(seeded.SecondId);
        // Every entry stays, best cover first.
        result.Value.Alternatives!.Select(a => a.ReleaseId).ShouldBe([seeded.SecondId, seeded.FirstId, seeded.FirstId]);
        covers.Fetched.Order().ShouldBe([SecondUrl, FirstUrl]);
    }

    [Fact]
    public async Task Two_compared_covers_of_three_alternatives_make_no_pick()
    {
        var (result, _, _, _) = await VerifyListedAsync(
            [(0, FirstUrl), (2, null), (1, SecondUrl)], cover => cover[0] == 0x01 ? 150 : 4);

        result.IsSuccess.ShouldBeTrue();
        result.Value.CoverPick.ShouldBeNull();
    }

    [Fact]
    public async Task One_cover_missing_and_the_other_unreachable_is_worth_trying_again()
    {
        var (result, _, _, _) = await VerifyListedAsync([(0, null), (1, "https://covers.test/gone.jpg")], _ => 150);

        result.Error!.Code.ShouldBe("scan.cover_unavailable");
    }

    [Fact]
    public async Task Unreachable_covers_leave_the_row_for_later()
    {
        var seeded = await SeedAsync();
        var acting = seeded.Library.ActingAs(LibraryRole.Viewer);
        await using var context = Db.CreateContext(acting);
        var handler = Handler(context, acting, new StubCovers([]), new StubVerifier((_, _) => 120));

        var result = await handler.HandleAsync(
            new VerifyCoverArtwork.Command(seeded.SessionId, seeded.CandidateId, JpegFixtures.Plain(), null), default);

        result.IsSuccess.ShouldBeFalse();
        result.Error!.Code.ShouldBe("scan.cover_unavailable");
    }

    [Fact]
    public async Task A_non_jpeg_capture_is_refused()
    {
        var seeded = await SeedAsync();
        var acting = seeded.Library.ActingAs(LibraryRole.Viewer);
        await using var context = Db.CreateContext(acting);
        var handler = Handler(context, acting, new StubCovers([]), new StubVerifier((_, _) => 120));

        var result = await handler.HandleAsync(
            new VerifyCoverArtwork.Command(seeded.SessionId, seeded.CandidateId, new byte[] { 1, 2, 3 }, null), default);

        result.IsSuccess.ShouldBeFalse();
        result.Error!.Code.ShouldBe("scan.photo_not_jpeg");
    }

    private const string Igdb = "https://images.igdb.com/igdb/image/upload/t_cover_big/co1.jpg";
    private const string IgdbLarger = "https://images.igdb.com/igdb/image/upload/t_cover_big_2x/co1.jpg";
    private const string Books = "https://books.google.com/books/content?id=x&img=1&zoom=1";
    private const string BooksLarger = "https://books.google.com/books/content?id=x&img=1&zoom=0";

    /// <summary>Reads the width the way the real verifier does: under the floor nothing is compared.</summary>
    private sealed class WidthVerifier : ICoverVerifier
    {
        public List<int> Widths { get; } = [];

        public Task<CoverComparison> CompareAsync(ReadOnlyMemory<byte> capture, ReadOnlyMemory<byte> cover, CoverQuad? quad, CancellationToken ct)
        {
            var width = ComparisonCover.SizeOf(cover.Span)!.Width;
            lock (Widths)
            {
                Widths.Add(width);
            }

            return Task.FromResult(width < CoverVerification.MinCoverWidth
                ? new CoverComparison(0, 0, 0, 1) { CoverTooSmall = true }
                : new CoverComparison(150, 200, 150, 12));
        }
    }

    private async Task<(Result<CandidateDto> Result, StubCovers Covers, WidthVerifier Verifier, CurrentUser Acting, Seeded Seeded)> VerifyOnlyAsync(
        Seeded seeded, Dictionary<string, byte[]> pictures, Dictionary<string, byte[]>? blobs = null)
    {
        var covers = new StubCovers(pictures);
        var verifier = new WidthVerifier();
        var acting = seeded.Library.ActingAs(LibraryRole.Viewer);
        await using var context = Db.CreateContext(acting);
        var result = await Handler(context, acting, covers, verifier, new StubCoverStore(blobs ?? [])).HandleAsync(
            new VerifyCoverArtwork.Command(seeded.SessionId, seeded.CandidateId, JpegFixtures.Plain(), null), default);
        return (result, covers, verifier, acting, seeded);
    }

    [Fact]
    public async Task A_small_cover_address_is_compared_at_its_larger_size()
    {
        var run = await VerifyOnlyAsync(
            await SeedAsync(firstCover: Igdb, single: true),
            new() { [Igdb] = PictureHeaders.Jpeg(264, 352), [IgdbLarger] = PictureHeaders.Jpeg(528, 704) });

        run.Verifier.Widths.ShouldBe([528]);
        run.Result.Value.CoverPick!.ReleaseId.ShouldBe(run.Seeded.FirstId);
        run.Result.Value.Alternatives![0].CoverUrl.ShouldBe(Igdb, "only the comparison uses the larger picture");
    }

    public static TheoryData<byte[]?> UselessLargerPictures => new()
    {
        (byte[]?)null, // the download fails
        PictureHeaders.Jpeg(100, 133), // smaller
        PictureHeaders.Jpeg(575, 92), // a strip of a page, as books.google.com answers when it has no larger scan
        PictureHeaders.Png(575, 750, 9103), // the "image not available" notice
    };

    [Theory]
    [MemberData(nameof(UselessLargerPictures))]
    public async Task A_useless_larger_picture_falls_back_to_the_stored_address(byte[]? larger)
    {
        var pictures = new Dictionary<string, byte[]> { [Books] = PictureHeaders.Jpeg(128, 170) };
        if (larger is not null)
        {
            pictures[BooksLarger] = larger;
        }

        var run = await VerifyOnlyAsync(await SeedAsync(firstCover: Books, single: true), pictures);

        run.Covers.Fetched.ShouldBe([Books, BooksLarger], ignoreOrder: true);
        run.Verifier.Widths.ShouldBe([128]);
        run.Result.Error!.Code.ShouldBe("scan.cover_no_covers");
    }

    [Fact]
    public async Task A_not_available_notice_is_not_a_compared_cover()
    {
        var seeded = await SeedAsync(firstCover: Books, secondCover: "https://covers.test/2001.jpg");

        var run = await VerifyOnlyAsync(seeded, new()
        {
            [Books] = PictureHeaders.Png(128, 170, 1269),
            [BooksLarger] = PictureHeaders.Png(575, 750, 9103),
            ["https://covers.test/2001.jpg"] = PictureHeaders.Jpeg(600, 900),
        });

        run.Verifier.Widths.ShouldBe([600]);
        run.Result.Value.CoverPick.ShouldBeNull();
        using var trace = await TraceOfAsync(Db, run.Acting, seeded.CandidateId);
        var missed = trace.RootElement.GetProperty("coverScores").EnumerateArray().Single(s => s.GetProperty("releaseId").GetGuid() == seeded.FirstId);
        missed.GetProperty("failure").GetString().ShouldBe("no-cover");
    }

    /// <summary>The first alternative as a catalogue release: with a stored cover file, or with only the provider's address.</summary>
    private async Task<Seeded> SeedHeldAsync(string? payloadCoverUrl = null, string? sourceUrl = null, bool stored = false, bool second = false)
    {
        var seeded = await SeedAsync(firstCover: null, single: !second);
        await using var seed = Db.CreateContext();
        var workId = Guid.CreateVersion7();
        Guid? assetId = stored ? Guid.CreateVersion7() : null;
        seed.Works.Add(new Work { Id = workId, Kind = WorkKind.Book, Title = "Suddenly You", CreatedAt = Now });
        seed.Releases.Add(new Release
        {
            Id = seeded.FirstId,
            WorkId = workId,
            Format = ReleaseFormat.Paperback,
            Source = ReleaseSource.Provider,
            CoverAssetId = assetId,
            ProviderPayloadsJson = payloadCoverUrl is null ? null : $$"""{"coverUrl":"{{payloadCoverUrl}}"}""",
            CreatedAt = Now,
        });
        if (assetId is { } id)
        {
            seed.Assets.Add(new Asset { Id = id, Kind = AssetKind.Cover, BlobPath = "ab/held.jpg", ContentType = "image/jpeg", SourceUrl = sourceUrl });
        }

        await seed.SaveChangesAsync();
        return seeded;
    }

    [Fact]
    public async Task A_stored_cover_under_the_floor_is_compared_at_the_larger_size_of_its_source()
    {
        var seeded = await SeedHeldAsync(sourceUrl: Igdb, stored: true);
        var file = PictureHeaders.Jpeg(264, 352);
        var blobs = new Dictionary<string, byte[]> { ["ab/held.jpg"] = file };

        var run = await VerifyOnlyAsync(seeded, new() { [IgdbLarger] = PictureHeaders.Jpeg(528, 704) }, blobs);

        run.Covers.Fetched.ShouldBe([IgdbLarger]);
        run.Verifier.Widths.ShouldBe([528]);
        run.Result.Value.CoverPick!.ReleaseId.ShouldBe(seeded.FirstId);
        blobs["ab/held.jpg"].ShouldBe(file, "the stored file is left as it is");
    }

    [Fact]
    public async Task A_stored_cover_wide_enough_is_compared_without_a_download()
    {
        var seeded = await SeedHeldAsync(sourceUrl: Igdb, stored: true);

        var run = await VerifyOnlyAsync(seeded, [], new() { ["ab/held.jpg"] = PictureHeaders.Jpeg(300, 450) });

        run.Covers.Fetched.ShouldBeEmpty();
        run.Verifier.Widths.ShouldBe([300]);
    }

    [Fact]
    public async Task A_stored_cover_whose_source_no_longer_answers_is_compared_as_it_is()
    {
        var seeded = await SeedHeldAsync(sourceUrl: Igdb, stored: true);

        var run = await VerifyOnlyAsync(seeded, [], new() { ["ab/held.jpg"] = PictureHeaders.Jpeg(264, 352) });

        run.Verifier.Widths.ShouldBe([264]);
        run.Result.Error!.Code.ShouldBe("scan.cover_no_covers");
    }

    [Fact]
    public async Task A_held_release_with_only_a_provider_address_is_compared_from_it()
    {
        var seeded = await SeedHeldAsync(payloadCoverUrl: Igdb);

        var run = await VerifyOnlyAsync(
            seeded, new() { [Igdb] = PictureHeaders.Jpeg(264, 352), [IgdbLarger] = PictureHeaders.Jpeg(528, 704) });

        run.Verifier.Widths.ShouldBe([528]);
        run.Result.Value.CoverPick!.ReleaseId.ShouldBe(seeded.FirstId);
        run.Result.Value.Alternatives![0].CoverUrl.ShouldBe(Igdb);
    }

    /// <summary>Answers by the order of the pictures it is shown, so two alike pictures can score apart, as they do from run to run.</summary>
    private sealed class FirstAheadVerifier : ICoverVerifier
    {
        private int _calls;

        public Task<CoverComparison> CompareAsync(ReadOnlyMemory<byte> capture, ReadOnlyMemory<byte> cover, CoverQuad? quad, CancellationToken ct) =>
            Task.FromResult(new CoverComparison(Interlocked.Increment(ref _calls) == 1 ? 300 : 60, 200, 150, 12));
    }

    private async Task<CandidateDto> VerifyAheadAsync(Seeded seeded, Dictionary<string, byte[]> pictures, Dictionary<string, byte[]>? blobs = null)
    {
        var acting = seeded.Library.ActingAs(LibraryRole.Viewer);
        await using var context = Db.CreateContext(acting);
        var result = await Handler(context, acting, new StubCovers(pictures), new FirstAheadVerifier(), new StubCoverStore(blobs ?? [])).HandleAsync(
            new VerifyCoverArtwork.Command(seeded.SessionId, seeded.CandidateId, JpegFixtures.Plain(), null), default);
        return result.Value;
    }

    [Theory]
    [InlineData(Igdb, "https://images.igdb.com/igdb/image/upload/t_cover_small/co1.jpg")]
    [InlineData(Books, "https://books.google.com/books/content?id=x&img=1&zoom=5")]
    public async Task Two_alternatives_on_one_address_are_never_picked_between(string first, string second)
    {
        var seeded = await SeedAsync(firstCover: first, secondCover: second);

        var dto = await VerifyAheadAsync(
            seeded, new() { [first] = PictureHeaders.Jpeg(600, 900, 1), [second] = PictureHeaders.Jpeg(600, 900, 2) });

        dto.CoverPick.ShouldBeNull();
    }

    [Fact]
    public async Task Two_alternatives_with_the_same_picture_are_never_picked_between()
    {
        var seeded = await SeedAsync(firstCover: "https://covers.test/a.jpg", secondCover: "https://covers.test/b.jpg");
        var picture = PictureHeaders.Jpeg(600, 900);

        var dto = await VerifyAheadAsync(
            seeded, new() { ["https://covers.test/a.jpg"] = picture, ["https://covers.test/b.jpg"] = picture });

        dto.CoverPick.ShouldBeNull();
    }

    [Fact]
    public async Task A_stored_cover_and_the_address_it_came_from_are_one_picture()
    {
        var seeded = await SeedHeldAsync(sourceUrl: Igdb, stored: true, second: true);
        await using (var seed = Db.CreateContext())
        {
            var candidate = await seed.ScanCandidates.IgnoreQueryFilters().SingleAsync(c => c.Id == seeded.CandidateId);
            candidate.AlternativesJson = AlternativesJson(seeded.FirstId, seeded.SecondId, null, Igdb);
            await seed.SaveChangesAsync();
        }

        var dto = await VerifyAheadAsync(
            seeded, new() { [Igdb] = PictureHeaders.Jpeg(600, 900, 1) }, new() { ["ab/held.jpg"] = PictureHeaders.Jpeg(600, 900, 2) });

        dto.CoverPick.ShouldBeNull();
    }

    [Theory]
    [InlineData("https://covers.test/a.jpg", "https://covers.test/b.jpg")]
    [InlineData(Igdb, "https://images.igdb.com/igdb/image/upload/t_cover_big/co2.jpg")]
    public async Task Two_different_pictures_can_be_picked_between(string first, string second)
    {
        var seeded = await SeedAsync(firstCover: first, secondCover: second);

        var dto = await VerifyAheadAsync(
            seeded, new() { [first] = PictureHeaders.Jpeg(600, 900, 1), [second] = PictureHeaders.Jpeg(600, 900, 2) });

        dto.CoverPick.ShouldNotBeNull();
    }

    public static TheoryData<byte[]> UselessForAStoredFile => new()
    {
        PictureHeaders.Jpeg(100, 133),
        PictureHeaders.Jpeg(575, 92),
        PictureHeaders.Png(575, 750, 9103),
    };

    [Theory]
    [MemberData(nameof(UselessForAStoredFile))]
    public async Task A_narrow_stored_cover_is_kept_over_a_useless_larger_picture(byte[] larger)
    {
        var seeded = await SeedHeldAsync(sourceUrl: Igdb, stored: true);

        var run = await VerifyOnlyAsync(seeded, new() { [IgdbLarger] = larger }, new() { ["ab/held.jpg"] = PictureHeaders.Jpeg(264, 352) });

        run.Verifier.Widths.ShouldBe([264]);
    }

    [Fact]
    public async Task A_stored_cover_is_compared_rather_than_the_address_saved_on_the_release()
    {
        var seeded = await SeedHeldAsync(payloadCoverUrl: Igdb, stored: true);

        var run = await VerifyOnlyAsync(
            seeded, new() { [Igdb] = PictureHeaders.Jpeg(600, 900) }, new() { ["ab/held.jpg"] = PictureHeaders.Jpeg(400, 600) });

        run.Covers.Fetched.ShouldBeEmpty();
        run.Verifier.Widths.ShouldBe([400]);
    }

    private const string OtherUrl = "https://covers.test/other.jpg";

    /// <summary>Scores each cover by its mark byte, one count after another for the same cover, the last one repeating.</summary>
    private sealed class ScriptedVerifier(Dictionary<byte, int[]> counts) : ICoverVerifier
    {
        private readonly Dictionary<byte, int> _calls = [];

        public int CallsFor(byte mark) => _calls.GetValueOrDefault(mark);

        public Task<CoverComparison> CompareAsync(ReadOnlyMemory<byte> capture, ReadOnlyMemory<byte> cover, CoverQuad? quad, CancellationToken ct)
        {
            var mark = cover.Span[^1];
            lock (_calls)
            {
                var call = _calls.GetValueOrDefault(mark);
                _calls[mark] = call + 1;
                return Task.FromResult(new CoverComparison(counts[mark][Math.Min(call, counts[mark].Length - 1)], 200, 150, 12));
            }
        }
    }

    private async Task<(CandidateDto Dto, ScriptedVerifier Verifier, Seeded Seeded, CurrentUser Acting)> VerifyScriptedAsync(int[] first, int[] second)
    {
        var seeded = await SeedAsync();
        var covers = new StubCovers(new() { [FirstUrl] = PictureHeaders.Jpeg(600, 900, 1), [SecondUrl] = PictureHeaders.Jpeg(600, 900, 2) });
        var verifier = new ScriptedVerifier(new() { [1] = first, [2] = second });
        var acting = seeded.Library.ActingAs(LibraryRole.Viewer);
        await using var context = Db.CreateContext(acting);
        var result = await Handler(context, acting, covers, verifier).HandleAsync(
            new VerifyCoverArtwork.Command(seeded.SessionId, seeded.CandidateId, JpegFixtures.Plain(), null), default);
        return (result.Value, verifier, seeded, acting);
    }

    // SIFT has been seen to answer 0 once and 121 on the same pair the next time.
    [Theory]
    [InlineData(0)]
    [InlineData(40)]
    public async Task A_cover_that_read_as_no_match_is_compared_again_before_another_is_picked(int firstCount)
    {
        var run = await VerifyScriptedAsync([300], [firstCount, 121]);

        run.Verifier.CallsFor(2).ShouldBe(2);
        run.Verifier.CallsFor(1).ShouldBe(1);
        run.Dto.CoverPick.ShouldBeNull();
        using var trace = await TraceOfAsync(Db, run.Acting, run.Seeded.CandidateId);
        trace.RootElement.GetProperty("coverScores").EnumerateArray().Select(s => s.GetProperty("inliers").GetInt32()).ShouldBe([300, 121]);
    }

    [Fact]
    public async Task A_cover_that_reads_as_no_match_twice_keeps_the_higher_count_and_the_pick_stands()
    {
        var run = await VerifyScriptedAsync([300], [12, 3, 500]);

        run.Verifier.CallsFor(2).ShouldBe(2);
        run.Dto.CoverPick.ShouldNotBeNull();
        using var trace = await TraceOfAsync(Db, run.Acting, run.Seeded.CandidateId);
        trace.RootElement.GetProperty("coverScores").EnumerateArray().Select(s => s.GetProperty("inliers").GetInt32()).ShouldBe([300, 12]);
    }

    [Theory]
    [InlineData(300, 41)] // the other matched something
    [InlineData(99, 0)] // nothing is about to be picked
    public async Task Nothing_is_compared_twice_otherwise(int first, int second)
    {
        var run = await VerifyScriptedAsync([first], [second]);

        run.Verifier.CallsFor(1).ShouldBe(1);
        run.Verifier.CallsFor(2).ShouldBe(1);
    }

    /// <summary>A narrow stored file that is enlarged from its source, beside a second alternative at <paramref name="other"/>.</summary>
    private async Task<CandidateDto> VerifyEnlargedBesideAsync(string other, byte[] otherPicture)
    {
        var seeded = await SeedHeldAsync(sourceUrl: Igdb, stored: true, second: true);
        await using (var seed = Db.CreateContext())
        {
            var candidate = await seed.ScanCandidates.IgnoreQueryFilters().SingleAsync(c => c.Id == seeded.CandidateId);
            candidate.AlternativesJson = AlternativesJson(seeded.FirstId, seeded.SecondId, null, other);
            await seed.SaveChangesAsync();
        }

        return await VerifyAheadAsync(
            seeded,
            new() { [IgdbLarger] = PictureHeaders.Jpeg(528, 704, 7), [other] = otherPicture },
            new() { ["ab/held.jpg"] = PictureHeaders.Jpeg(264, 352) });
    }

    [Fact]
    public async Task An_enlarged_stored_cover_is_still_the_picture_of_its_source_address()
    {
        var dto = await VerifyEnlargedBesideAsync(
            "https://images.igdb.com/igdb/image/upload/t_cover_small/co1.jpg", PictureHeaders.Jpeg(600, 900, 8));

        dto.CoverPick.ShouldBeNull();
    }

    [Fact]
    public async Task An_enlarged_stored_cover_and_the_same_picture_elsewhere_are_never_picked_between()
    {
        var dto = await VerifyEnlargedBesideAsync(OtherUrl, PictureHeaders.Jpeg(528, 704, 7));

        dto.CoverPick.ShouldBeNull();
    }

    [Fact]
    public async Task An_enlarged_stored_cover_can_be_picked_over_another_picture()
    {
        var dto = await VerifyEnlargedBesideAsync(OtherUrl, PictureHeaders.Jpeg(528, 704, 9));

        dto.CoverPick.ShouldNotBeNull();
    }

    [Fact]
    public async Task A_larger_picture_and_the_same_bytes_at_another_address_are_never_picked_between()
    {
        var seeded = await SeedAsync(firstCover: Igdb, secondCover: OtherUrl);

        var dto = await VerifyAheadAsync(seeded, new()
        {
            [Igdb] = PictureHeaders.Jpeg(264, 352),
            [IgdbLarger] = PictureHeaders.Jpeg(528, 704, 7),
            [OtherUrl] = PictureHeaders.Jpeg(528, 704, 7),
        });

        dto.CoverPick.ShouldBeNull();
    }
}
