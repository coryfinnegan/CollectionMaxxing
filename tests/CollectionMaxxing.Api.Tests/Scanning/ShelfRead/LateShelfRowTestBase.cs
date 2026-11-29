using System.Collections.Concurrent;
using System.Text.Json;
using CollectionMaxxing.Api.Tests.Support;
using CollectionMaxxing.Application.Catalog.Providers;
using CollectionMaxxing.Application.ShelfReading;
using CollectionMaxxing.Domain.Catalog;
using CollectionMaxxing.Domain.Catalog.Matching;
using CollectionMaxxing.Domain.Identifiers;
using CollectionMaxxing.Domain.Libraries;
using CollectionMaxxing.Domain.Scanning;
using CollectionMaxxing.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CollectionMaxxing.Api.Tests.Scanning.ShelfRead;

/// <summary>
/// A catalogue that answers each title with the release a test scripted for it. A title the test holds fails at once, as a provider that is down
/// does (the row is Pending, whatever the budget), until the test lets it go (<see cref="Release"/> or <see cref="Open"/>): no clock decides what is
/// Pending. An answer can be scripted for one kind a read is asked as (<c>whenKind</c>), for a pass that asks again as that kind.
/// </summary>
public sealed class ScriptedCatalog : ICatalogProvider, ISearchableCatalogProvider
{
    private readonly ConcurrentDictionary<(string Key, WorkKind? Kind), ProviderRelease> _answers = new();
    private readonly ConcurrentDictionary<string, bool> _held = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<(string Title, WorkKind? Kind)> _asked = [];

    public string Name => "tmdb";

    public bool Supports(WorkKind kind) => true;

    /// <summary>What a read of <paramref name="readAs"/> finds (the first match); held until <see cref="Release"/> when <paramref name="held"/>.</summary>
    public void Answer(string readAs, ProviderRelease release, bool held = false, WorkKind? whenKind = null)
    {
        _answers[(Key(readAs), whenKind)] = release;
        _held[Key(readAs)] = held;
    }

    /// <summary>A read that finds nothing at all; held until <see cref="Release"/> when <paramref name="held"/>.</summary>
    public void AnswerNothing(string readAs, bool held = false)
    {
        foreach (var key in _answers.Keys.Where(k => k.Key == Key(readAs)))
        {
            _answers.TryRemove(key, out _);
        }

        _held[Key(readAs)] = held;
    }

    /// <summary>Holds the reads of these titles: they fail until <see cref="Open"/> or <see cref="Release"/>.</summary>
    public void Hold(params string[] readAs)
    {
        foreach (var title in readAs)
        {
            _held[Key(title)] = true;
        }
    }

    /// <summary>Lets these titles answer.</summary>
    public void Open(params string[] readAs)
    {
        foreach (var title in readAs)
        {
            _held[Key(title)] = false;
        }
    }

    /// <summary>Lets every held title answer.</summary>
    public void Release()
    {
        foreach (var key in _held.Keys)
        {
            _held[key] = false;
        }
    }

    /// <summary>What the app asked for, in order: the title and the kind it was asked as.</summary>
    public IReadOnlyList<(string Title, WorkKind? Kind)> Asked => [.. _asked];

    private static string Key(string title) => TitleNormalizer.Normalize(title);

    public Task<ProviderRelease?> LookupAsync(Identifier id, CancellationToken ct) => Task.FromResult<ProviderRelease?>(null);

    public Task<IReadOnlyList<ProviderRelease>> SearchAsync(CatalogQuery query, CancellationToken ct)
    {
        var key = Key(query.Title);
        _asked.Enqueue((key, query.Kind));
        if (_held.TryGetValue(key, out var held) && held)
        {
            throw new HttpRequestException("The provider is down (held by the test).");
        }

        IReadOnlyList<ProviderRelease> found =
            _answers.TryGetValue((key, query.Kind), out var ofKind) ? [ofKind]
            : _answers.TryGetValue((key, null), out var release) ? [release]
            : [];
        return Task.FromResult(found);
    }
}

/// <summary>The shared arrangement of the late-row tests: a scripted catalogue that outlasts identify's budget, and helpers to read the rows and run the job.</summary>
public abstract class LateShelfRowTestBase : ShelfReadTest
{
    protected LateShelfRowTestBase(ApiFixture api)
        : base(api)
    {
        Options.ResolveBudget = TimeSpan.FromSeconds(30); // what is held fails at once; nothing waits for a clock
        AddServices(services =>
        {
            services.RemoveAll<ICatalogProvider>();
            services.AddSingleton<ICatalogProvider>(Catalog);
        });
    }

    protected ScriptedCatalog Catalog { get; } = new();

    protected static ProviderRelease Film(string title, string id) => new()
    {
        Provider = "tmdb",
        ExternalId = id,
        Title = title,
        Kind = WorkKind.Film,
        Format = ReleaseFormat.Vhs,
        Year = 1995,
    };

    protected static ProviderRelease Book(string title, string id) => new()
    {
        Provider = "tmdb",
        ExternalId = id,
        Title = title,
        Kind = WorkKind.Book,
        Format = ReleaseFormat.Paperback,
        Year = 2001,
    };

    protected static ShelfReadResult Found(params (string Title, ShelfItemKind Kind)[] items) =>
        new([.. items.Select(item => new ShelfReadItem(item.Title, string.Empty, item.Kind))], ShelfReadStatus.Ok);

    protected static Dictionary<string, object?> Boxed(Dictionary<string, object?> read, double x)
    {
        read["box"] = new { x, y = 0.1, width = 0.05, height = 0.8 };
        return read;
    }

    protected static Dictionary<string, object?> ModelRead(string title, double x)
    {
        var read = Boxed(Read(title: title), x);
        read["unconfirmed"] = true;
        return read;
    }

    protected async Task<(HttpClient Editor, Guid SessionId)> ArrangeAsync()
    {
        var library = await CreateLibraryAsync();
        var editor = As(library, LibraryRole.Editor);
        return (editor, await StartSessionWithoutAutoCommitAsync(editor, library.Id));
    }

    protected async Task<List<ScanCandidate>> RowsAsync(Guid sessionId)
    {
        await using var context = Db.CreateContext();
        return await context.ScanCandidates.IgnoreQueryFilters().AsNoTracking().Where(c => c.SessionId == sessionId).OrderBy(c => c.Seq).ToListAsync();
    }

    /// <summary>Runs every resolve job that is due, one at a time.</summary>
    protected async Task RunJobsAsync()
    {
        for (var i = 0; i < 100; i++)
        {
            using var scope = Factory.Services.CreateScope();
            if (!await scope.ServiceProvider.GetRequiredService<JobRunner>().RunNextAsync("test-worker", CancellationToken.None))
            {
                return;
            }
        }
    }

    protected static List<(string Provider, string Outcome)> StepsOf(ScanCandidate row)
    {
        using var json = JsonDocument.Parse(row.TraceJson ?? "{}");
        return json.RootElement.TryGetProperty("steps", out var steps)
            ? [.. steps.EnumerateArray().Select(s => (s.GetProperty("provider").GetString()!, s.GetProperty("outcome").GetString()!))]
            : [];
    }

    /// <summary>The step that skipped the row (repeat, place, server_read), or null when it stands.</summary>
    protected static string? SkippedBy(ScanCandidate row) =>
        row.Decision == CandidateDecision.Rejected ? StepsOf(row).Where(s => s.Outcome == "skipped").Select(s => s.Provider).FirstOrDefault() : null;

    protected static string? ReasonOf(ScanCandidate row) => StepsOf(row).Where(s => s.Provider == "shelf_settle").Select(s => s.Outcome).FirstOrDefault();

    protected static ScanCandidate ReadAs(List<ScanCandidate> rows, string readAs) => rows.Single(r => r.VisibleText == readAs);

    /// <summary>The release a row shows first, as a key (its title, folded, and its year); null when it shows none.</summary>
    protected static (string Title, int? Year)? ReleaseOf(ScanCandidate row)
    {
        using var json = JsonDocument.Parse(row.AlternativesJson ?? "[]");
        return json.RootElement.EnumerateArray().FirstOrDefault() is { ValueKind: JsonValueKind.Object } best
            ? (TitleNormalizer.Normalize(best.GetProperty("title").GetString()), best.TryGetProperty("year", out var year) && year.ValueKind == JsonValueKind.Number ? year.GetInt32() : null)
            : null;
    }

    /// <summary>
    /// The invariant of a settled snap: every release the server read is stood for by as many rows as the server read it, whichever row stands (its own server
    /// row, or a phone row it was folded into), unless a person set one of them aside (a rejection that is not the server's skip). <paramref name="copies"/>
    /// is how many more standing rows of each release the test arranged as copies of it (a second spine of the same release, apart): exact, never "at least".
    /// <paramref name="pairings"/> are the stand-ins the rule chose by sameness of item rather than by release (a Vision row that is the same item as the
    /// server's read of another release): the phone row (its read text) counts for that release, once, when it stands.
    /// </summary>
    protected static void AssertEveryServerReadIsStoodFor(List<ScanCandidate> rows, int copies = 0, params (string ReleaseTitle, string PhoneText)[] pairings)
    {
        foreach (var read in rows.Where(r => r.Source == CandidateSource.PictureServerModel && ReleaseOf(r) is not null).GroupBy(r => ReleaseOf(r)!.Value))
        {
            var ofThatRelease = rows.Where(r => ReleaseOf(r) == read.Key).ToList();
            if (ofThatRelease.Any(r => r.Decision == CandidateDecision.Rejected && SkippedBy(r) is null))
            {
                continue; // the person set a row aside
            }

            var stand = ofThatRelease.Count(r => SkippedBy(r) is null || SkippedBy(r) is not ("repeat" or "place" or "server_read" or "fragment" or "unfound_spine"));
            stand += pairings.Where(p => TitleNormalizer.Normalize(p.ReleaseTitle) == read.Key.Title)
                .Count(p => rows.Any(r => r.Source != CandidateSource.PictureServerModel && r.VisibleText == p.PhoneText && SkippedBy(r) is null && ReleaseOf(r) != read.Key));
            stand.ShouldBe(read.Count() + copies, $"the server read {read.Key.Title} {read.Count()} time(s): each is stood for by one row ({string.Join(", ", ofThatRelease.Select(r => $"{r.Source}:{r.VisibleText}:{SkippedBy(r)}"))})");
        }
    }
}
