using CollectionMaxxing.Application.Common;
using CollectionMaxxing.Domain.Catalog;
using CollectionMaxxing.Domain.Catalog.Matching;
using Microsoft.EntityFrameworkCore;

namespace CollectionMaxxing.Application.Catalog;

/// <summary>
/// Finds, or adds, the release of the same work that has a given format, platform and edition. Shared by the scan commit
/// (an edited Review row) and by changing an owned item's edition. An existing sibling is used (global first, then the
/// library's own, then one added earlier in this unit of work); otherwise a release the library keeps for itself is added.
/// Saves nothing: the caller saves everything at once.
/// </summary>
public sealed class EditionReleases(IAppDbContext db, IIdGenerator ids)
{
    /// <param name="origin">The release the new one is based on: same work, and the cover it copies.</param>
    /// <param name="sessionId">The scan session that adds it, so undoing that commit can remove it again; null outside a scan.</param>
    public async Task<Guid> FindOrAddAsync(
        Release origin, ReleaseFormat format, Guid? platformId, string? edition, Guid libraryId, Guid? sessionId, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        // Global releases and this library's own, never another library's: the query filter allows every library the CALLER
        // belongs to, which is wider than the item's library. Global ones come first.
        var siblings = await db.Releases.AsNoTracking()
            .Where(r => r.WorkId == origin.WorkId && r.Format == format && r.PlatformId == platformId
                && (r.OwnerLibraryId == null || r.OwnerLibraryId == libraryId))
            .OrderBy(r => r.OwnerLibraryId != null).ThenBy(r => r.CreatedAt).ThenBy(r => r.Id)
            .ToListAsync(cancellationToken);
        if (siblings.FirstOrDefault(r => SameEdition(r.Edition, edition)) is { } found)
        {
            return found.Id;
        }

        // One an earlier read of this request added is no row until the save, but it is the release this read means too.
        var unsaved = db.Releases.Local
            .Where(r => r.WorkId == origin.WorkId && r.Format == format && r.PlatformId == platformId
                && (r.OwnerLibraryId == null || r.OwnerLibraryId == libraryId) && SameEdition(r.Edition, edition))
            .OrderBy(r => r.OwnerLibraryId != null)
            .FirstOrDefault();
        if (unsaved is not null)
        {
            return unsaved.Id;
        }

        var release = new Release
        {
            Id = ids.NewId(),
            WorkId = origin.WorkId,
            Format = format,
            PlatformId = platformId,
            Edition = string.IsNullOrWhiteSpace(edition) ? null : edition.Trim(),
            CoverAssetId = origin.CoverAssetId, // a corrected edition shows the same picture
            Source = ReleaseSource.User,
            OwnerLibraryId = libraryId,
            CreatedBySessionId = sessionId, // so undoing a scan commit can remove it again
            // The provider's cover address travels with it, so the commit's cover step fetches what the origin hasn't yet.
            ProviderPayloadsJson = origin.CoverAssetId is null ? origin.ProviderPayloadsJson : null,
            CreatedAt = now,
        };
        db.Releases.Add(release);
        return release.Id;
    }

    /// <summary>The platform row a typed platform name means, or null when none does.</summary>
    public static Guid? PlatformOf(IEnumerable<Platform> platforms, string? name)
    {
        var canonical = PlatformNames.Canonicalize(name);
        return canonical is null
            ? null
            : platforms.FirstOrDefault(p => PlatformNames.Canonicalize(p.Name) == canonical || PlatformNames.Canonicalize(p.ShortName) == canonical)?.Id;
    }

    public static string NormalEdition(string? edition) => (edition ?? string.Empty).Trim().ToUpperInvariant();

    public static bool SameEdition(string? a, string? b) => NormalEdition(a) == NormalEdition(b);
}
