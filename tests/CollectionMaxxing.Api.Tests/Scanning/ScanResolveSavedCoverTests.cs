using CollectionMaxxing.Api.Tests.Catalog;
using CollectionMaxxing.Api.Tests.Support;
using CollectionMaxxing.Domain.Catalog;
using CollectionMaxxing.Domain.Identifiers;
using CollectionMaxxing.Domain.Libraries;
using Microsoft.EntityFrameworkCore;

namespace CollectionMaxxing.Api.Tests.Scanning;

// #869: a row resolved against a release the catalogue already has takes the provider's saved cover address when no cover was downloaded.
public class ScanResolveSavedCoverTests(ApiFixture api) : ScanTest(api)
{
    private const string ProviderCover = "https://image.tmdb.org/t/p/w500/heat.jpg";

    [Fact]
    public async Task A_row_resolved_to_a_catalogue_release_stores_the_providers_saved_cover_when_none_was_downloaded()
    {
        var library = await CreateLibraryAsync();
        var code = ScanData.Upc(8691);
        Identifier.TryParse(code, out var id).ShouldBeTrue();
        var (_, releaseId) = await CatalogSeed.AddAsync(
            Db, "Heat", WorkKind.Film, 1995, barcode: id!.Value, barcodeType: id.Type, providerPayloads: $$"""{"coverUrl":"{{ProviderCover}}"}""");
        using var editor = As(library, LibraryRole.Editor);
        var sessionId = await StartSessionAsync(editor, library.Id);

        var row = (await ScanAsync(editor, sessionId, code))[0];

        Resolution(row).ShouldBe("matched");
        await using var context = Db.CreateContext();
        var stored = await context.ScanCandidates.IgnoreQueryFilters().Where(c => c.Id == Id(row)).Select(c => c.AlternativesJson).SingleAsync();
        stored.ShouldNotBeNull().ShouldContain(ProviderCover);
        stored.ShouldContain(releaseId.ToString());
    }
}
