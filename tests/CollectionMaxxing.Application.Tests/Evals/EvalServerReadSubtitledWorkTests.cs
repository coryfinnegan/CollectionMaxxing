using CollectionMaxxing.Application.Catalog.Providers;
using CollectionMaxxing.Application.Evals;
using CollectionMaxxing.Application.GameSerials;
using CollectionMaxxing.Application.Scanning;
using CollectionMaxxing.Application.Scanning.Identify;
using CollectionMaxxing.Application.ShelfReading;
using CollectionMaxxing.Domain.Catalog;
using CollectionMaxxing.Domain.Identifiers;
using CollectionMaxxing.Domain.Scanning;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static CollectionMaxxing.Application.Tests.Scanning.Identify.TrimmedRetryHarness;

namespace CollectionMaxxing.Application.Tests.Evals;

// #951: the eval grounds a read as the live paths do, so a book nothing matched is asked for under its main title.
public class EvalServerReadSubtitledWorkTests
{
    private const string Title = "Strangers: A Memoir of Marriage";

    private const string Author = "Belle Burden";

    private sealed class NoSerials : IGameSerialLookup
    {
        public IReadOnlyList<GameSerialMatch> Find(string? code, string? platform = null) => [];
    }

    private sealed class SubtitledCatalogue : ICatalogProvider, ISubtitleSearchProvider
    {
        public string Name => "openlibrary";

        public bool Supports(WorkKind kind) => kind == WorkKind.Book;

        public Task<ProviderRelease?> LookupAsync(Identifier id, CancellationToken ct) => Task.FromResult<ProviderRelease?>(null);

        public Task<IReadOnlyList<ProviderRelease>> SearchAsync(CatalogQuery query, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ProviderRelease>>([]);

        public Task<IReadOnlyList<SubtitledRelease>?> SearchWithSubtitlesAsync(CatalogQuery query, CancellationToken ct)
        {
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

    private sealed class Reader : IServerReadings
    {
        public bool IsConfigured => true;

        public string ReaderLabel => "model example, prompt hash 000000000000";

        public Task<ServerReading?> ReadAsync(string photoId, bool cachedOnly, CancellationToken cancellationToken) =>
            Task.FromResult<ServerReading?>(new ServerReading(
                new ShelfReadResult([new ShelfReadItem(Title, Author, ShelfItemKind.Book)], ShelfReadStatus.Ok), 10));
    }

    [Fact]
    public async Task A_server_read_nothing_matched_is_found_under_its_main_title()
    {
        var scanning = new ScanningOptions { JobResolveBudget = TimeSpan.FromSeconds(30) };
        var resolver = new TextSearchResolver(null!, new Catalogue(), [new SubtitledCatalogue()], scanning, NullLogger<TextSearchResolver>.Instance);
        var grounder = new EvalGrounder(
            new IdentifyGrounding(resolver, new FixedScoring()), null!, scanning,
            Options.Create(new EvalsOptions { GroundingParallelism = 1 }), new NoSerials(), TimeProvider.System);
        var scoring = new EvalRunScoring(
            new StubGoldenSet(), null!, grounder, Options.Create(new EvalsOptions()), new FixedScoring(), NullLogger<EvalRunScoring>.Instance,
            new Reader());
        var phone = new EvalPhotoInput("p1", ScanEngine.AppleModel, EvalOutcome.Ok, null, [], 0, 1000, null, ThermalState.Nominal);

        var rows = await scoring.GroundPhotoAsync([phone], new EvalGroundingMemo(), CancellationToken.None, ServerReadMode.Read);

        rows.Single(r => r.Engine == ServerEngines.Model).Items.Single().Candidates[0].Title.ShouldBe("Strangers");
    }
}
