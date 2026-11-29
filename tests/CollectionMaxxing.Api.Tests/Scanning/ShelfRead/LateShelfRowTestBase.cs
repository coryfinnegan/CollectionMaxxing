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
/// A catalogue that answers each title with the release a test scripted for it, and holds the titles it is told to hold until the test lets
/// them go: a held ask outlasts identify's budget (the row is Pending) and the resolve job asks again after the gate is open.
/// </summary>
public sealed class ScriptedCatalog : ICatalogProvider, ISearchableCatalogProvider
{
    private readonly ConcurrentDictionary<string, ProviderRelease> _answers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _held = new(StringComparer.Ordinal);
    private readonly ConcurrentBag<string> _unmatched = [];
    private TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public string Name => "tmdb";

    public bool Supports(WorkKind kind) => true;

    /// <summary>What a read of <paramref name="readAs"/> finds (the first match); held until <see cref="Release"/> when <paramref name="held"/>.</summary>
    public void Answer(string readAs, ProviderRelease release, bool held = false)
    {
        _answers[Key(readAs)] = release;
        _held[Key(readAs)] = held;
    }

    /// <summary>A read that finds nothing at all; held until <see cref="Release"/> when <paramref name="held"/>.</summary>
    public void AnswerNothing(string readAs, bool held = false)
    {
        _answers.TryRemove(Key(readAs), out _);
        _held[Key(readAs)] = held;
    }

    /// <summary>The titles the app asked for that the test scripted no answer for.</summary>
    public IReadOnlyCollection<string> Unmatched => [.. _unmatched.Distinct()];

    /// <summary>Closes the gate again: reads answered as held wait for the next <see cref="Release"/>.</summary>
    public void Hold() => _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Release() => _gate.TrySetResult();

    private static string Key(string title) => TitleNormalizer.Normalize(title);

    public Task<ProviderRelease?> LookupAsync(Identifier id, CancellationToken ct) => Task.FromResult<ProviderRelease?>(null);

    public async Task<IReadOnlyList<ProviderRelease>> SearchAsync(CatalogQuery query, CancellationToken ct)
    {
        var key = Key(query.Title);
        if (_held.TryGetValue(key, out var held) && held)
        {
            await _gate.Task.WaitAsync(ct);
        }

        if (_answers.TryGetValue(key, out var release))
        {
            return [release];
        }

        if (!_held.ContainsKey(key))
        {
            _unmatched.Add(query.Title);
        }

        return [];
    }
}

/// <summary>The shared arrangement of the late-row tests: a scripted catalogue that outlasts identify's budget, and helpers to read the rows and run the job.</summary>
public abstract class LateShelfRowTestBase : ShelfReadTest
{
    protected LateShelfRowTestBase(ApiFixture api)
        : base(api)
    {
        Options.ResolveBudget = TimeSpan.FromMilliseconds(300); // the catalogue outlasts it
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
}
