using CollectionMaxxing.Api.Tests.Scanning;
using CollectionMaxxing.Api.Tests.Support;
using CollectionMaxxing.Application.Evals;
using CollectionMaxxing.Application.ShelfReading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;

namespace CollectionMaxxing.Api.Tests.Evals;

/// <summary>A re-score while the PC's graphics card is busy: it stops asking after a few timeouts, says why, and tries again later with a growing pause.</summary>
public class EvalBusyReaderTests(ApiFixture api) : RegroundTest(api)
{
    private static readonly TimeSpan Pause = EvalRegrounder.UnreadRetryPause;

    private sealed class DownReader : IShelfReader
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public Task<ShelfReadResult> ReadCoverAsync(byte[] jpeg, CancellationToken cancellationToken) => ReadAsync(jpeg, cancellationToken);

        public Task<ShelfReadResult> ReadAsync(byte[] jpeg, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(ShelfReadResult.Empty(ShelfReadStatus.TimedOut));
        }
    }

    private async Task<(DownReader Reader, FakeTimeProvider Clock)> RescoreAsync(params string[] photoIds)
    {
        foreach (var id in photoIds)
        {
            Golden.AddSingle(id, StarFoxTruth);
            File.AppendAllText(Path.Combine(Golden.Golden, "single", id + ".jpg"), id);
        }

        Games.Results.Add(ScanData.Game("Star Fox 64", "Nintendo 64", 1997, "g1"));
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero));
        var reader = new DownReader();
        UseClock(clock);
        AddConfigureServices(services =>
        {
            services.RemoveAll<IShelfReader>();
            services.AddSingleton<IShelfReader>(reader);
        });
        using var phone = AdminClient();
        var first = await PhoneRunAsync(phone, photoIds);
        await RedeployAsync(change: settings =>
        {
            settings["ShelfReader:Endpoint"] = "http://127.0.0.1:1"; // never called: the fake replaces the reader
            settings["ShelfReader:Model"] = "example-vl";
        });
        await NextLatestAfterAsync(first);
        return (reader, clock);
    }

    [Fact]
    public async Task After_three_timeouts_in_a_row_the_rest_are_not_asked_and_the_report_says_why()
    {
        var (reader, _) = await RescoreAsync("c1", "c2", "c3", "c4", "c5");

        reader.Calls.ShouldBe(3);
        var unread = TryLatestSummary()!.Value.GetProperty("serverNotRead");
        unread.GetProperty("photoIds").GetArrayLength().ShouldBe(5);
        unread.GetProperty("timedOut").GetInt32().ShouldBe(3);
        (await File.ReadAllTextAsync(Path.Combine(Golden.Results, "report.md")))
            .ShouldContain("5 photos not read: the reader timed out on 3 and was not asked about 2 (the PC's graphics card is busy)");
    }

    [Fact]
    public async Task The_pause_between_tries_at_the_unread_photos_grows()
    {
        var (reader, clock) = await RescoreAsync("c1", "c2");

        async Task<int> CallsAfterAsync(TimeSpan moved)
        {
            clock.Advance(moved);
            for (var i = 0; i < 20; i++)
            {
                await Task.Delay(50);
            }

            return reader.Calls;
        }

        (await CallsAfterAsync(Pause)).ShouldBe(4, "the first try, one pause later");
        (await CallsAfterAsync(Pause)).ShouldBe(4, "the next pause is twice as long");
        (await CallsAfterAsync(Pause)).ShouldBe(6);
    }
}
