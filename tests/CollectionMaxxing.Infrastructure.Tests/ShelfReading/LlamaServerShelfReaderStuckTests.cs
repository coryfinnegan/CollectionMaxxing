using System.Text.Json;
using CollectionMaxxing.Application.ShelfReading;
using CollectionMaxxing.Infrastructure.ShelfReading;
using CollectionMaxxing.Infrastructure.Tests.Providers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using Xunit;

namespace CollectionMaxxing.Infrastructure.Tests.ShelfReading;

/// <summary>
/// The reader giving up fast when the graphics card is busy, against WireMock. The reader's clocks are the test's own; WireMock's delays are real, so
/// the clock is moved in small steps with a short real pause after each.
/// </summary>
public sealed class LlamaServerShelfReaderStuckTests : IDisposable
{
    private const string Chat = "/v1/chat/completions";

    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 4, 0xFF, 0xD9];
    private static readonly TimeSpan Never = TimeSpan.FromSeconds(60);

    private readonly WireMockServer _server = LoopbackWireMock.Start();
    private readonly FakeTimeProvider _time = new();
    private readonly ShelfReaderState _state;
    private volatile bool _asleep;

    public LlamaServerShelfReaderStuckTests() =>
        _state = new ShelfReaderState(Options.Create(new ShelfReaderStuckOptions()), _time, NullLogger<ShelfReaderState>.Instance);

    public void Dispose() => _server.Dispose();

    private LlamaServerShelfReader Reader(Action<ShelfReaderOptions>? tweak = null)
    {
        var options = new ShelfReaderOptions { Endpoint = _server.Url!, Model = "test-model" };
        tweak?.Invoke(options);
        return new LlamaServerShelfReader(new HttpClient(), Options.Create(options), NullLogger<LlamaServerShelfReader>.Instance, _state, _time);
    }

    private void Props(TimeSpan? delay = null)
    {
        var response = Response.Create().WithStatusCode(200).WithBody(_ => JsonSerializer.Serialize(new { is_sleeping = _asleep }));
        _server.Given(Request.Create().WithPath("/props").UsingGet()).RespondWith(delay is { } d ? response.WithDelay(d) : response);
    }

    private void Reply(string content, TimeSpan? delay = null, object? timings = null, object? usage = null, int status = 200)
    {
        var body = JsonSerializer.Serialize(new { choices = new[] { new { message = new { role = "assistant", content }, finish_reason = "stop" } }, timings, usage });
        var response = Response.Create().WithStatusCode(status).WithHeader("Content-Type", "application/json").WithBody(body);
        _server.Given(Request.Create().WithPath(Chat).UsingPost()).RespondWith(delay is { } d ? response.WithDelay(d) : response);
    }

    private static string Cover() => JsonSerializer.Serialize(new { title = "Dune", creator = "", platform = "", edition = "", kind = "film", format = "dvd", shown = "packaged" });

    private const string Shelf = """{"items":[{"title":"Dune","creator":"","kind":"film"}]}""";

    private static object Timings(int tokens, double milliseconds) => new { predicted_n = tokens, predicted_ms = milliseconds };

    private int ChatCalls => _server.LogEntries.Count(e => e.RequestMessage!.Path == Chat);

    /// <summary>Moves the clock until the read ends or <paramref name="seconds"/> have passed; answers the seconds moved.</summary>
    private async Task<double> DriveAsync(Task read, double seconds)
    {
        var moved = 0.0;
        while (!read.IsCompleted && moved < seconds)
        {
            await Task.Delay(50);
            if (!read.IsCompleted)
            {
                _time.Advance(TimeSpan.FromSeconds(0.5));
                moved += 0.5;
            }
        }

        await Task.WhenAny(read, Task.Delay(200));
        return moved;
    }

    [Fact]
    public async Task A_cover_read_is_given_up_after_its_own_twenty_seconds_and_the_next_one_is_not_sent()
    {
        Props();
        Reply(Cover(), Never);
        var reader = Reader();

        var read = reader.ReadCoverAsync(Jpeg, default);
        var moved = await DriveAsync(read, 60);

        read.IsCompleted.ShouldBeTrue();
        (await read).Status.ShouldBe(ShelfReadStatus.TimedOut);
        moved.ShouldBeInRange(19.5, 24);
        _state.IsStuck.ShouldBeTrue();

        (await reader.ReadCoverAsync(Jpeg, default).WaitAsync(TimeSpan.FromSeconds(5))).Status.ShouldBe(ShelfReadStatus.Busy);
        (await reader.ReadAsync(Jpeg, default).WaitAsync(TimeSpan.FromSeconds(5))).Status.ShouldBe(ShelfReadStatus.Busy);
        _server.LogEntries.Count(e => e.RequestMessage!.Path == Chat).ShouldBeLessThanOrEqualTo(1, "a stuck reader is not asked");
    }

    [Fact]
    public async Task A_cover_read_behind_a_cold_load_gets_its_twenty_seconds_after_the_load_and_nothing_is_stuck()
    {
        _asleep = true;
        Props();
        Reply(Cover(), TimeSpan.FromSeconds(8), Timings(60, 900));

        var read = Reader().ReadCoverAsync(Jpeg, default);
        await DriveAsync(read, 35);
        read.IsCompleted.ShouldBeFalse("the model is still loading, so the cover's clock has not started");
        _asleep = false;
        await DriveAsync(read, 10);

        var result = await read.WaitAsync(TimeSpan.FromSeconds(30));
        result.Status.ShouldBe(ShelfReadStatus.Ok);
        _state.IsStuck.ShouldBeFalse();
    }

    [Fact]
    public async Task A_server_that_does_not_answer_props_is_loading_its_model()
    {
        Props(Never); // llama-server holds its queue lock while it loads, so /props waits for the load
        Reply(Cover(), Never);
        using var stop = new CancellationTokenSource();

        var read = Reader().ReadCoverAsync(Jpeg, stop.Token);
        await DriveAsync(read, 40);

        read.IsCompleted.ShouldBeFalse();
        _state.IsStuck.ShouldBeFalse();
        await stop.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => read);
    }

    [Fact]
    public async Task A_shelf_read_keeps_its_limit_and_its_timeout_makes_the_reader_stuck()
    {
        Props();
        Reply(Shelf, Never);

        var read = Reader(o => o.TimeoutSeconds = 40).ReadAsync(Jpeg, default);
        var moved = await DriveAsync(read, 90);

        (await read).Status.ShouldBe(ShelfReadStatus.TimedOut);
        moved.ShouldBeInRange(39.5, 45);
        _state.IsStuck.ShouldBeTrue();
    }

    [Fact]
    public async Task A_slow_answer_by_the_servers_own_timings_is_used_but_marks_the_reader_and_skips_the_second_look()
    {
        Reply(Shelf, timings: Timings(60, 24000)); // 2.5 tokens a second, as seen with the card busy

        var result = await Reader(o => o.BoxesTurn = true).ReadAsync(Jpeg, default);

        result.Status.ShouldBe(ShelfReadStatus.Ok);
        result.Items.ShouldHaveSingleItem().Title.ShouldBe("Dune");
        _state.IsStuck.ShouldBeTrue();
        (await result.Locate.ShouldNotBeNull()(default)).ShouldAllBe(box => box == null);
        ChatCalls.ShouldBe(1, "no second look and no boxes turn on a stuck reader");
    }

    [Theory]
    [InlineData(60, 900.0)] // 67 tokens a second, the usual
    [InlineData(5, 2000.0)] // too few tokens to judge
    public async Task A_normal_or_tiny_answer_marks_nothing(int tokens, double milliseconds)
    {
        Reply(Cover(), timings: Timings(tokens, milliseconds));

        (await Reader().ReadCoverAsync(Jpeg, default)).Status.ShouldBe(ShelfReadStatus.Ok);

        _state.IsStuck.ShouldBeFalse();
    }

    [Theory]
    [InlineData(10, true)]
    [InlineData(0, false)]
    public async Task Without_timings_the_tokens_over_the_time_taken_judge_an_answer_that_took_long_enough(int seconds, bool stuck)
    {
        Props();
        Reply(Cover(), TimeSpan.FromSeconds(1.5), usage: new { completion_tokens = 60 });

        var read = Reader().ReadCoverAsync(Jpeg, default);
        await Task.Delay(300);
        _time.Advance(TimeSpan.FromSeconds(seconds));

        (await read.WaitAsync(TimeSpan.FromSeconds(30))).Status.ShouldBe(ShelfReadStatus.Ok);
        _state.IsStuck.ShouldBe(stuck);
    }

    [Fact]
    public async Task A_server_error_marks_nothing()
    {
        Reply(Cover(), status: 500);

        (await Reader().ReadCoverAsync(Jpeg, default)).Status.ShouldBe(ShelfReadStatus.Unavailable);

        _state.IsStuck.ShouldBeFalse();
    }
}
