namespace CollectionMaxxing.Application.Catalog.Providers;

/// <summary>One work of a title search that also tells each work's subtitle, apart from its title.</summary>
public sealed record SubtitledRelease(ProviderRelease Release, string? Subtitle);

/// <summary>
/// A provider whose title search can also say each work's subtitle. An optional extra search, never part of
/// <see cref="ICatalogProvider.SearchAsync"/>: for a book read as "Main: Subtitle" that nothing matched, the resolver asks
/// for the works of the main title.
/// </summary>
public interface ISubtitleSearchProvider : ICatalogProvider
{
    /// <summary>
    /// The works titled like <paramref name="query"/>'s title by its creator, with their subtitles. The call is sent once, and
    /// null means the provider did not answer (a failure, a refused call); that is not added to the failure report.
    /// </summary>
    Task<IReadOnlyList<SubtitledRelease>?> SearchWithSubtitlesAsync(CatalogQuery query, CancellationToken ct);
}
