using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CollectionMaxxing.Application.Catalog;
using CollectionMaxxing.Application.Catalog.Providers;
using CollectionMaxxing.Application.Evals;
using CollectionMaxxing.Application.Scanning;
using CollectionMaxxing.Application.Scanning.Identify;
using CollectionMaxxing.Domain.Catalog;
using CollectionMaxxing.Domain.Catalog.Matching;
using CollectionMaxxing.Domain.Scanning;
using CollectionMaxxing.Infrastructure.Providers.GoogleBooks;
using CollectionMaxxing.Infrastructure.Providers.OpenLibrary;
using CollectionMaxxing.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using WireMock;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Types;
using WireMock.Util;
using Xunit;

namespace CollectionMaxxing.Infrastructure.Tests.Providers;

/// <summary>
/// #951. A work is often titled without its subtitle ("Strangers"), so a read of "Strangers: A Memoir of Marriage" does
/// not find it in Open Library. When no release of a book read is matched, the resolver asks for the works of the main
/// title and adds those whose subtitle agrees with the read's. Both book providers, the real resolver and scorer.
/// </summary>
public class OpenLibraryMainTitleTests(PostgresFixture db) : DatabaseTest(db)
{
    private const string Read = "Strangers: A Memoir of Marriage";

    private const string Author = "Belle Burden";

    private const string Sapiens = "Sapiens: A Brief History of Humankind";

    private const string Harari = "Yuval Noah Harari";

    private const string Sarah = "Sarah J. Maas";

    private const string FirstFields = "key,title,author_name,first_publish_year,isbn,cover_i,publisher";

    private sealed record Doc(string Id, string Title, string? Subtitle = null, string By = Author);

    private static readonly Doc Spanish = new("OL3W", "Extraños / Strangers. a Memoir of Marriage");

    private static readonly Doc Plain = new("OL1W", "Strangers");

    private static readonly Doc Subtitled = new("OL2W", "Strangers", "A Memoir of a Marriage");

    private sealed class EmptyCatalogue : ILocalCatalogSearch
    {
        public Task<IReadOnlyList<LocalHit>> FindAsync(LocalSearch search, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<LocalHit>>([]);
    }

    private sealed class FixedScoring : IOptionsMonitor<ScoringOptions>
    {
        public ScoringOptions CurrentValue { get; } = new();

        public ScoringOptions Get(string? name) => CurrentValue;

        public IDisposable? OnChange(Action<ScoringOptions, string?> listener) => null;
    }

    // An attempt is given time to finish: these tests are about which searches are made, not about retries.
    private ProviderHost Host() => ProviderHost.Create(Db, settings: new() { ["Providers:Resilience:AttemptTimeout"] = "00:01:00" });

    private static string Docs(params Doc[] docs) => JsonSerializer.Serialize(new
    {
        docs = docs.Select(d => new { key = "/works/" + d.Id, title = d.Title, subtitle = d.Subtitle, author_name = new[] { d.By } }),
    });

    private static string Volumes(params Doc[] docs) => JsonSerializer.Serialize(new
    {
        totalItems = docs.Length,
        items = docs.Select(d => new { id = d.Id, volumeInfo = new { title = d.Title, subtitle = d.Subtitle, authors = new[] { d.By } } }),
    });

    private static Dictionary<string, string> QueryOf(string url) =>
        new Uri(url).Query.TrimStart('?').Split('&').Select(p => p.Split('=', 2))
            .ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]), StringComparer.Ordinal);

    private static bool AsksSubtitles(string url) => QueryOf(url).GetValueOrDefault("fields")?.EndsWith(",subtitle", StringComparison.Ordinal) == true;

    /// <summary>
    /// Open Library: <paramref name="first"/> answers its ordinary searches by their <c>title</c> (or <c>q</c>), and
    /// <paramref name="works"/> the search that asks for subtitles.
    /// </summary>
    private static void OpenLibrary(
        ProviderHost host, Func<string, string> first, Func<string, string>? works = null, int worksStatus = 200, TimeSpan? worksDelay = null)
    {
        Stub(false, first, 200, null);
        Stub(true, works ?? (_ => Docs()), worksStatus, worksDelay);

        void Stub(bool subtitles, Func<string, string> answer, int status, TimeSpan? delay)
        {
            var response = Response.Create().WithCallback(request =>
            {
                var query = QueryOf(request.Url);
                var message = new ResponseMessage
                {
                    StatusCode = status,
                    BodyData = new BodyData
                    {
                        BodyAsString = answer(query.GetValueOrDefault("title") ?? query["q"]),
                        DetectedBodyType = BodyType.String,
                    },
                };
                message.AddHeader("Content-Type", "application/json");
                return message;
            });
            if (delay is { } wait)
            {
                response = response.WithDelay(wait);
            }

            host.Server.Given(Request.Create().WithPath("/search.json").UsingGet().WithUrl(url => AsksSubtitles(url) == subtitles))
                .RespondWith(response);
        }
    }

    private static void GoogleBooks(ProviderHost host, string body, int status = 200) =>
        host.Server.Given(Request.Create().WithPath("/books/v1/volumes").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(status).WithHeader("Content-Type", "application/json").WithBody(body));

    private static IdentifyGrounding Grounding(ProviderHost host) => new(
        new TextSearchResolver(
            null!, new EmptyCatalogue(), [host.Get<OpenLibraryProvider>(), host.Get<GoogleBooksProvider>()], new ScanningOptions(),
            NullLogger<TextSearchResolver>.Instance),
        new FixedScoring());

    private static Task<BarcodeResolution> GroundAsync(
        ProviderHost host, string title, string? creator, ScoringProfileKind profile = ScoringProfileKind.Cover,
        WorkKind kind = WorkKind.Book, TimeSpan? budget = null)
    {
        var facts = ReadSanitizer.Sanitize(new ReadFacts(title, null, creator, null, null, kind, null, null, null));
        return Grounding(host).GroundAsync(facts, profile, budget ?? TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
    }

    private static List<string> Offered(BarcodeResolution answer) => [.. answer.Options.Select(o => o.Provider!.ExternalId)];

    private static List<string> Urls(ProviderHost host) =>
        [.. host.Server.LogEntries.Where(e => e.RequestMessage!.Path == "/search.json").OrderBy(e => e.RequestMessage!.DateTime)
            .Select(e => e.RequestMessage!.Url)];

    private static List<string> WorksSearches(ProviderHost host) => [.. Urls(host).Where(AsksSubtitles).Select(u => QueryOf(u)["title"])];

    private static string StrangersFirst(string terms) => terms == Read ? Docs(Spanish) : Docs();

    private static string StrangersWorks(string terms) => terms == "Strangers" ? Docs(Plain, Subtitled, Spanish) : Docs();

    [Theory]
    [InlineData(ScoringProfileKind.Cover)]
    [InlineData(ScoringProfileKind.ShelfSpine)]
    public async Task A_read_google_books_matches_asks_nothing_more(ScoringProfileKind profile)
    {
        using var host = Host();
        OpenLibrary(host, StrangersFirst, StrangersWorks);
        GoogleBooks(host, Volumes(new Doc("g1", "Strangers", "A Memoir of Marriage")));

        var answer = await GroundAsync(host, Read, Author, profile);

        answer.Verdict.ShouldBe(ResolutionVerdict.Matched);
        Offered(answer).ShouldBe(["g1", "OL3W"]);
        WorksSearches(host).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(ScoringProfileKind.Cover)]
    [InlineData(ScoringProfileKind.ShelfSpine)]
    public async Task Without_google_books_the_english_work_with_the_subtitle_is_offered_first(ScoringProfileKind profile)
    {
        using var host = Host();
        OpenLibrary(host, StrangersFirst, StrangersWorks);
        GoogleBooks(host, Volumes());

        var answer = await GroundAsync(host, Read, Author, profile);

        Offered(answer).ShouldBe(["OL2W", "OL3W"]); // the work with no subtitle is not added
        answer.Options[0].Provider!.Title.ShouldBe("Strangers");
        WorksSearches(host).ShouldBe(["Strangers"]);
    }

    [Fact]
    public async Task The_first_searches_are_sent_as_before()
    {
        using var host = Host();
        OpenLibrary(host, StrangersFirst, StrangersWorks);
        GoogleBooks(host, Volumes());

        await GroundAsync(host, Read, Author);

        var queries = Urls(host).Select(u => new Uri(u).Query).ToList();
        queries[0].ShouldBe($"?title=Strangers%3A%20A%20Memoir%20of%20Marriage&author=Belle%20Burden&limit=10&fields={FirstFields}");
        queries.Count(q => q.EndsWith(",subtitle", StringComparison.Ordinal)).ShouldBe(1);
        queries[^1].ShouldBe($"?title=Strangers&author=Belle%20Burden&limit=10&fields={FirstFields},subtitle");
    }

    [Fact]
    public async Task Sapiens_that_google_books_matches_asks_nothing_more()
    {
        using var host = Host();
        OpenLibrary(host, _ => Docs(), _ => Docs(new Doc("OL20W", "Sapiens", "A Brief History of Humankind", Harari)));
        GoogleBooks(host, Volumes(new Doc("g2", "Sapiens", "A Brief History of Humankind", Harari)));

        var answer = await GroundAsync(host, Sapiens, Harari);

        answer.Verdict.ShouldBe(ResolutionVerdict.Matched);
        Offered(answer).ShouldBe(["g2"]);
        WorksSearches(host).ShouldBeEmpty();
    }

    [Fact]
    public async Task Sapiens_without_google_books_is_found_under_its_main_title()
    {
        using var host = Host();
        OpenLibrary(host, _ => Docs(), _ => Docs(new Doc("OL20W", "Sapiens", "A Brief History of Humankind", Harari)));
        GoogleBooks(host, Volumes());

        var answer = await GroundAsync(host, Sapiens, Harari);

        answer.Verdict.ShouldBe(ResolutionVerdict.Matched);
        Offered(answer).ShouldBe(["OL20W"]);
        answer.Options[0].Provider!.Title.ShouldBe("Sapiens");
    }

    [Theory]
    [InlineData("Mistborn: The Final Empire", "The Final Empire", "Mistborn", "Brandon Sanderson")]
    [InlineData("Red Rising: Golden Son", "Golden Son", "Red Rising", "Pierce Brown")]
    [InlineData("Percy Jackson: The Lightning Thief", "The Lightning Thief", "Percy Jackson", "Rick Riordan")]
    public async Task A_series_name_work_neither_stops_the_ladder_nor_joins_the_offer(
        string read, string book, string series, string author)
    {
        using var host = Host();
        OpenLibrary(
            host,
            terms => terms == book ? Docs(new Doc("OL30W", book, By: author)) : Docs(),
            _ => Docs(new Doc("OL31W", series, By: author)));
        GoogleBooks(host, Volumes());

        var answer = await GroundAsync(host, read, author, ScoringProfileKind.ShelfSpine);

        answer.Verdict.ShouldBe(ResolutionVerdict.Ambiguous); // a title that is only the part after the colon is never matched alone
        Offered(answer).ShouldBe(["OL30W"]);
        WorksSearches(host).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("Mistborn: The Final Empire", "The Final Empire", "Mistborn", "Brandon Sanderson")]
    [InlineData("Red Rising: Golden Son", "Golden Son", "Red Rising", "Pierce Brown")]
    [InlineData("Percy Jackson: The Lightning Thief", "The Lightning Thief", "Percy Jackson", "Rick Riordan")]
    public async Task A_series_read_google_books_matches_stays_matched(string read, string book, string series, string author)
    {
        using var host = Host();
        OpenLibrary(
            host,
            terms => terms == book ? Docs(new Doc("OL30W", book, By: author)) : Docs(),
            _ => Docs(new Doc("OL31W", series, By: author)));
        GoogleBooks(host, Volumes(new Doc("g3", series, book, author)));

        var answer = await GroundAsync(host, read, author, ScoringProfileKind.ShelfSpine);

        answer.Verdict.ShouldBe(ResolutionVerdict.Matched);
        Offered(answer).ShouldBe(["g3", "OL30W"]);
        WorksSearches(host).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("Crescent City House of Sky and Breath")]
    [InlineData("House of Sky and Breath")]
    public async Task A_work_titled_with_the_whole_read_or_what_follows_the_colon_asks_nothing_more(string title)
    {
        using var host = Host();
        const string read = "Crescent City: House of Sky and Breath";
        OpenLibrary(
            host,
            terms => terms == read ? Docs(new Doc("OL14W", title, By: Sarah)) : Docs(),
            _ => Docs(new Doc("OL11W", "Crescent City", By: Sarah)));
        GoogleBooks(host, Volumes());

        var answer = await GroundAsync(host, read, Sarah, ScoringProfileKind.ShelfSpine);

        Offered(answer).ShouldBe(["OL14W"]);
        WorksSearches(host).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("Saga", "Book A")]
    [InlineData("Saga", null)]
    [InlineData("Saga", "A Novel of the North")]
    [InlineData("Another Saga", "Book B")]
    public async Task A_work_whose_subtitle_or_main_title_disagrees_is_not_added(string title, string? subtitle)
    {
        using var host = Host();
        OpenLibrary(host, _ => Docs(), _ => Docs(new Doc("OL40W", title, subtitle)));
        GoogleBooks(host, Volumes());

        var answer = await GroundAsync(host, "Saga: Book B", Author);

        answer.Verdict.ShouldBe(ResolutionVerdict.NotFound);
        answer.Options.ShouldBeEmpty();
        WorksSearches(host).ShouldBe(["Saga"]);
    }

    [Theory]
    [InlineData("Saga: Book B", "Book B")]
    [InlineData("Saga: A Tale of the North", "A Tale of the North and Its People")] // the work says more than the read
    [InlineData("Saga: A Tale of the North and Its People", "A Tale of the North")] // the read says more than the work
    public async Task A_work_whose_subtitle_agrees_with_the_reads_is_added(string read, string subtitle)
    {
        using var host = Host();
        OpenLibrary(host, _ => Docs(), _ => Docs(new Doc("OL40W", "Saga", subtitle)));
        GoogleBooks(host, Volumes());

        var answer = await GroundAsync(host, read, Author);

        Offered(answer).ShouldBe(["OL40W"]);
    }

    [Fact]
    public async Task The_main_title_is_what_stands_before_the_first_colon()
    {
        using var host = Host();
        OpenLibrary(host, _ => Docs());
        GoogleBooks(host, Volumes());

        await GroundAsync(host, "Saga: Book B: The Return", Author);

        WorksSearches(host).ShouldBe(["Saga"]);
    }

    [Theory]
    [InlineData(Read, null, WorkKind.Book)]
    [InlineData(Read, Author, WorkKind.Film)]
    [InlineData("Strangers A Memoir of Marriage", Author, WorkKind.Book)]
    [InlineData("Strangers:", Author, WorkKind.Book)]
    [InlineData(": A Memoir of Marriage", Author, WorkKind.Book)]
    public async Task A_read_that_is_not_a_book_with_an_author_and_a_subtitle_asks_nothing_more(string read, string? creator, WorkKind kind)
    {
        using var host = Host();
        OpenLibrary(host, _ => Docs(), StrangersWorks);
        GoogleBooks(host, Volumes());

        await GroundAsync(host, read, creator, kind: kind);

        WorksSearches(host).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_read_of_the_main_title_alone_never_gets_the_subtitle_searchs_answer()
    {
        using var host = Host();
        OpenLibrary(host, terms => terms == "Strangers" ? Docs(Plain) : Docs(), _ => Docs(Subtitled));
        GoogleBooks(host, Volumes());
        await GroundAsync(host, Read, Author);

        var results = await host.Get<OpenLibraryProvider>().SearchAsync(
            new CatalogQuery { Title = "Strangers", Creator = Author }, TestContext.Current.CancellationToken);

        results.Select(r => r.ExternalId).ShouldBe(["OL1W"]);
        Urls(host).Count(u => QueryOf(u).GetValueOrDefault("title") == "Strangers").ShouldBe(2);
    }

    [Theory]
    [InlineData(500)]
    [InlineData(429)]
    public async Task A_failed_subtitle_search_leaves_the_answer_as_it_was(int status)
    {
        using var host = Host();
        OpenLibrary(host, StrangersFirst, StrangersWorks, worksStatus: status);
        GoogleBooks(host, Volumes());
        using var report = ProviderCalls.Observe();

        var answer = await GroundAsync(host, Read, Author);

        answer.Verdict.ShouldBe(ResolutionVerdict.Ambiguous);
        Offered(answer).ShouldBe(["OL3W"]);
        report.Failed.ShouldBeFalse();
        WorksSearches(host).Count.ShouldBe(1); // sent once, never retried
    }

    [Fact]
    public async Task A_subtitle_search_cut_off_after_an_empty_first_answer_leaves_the_read_not_found()
    {
        using var host = Host();
        OpenLibrary(host, _ => Docs(), StrangersWorks, worksDelay: TimeSpan.FromSeconds(30));
        GoogleBooks(host, Volumes());

        var answer = await GroundAsync(host, Read, Author, budget: TimeSpan.FromSeconds(5));

        answer.Verdict.ShouldBe(ResolutionVerdict.NotFound);
        answer.Options.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_read_left_pending_by_a_provider_that_failed_stays_pending()
    {
        using var host = Host();
        OpenLibrary(host, _ => Docs(), StrangersWorks);
        GoogleBooks(host, "{}", status: 500);

        var answer = await GroundAsync(host, Read, Author);

        answer.Verdict.ShouldBe(ResolutionVerdict.Pending);
        WorksSearches(host).ShouldBeEmpty();
    }

    [Fact]
    public async Task An_eval_recording_holds_both_searches_and_replays_them_with_no_call()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = Host();
        OpenLibrary(host, StrangersFirst, StrangersWorks);
        GoogleBooks(host, Volumes());
        var first = new EvalAnswerRecording("run1", new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero), EvalRecordingOrigin.PhoneRun);
        using (first.Begin())
        {
            await GroundAsync(host, Read, Author);
        }

        // The first search keeps the key it has always had, so answers recorded before this change still replay.
        var firstKey = "search:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            "title|strangers: a memoir of marriage|belle burden|10"))).ToLowerInvariant();
        first.Answers().Select(a => a.Key).ShouldContain(firstKey);

        host.Server.ResetLogEntries();
        await using (var context = Db.CreateContext())
        {
            await context.ProviderCache.ExecuteDeleteAsync(ct);
        }

        var replay = new EvalAnswerRecording("run1", first.ReadAt, EvalRecordingOrigin.Replay, first.Answers());
        using (replay.Begin())
        {
            Offered(await GroundAsync(host, Read, Author)).ShouldBe(["OL2W", "OL3W"]);
        }

        host.Server.LogEntries.ShouldBeEmpty();
    }
}
