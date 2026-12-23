using System.Text.Json;
using CollectionMaxxing.Api.Tests.Scanning;
using CollectionMaxxing.Api.Tests.Support;
using CollectionMaxxing.Application.Evals;
using CollectionMaxxing.Application.ShelfReading;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;

namespace CollectionMaxxing.Api.Tests.Evals;

/// <summary>
/// A server read that timed out (a game holds the PC's graphics card, say) is "not read": the re-score leaves the photo out of the server rows and names it,
/// and the worker reads just those photos again later, bounded, never while a phone run is open, then scores once more. A fake reader stands in for the model
/// and the clock is the test's own, so the pause between tries is advanced by hand.
/// </summary>
public class EvalUnreadServerPhotosTests(ApiFixture api) : RegroundTest(api)
{
    private static readonly TimeSpan Pause = EvalRegrounder.UnreadRetryPause;

    private sealed class ScriptedReader(Func<int, ShelfReadResult> answer) : IShelfReader
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public Task<ShelfReadResult> ReadCoverAsync(byte[] jpeg, CancellationToken cancellationToken) => ReadAsync(jpeg, cancellationToken);

        public Task<ShelfReadResult> ReadAsync(byte[] jpeg, CancellationToken cancellationToken) =>
            Task.FromResult(answer(Interlocked.Increment(ref _calls)));
    }

    private static ShelfReadResult StarFox() => new([new ShelfReadItem("Star Fox 64", "", ShelfItemKind.Game)], ShelfReadStatus.Ok);

    private static ShelfReadResult Cut() => ShelfReadResult.Empty(ShelfReadStatus.TimedOut);

    private FakeTimeProvider Setup(ScriptedReader reader, params string[] photoIds)
    {
        foreach (var id in photoIds)
        {
            Golden.AddSingle(id, StarFoxTruth);
            // Each picture differs by its bytes, as real ones do: a reading is kept per picture, so identical pictures would share one.
            File.AppendAllText(Path.Combine(Golden.Golden, "single", id + ".jpg"), id);
        }

        Games.Results.Add(ScanData.Game("Star Fox 64", "Nintendo 64", 1997, "g1"));
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero));
        UseClock(clock);
        AddConfigureServices(services =>
        {
            services.RemoveAll<IShelfReader>();
            services.AddSingleton<IShelfReader>(reader);
        });
        return clock;
    }

    private static void SetUpReader(Dictionary<string, string?> settings)
    {
        settings["ShelfReader:Endpoint"] = "http://127.0.0.1:1"; // never called: the fake replaces the reader
        settings["ShelfReader:Model"] = "example-vl";
    }

    private static JsonElement ServerModel(JsonElement summary) => summary.GetProperty("engines").GetProperty("server_model");

    private async Task<(string FirstRun, WebApplicationFactory<Program> Host)> RescoredAsync(string[] photoIds)
    {
        using var phone = AdminClient();
        var first = await PhoneRunAsync(phone, photoIds);
        return (first, await RedeployAsync(change: SetUpReader));
    }

    [Fact]
    public async Task A_re_score_with_two_of_five_reads_timed_out_leaves_them_out_names_them_and_counts_the_timeouts()
    {
        var reader = new ScriptedReader(call => call is 2 or 4 ? Cut() : StarFox());
        Setup(reader, "c1", "c2", "c3", "c4", "c5");

        var (first, _) = await RescoredAsync(["c1", "c2", "c3", "c4", "c5"]);
        var rescored = await NextLatestAfterAsync(first);

        ServerModel(rescored).GetProperty("single").GetProperty("photos").GetInt32().ShouldBe(3);
        var unread = rescored.GetProperty("serverNotRead");
        unread.GetProperty("photoIds").GetArrayLength().ShouldBe(2);
        unread.GetProperty("timedOut").GetInt32().ShouldBe(2);
        rescored.GetProperty("partial").GetBoolean().ShouldBeFalse("only the server rows are partial");
        (await File.ReadAllTextAsync(Path.Combine(Golden.Results, "report.md"))).ShouldContain("Server rows partial: 2 photos not read: the reader timed out on 2");
        reader.Calls.ShouldBe(5);
    }

    [Fact]
    public async Task The_next_pass_after_the_pause_reads_only_the_two_unread_photos_and_scores_the_whole_run()
    {
        var reader = new ScriptedReader(call => call is 2 or 4 ? Cut() : StarFox());
        var clock = Setup(reader, "c1", "c2", "c3", "c4", "c5");
        var (first, _) = await RescoredAsync(["c1", "c2", "c3", "c4", "c5"]);
        var partial = await NextLatestAfterAsync(first);
        var partialId = partial.GetProperty("runId").GetString()!;
        reader.Calls.ShouldBe(5);

        (await BecomesTrueAsync(
            () =>
            {
                clock.Advance(Pause);
                return LatestRunId() is { } id && id != partialId;
            },
            Bounded)).ShouldBeTrue("the unread photos are tried again and the run is scored once more");

        var whole = TryLatestSummary()!.Value;
        reader.Calls.ShouldBe(7, "only the two unread photos were read; the other three come from the reader's cache");
        whole.TryGetProperty("serverNotRead", out _).ShouldBeFalse();
        ServerModel(whole).GetProperty("single").GetProperty("photos").GetInt32().ShouldBe(5);
    }

    [Fact]
    public async Task A_reader_that_stays_down_is_tried_a_bounded_number_of_times_and_then_left_alone()
    {
        var reader = new ScriptedReader(_ => Cut());
        var clock = Setup(reader, "c1", "c2");
        var (first, _) = await RescoredAsync(["c1", "c2"]);
        await NextLatestAfterAsync(first);
        var expected = 2 + (2 * EvalRegrounder.UnreadMaxTries);

        (await BecomesTrueAsync(
            () =>
            {
                clock.Advance(Pause);
                return reader.Calls >= expected;
            },
            Bounded)).ShouldBeTrue();
        for (var i = 0; i < 10; i++)
        {
            clock.Advance(Pause);
            await Task.Delay(50);
        }

        reader.Calls.ShouldBe(expected, "after the last try nothing reads until the next start or run");
    }

    [Fact]
    public async Task With_re_grounding_on_start_switched_off_a_start_does_not_read_the_unread_photos()
    {
        var reader = new ScriptedReader(call => call == 1 ? Cut() : StarFox());
        var clock = Setup(reader, "c1", "c2");
        var (first, before) = await RescoredAsync(["c1", "c2"]);
        var partial = await NextLatestAfterAsync(first);
        reader.Calls.ShouldBe(2);

        await before.DisposeAsync(); // the host that scored it is stopped, as at a restart
        await RedeployAsync(change: s => s["Evals:RegroundOnStart"] = "false");
        for (var i = 0; i < 6; i++)
        {
            clock.Advance(Pause);
            await Task.Delay(50);
        }

        reader.Calls.ShouldBe(2);
        LatestRunId().ShouldBe(partial.GetProperty("runId").GetString());
    }

    [Fact]
    public async Task While_a_phone_run_is_open_the_unread_photos_are_not_read()
    {
        var reader = new ScriptedReader(call => call == 1 ? Cut() : StarFox());
        var clock = Setup(reader, "c1", "c2");
        var (first, host) = await RescoredAsync(["c1", "c2"]);
        await NextLatestAfterAsync(first);
        reader.Calls.ShouldBe(2);
        using var phone = AdminOn(host);
        await OpenOkAsync(phone);

        for (var i = 0; i < 6; i++)
        {
            clock.Advance(Pause);
            await Task.Delay(50);
        }

        reader.Calls.ShouldBe(2, "a phone run is open: the reader's turn is the phone run's");
    }
}
