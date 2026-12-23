using System.Net;
using System.Net.Http.Headers;
using CollectionMaxxing.Api.Tests.Catalog;
using CollectionMaxxing.Api.Tests.Support;
using CollectionMaxxing.Application.Catalog;
using CollectionMaxxing.Application.Catalog.Providers;
using CollectionMaxxing.Domain.Catalog;
using CollectionMaxxing.Domain.Libraries;
using CollectionMaxxing.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CollectionMaxxing.Api.Tests.Scanning.Identify;

/// <summary>
/// <c>:verify-cover</c> on a cover snap whose answer names one release twice: a provider result for a novel the catalogue
/// already holds is pointed at that release (#514), and both entries stay in the list.
/// </summary>
public class CoverVerifyRepeatedReleaseTests : IdentifyTest
{
    private const string Title = "Suddenly You";
    private const string Author = "Lisa Kleypas";

    private readonly ServedCovers _covers = new();

    public CoverVerifyRepeatedReleaseTests(ApiFixture api)
        : base(api)
    {
        ConfigureServices = services =>
        {
            services.RemoveAll<ICoverFetcher>();
            services.AddSingleton<ICoverFetcher>(_covers);
        };
        Settings["Catalog:CoversRoot"] = _coversDir;
    }

    private readonly string _coversDir = Path.Combine(Path.GetTempPath(), "cm-verify-" + Guid.NewGuid().ToString("N"));

    public override ValueTask DisposeAsync()
    {
        try
        {
            if (Directory.Exists(_coversDir))
            {
                Directory.Delete(_coversDir, recursive: true);
            }
        }
        catch (IOException)
        {
            // best effort
        }

        GC.SuppressFinalize(this);
        return base.DisposeAsync();
    }

    private sealed class ServedCovers : ICoverFetcher
    {
        public Dictionary<string, byte[]> Images { get; } = [];

        public Task<CoverFetchResult> FetchAsync(string url, CancellationToken cancellationToken) =>
            Task.FromResult(Images.TryGetValue(url, out var bytes)
                ? new CoverFetchResult(new FetchedCover(bytes, "image/png"), null)
                : new CoverFetchResult(null, CoverFailure.FetchFailed));
    }

    private static ProviderRelease Doc(string id, string author, string coverUrl) => new()
    {
        Provider = "openlibrary",
        ExternalId = id,
        WorkKey = id,
        Title = Title,
        Kind = WorkKind.Book,
        Year = 2005,
        Creators = [author],
        CoverUrl = coverUrl,
    };

    [Fact]
    public async Task A_cover_snap_that_lists_a_release_twice_is_verified()
    {
        const string sameNovel = "https://covers.openlibrary.org/b/id/7632416-L.jpg";
        const string otherBook = "https://covers.openlibrary.org/b/id/9999999-L.jpg";
        using var edition = CoverFixtures.Edition2001();
        using var other = CoverFixtures.OtherBook();
        Directory.CreateDirectory(Path.Combine(_coversDir, "sy"));
        await File.WriteAllBytesAsync(Path.Combine(_coversDir, "sy", "held.png"), CoverFixtures.PngOf(edition));
        var asset = await CatalogSeed.AddAssetAsync(Db, "sy/held.png", "image/png");
        _covers.Images[otherBook] = CoverFixtures.PngOf(other);
        var library = await CreateLibraryAsync();
        var (_, heldId) = await CatalogSeed.AddAsync(
            Db, Title, WorkKind.Book, 2003, format: ReleaseFormat.Unknown, creators: [Author], coverAssetId: asset);
        Books.Results.Add(Doc("OL999W", Author, sameNovel));
        Books.Results.Add(Doc("OL17465093W", "Sarah Mayberry", otherBook));
        using var editor = As(library, LibraryRole.Editor);
        var sessionId = await StartSessionWithoutAutoCommitAsync(editor, library.Id);
        var body = Body(Guid.NewGuid(), [Read(title: Title, kind: "book")]);
        body["kind"] = "cover";
        body["shotKind"] = "single_cover";
        var identified = await editor.PostAsync(IdentifyUrl(sessionId), Json(body));
        identified.StatusCode.ShouldBe(HttpStatusCode.OK, await identified.Content.ReadAsStringAsync());
        var candidate = (await ReadJsonAsync(identified)).GetProperty("candidates").EnumerateArray().Single();
        var listed = candidate.GetProperty("alternatives").EnumerateArray().Select(a => a.GetProperty("releaseId").GetGuid()).ToList();
        listed.Count(id => id == heldId).ShouldBe(2, "the path under test lists the held release twice");

        using var form = new MultipartFormDataContent();
        using var file = new ByteArrayContent(CoverFixtures.CaptureOf(edition, CoverFixtures.GentleCorners()));
        file.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        form.Add(file, "file", "capture.jpg");
        var response = await editor.PostAsync($"{SessionUrl(sessionId)}/candidates/{Id(candidate)}:verify-cover", form);

        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var verified = await ReadJsonAsync(response);
        verified.GetProperty("coverPick").GetProperty("releaseId").GetGuid().ShouldBe(heldId);
        verified.GetProperty("alternatives").GetArrayLength().ShouldBe(listed.Count);
    }
}
