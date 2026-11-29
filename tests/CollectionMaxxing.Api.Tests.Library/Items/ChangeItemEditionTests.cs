using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using CollectionMaxxing.Api.Tests.Support;
using CollectionMaxxing.Domain.Catalog;
using CollectionMaxxing.Domain.Items;
using CollectionMaxxing.Domain.Libraries;
using CollectionMaxxing.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace CollectionMaxxing.Api.Tests.Items;

// Issue #897: POST …/items/{id}:rematch with format, platform or edition moves an owned item to the release of the same work
// that has them, finding one the catalogue holds or adding one the library keeps for itself.
public class ChangeItemEditionTests(ApiFixture api) : ApiTest(api)
{
    private static string RematchUrl(Guid libraryId, Guid itemId) => $"/api/v1/libraries/{libraryId}/items/{itemId}:rematch";

    private static string ItemUrl(Guid libraryId, Guid itemId) => $"/api/v1/libraries/{libraryId}/items/{itemId}";

    private static async Task<string> ETagAsync(HttpClient client, Guid libraryId, Guid itemId) =>
        (await client.GetAsync(ItemUrl(libraryId, itemId))).Headers.ETag!.Tag;

    private static async Task<HttpResponseMessage> ChangeAsync(HttpClient client, Guid libraryId, Guid itemId, string? ifMatch, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, RematchUrl(libraryId, itemId))
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
        if (ifMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> ChangeCurrentAsync(HttpClient client, Guid libraryId, Guid itemId, object body) =>
        await ChangeAsync(client, libraryId, itemId, await ETagAsync(client, libraryId, itemId), body);

    private async Task<(TestLibrary Library, HttpClient Editor, Guid ItemId, Guid ReleaseId, Guid WorkId)> OwnedDvdAsync(
        string title = "The Lion King")
    {
        var library = await CreateLibraryAsync();
        var releaseId = await ItemSeed.AddReleaseAsync(Db, title);
        var itemId = await TestData.CreateItemAsync(Db, library, releaseId);
        return (library, ClientFor(library, LibraryRole.Editor), itemId, releaseId, await ItemSeed.WorkOfAsync(Db, releaseId));
    }

    private async Task<Item> ReadItemAsync(Guid itemId)
    {
        await using var context = Db.CreateContext();
        return await context.Items.IgnoreQueryFilters().AsNoTracking().SingleAsync(i => i.Id == itemId);
    }

    private async Task<Release> ReadReleaseAsync(Guid releaseId)
    {
        await using var context = Db.CreateContext();
        return await context.Releases.IgnoreQueryFilters().AsNoTracking().SingleAsync(r => r.Id == releaseId);
    }

    [Fact]
    public async Task Changing_the_format_moves_the_item_to_the_sibling_release_the_catalogue_already_has()
    {
        var (library, editor, itemId, _, workId) = await OwnedDvdAsync();
        var bluray = await ItemSeed.AddReleaseAsync(Db, workId: workId, format: ReleaseFormat.Bluray);

        var response = await ChangeCurrentAsync(editor, library.Id, itemId, new { format = "bluray" });

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var item = await ReadJsonAsync(response);
        item.GetProperty("releaseId").GetGuid().ShouldBe(bluray);
        item.GetProperty("otherCopiesOnRelease").GetInt32().ShouldBe(0);
        response.Headers.ETag.ShouldNotBeNull();
        (await ReadItemAsync(itemId)).ReleaseId.ShouldBe(bluray);
        (await ItemSeed.CountReleasesAsync(Db)).ShouldBe(2, "nothing was added");
    }

    [Fact]
    public async Task Changing_the_format_adds_a_private_release_with_the_works_cover_when_the_catalogue_has_none()
    {
        var (library, editor, itemId, releaseId, workId) = await OwnedDvdAsync();
        var coverId = Guid.CreateVersion7();
        await using (var context = Db.CreateContext())
        {
            context.Assets.Add(new Asset
            {
                Id = coverId,
                Kind = AssetKind.Cover,
                BlobPath = $"cover/{coverId:N}.jpg",
                ContentType = "image/jpeg",
                Sha256 = coverId.ToString("N") + coverId.ToString("N"),
                CreatedAt = DateTimeOffset.UtcNow,
            });
            await context.SaveChangesAsync();
            await context.Releases.Where(r => r.Id == releaseId).ExecuteUpdateAsync(s => s.SetProperty(r => r.CoverAssetId, coverId));
        }

        var response = await ChangeCurrentAsync(editor, library.Id, itemId, new { format = "uhd_bluray", edition = " Anniversary " });

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var newId = (await ReadJsonAsync(response)).GetProperty("releaseId").GetGuid();
        newId.ShouldNotBe(releaseId);
        var created = await ReadReleaseAsync(newId);
        created.WorkId.ShouldBe(workId);
        created.Format.ShouldBe(ReleaseFormat.UhdBluray);
        created.Edition.ShouldBe("Anniversary");
        created.Source.ShouldBe(ReleaseSource.User);
        created.OwnerLibraryId.ShouldBe(library.Id);
        created.CoverAssetId.ShouldBe(coverId);
    }

    [Fact]
    public async Task A_second_change_to_the_same_edition_reuses_the_release_the_first_added()
    {
        var (library, editor, itemId, _, _) = await OwnedDvdAsync();
        var otherItem = await TestData.CreateItemAsync(Db, library, (await ReadItemAsync(itemId)).ReleaseId);

        var first = await ReadJsonAsync(await ChangeCurrentAsync(editor, library.Id, itemId, new { format = "vhs", edition = "Clamshell" }));
        var second = await ReadJsonAsync(await ChangeCurrentAsync(editor, library.Id, otherItem, new { format = "vhs", edition = "CLAMSHELL" }));

        second.GetProperty("releaseId").GetGuid().ShouldBe(first.GetProperty("releaseId").GetGuid());
        second.GetProperty("otherCopiesOnRelease").GetInt32().ShouldBe(1);
    }

    [Fact]
    public async Task A_format_that_does_not_fit_the_works_kind_is_refused()
    {
        var (library, editor, itemId, releaseId, _) = await OwnedDvdAsync();

        var response = await ChangeCurrentAsync(editor, library.Id, itemId, new { format = "paperback" });

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await ReadJsonAsync(response)).GetProperty("code").GetString().ShouldBe("item.format_does_not_fit");
        (await ReadItemAsync(itemId)).ReleaseId.ShouldBe(releaseId);
    }

    [Fact]
    public async Task A_platform_the_catalogue_does_not_know_is_refused()
    {
        var (library, editor, itemId, _, _) = await OwnedDvdAsync();

        var response = await ChangeCurrentAsync(editor, library.Id, itemId, new { platform = "Nonexistent Machine 9000" });

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await ReadJsonAsync(response)).GetProperty("code").GetString().ShouldBe("item.platform_unknown");
    }

    [Fact]
    public async Task A_stale_or_missing_if_match_is_refused_with_412()
    {
        var (library, editor, itemId, releaseId, _) = await OwnedDvdAsync();

        (await ChangeAsync(editor, library.Id, itemId, "\"999999\"", new { format = "bluray" })).StatusCode
            .ShouldBe(HttpStatusCode.PreconditionFailed);
        (await ChangeAsync(editor, library.Id, itemId, null, new { format = "bluray" })).StatusCode
            .ShouldBe(HttpStatusCode.PreconditionFailed);
        (await ReadItemAsync(itemId)).ReleaseId.ShouldBe(releaseId);
    }

    [Fact]
    public async Task A_viewer_is_refused()
    {
        var (library, _, itemId, _, _) = await OwnedDvdAsync();

        var response = await ChangeAsync(ClientFor(library, LibraryRole.Viewer), library.Id, itemId, "\"1\"", new { format = "bluray" });

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Someone_outside_the_library_cannot_change_its_items()
    {
        var (library, _, itemId, releaseId, _) = await OwnedDvdAsync();
        var stranger = await CreateLibraryAsync();

        var response = await ChangeAsync(ClientFor(stranger, LibraryRole.Editor), library.Id, itemId, "\"1\"", new { format = "bluray" });

        ((int)response.StatusCode).ShouldBeOneOf(403, 404);
        (await ReadItemAsync(itemId)).ReleaseId.ShouldBe(releaseId);
    }

    [Fact]
    public async Task An_item_of_another_library_is_not_found_through_this_one()
    {
        var (library, editor, _, _, _) = await OwnedDvdAsync();
        var (_, _, foreignItem, _, _) = await OwnedDvdAsync("Elsewhere");

        var response = await ChangeAsync(editor, library.Id, foreignItem, "\"1\"", new { format = "bluray" });

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData("""{ "format": "bluray", "releaseId": "00000000-0000-0000-0000-000000000001" }""")]
    [InlineData("""{ "edition": "Special", "barcode": "0786936830309" }""")]
    [InlineData("""{ "platform": "SNES", "releaseId": "00000000-0000-0000-0000-000000000001" }""")]
    public async Task Mixing_the_edition_fields_with_a_release_or_a_barcode_is_a_bad_request(string body)
    {
        var (library, editor, itemId, releaseId, _) = await OwnedDvdAsync();
        await ItemSeed.AddPlatformAsync(Db, "Super Nintendo", "SNES"); // a KNOWN platform: the 400 is the exclusivity rule, not an unknown name

        var response = await ChangeAsync(editor, library.Id, itemId, await ETagAsync(editor, library.Id, itemId), JsonSerializer.Deserialize<JsonElement>(body));

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await ReadJsonAsync(response)).GetProperty("code").GetString().ShouldBe("item.edition_or_release");
        (await ReadItemAsync(itemId)).ReleaseId.ShouldBe(releaseId);
    }

    [Fact]
    public async Task The_item_keeps_its_cover_choice_and_photo_and_its_edition_is_no_longer_verified()
    {
        var (library, editor, itemId, _, workId) = await OwnedDvdAsync();
        await ItemSeed.AddReleaseAsync(Db, workId: workId, format: ReleaseFormat.Bluray);
        var photoId = Guid.CreateVersion7();
        await using (var context = Db.CreateContext())
        {
            context.Assets.Add(new Asset
            {
                Id = photoId,
                Kind = AssetKind.UserPhoto,
                BlobPath = $"photo/{photoId:N}.jpg",
                ContentType = "image/jpeg",
                Sha256 = photoId.ToString("N") + photoId.ToString("N"),
                OwnerLibraryId = library.Id,
                CreatedAt = DateTimeOffset.UtcNow,
            });
            await context.SaveChangesAsync();
            await context.Items.IgnoreQueryFilters().Where(i => i.Id == itemId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(i => i.CoverChoice, CoverChoice.MyPhoto)
                    .SetProperty(i => i.CustomCoverAssetId, photoId)
                    .SetProperty(i => i.EditionVerified, true));
        }

        var response = await ChangeCurrentAsync(editor, library.Id, itemId, new { format = "bluray" });

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var item = await ReadItemAsync(itemId);
        item.EditionVerified.ShouldBeFalse();
        item.CoverChoice.ShouldBe(CoverChoice.MyPhoto);
        item.CustomCoverAssetId.ShouldBe(photoId);
        var dto = await ReadJsonAsync(response);
        dto.GetProperty("editionVerified").GetBoolean().ShouldBeFalse();
        dto.GetProperty("coverChoice").GetString().ShouldBe("my_photo");
    }

    [Fact]
    public async Task The_feature_print_follows_the_item_to_the_new_release()
    {
        var (library, editor, itemId, releaseId, workId) = await OwnedDvdAsync();
        var bluray = await ItemSeed.AddReleaseAsync(Db, workId: workId, format: ReleaseFormat.Bluray);
        await using (var context = Db.CreateContext())
        {
            context.ItemFeaturePrints.Add(new ItemFeaturePrint
            {
                Id = Guid.CreateVersion7(),
                LibraryId = library.Id,
                ItemId = itemId,
                ReleaseId = releaseId,
                Revision = 2,
                Data = [9, 8, 7],
                CreatedAt = DateTimeOffset.UtcNow,
            });
            await context.SaveChangesAsync();
        }

        (await ChangeCurrentAsync(editor, library.Id, itemId, new { format = "bluray" })).StatusCode.ShouldBe(HttpStatusCode.OK);

        await using var read = Db.CreateContext();
        var prints = await read.ItemFeaturePrints.IgnoreQueryFilters().AsNoTracking().Where(p => p.ItemId == itemId).ToListAsync();
        var print = prints.ShouldHaveSingleItem();
        print.ReleaseId.ShouldBe(bluray);
        print.Data.ShouldBe([9, 8, 7]);
        print.Revision.ShouldBe(2);
    }

    [Fact]
    public async Task The_change_is_audited_with_ids_only()
    {
        var (library, editor, itemId, releaseId, workId) = await OwnedDvdAsync();
        await ItemSeed.AddReleaseAsync(Db, workId: workId, format: ReleaseFormat.Bluray);

        (await ChangeCurrentAsync(editor, library.Id, itemId, new { format = "bluray", edition = "Diamond" })).StatusCode
            .ShouldBe(HttpStatusCode.OK);

        await using var context = Db.CreateContext();
        var events = await context.AuditEvents.IgnoreQueryFilters().AsNoTracking()
            .Where(e => e.Action == "item.edition_changed" && e.LibraryId == library.Id).ToListAsync();
        var audit = events.ShouldHaveSingleItem();
        audit.EntityId.ShouldBe(itemId);
        var details = audit.DetailsJson.ShouldNotBeNull();
        details.ShouldContain(releaseId.ToString());
        details.ShouldContain((await ReadItemAsync(itemId)).ReleaseId.ToString());
        details.ShouldNotContain("Diamond");
        details.ShouldNotContain("bluray");
    }

    [Fact]
    public async Task Other_copies_on_the_release_counts_the_librarys_other_items_of_it()
    {
        var (library, editor, itemId, _, workId) = await OwnedDvdAsync();
        var bluray = await ItemSeed.AddReleaseAsync(Db, workId: workId, format: ReleaseFormat.Bluray);
        await TestData.CreateItemAsync(Db, library, bluray);
        await TestData.CreateItemAsync(Db, library, bluray);
        var deleted = await TestData.CreateItemAsync(Db, library, bluray);
        await ItemSeed.SetDeletedAtAsync(Db, deleted, DateTimeOffset.UtcNow);
        var otherLibrary = await CreateLibraryAsync();
        await TestData.CreateItemAsync(Db, otherLibrary, bluray);

        var response = await ChangeCurrentAsync(editor, library.Id, itemId, new { format = "bluray" });

        (await ReadJsonAsync(response)).GetProperty("otherCopiesOnRelease").GetInt32().ShouldBe(2);
    }

    [Fact]
    public async Task Other_copies_on_the_release_counts_owned_lent_and_missing_but_not_wishlist_or_sold()
    {
        var (library, editor, itemId, _, workId) = await OwnedDvdAsync();
        var bluray = await ItemSeed.AddReleaseAsync(Db, workId: workId, format: ReleaseFormat.Bluray);
        foreach (var status in new[] { ItemStatus.Owned, ItemStatus.Lent, ItemStatus.Missing, ItemStatus.Wishlist, ItemStatus.Sold })
        {
            await TestData.CreateItemAsync(Db, library, bluray, status: status);
        }

        var response = await ChangeCurrentAsync(editor, library.Id, itemId, new { format = "bluray" });

        (await ReadJsonAsync(response)).GetProperty("otherCopiesOnRelease").GetInt32().ShouldBe(3);
    }

    [Fact]
    public async Task Another_works_release_of_the_same_format_is_never_chosen()
    {
        var library = await CreateLibraryAsync();
        var editor = ClientFor(library, LibraryRole.Editor);
        var strangerBluray = await ItemSeed.AddReleaseAsync(Db, "Some Other Film", format: ReleaseFormat.Bluray); // seeded first: sorts first
        var releaseId = await ItemSeed.AddReleaseAsync(Db, "The Lion King");
        var itemId = await TestData.CreateItemAsync(Db, library, releaseId);

        var response = await ChangeCurrentAsync(editor, library.Id, itemId, new { format = "bluray" });

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var newId = (await ReadJsonAsync(response)).GetProperty("releaseId").GetGuid();
        newId.ShouldNotBe(strangerBluray);
        (await ReadReleaseAsync(newId)).WorkId.ShouldBe(await ItemSeed.WorkOfAsync(Db, releaseId));
    }

    [Fact]
    public async Task Another_librarys_private_release_is_never_chosen_even_for_an_editor_of_both()
    {
        var (library, _, itemId, _, workId) = await OwnedDvdAsync();
        var other = await CreateLibraryAsync();
        var foreign = await ItemSeed.AddReleaseAsync(Db, workId: workId, format: ReleaseFormat.Bluray, ownerLibraryId: other.Id);
        await using (var context = Db.CreateContext())
        {
            context.LibraryMembers.Add(new LibraryMember(other.Id, library.EditorId, LibraryRole.Editor, DateTimeOffset.UtcNow));
            await context.SaveChangesAsync();
        }

        var response = await ChangeCurrentAsync(ClientFor(library, LibraryRole.Editor), library.Id, itemId, new { format = "bluray" });

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var newId = (await ReadJsonAsync(response)).GetProperty("releaseId").GetGuid();
        newId.ShouldNotBe(foreign);
        (await ReadReleaseAsync(newId)).OwnerLibraryId.ShouldBe(library.Id, "a private release for this library was made instead");
        (await ClientFor(library, LibraryRole.Owner).GetAsync(ItemUrl(library.Id, itemId))).StatusCode
            .ShouldBe(HttpStatusCode.OK, "the library's other members can still read the item");
    }

    [Theory]
    [InlineData(200, HttpStatusCode.OK)]
    [InlineData(201, HttpStatusCode.BadRequest)]
    public async Task An_edition_is_at_most_200_characters(int length, HttpStatusCode expected)
    {
        var (library, editor, itemId, _, _) = await OwnedDvdAsync();

        var response = await ChangeCurrentAsync(editor, library.Id, itemId, new { edition = new string('x', length) });

        response.StatusCode.ShouldBe(expected);
        if (expected == HttpStatusCode.BadRequest)
        {
            (await ReadJsonAsync(response)).GetProperty("code").GetString().ShouldBe("item.edition_too_long");
        }
    }

    [Fact]
    public async Task A_platform_on_a_work_that_is_not_a_game_is_refused()
    {
        var (library, editor, itemId, releaseId, _) = await OwnedDvdAsync();
        await ItemSeed.AddPlatformAsync(Db, "Super Nintendo", "SNES");

        var response = await ChangeCurrentAsync(editor, library.Id, itemId, new { platform = "SNES" });

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await ReadJsonAsync(response)).GetProperty("code").GetString().ShouldBe("item.platform_not_for_kind");
        (await ReadItemAsync(itemId)).ReleaseId.ShouldBe(releaseId);
    }

    [Fact]
    public async Task A_request_that_changes_nothing_answers_ok_and_writes_nothing()
    {
        var (library, editor, itemId, releaseId, _) = await OwnedDvdAsync();
        var before = await ReadItemAsync(itemId);

        var response = await ChangeCurrentAsync(editor, library.Id, itemId, new { format = "dvd", edition = "  " });

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await ReadJsonAsync(response)).GetProperty("releaseId").GetGuid().ShouldBe(releaseId);
        var after = await ReadItemAsync(itemId);
        after.Version.ShouldBe(before.Version);
        after.UpdatedAt.ShouldBe(before.UpdatedAt);
        await using var context = Db.CreateContext();
        (await context.AuditEvents.IgnoreQueryFilters().CountAsync(e => e.Action == "item.edition_changed" && e.LibraryId == library.Id))
            .ShouldBe(0);
        (await ItemSeed.CountReleasesAsync(Db)).ShouldBe(1);
    }

    [Fact]
    public async Task Changing_the_platform_of_a_game_finds_or_adds_the_release_on_that_platform()
    {
        var library = await CreateLibraryAsync();
        var editor = ClientFor(library, LibraryRole.Editor);
        var snes = await ItemSeed.AddPlatformAsync(Db, "Super Nintendo", "SNES");
        var n64 = await ItemSeed.AddPlatformAsync(Db, "Nintendo 64", "N64");
        var releaseId = await ItemSeed.AddReleaseAsync(Db, "Chrono Trigger", WorkKind.Game, ReleaseFormat.GameCartridge, 1995, snes);
        var itemId = await TestData.CreateItemAsync(Db, library, releaseId);

        var response = await ChangeCurrentAsync(editor, library.Id, itemId, new { platform = "N64" });

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var created = await ReadReleaseAsync((await ReadJsonAsync(response)).GetProperty("releaseId").GetGuid());
        created.PlatformId.ShouldBe(n64);
        created.Format.ShouldBe(ReleaseFormat.GameCartridge);
    }
}
