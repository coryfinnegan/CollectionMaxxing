using System.Data.Common;
using CollectionMaxxing.Application.Accounts;
using CollectionMaxxing.Application.Common;
using CollectionMaxxing.Application.Scanning;
using CollectionMaxxing.Application.Scanning.Events;
using CollectionMaxxing.Domain.Catalog;
using CollectionMaxxing.Domain.Libraries;
using CollectionMaxxing.Domain.Scanning;
using CollectionMaxxing.Infrastructure.Persistence;
using CollectionMaxxing.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace CollectionMaxxing.Application.Tests.Scanning;

/// <summary>A match in Review shows the cover its release has now, not the one frozen into the row when it was resolved (#869).</summary>
public class MatchCoverTests(PostgresFixture db) : DatabaseTest(db)
{
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 0, 0, 0, TimeSpan.Zero);

    private const string ProviderCover = "https://image.tmdb.org/t/p/w500/poster.jpg";

    private const string ProviderPayload = $$"""{"coverUrl":"{{ProviderCover}}"}""";

    private sealed class CommandLog : DbCommandInterceptor
    {
        public List<string> Commands { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Commands.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }

    private static string AlternativeJson(Guid releaseId, string? storedCover) =>
        $$"""{"releaseId":"{{releaseId}}","title":"Heat","format":"dvd","year":1995,"score":0.9,"creators":[],"coverUrl":{{(storedCover is null ? "null" : $"\"{storedCover}\"")}},"alreadyOwnedCount":0}""";

    private async Task<Guid> ReleaseAsync(Guid? coverAssetId = null, string? payloads = null)
    {
        var releaseId = await TestData.CreateReleaseAsync(Db, title: "Heat");
        await using var context = Db.CreateContext();
        await context.Releases.Where(r => r.Id == releaseId).ExecuteUpdateAsync(
            set => set.SetProperty(r => r.CoverAssetId, coverAssetId).SetProperty(r => r.ProviderPayloadsJson, payloads),
            TestContext.Current.CancellationToken);
        return releaseId;
    }

    private async Task<(TestLibrary Library, List<ScanCandidate> Rows)> RowsAsync(params (Guid ReleaseId, string? StoredCover)[] matches)
    {
        var library = await TestData.CreateLibraryAsync(Db);
        var sessionId = await TestData.CreateScanSessionAsync(Db, library);
        var rows = new List<ScanCandidate>();
        await using var context = Db.CreateContext();
        var seq = 0;
        foreach (var (releaseId, storedCover) in matches)
        {
            var row = new ScanCandidate
            {
                Id = Guid.CreateVersion7(),
                LibraryId = library.Id,
                SessionId = sessionId,
                Seq = ++seq,
                Source = CandidateSource.Barcode,
                RawCode = $"0{seq}",
                Resolution = CandidateResolution.Matched,
                MatchedReleaseId = releaseId,
                AlternativesJson = $"[{AlternativeJson(releaseId, storedCover)}]",
                TraceJson = """{"steps":[],"ownedAt":[]}""",
                CreatedAt = Now,
            };
            context.ScanCandidates.Add(row);
            rows.Add(row);
        }

        await context.SaveChangesAsync();
        return (library, rows);
    }

    private sealed class Members(Guid libraryId) : IMembershipReader
    {
        public Task<IReadOnlyList<Membership>> GetMembershipsAsync(Guid userId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<Membership>>([new Membership(libraryId, LibraryRole.Editor)]);
    }

    /// <summary>Reads the session the way Review does (the event feed's first look) and returns each row's first match cover.</summary>
    private async Task<List<string?>> CoversShownAsync(TestLibrary library, List<ScanCandidate> rows, CommandLog? log = null)
    {
        var acting = library.ActingAs(LibraryRole.Editor);
        await using var context = log is null ? Db.CreateContext(acting) : Db.CreateContext(acting, log);
        var feed = new ScanEventFeed(context, acting, new Members(library.Id));
        var cursor = (await feed.OpenAsync(rows[0].SessionId, null, TestContext.Current.CancellationToken)).ShouldNotBeNull();
        var batch = await cursor.NextAsync(TestContext.Current.CancellationToken);
        return batch.Events.Where(e => e.Data is CandidateDto).Select(e => (CandidateDto)e.Data)
            .OrderBy(d => d.Seq).Select(d => d.Alternatives!.Single().CoverUrl).ToList();
    }

    [Fact]
    public async Task A_match_with_no_stored_cover_shows_the_cover_its_release_downloaded_since()
    {
        var asset = Guid.CreateVersion7();
        await using (var seed = Db.CreateContext())
        {
            seed.Assets.Add(new Asset { Id = asset, Kind = AssetKind.Cover, BlobPath = "covers/heat.jpg", ContentType = "image/jpeg", Sha256 = "ab12", CreatedAt = Now });
            await seed.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var releaseId = await ReleaseAsync(coverAssetId: asset, payloads: ProviderPayload);
        var (library, rows) = await RowsAsync((releaseId, null));

        (await CoversShownAsync(library, rows)).ShouldBe([$"/media/covers/{asset}"]);
    }

    [Fact]
    public async Task A_match_whose_release_has_no_cover_of_its_own_shows_the_cover_its_work_downloaded()
    {
        var asset = Guid.CreateVersion7();
        await using (var seed = Db.CreateContext())
        {
            seed.Assets.Add(new Asset { Id = asset, Kind = AssetKind.Cover, BlobPath = "covers/heat-work.jpg", ContentType = "image/jpeg", Sha256 = "cd34", CreatedAt = Now });
            await seed.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var releaseId = await ReleaseAsync(payloads: ProviderPayload);
        await using (var context = Db.CreateContext())
        {
            var workId = await context.Releases.Where(r => r.Id == releaseId).Select(r => r.WorkId).SingleAsync(TestContext.Current.CancellationToken);
            await context.Works.Where(w => w.Id == workId).ExecuteUpdateAsync(
                set => set.SetProperty(w => w.CoverAssetId, asset), TestContext.Current.CancellationToken);
        }

        var (library, rows) = await RowsAsync((releaseId, null));

        (await CoversShownAsync(library, rows)).ShouldBe([$"/media/covers/{asset}"]);
    }

    [Fact]
    public async Task A_match_with_no_stored_cover_shows_the_providers_saved_address_when_nothing_was_downloaded()
    {
        var releaseId = await ReleaseAsync(payloads: ProviderPayload);
        var (library, rows) = await RowsAsync((releaseId, null));

        (await CoversShownAsync(library, rows)).ShouldBe([ProviderCover]);
    }

    [Fact]
    public async Task A_match_whose_release_has_no_cover_keeps_what_its_row_stored()
    {
        var bare = await ReleaseAsync();
        var kept = await ReleaseAsync();
        var (library, rows) = await RowsAsync((bare, null), (kept, "https://covers.test/kept.jpg"));

        (await CoversShownAsync(library, rows)).ShouldBe([null, "https://covers.test/kept.jpg"]);
    }

    [Fact]
    public async Task Reading_many_matches_asks_for_their_releases_covers_in_one_query()
    {
        var matches = new List<(Guid, string?)>();
        for (var i = 0; i < 5; i++)
        {
            matches.Add((await ReleaseAsync(payloads: ProviderPayload), null));
        }

        var (library, rows) = await RowsAsync([.. matches]);
        var log = new CommandLog();

        (await CoversShownAsync(library, rows, log)).ShouldAllBe(c => c == ProviderCover);

        log.Commands.Count(c => c.Contains("provider_payloads", StringComparison.Ordinal)).ShouldBeLessThanOrEqualTo(2);
    }
}
