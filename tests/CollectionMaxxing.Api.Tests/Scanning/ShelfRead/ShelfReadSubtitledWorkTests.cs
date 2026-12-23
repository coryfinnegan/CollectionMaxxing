using System.Collections.Concurrent;
using CollectionMaxxing.Api.Tests.Support;
using CollectionMaxxing.Application.Catalog.Providers;
using CollectionMaxxing.Application.ShelfReading;
using CollectionMaxxing.Domain.Catalog;
using CollectionMaxxing.Domain.Identifiers;
using CollectionMaxxing.Domain.Libraries;
using Microsoft.Extensions.DependencyInjection;

namespace CollectionMaxxing.Api.Tests.Scanning.ShelfRead;

// #951: a book read as "Main: Subtitle" that nothing matched is asked for under its main title, by the server's own reads and by
// the phone's identify. A fake catalogue knows the work only by its main title and subtitle.
public class ShelfReadSubtitledWorkTests(ApiFixture api) : ShelfReadTest(api)
{
    private const string Title = "Strangers: A Memoir of Marriage";

    private const string Author = "Belle Burden";

    private sealed class SubtitledCatalogue : ICatalogProvider, ISearchableCatalogProvider, ISubtitleSearchProvider
    {
        public ConcurrentQueue<string> Asked { get; } = new();

        public string Name => "subtitled";

        public bool Supports(WorkKind kind) => kind == WorkKind.Book;

        public Task<ProviderRelease?> LookupAsync(Identifier id, CancellationToken ct) => Task.FromResult<ProviderRelease?>(null);

        public Task<IReadOnlyList<ProviderRelease>> SearchAsync(CatalogQuery query, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ProviderRelease>>([]);

        public Task<IReadOnlyList<SubtitledRelease>?> SearchWithSubtitlesAsync(CatalogQuery query, CancellationToken ct)
        {
            Asked.Enqueue(query.Title);
            var work = new ProviderRelease
            {
                Provider = Name,
                ExternalId = "work/1",
                WorkKey = "work/1",
                Title = "Strangers",
                Kind = WorkKind.Book,
                Creators = [Author],
            };
            return Task.FromResult<IReadOnlyList<SubtitledRelease>?>([new SubtitledRelease(work, "A Memoir of a Marriage")]);
        }
    }

    private SubtitledCatalogue UseCatalogue()
    {
        var catalogue = new SubtitledCatalogue();
        AddServices(services => services.AddSingleton<ICatalogProvider>(catalogue));
        return catalogue;
    }

    [Fact]
    public async Task A_server_read_nothing_matched_is_found_under_its_main_title()
    {
        var catalogue = UseCatalogue();
        var library = await CreateLibraryAsync();
        using var editor = As(library, LibraryRole.Editor);
        var sessionId = await StartSessionWithoutAutoCommitAsync(editor, library.Id);
        var snap = await IdentifyShelfSnapAsync(editor, sessionId);
        Reader.Answer = _ => new ShelfReadResult([new ShelfReadItem(Title, Author, ShelfItemKind.Book)], ShelfReadStatus.Ok);

        var added = await CandidatesOfAsync(await ReadShelfAsync(editor, sessionId, snap));

        ReleaseTitle(added.Single(c => SourceOf(c) == "picture_server_model")).ShouldBe("Strangers");
        catalogue.Asked.ShouldBe(["Strangers"]);
    }

    [Fact]
    public async Task The_phones_identify_of_the_same_book_finds_it_too()
    {
        var catalogue = UseCatalogue();
        var library = await CreateLibraryAsync();
        using var editor = As(library, LibraryRole.Editor);
        var sessionId = await StartSessionWithoutAutoCommitAsync(editor, library.Id);

        var rows = await IdentifyOkAsync(editor, sessionId, Read(title: Title, creator: Author, kind: "book"));

        ReleaseTitle(rows.Single()).ShouldBe("Strangers");
        catalogue.Asked.ShouldBe(["Strangers"]);
    }
}
