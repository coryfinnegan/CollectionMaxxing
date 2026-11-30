using System.Net;
using CollectionMaxxing.Api.Tests.Items;
using CollectionMaxxing.Api.Tests.Support;
using CollectionMaxxing.Domain.Catalog;
using CollectionMaxxing.Domain.Libraries;
using Microsoft.EntityFrameworkCore;

namespace CollectionMaxxing.Api.Tests.Scanning;

// Issue #897 follow-up: an edited scan row is added as the release of the same work that has the edited format, but never
// as another library's private release, even when the person belongs to both libraries.
public class ScanCommitEditedReleaseIsolationTests(ApiFixture api) : ScanTest(api)
{
    [Fact]
    public async Task An_edited_format_never_picks_another_librarys_private_release_even_for_an_editor_of_both()
    {
        var library = await CreateLibraryAsync();
        var other = await CreateLibraryAsync();
        var code = ScanData.Upc(7801);
        var original = await CatalogAsync("Isolation game 7801", code);
        var editor = As(library, LibraryRole.Editor);
        await using (var context = Db.CreateContext())
        {
            context.LibraryMembers.Add(new LibraryMember(other.Id, library.EditorId, LibraryRole.Editor, DateTimeOffset.UtcNow));
            await context.SaveChangesAsync();
        }

        var work = await ItemSeed.WorkOfAsync(Db, original);
        var foreign = await ItemSeed.AddReleaseAsync(Db, "unused", WorkKind.Game, ReleaseFormat.GameCartridge, 1996, workId: work, ownerLibraryId: other.Id);
        await using (var seed = Db.CreateContext())
        {
            await seed.Releases.IgnoreQueryFilters().Where(r => r.Id == foreign).ExecuteUpdateAsync(s => s.SetProperty(r => r.Edition, "Isolation Edition"));
        }

        var sessionId = await StartSessionWithoutAutoCommitAsync(editor, library.Id);
        var candidate = (await ScanAsync(editor, sessionId, code))[0];
        (await DecideAsync(editor, sessionId, Id(candidate), new { format = "game_cartridge", edition = "Isolation Edition" })).StatusCode.ShouldBe(HttpStatusCode.OK);

        (await CommitAsync(editor, sessionId)).StatusCode.ShouldBe(HttpStatusCode.OK);

        var item = (await ScanReaders.ItemsAsync(Db, library.Id)).Single();
        item.ReleaseId.ShouldNotBe(foreign);
        await using var read = Db.CreateContext();
        (await read.Releases.IgnoreQueryFilters().SingleAsync(r => r.Id == item.ReleaseId)).OwnerLibraryId.ShouldBe(library.Id);
    }
}
