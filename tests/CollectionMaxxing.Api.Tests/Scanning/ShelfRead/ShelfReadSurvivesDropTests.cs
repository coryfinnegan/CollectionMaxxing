using System.Net;
using CollectionMaxxing.Api.Tests.Support;
using CollectionMaxxing.Application.ShelfReading;
using CollectionMaxxing.Domain.Libraries;
using CollectionMaxxing.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace CollectionMaxxing.Api.Tests.Scanning.ShelfRead;

// #873: a shelf read the reader has started is finished and kept when the phone's request goes away; the phone gets the rows from its next ask.
public class ShelfReadSurvivesDropTests(ApiFixture api) : ShelfReadTest(api)
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private async Task<(HttpClient Client, Guid SessionId, Guid[] Snaps)> ArrangeAsync(int snaps = 1)
    {
        var library = await CreateLibraryAsync();
        await CatalogAsync("Star Fox 64", ScanData.Upc(9501));
        await CatalogAsync("Wave Race 64", ScanData.Upc(9502));
        var client = As(library, LibraryRole.Editor);
        var sessionId = await StartSessionWithoutAutoCommitAsync(client, library.Id);
        var ids = new List<Guid>();
        for (var i = 0; i < snaps; i++)
        {
            ids.Add(await IdentifyShelfSnapAsync(client, sessionId, "shelf_segment", Read(title: "Star Fox 64", kind: "game", year: 1996)));
        }

        Reader.Answer = _ => ScriptedReader.Found("Wave Race 64");
        return (client, sessionId, [.. ids]);
    }

    private void HoldTheFirstRead() => Reader.Hold = (call, token) => call == 1 ? _release.Task.WaitAsync(token) : Task.CompletedTask;

    private async Task<DateTimeOffset?> ServerReadAtAsync(Guid snapId)
    {
        await using var context = Db.CreateContext();
        return (await context.ScanSnaps.IgnoreQueryFilters().AsNoTracking().SingleAsync(s => s.Id == snapId)).ServerReadAt;
    }

    private static async Task UntilAsync(Func<Task<bool>> condition)
    {
        var until = DateTime.UtcNow + Patience;
        while (!await condition())
        {
            DateTime.UtcNow.ShouldBeLessThan(until, "the condition never came true");
            await Task.Delay(20);
        }
    }

    private static Task UntilAsync(Func<bool> condition) => UntilAsync(() => Task.FromResult(condition()));

    [Fact]
    public async Task A_read_under_way_is_finished_and_kept_when_the_phone_drops_and_the_next_ask_gets_the_same_rows()
    {
        var (client, sessionId, snaps) = await ArrangeAsync();
        using var _ = client;
        HoldTheFirstRead();
        using var dropped = new CancellationTokenSource();
        var first = ReadShelfAsync(client, sessionId, snaps[0], cancellationToken: dropped.Token);
        await UntilAsync(() => Reader.Calls == 1);

        await dropped.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(async () => await first);
        await Task.Delay(300);
        Reader.Cancelled.ShouldBe(0, "the reader was not told to stop");
        _release.SetResult();

        await UntilAsync(async () => await ServerReadAtAsync(snaps[0]) is not null);
        (await CountCandidatesAsync(sessionId)).ShouldBe(2, "the phone's row and the server's one, stored once");

        var again = await CandidatesOfAsync(await ReadShelfAsync(client, sessionId, snaps[0]));
        again.Select(ReleaseTitle).ShouldBe(["Wave Race 64"]);
        Reader.Calls.ShouldBe(1, "the same answer, no second read");
        (await CountCandidatesAsync(sessionId)).ShouldBe(2);
    }

    [Fact]
    public async Task A_snap_that_already_has_its_read_is_answered_without_the_reader()
    {
        var (client, sessionId, snaps) = await ArrangeAsync();
        using var _ = client;
        (await CandidatesOfAsync(await ReadShelfAsync(client, sessionId, snaps[0]))).Count.ShouldBe(1);

        var again = await CandidatesOfAsync(await ReadShelfAsync(client, sessionId, snaps[0]));

        again.Count.ShouldBe(1);
        Reader.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task A_second_request_for_the_same_snap_while_the_read_is_under_way_joins_it_and_the_reader_reads_once()
    {
        var (client, sessionId, snaps) = await ArrangeAsync();
        using var _ = client;
        HoldTheFirstRead();
        var first = ReadShelfAsync(client, sessionId, snaps[0]);
        await UntilAsync(() => Reader.Calls == 1);
        var second = ReadShelfAsync(client, sessionId, snaps[0]);
        await Task.Delay(500);

        _release.SetResult();

        (await CandidatesOfAsync(await first)).Count.ShouldBe(1);
        (await CandidatesOfAsync(await second)).Count.ShouldBe(1);
        Reader.Calls.ShouldBe(1);
        (await CountCandidatesAsync(sessionId)).ShouldBe(2);
    }

    [Fact]
    public async Task A_read_that_outlives_its_request_still_holds_the_reader_so_the_next_snap_waits_its_turn()
    {
        Settings["ShelfReader:QueueWaitSeconds"] = "30";
        var (client, sessionId, snaps) = await ArrangeAsync(2);
        using var _ = client;
        HoldTheFirstRead();
        using var dropped = new CancellationTokenSource();
        var first = ReadShelfAsync(client, sessionId, snaps[0], cancellationToken: dropped.Token);
        await UntilAsync(() => Reader.Calls == 1);
        await dropped.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(async () => await first);

        var next = ReadShelfAsync(client, sessionId, snaps[1]);
        await Task.Delay(500);
        next.IsCompleted.ShouldBeFalse("the reader is still reading the first snap");
        Reader.Calls.ShouldBe(1);
        _release.SetResult();

        (await next).StatusCode.ShouldBe(HttpStatusCode.OK);
        Reader.MostAtOnce.ShouldBe(1);
        // The first read gives the reader's turn back before its own save, and nobody waits for it any more: it is stored a moment later.
        await UntilAsync(async () => await ServerReadAtAsync(snaps[0]) is not null);
        (await ServerReadAtAsync(snaps[1])).ShouldNotBeNull();
    }

    [Fact]
    public async Task A_read_that_outlives_its_request_and_fails_leaves_the_snap_readable_again()
    {
        var (client, sessionId, snaps) = await ArrangeAsync();
        using var _ = client;
        HoldTheFirstRead();
        Reader.Answer = call => call == 1 ? ShelfReadResult.Empty(ShelfReadStatus.Unavailable) : ScriptedReader.Found("Wave Race 64");
        using var dropped = new CancellationTokenSource();
        var first = ReadShelfAsync(client, sessionId, snaps[0], cancellationToken: dropped.Token);
        await UntilAsync(() => Reader.Calls == 1);
        await dropped.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(async () => await first);
        _release.SetResult();
        await Task.Delay(500);

        (await ServerReadAtAsync(snaps[0])).ShouldBeNull("nothing half stored");
        (await CountCandidatesAsync(sessionId)).ShouldBe(1);

        (await CandidatesOfAsync(await ReadShelfAsync(client, sessionId, snaps[0]))).Count.ShouldBe(1);
        Reader.Calls.ShouldBe(2);
    }

    [Fact]
    public async Task The_application_stopping_still_cancels_a_read_under_way()
    {
        var (client, sessionId, snaps) = await ArrangeAsync();
        using var _ = client;
        HoldTheFirstRead();
        var first = ReadShelfAsync(client, sessionId, snaps[0]);
        await UntilAsync(() => Reader.Calls == 1);

        Factory.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();

        await UntilAsync(() => Reader.Cancelled == 1);
        (await ServerReadAtAsync(snaps[0])).ShouldBeNull();
        try
        {
            await first;
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException)
        {
            // the host is stopping; the answer does not matter
        }
    }
}
