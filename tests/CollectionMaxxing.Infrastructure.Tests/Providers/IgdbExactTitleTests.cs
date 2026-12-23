using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CollectionMaxxing.Application.Catalog.Providers;
using CollectionMaxxing.Application.Evals;
using CollectionMaxxing.Domain.Catalog;
using CollectionMaxxing.Infrastructure.Providers.Igdb;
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
/// IGDB's title search can fill its page with variants and leave out the game with exactly that name (#950). For a read
/// known to be a game, the exact name is then asked for too.
/// </summary>
public class IgdbExactTitleTests(PostgresFixture db) : DatabaseTest(db)
{
    private const string Fields =
        "name,first_release_date,summary,cover.image_id,platforms.name,involved_companies.company.name,"
        + "involved_companies.developer,involved_companies.publisher";

    private const string Genesis = "Sega Mega Drive/Genesis";

    private const string Snes = "Super Nintendo Entertainment System";

    private static readonly (long Id, string Name, string Platform)[] Variants =
    [
        (1, "The Lion King Legend", Genesis),
        (2, "The Lion King II", Genesis),
        (3, "The Lion King: Simba's Mighty Adventure", "PlayStation"),
    ];

    private static CatalogQuery LionKing => new() { Title = "The Lion King", Kind = WorkKind.Game, Platform = "Genesis", Limit = 3 };

    private static string Games(params (long Id, string Name, string Platform)[] games) =>
        JsonSerializer.Serialize(games.Select(g => new { id = g.Id, name = g.Name, platforms = new[] { new { name = g.Platform } } }));

    // The title search opens with "search", whatever the title it quotes holds.
    private static bool IsExactQuery(string body) => body.StartsWith("fields ", StringComparison.Ordinal);

    /// <summary>Answers the title search with <paramref name="page"/> and the exact-name query with <paramref name="exact"/>.</summary>
    private static void Stub(ProviderHost host, string page, string exact, int exactStatus = 200)
    {
        host.StubIgdbToken();
        host.Server.Given(Request.Create().WithPath("/v4/games").UsingPost()).RespondWith(Response.Create().WithCallback(request =>
        {
            var second = IsExactQuery(request.Body!);
            var message = new ResponseMessage
            {
                StatusCode = second ? exactStatus : 200,
                BodyData = new BodyData { BodyAsString = second ? exact : page, DetectedBodyType = BodyType.String },
            };
            message.AddHeader("Content-Type", "application/json");
            return message;
        }));
    }

    private static Task<IReadOnlyList<ProviderRelease>> SearchAsync(ProviderHost host, CatalogQuery query) =>
        host.Get<IgdbProvider>().SearchAsync(query, TestContext.Current.CancellationToken);

    private static List<string> Bodies(ProviderHost host) =>
        [.. host.Server.LogEntries.Where(e => e.RequestMessage!.Path == "/v4/games").OrderBy(e => e.RequestMessage!.DateTime)
            .Select(e => e.RequestMessage!.Body!)];

    [Fact]
    public async Task A_full_page_of_variants_is_followed_by_the_exact_name_and_that_game_comes_first()
    {
        using var host = ProviderHost.Create(Db);
        Stub(host, Games(Variants), Games((9, "The Lion King", Genesis)));

        var results = await SearchAsync(host, LionKing);

        results.Select(r => (r.Title, r.Platform)).ShouldBe(
            [("The Lion King", Genesis), ("The Lion King Legend", Genesis), ("The Lion King II", Genesis)]);
        Bodies(host).ShouldBe(
            [
                $"search \"The Lion King\"; fields {Fields}; limit 3;",
                $"fields {Fields}; where name ~ \"The Lion King\"; limit 3;",
            ]);
    }

    [Fact]
    public async Task A_game_the_page_already_holds_is_listed_once()
    {
        using var host = ProviderHost.Create(Db);
        Stub(host, Games(Variants), Games((9, "The Lion King", Genesis), (1, "The Lion King Legend", Genesis)));

        var results = await SearchAsync(host, LionKing);

        results.Select(r => r.ExternalId).ShouldBe(["9", "1", "2"]);
    }

    [Fact]
    public async Task Games_of_the_same_name_still_rank_by_the_platform_read()
    {
        using var host = ProviderHost.Create(Db);
        Stub(host, Games(Variants), Games((8, "The Lion King", Snes), (9, "The Lion King", Genesis)));

        var results = await SearchAsync(host, LionKing);

        results.Select(r => r.ExternalId).ShouldBe(["9", "1", "2"]);
    }

    [Theory]
    [InlineData("The Lion King")]
    [InlineData("LION KING, THE")]
    public async Task A_page_that_holds_the_exact_title_asks_nothing_more(string inPage)
    {
        using var host = ProviderHost.Create(Db);
        Stub(host, Games(Variants[0], Variants[1], (4, inPage, Genesis)), "[]");

        await SearchAsync(host, LionKing);

        host.Requests("/v4/games").ShouldBe(1);
    }

    [Fact]
    public async Task A_page_that_is_not_full_asks_nothing_more()
    {
        using var host = ProviderHost.Create(Db);
        Stub(host, Games(Variants[0], Variants[1]), "[]");

        await SearchAsync(host, LionKing);

        host.Requests("/v4/games").ShouldBe(1);
    }

    [Theory]
    [InlineData(null, 1)]
    [InlineData(WorkKind.Film, 0)]
    [InlineData(WorkKind.Other, 0)]
    public async Task A_read_not_known_to_be_a_game_asks_nothing_more(WorkKind? kind, int requests)
    {
        using var host = ProviderHost.Create(Db);
        Stub(host, Games(Variants), "[]");

        await SearchAsync(host, LionKing with { Kind = kind });

        host.Requests("/v4/games").ShouldBe(requests);
    }

    [Fact]
    public async Task Both_answers_are_cached_each_under_its_own_key()
    {
        using var host = ProviderHost.Create(Db);
        Stub(host, Games(Variants), Games((9, "The Lion King", Genesis)));

        await SearchAsync(host, LionKing);
        var again = await SearchAsync(host, LionKing);

        again[0].ExternalId.ShouldBe("9");
        host.Requests("/v4/games").ShouldBe(2);
    }

    [Fact]
    public async Task An_eval_recording_holds_both_answers_and_replays_them_with_no_call()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = ProviderHost.Create(Db);
        Stub(host, Games(Variants), Games((9, "The Lion King", Genesis)));
        var first = new EvalAnswerRecording("run1", new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero), EvalRecordingOrigin.PhoneRun);
        using (first.Begin())
        {
            await SearchAsync(host, LionKing);
        }

        // The title search keeps the key it has always had, so answers recorded before this query existed still replay.
        var titleKey = "search:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("title|the lion king|3"))).ToLowerInvariant();
        first.Count.ShouldBe(2);
        first.Answers().Select(a => a.Key).ShouldContain(titleKey);

        host.Server.ResetLogEntries();
        await using (var context = Db.CreateContext())
        {
            await context.ProviderCache.ExecuteDeleteAsync(ct);
        }

        var replay = new EvalAnswerRecording("run1", first.ReadAt, EvalRecordingOrigin.Replay, first.Answers());
        using (replay.Begin())
        {
            (await SearchAsync(host, LionKing))[0].ExternalId.ShouldBe("9");
        }

        host.Requests("/v4/games").ShouldBe(0);
    }

    [Theory]
    [InlineData(500)]
    [InlineData(400)]
    public async Task A_failed_exact_name_query_leaves_the_first_page_standing(int status)
    {
        using var host = ProviderHost.Create(Db);
        Stub(host, Games(Variants), "{}", status);
        using var report = ProviderCalls.Observe();

        var results = await SearchAsync(host, LionKing);

        results.Select(r => r.ExternalId).ShouldBe(["1", "2", "3"]);
        report.Failed.ShouldBeFalse();
    }

    [Theory]
    [InlineData("The \"Lion\" King", "The  Lion  King")]
    [InlineData("The Lion King\\", "The Lion King")]
    [InlineData("*The Lion King*", "The Lion King")]
    [InlineData("The Lion King\"; limit 500; where name ~ *\"a", "The Lion King ; limit 500; where name ~   a")]
    [InlineData("The Lion\r\nKing", "The Lion  King")]
    public async Task Quotes_backslashes_and_wildcards_cannot_change_the_exact_name_query(string title, string sent)
    {
        using var host = ProviderHost.Create(Db);
        Stub(host, Games(Variants), "[]");

        await SearchAsync(host, LionKing with { Title = title });

        Bodies(host).Where(IsExactQuery).ShouldBe([$"fields {Fields}; where name ~ \"{sent}\"; limit 3;"]);
    }
}
