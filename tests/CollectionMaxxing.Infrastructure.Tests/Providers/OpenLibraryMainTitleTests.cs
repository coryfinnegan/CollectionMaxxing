using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CollectionMaxxing.Application.Catalog.Providers;
using CollectionMaxxing.Application.Evals;
using CollectionMaxxing.Domain.Catalog;
using CollectionMaxxing.Domain.Catalog.Matching;
using CollectionMaxxing.Infrastructure.Providers.OpenLibrary;
using CollectionMaxxing.TestSupport;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using WireMock;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Types;
using WireMock.Util;
using Xunit;

namespace CollectionMaxxing.Infrastructure.Tests.Providers;

/// <summary>
/// #951. Open Library's <c>title=</c> wants the work's own title, and a work is often titled without its subtitle
/// ("Strangers"), so a read of "Strangers: A Memoir of Marriage" found only an edition titled with the whole of it. When
/// the first answer holds no work of exactly the read's title, the main title is asked for too.
/// </summary>
public class OpenLibraryMainTitleTests(PostgresFixture db) : DatabaseTest(db)
{
    private const string Read = "Strangers: A Memoir of Marriage";

    private const string Author = "Belle Burden";

    private const string FirstFields = "key,title,author_name,first_publish_year,isbn,cover_i,publisher";

    private sealed record Doc(string Id, string Title, string? Subtitle = null, string By = Author);

    private static readonly Doc Spanish = new("OL3W", "Extraños / Strangers. a Memoir of Marriage");

    private static readonly Doc Plain = new("OL1W", "Strangers");

    private static readonly Doc Subtitled = new("OL2W", "Strangers", "A Memoir of a Marriage");

    private const string Sarah = "Sarah J. Maas";

    private static readonly Doc Boxed =
        new("OL10W", "Crescent City", "House of Earth and Blood / House of Sky and Breath", Sarah);

    private static readonly Doc Series = new("OL11W", "Crescent city", By: Sarah);

    private static readonly Doc EarthAndBlood = new("OL12W", "Crescent City", "House of Earth and Blood", Sarah);

    private static CatalogQuery Strangers => new() { Title = Read, Creator = Author, Kind = WorkKind.Book };

    private static string Docs(params Doc[] docs) => JsonSerializer.Serialize(new
    {
        docs = docs.Select(d => new { key = "/works/" + d.Id, title = d.Title, subtitle = d.Subtitle, author_name = new[] { d.By } }),
    });

    /// <summary>Answers a search by its <c>title</c> (or <c>q</c>) parameter; anything not listed finds nothing.</summary>
    private static void Stub(ProviderHost host, Func<string, string> answer, Func<string, int>? status = null, Action<string>? seen = null) =>
        host.Server.Given(Request.Create().WithPath("/search.json").UsingGet()).RespondWith(Response.Create().WithCallback(request =>
        {
            var query = QueryOf(request.Url);
            var terms = query.GetValueOrDefault("title") ?? query["q"];
            seen?.Invoke(terms);
            var message = new ResponseMessage
            {
                StatusCode = status?.Invoke(terms) ?? 200,
                BodyData = new BodyData { BodyAsString = answer(terms), DetectedBodyType = BodyType.String },
            };
            message.AddHeader("Content-Type", "application/json");
            return message;
        }));

    private static Dictionary<string, string> QueryOf(string url) =>
        new Uri(url).Query.TrimStart('?').Split('&').Select(p => p.Split('=', 2))
            .ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]), StringComparer.Ordinal);

    private static void StubStrangers(ProviderHost host) =>
        Stub(host, terms => terms switch
        {
            Read => Docs(Spanish),
            "Strangers" => Docs(Plain, Subtitled, Spanish),
            _ => Docs(),
        });

    private static Task<IReadOnlyList<ProviderRelease>> SearchAsync(ProviderHost host, CatalogQuery query) =>
        host.Get<OpenLibraryProvider>().SearchAsync(query, TestContext.Current.CancellationToken);

    private static List<string> Urls(ProviderHost host) =>
        [.. host.Server.LogEntries.OrderBy(e => e.RequestMessage!.DateTime).Select(e => new Uri(e.RequestMessage!.Url).Query)];

    private static MatchResult Rank(CatalogQuery query, IReadOnlyList<ProviderRelease> releases) =>
        MatchScorer.Evaluate(
            new ReadItem { Title = query.Title, Creator = query.Creator, Kind = WorkKind.Book },
            [.. releases.Select(r => r.ToCandidate())],
            new ScoringOptions().Profile(ScoringProfileKind.ShelfSpine));

    [Fact]
    public async Task A_subtitled_read_also_searches_the_main_title_with_the_author_and_asks_for_subtitles()
    {
        using var host = ProviderHost.Create(Db);
        StubStrangers(host);

        await SearchAsync(host, Strangers);

        Urls(host).ShouldBe(
            [
                $"?title=Strangers%3A%20A%20Memoir%20of%20Marriage&author=Belle%20Burden&limit=10&fields={FirstFields}",
                $"?title=Strangers&author=Belle%20Burden&limit=10&fields={FirstFields},subtitle",
            ]);
    }

    [Fact]
    public async Task A_work_of_the_main_title_keeps_its_title_and_is_also_known_with_its_subtitle()
    {
        using var host = ProviderHost.Create(Db);
        StubStrangers(host);

        var results = await SearchAsync(host, Strangers);

        results.Select(r => (r.ExternalId, r.Title)).ShouldBe([("OL1W", "Strangers"), ("OL2W", "Strangers"), ("OL3W", Spanish.Title)]);
        results[1].AlternativeTitles.ShouldBe(["Strangers: A Memoir of a Marriage"]);
        results[0].AlternativeTitles.ShouldBeEmpty();
        results[2].AlternativeTitles.ShouldBeEmpty();
    }

    [Fact]
    public async Task The_english_work_with_the_subtitle_ranks_above_the_spanish_edition()
    {
        using var host = ProviderHost.Create(Db);
        StubStrangers(host);

        var ranked = Rank(Strangers, await SearchAsync(host, Strangers)).Ranked;

        ranked[0].Release.Key.ShouldBe((await SearchAsync(host, Strangers))[1].ToCandidate().Key);
        ranked[0].Score.ShouldBeGreaterThan(ranked.Single(r => r.Release.Title == Spanish.Title).Score);
    }

    [Fact]
    public async Task A_first_answer_with_nothing_in_it_is_followed_by_the_main_title_too()
    {
        using var host = ProviderHost.Create(Db);
        Stub(host, terms => terms == "Strangers" ? Docs(Subtitled) : Docs());

        var results = await SearchAsync(host, Strangers);

        results.Select(r => r.ExternalId).ShouldBe(["OL2W"]);
        host.Requests("/search.json").ShouldBe(3); // the title, the general search as before, then the main title
    }

    [Fact]
    public async Task A_work_titled_with_the_whole_read_but_for_its_colon_asks_nothing_more()
    {
        using var host = ProviderHost.Create(Db);
        Stub(host, _ => Docs(new Doc("OL13W", "Crescent City House of Sky and Breath", By: Sarah)));

        await SearchAsync(host, new() { Title = "Crescent City: House of Sky and Breath", Creator = Sarah });

        host.Requests("/search.json").ShouldBe(1);
    }

    [Fact]
    public async Task A_work_titled_with_what_follows_the_colon_asks_nothing_more()
    {
        using var host = ProviderHost.Create(Db);
        var query = new CatalogQuery { Title = "Crescent City: House of Sky and Breath", Creator = Sarah };
        Stub(host, terms => terms == query.Title ? Docs(new Doc("OL14W", "House of Sky and Breath", By: Sarah)) : Docs(Series, Boxed));

        var results = await SearchAsync(host, query);

        results.Select(r => r.ExternalId).ShouldBe(["OL14W"]);
        host.Requests("/search.json").ShouldBe(1);
    }

    [Fact]
    public async Task Other_books_of_the_series_never_outrank_the_book_read()
    {
        using var host = ProviderHost.Create(Db);
        var query = new CatalogQuery { Title = "Crescent City: House of Sky and Breath", Creator = Sarah };
        var right = new Doc("OL15W", "Crescent City House of Sky and Breath", By: Sarah);
        Stub(host, terms => terms == "Crescent City" ? Docs(Boxed, Series, EarthAndBlood, right) : Docs());

        var results = await SearchAsync(host, query);
        var match = Rank(query, results);

        results.Select(r => r.ExternalId).Order().ShouldBe(["OL10W", "OL11W", "OL12W", "OL15W"]);
        match.Ranked[0].Release.Title.ShouldBe(right.Title);
        match.Outcome.ShouldBe(MatchOutcome.Matched);
    }

    [Fact]
    public async Task A_subtitle_the_read_does_not_carry_earns_nothing()
    {
        using var host = ProviderHost.Create(Db);
        var query = new CatalogQuery { Title = "Crescent City: House of Sky and Breath", Creator = Sarah };
        Stub(host, terms => terms == query.Title ? Docs() : Docs(EarthAndBlood));

        var results = await SearchAsync(host, query);

        results.ShouldHaveSingleItem().AlternativeTitles.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_work_of_another_title_earns_nothing_from_a_subtitle_like_the_reads()
    {
        using var host = ProviderHost.Create(Db);
        Stub(host, terms => terms == "Strangers" ? Docs(new Doc("OL4W", "Committed", "A Memoir of Marriage")) : Docs());

        var results = await SearchAsync(host, Strangers);

        results.ShouldHaveSingleItem().AlternativeTitles.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_full_first_answer_still_makes_room_for_the_work_of_the_main_title()
    {
        using var host = ProviderHost.Create(Db);
        Stub(host, terms => terms == Read ? Docs(Spanish, new Doc("OL5W", "Strangers Abroad")) : Docs(Subtitled, Spanish));

        var results = await SearchAsync(host, Strangers with { Limit = 2 });

        results.Select(r => r.ExternalId).ShouldBe(["OL2W", "OL3W"]);
    }

    [Theory]
    [InlineData(Read, null)]
    [InlineData(Read, "  ")]
    [InlineData("Strangers", Author)]
    [InlineData("Strangers A Memoir of Marriage", Author)]
    [InlineData("Strangers:", Author)]
    [InlineData(": A Memoir of Marriage", Author)]
    public async Task A_read_without_an_author_or_a_subtitle_asks_nothing_more(string title, string? creator)
    {
        using var host = ProviderHost.Create(Db);
        Stub(host, _ => Docs(Spanish));

        await SearchAsync(host, new() { Title = title, Creator = creator });

        host.Requests("/search.json").ShouldBe(1);
    }

    [Fact]
    public async Task A_first_answer_with_the_exact_title_asks_nothing_more()
    {
        using var host = ProviderHost.Create(Db);
        Stub(host, _ => Docs(Spanish, new Doc("OL6W", "STRANGERS - A Memoir of Marriage")));

        await SearchAsync(host, Strangers);

        host.Requests("/search.json").ShouldBe(1);
    }

    [Fact]
    public async Task A_short_read_scores_as_it_did()
    {
        using var host = ProviderHost.Create(Db);
        StubStrangers(host);
        var query = new CatalogQuery { Title = "Strangers", Creator = Author };

        var results = await SearchAsync(host, query);

        Urls(host).ShouldHaveSingleItem().ShouldEndWith(FirstFields);
        results.ShouldAllBe(r => r.AlternativeTitles.Count == 0);
        Rank(query, results).Ranked[0].Score.ShouldBe(1.0);
    }

    [Fact]
    public async Task A_read_of_the_same_main_title_shares_that_answer_and_judges_the_subtitles_for_itself()
    {
        using var host = ProviderHost.Create(Db);
        Stub(host, terms => terms == "Strangers" ? Docs(Subtitled) : Docs());

        var first = await SearchAsync(host, Strangers);
        var second = await SearchAsync(host, Strangers with { Title = "Strangers: Stories of the Night" });

        first[0].AlternativeTitles.ShouldNotBeEmpty();
        second[0].AlternativeTitles.ShouldBeEmpty();
        Urls(host).Count(u => u.EndsWith(",subtitle", StringComparison.Ordinal)).ShouldBe(1);
    }

    [Fact]
    public async Task Different_main_titles_authors_or_limits_never_share_an_answer()
    {
        using var host = ProviderHost.Create(Db);
        Stub(host, _ => Docs(Spanish));

        await SearchAsync(host, Strangers);
        await SearchAsync(host, Strangers with { Title = "Drifters: A Memoir of Marriage" });
        await SearchAsync(host, Strangers with { Creator = "Ann Other" });
        await SearchAsync(host, Strangers with { Limit = 5 });
        await SearchAsync(host, Strangers);

        Urls(host).Count(u => u.EndsWith(",subtitle", StringComparison.Ordinal)).ShouldBe(4);
    }

    [Theory]
    [InlineData(500)]
    [InlineData(429)]
    public async Task A_failed_main_title_search_leaves_the_first_answer_standing(int failure)
    {
        using var host = ProviderHost.Create(Db);
        Stub(host, _ => Docs(Spanish), terms => terms == "Strangers" ? failure : 200);
        using var report = ProviderCalls.Observe();

        var results = await SearchAsync(host, Strangers);

        results.Select(r => r.ExternalId).ShouldBe(["OL3W"]);
        report.Failed.ShouldBeFalse();
        host.Requests("/search.json").ShouldBe(2); // the optional search is sent once, never retried
    }

    [Fact]
    public async Task A_failed_first_search_is_not_followed_by_the_main_title()
    {
        using var host = ProviderHost.Create(Db);
        Stub(host, _ => Docs(), _ => 400);

        (await SearchAsync(host, Strangers)).ShouldBeEmpty();

        host.Requests("/search.json").ShouldBe(1);
    }

    [Fact]
    public async Task Running_out_of_time_during_the_main_title_search_leaves_the_first_answer_standing()
    {
        using var host = ProviderHost.Create(Db);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        Stub(host, _ => Docs(Spanish), seen: terms => CancelWhen(budget, terms == "Strangers"));

        var results = await host.Get<OpenLibraryProvider>().SearchAsync(Strangers, budget.Token);

        results.Select(r => r.ExternalId).ShouldBe(["OL3W"]);
    }

    [Fact]
    public async Task Running_out_of_time_during_the_first_search_is_still_a_cancellation()
    {
        using var host = ProviderHost.Create(Db);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        Stub(host, _ => Docs(Spanish), seen: terms => CancelWhen(budget, terms == Read));

        await Should.ThrowAsync<OperationCanceledException>(
            () => host.Get<OpenLibraryProvider>().SearchAsync(Strangers, budget.Token));
    }

    private static void CancelWhen(CancellationTokenSource budget, bool now)
    {
        if (now)
        {
            budget.Cancel();
        }
    }

    [Fact]
    public async Task An_eval_recording_holds_both_answers_and_replays_them_with_no_call()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = ProviderHost.Create(Db);
        StubStrangers(host);
        var first = new EvalAnswerRecording("run1", new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero), EvalRecordingOrigin.PhoneRun);
        using (first.Begin())
        {
            await SearchAsync(host, Strangers);
        }

        // The first search keeps the key it has always had, so answers recorded before this change still replay.
        var firstKey = "search:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            "title|strangers: a memoir of marriage|belle burden|10"))).ToLowerInvariant();
        first.Count.ShouldBe(2);
        first.Answers().Select(a => a.Key).ShouldContain(firstKey);

        host.Server.ResetLogEntries();
        await using (var context = Db.CreateContext())
        {
            await context.ProviderCache.ExecuteDeleteAsync(ct);
        }

        var replay = new EvalAnswerRecording("run1", first.ReadAt, EvalRecordingOrigin.Replay, first.Answers());
        using (replay.Begin())
        {
            (await SearchAsync(host, Strangers))[1].AlternativeTitles.ShouldNotBeEmpty();
        }

        host.Requests("/search.json").ShouldBe(0);
    }
}
