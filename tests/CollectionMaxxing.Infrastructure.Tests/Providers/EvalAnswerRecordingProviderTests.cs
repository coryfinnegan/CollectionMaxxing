using CollectionMaxxing.Application.Catalog.Providers;
using CollectionMaxxing.Application.Evals;
using CollectionMaxxing.Domain.Catalog;
using CollectionMaxxing.Infrastructure.Providers.OpenLibrary;
using CollectionMaxxing.Infrastructure.Providers.UpcItemDb;
using CollectionMaxxing.TestSupport;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using Xunit;

namespace CollectionMaxxing.Infrastructure.Tests.Providers;

/// <summary>
/// The provider layer under an eval recording (#881): an answer the run's recording holds is served with no cache and no call, one it does not hold is asked as always, kept and
/// counted, and a flow with no recording open (every live scan) neither reads nor writes one.
/// </summary>
public class EvalAnswerRecordingProviderTests(PostgresFixture db) : DatabaseTest(db)
{
    private static readonly DateTimeOffset ReadAt = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    private static void Answer(ProviderHost host, string title) =>
        host.Server.Given(Request.Create().WithPath("/search.json").UsingGet()).RespondWith(
            Response.Create().WithHeader("Content-Type", "application/json").WithBody($$"""{"docs":[{"key":"/works/OL1W","title":"{{title}}"}]}"""));

    private static CatalogQuery Query(string title) => new() { Title = title, Kind = WorkKind.Book };

    private static async Task<List<string>> TitlesAsync(ProviderHost host, string asked) =>
        [.. (await host.Get<OpenLibraryProvider>().SearchAsync(Query(asked), TestContext.Current.CancellationToken)).Select(r => r.Title)];

    private async Task ForgetCacheAsync()
    {
        await using var context = Db.CreateContext();
        await context.ProviderCache.ExecuteDeleteAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task A_recorded_answer_is_served_though_the_provider_now_answers_differently_and_asks_it_nothing()
    {
        using var host = ProviderHost.Create(Db);
        Answer(host, "Harbor Light");
        var first = new EvalAnswerRecording("run1", ReadAt, EvalRecordingOrigin.PhoneRun);
        List<string> before;
        using (first.Begin())
        {
            before = await TitlesAsync(host, "Harbor Light");
        }

        first.Count.ShouldBeGreaterThan(0);
        host.Server.Reset();
        Answer(host, "Something Else Entirely");
        await ForgetCacheAsync(); // the 30 days passed
        var replay = new EvalAnswerRecording("run1", ReadAt, EvalRecordingOrigin.Replay, first.Answers());

        List<string> after;
        using (replay.Begin())
        {
            after = await TitlesAsync(host, "Harbor Light");
        }

        after.ShouldBe(before);
        host.Server.LogEntries.Count.ShouldBe(0, "the provider was asked nothing");
        replay.Stats.NotInRecording.ShouldBe(0);
        replay.Stats.Replayed.ShouldBeGreaterThan(0);
        replay.Changed.ShouldBeFalse();
    }

    [Fact]
    public async Task A_search_the_recording_does_not_hold_is_asked_live_once_kept_and_counted()
    {
        using var host = ProviderHost.Create(Db);
        Answer(host, "Harbor Light");
        var recording = new EvalAnswerRecording("run1", ReadAt, EvalRecordingOrigin.Replay, [new EvalRecordedAnswer("openlibrary", "search:other", "{\"docs\":[]}")]);
        var title = $"Fresh Lanterns {Guid.NewGuid():N}"[..26];

        using (recording.Begin())
        {
            await TitlesAsync(host, title);
            var requests = host.Server.LogEntries.Count;
            requests.ShouldBeGreaterThan(0);
            await TitlesAsync(host, title);
            host.Server.LogEntries.Count.ShouldBe(requests, "the second ask is served from what the first kept");
        }

        recording.Changed.ShouldBeTrue();
        recording.Stats.NotInRecording.ShouldBe(recording.Count - 1);
        recording.Stats.AskedLive.ShouldBe(recording.Stats.NotInRecording, "the cache was empty for it, so every new answer came over the network");
        recording.Stats.Describe().ShouldContain($"{recording.Stats.NotInRecording} searches were not in it");
    }

    [Fact]
    public async Task A_flow_with_no_recording_open_never_reads_or_writes_one()
    {
        using var host = ProviderHost.Create(Db);
        Answer(host, "Harbor Light");
        var idle = new EvalAnswerRecording("run1", ReadAt, EvalRecordingOrigin.Replay, [new EvalRecordedAnswer("openlibrary", "search:x", "{}")]);
        EvalAnswerRecording.Current.ShouldBeNull();

        await TitlesAsync(host, "Harbor Light");

        idle.Count.ShouldBe(1, "a live search added nothing to a recording that was not open");
        idle.Stats.Replayed.ShouldBe(0);
        using (idle.Begin())
        {
            EvalAnswerRecording.Current.ShouldBe(idle);
        }

        EvalAnswerRecording.Current.ShouldBeNull();
    }

    private async Task<List<(string Key, string Payload, DateTimeOffset FetchedAt, DateTimeOffset ExpiresAt)>> CacheRowsAsync()
    {
        await using var context = Db.CreateContext();
        return [.. (await context.ProviderCache.AsNoTracking().Where(c => c.Provider == "openlibrary").OrderBy(c => c.Key).ToListAsync(TestContext.Current.CancellationToken))
            .Select(c => (c.Key, c.PayloadJson, c.FetchedAt, c.ExpiresAt))];
    }

    [Fact]
    public async Task A_replayed_answer_is_not_created_refreshed_or_rewritten_in_the_provider_cache()
    {
        using var host = ProviderHost.Create(Db);
        Answer(host, "Harbor Light");
        var first = new EvalAnswerRecording("run1", ReadAt, EvalRecordingOrigin.PhoneRun);
        using (first.Begin())
        {
            await TitlesAsync(host, "Harbor Light");
        }

        await using (var context = Db.CreateContext())
        {
            var old = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            await context.ProviderCache.ExecuteUpdateAsync(s => s.SetProperty(c => c.FetchedAt, old), TestContext.Current.CancellationToken);
        }

        var before = await CacheRowsAsync();
        before.ShouldNotBeEmpty();
        var replay = new EvalAnswerRecording("run1", ReadAt, EvalRecordingOrigin.Replay, first.Answers());
        using (replay.Begin())
        {
            await TitlesAsync(host, "Harbor Light");
        }

        (await CacheRowsAsync()).ShouldBe(before, "not refreshed, not rewritten");
        await ForgetCacheAsync();
        using (replay.Begin())
        {
            await TitlesAsync(host, "Harbor Light");
        }

        (await CacheRowsAsync()).ShouldBeEmpty("not created");
    }

    [Fact]
    public async Task A_replayed_barcode_answer_spends_no_quota_and_asks_nothing()
    {
        using var host = ProviderHost.Create(Db);
        host.Server.Given(Request.Create().WithPath("/prod/trial/lookup").UsingGet())
            .RespondWith(Response.Create().WithHeader("Content-Type", "application/json").WithBody(ProviderHost.Fixture("upcitemdb-game.json")));
        var first = new EvalAnswerRecording("run1", ReadAt, EvalRecordingOrigin.PhoneRun);
        using (first.Begin())
        {
            (await host.Get<UpcItemDbProvider>().LookupAsync(ProviderCase.Upc, TestContext.Current.CancellationToken)).ShouldNotBeNull();
        }

        await ForgetCacheAsync();
        var asked = host.Server.LogEntries.Count;
        var replay = new EvalAnswerRecording("run1", ReadAt, EvalRecordingOrigin.Replay, first.Answers());
        using (replay.Begin())
        {
            (await host.Get<UpcItemDbProvider>().LookupAsync(ProviderCase.Upc, TestContext.Current.CancellationToken)).ShouldNotBeNull();
        }

        await using var context = Db.CreateContext();
        (await context.ProviderQuotas.SingleAsync(TestContext.Current.CancellationToken)).Used.ShouldBe(1, "only the first, live ask spent quota");
        host.Server.LogEntries.Count.ShouldBe(asked);
        replay.Stats.Replayed.ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task A_live_search_on_another_flow_is_neither_served_from_an_open_recording_nor_added_to_it()
    {
        using var host = ProviderHost.Create(Db);
        Answer(host, "Harbor Light");
        var first = new EvalAnswerRecording("run1", ReadAt, EvalRecordingOrigin.PhoneRun);
        using (first.Begin())
        {
            await TitlesAsync(host, "Harbor Light");
        }

        host.Server.Reset();
        Answer(host, "A Live Answer");
        await ForgetCacheAsync();
        var replay = new EvalAnswerRecording("run1", ReadAt, EvalRecordingOrigin.Replay, first.Answers());
        var held = replay.Count;
        var gate = new TaskCompletionSource();
        var other = Task.Run(
            async () =>
            {
                await gate.Task;
                return await TitlesAsync(host, "Harbor Light");
            },
            TestContext.Current.CancellationToken);

        List<string> live;
        using (replay.Begin())
        {
            gate.SetResult(); // the other flow runs while this one has the recording open
            live = await other;
        }

        live.ShouldBe(["A Live Answer"], "asked the provider, as every live scan does");
        replay.Count.ShouldBe(held);
        replay.Stats.Replayed.ShouldBe(0);
        replay.Changed.ShouldBeFalse();
    }

    [Fact]
    public async Task An_ask_that_gets_no_answer_is_counted_and_not_recorded_and_the_report_line_says_so()
    {
        using var host = ProviderHost.Create(Db);
        host.Server.Given(Request.Create().WithPath("/search.json").UsingGet()).RespondWith(Response.Create().WithStatusCode(500));
        var recording = new EvalAnswerRecording("run1", ReadAt, EvalRecordingOrigin.PhoneRun);

        using (recording.Begin())
        {
            (await TitlesAsync(host, "Harbor Light")).ShouldBeEmpty();
        }

        recording.Count.ShouldBe(0);
        recording.Stats.Unanswered.ShouldBeGreaterThan(0);
        recording.Stats.Describe().ShouldContain("asks got no answer");
        new EvalReplayStats(EvalRecordingOrigin.Replay, 3, 3, 0, 0).Describe().ShouldNotContain("no answer");
    }
}
