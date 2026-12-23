using System.Net;
using CollectionMaxxing.Api.Tests.Support;
using CollectionMaxxing.Application.ShelfReading;
using CollectionMaxxing.Domain.Libraries;
using Microsoft.Extensions.DependencyInjection;

namespace CollectionMaxxing.Api.Tests.Scanning.ShelfRead;

// While the PC's reader is stuck, :read-shelf says "busy" at once, with a Retry-After, and nothing is asked of the reader.
public class ShelfReadStuckTests(ApiFixture api) : ShelfReadTest(api)
{
    private async Task<(HttpClient Client, Guid SessionId, Guid SnapId)> ArrangeAsync()
    {
        var library = await CreateLibraryAsync();
        await CatalogAsync("Star Fox 64", ScanData.Upc(9451));
        var client = As(library, LibraryRole.Editor);
        var sessionId = await StartSessionWithoutAutoCommitAsync(client, library.Id);
        var snapId = await IdentifyShelfSnapAsync(client, sessionId, "shelf_segment", Read(title: "Star Fox 64", kind: "game", year: 1996));
        Reader.Answer = _ => ScriptedReader.Found("Star Fox 64");
        return (client, sessionId, snapId);
    }

    private void GetStuck()
    {
        using var attempt = Factory.Services.GetRequiredService<ShelfReaderState>().TryBegin().ShouldNotBeNull();
        attempt.TimedOut();
    }

    [Fact]
    public async Task A_stuck_reader_is_answered_busy_at_once_with_the_time_to_wait_and_is_not_asked()
    {
        var (client, sessionId, snapId) = await ArrangeAsync();
        using var _ = client;
        GetStuck();

        var response = await ReadShelfAsync(client, sessionId, snapId);

        response.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        (await ProblemCodeAsync(response)).ShouldBe("scan.reader_busy");
        response.Headers.RetryAfter!.Delta!.Value.TotalSeconds.ShouldBeInRange(20, 30);
        Reader.Calls.ShouldBe(0);
        Stills.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task A_snap_already_read_still_answers_its_rows_while_the_reader_is_stuck()
    {
        var (client, sessionId, snapId) = await ArrangeAsync();
        using var _ = client;
        (await ReadShelfAsync(client, sessionId, snapId)).StatusCode.ShouldBe(HttpStatusCode.OK);
        GetStuck();

        (await ReadShelfAsync(client, sessionId, snapId)).StatusCode.ShouldBe(HttpStatusCode.OK);
        Reader.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task A_reader_that_says_it_is_busy_is_answered_busy_not_unavailable()
    {
        var (client, sessionId, snapId) = await ArrangeAsync();
        using var _ = client;
        Reader.Answer = _ => ShelfReadResult.Empty(ShelfReadStatus.Busy);

        var response = await ReadShelfAsync(client, sessionId, snapId);

        (await ProblemCodeAsync(response)).ShouldBe("scan.reader_busy");
    }
}
