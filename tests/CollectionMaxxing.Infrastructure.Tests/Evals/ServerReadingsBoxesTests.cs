using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CollectionMaxxing.Application.Evals;
using CollectionMaxxing.Application.ShelfReading;
using CollectionMaxxing.Infrastructure.Evals;
using CollectionMaxxing.Infrastructure.ShelfReading;
using CollectionMaxxing.TestSupport;
using CollectionMaxxing.TestSupport.Evals;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace CollectionMaxxing.Infrastructure.Tests.Evals;

/// <summary>The eval's server reading with the reader's boxes turn: the boxes are asked for and kept with the reading, and the reader cache key knows the new settings. Fake reader; no model.</summary>
public sealed class ServerReadingsBoxesTests : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    private readonly SyntheticGolden _golden = new();
    private readonly FakeTimeProvider _clock = new();
    private readonly ShelfReadGate _gate = new(Options.Create(new ShelfReadQueueOptions { QueueWaitSeconds = 1, QueueMaxWaiting = 0 }));
    private readonly CancellationTokenSource _patience = new(Patience);

    public void Dispose()
    {
        _patience.Cancel();
        _patience.Dispose();
        _gate.Dispose();
        _golden.Dispose();
    }

    private sealed class BoxingReader(FakeTimeProvider clock) : IShelfReader
    {
        public int Reads { get; private set; }

        public int Locates { get; private set; }

        public Task<ShelfReadResult> ReadAsync(byte[] jpeg, CancellationToken cancellationToken)
        {
            Reads++;
            clock.Advance(TimeSpan.FromSeconds(7));
            return Task.FromResult(new ShelfReadResult([new ShelfReadItem("Quiet Harbor Atlas", "", ShelfItemKind.Book), new ShelfReadItem("Lantern Row", "", ShelfItemKind.Book)], ShelfReadStatus.Ok)
            {
                Locate = _ =>
                {
                    Locates++;
                    clock.Advance(TimeSpan.FromSeconds(20));
                    return Task.FromResult<IReadOnlyList<ShelfBox?>>([new ShelfBox(0.1, 0.1, 0.05, 0.8), null]);
                },
            });
        }
    }

    private sealed class PassThrough : IShelfStillMaker
    {
        public byte[]? Make(byte[] picture) => picture;
    }

    private ServerReadings Readings(IShelfReader reader, ShelfReaderOptions? options = null) => new(
        new FileGoldenSet(Options.Create(new EvalsOptions { Enabled = true, GoldenPath = _golden.Golden, ResultsPath = _golden.Results })),
        reader,
        new PassThrough(),
        _gate,
        Options.Create(options ?? new ShelfReaderOptions { Endpoint = "http://127.0.0.1:1", Model = "example-vl" }),
        Options.Create(new EvalsOptions { Enabled = true, GoldenPath = _golden.Golden, ResultsPath = _golden.Results }),
        _clock,
        NullLogger<ServerReadings>.Instance);

    private string CacheFolder => Path.Combine(_golden.Results, "reader-cache");

    [Fact]
    public async Task The_boxes_are_asked_for_once_kept_with_the_reading_and_not_counted_in_the_reads_time()
    {
        _golden.AddSingle("c1", null);
        var reader = new BoxingReader(_clock);
        var readings = Readings(reader);

        var first = await readings.ReadAsync("c1", false, _patience.Token).WaitAsync(Patience);
        var again = await readings.ReadAsync("c1", false, _patience.Token).WaitAsync(Patience);

        reader.Reads.ShouldBe(1);
        reader.Locates.ShouldBe(1);
        first!.LatencyMs.ShouldBe(7000, "the titles' time; the boxes turn is extra");
        first.Result.Items[0].Box.ShouldBe(new ShelfBox(0.1, 0.1, 0.05, 0.8));
        first.Result.Items[1].Box.ShouldBeNull();
        again!.Result.Items[0].Box.ShouldBe(new ShelfBox(0.1, 0.1, 0.05, 0.8), "the cached reading keeps its boxes");
    }

    [Fact]
    public async Task A_new_boxes_setting_reads_again()
    {
        _golden.AddSingle("c1", null);
        var reader = new BoxingReader(_clock);
        ShelfReaderOptions Settings(Action<ShelfReaderOptions>? tweak = null)
        {
            var settings = new ShelfReaderOptions { Endpoint = "http://127.0.0.1:1", Model = "example-vl", BoxesTurn = true };
            tweak?.Invoke(settings);
            return settings;
        }

        await Readings(reader, Settings()).ReadAsync("c1", false, _patience.Token).WaitAsync(Patience);
        await Readings(reader, Settings()).ReadAsync("c1", false, _patience.Token).WaitAsync(Patience);
        reader.Reads.ShouldBe(1, "the same settings");

        await Readings(reader, Settings(o => o.BoxesTurn = false)).ReadAsync("c1", false, _patience.Token).WaitAsync(Patience);
        await Readings(reader, Settings(o => o.BoxesMaxTokens = 1200)).ReadAsync("c1", false, _patience.Token).WaitAsync(Patience);
        await Readings(reader, Settings(o => o.BoxesTimeoutSeconds = 30)).ReadAsync("c1", false, _patience.Token).WaitAsync(Patience);

        reader.Reads.ShouldBe(4);
        Directory.GetFiles(CacheFolder).Length.ShouldBe(4);
    }

    [Fact]
    public async Task With_the_boxes_turn_off_the_cache_key_is_the_one_the_reader_had_before_the_boxes_turn()
    {
        var photo = _golden.AddSingle("c1", null);
        var settings = new ShelfReaderOptions { Endpoint = "http://127.0.0.1:1", Model = "example-vl" };
        await Readings(new BoxingReader(_clock), settings).ReadAsync("c1", false, _patience.Token).WaitAsync(Patience);

        // The settings object exactly as it was hashed before the boxes turn existed: a deploy must not make every golden photo read again.
        var before = JsonSerializer.Serialize(new { ReaderVersion = ServerReadings.ReaderVersion, settings.Model, settings.Prompt, settings.MaxTokens, settings.MaxLongEdge, settings.MaxRepeats, settings.SecondLook, settings.SecondLookMaxTokens });
        var expected = Hex(SHA256.HashData(File.ReadAllBytes(photo))) + "-" + Hex(SHA256.HashData(Encoding.UTF8.GetBytes(before))) + ".json";

        Path.GetFileName(Directory.GetFiles(CacheFolder).Single()).ShouldBe(expected);
    }

    [Fact]
    public async Task A_boxes_setting_changes_the_key_only_while_the_boxes_turn_is_on()
    {
        _golden.AddSingle("c1", null);
        var reader = new BoxingReader(_clock);
        ShelfReaderOptions Settings(Action<ShelfReaderOptions> tweak)
        {
            var settings = new ShelfReaderOptions { Endpoint = "http://127.0.0.1:1", Model = "example-vl" };
            tweak(settings);
            return settings;
        }

        async Task ReadAsync(Action<ShelfReaderOptions> tweak) => await Readings(reader, Settings(tweak)).ReadAsync("c1", false, _patience.Token).WaitAsync(Patience);

        await ReadAsync(_ => { });
        await ReadAsync(o => o.BoxesMaxTokens = 1200);
        await ReadAsync(o => o.BoxesTimeoutSeconds = 30);
        reader.Reads.ShouldBe(1, "off: the boxes settings do not matter");

        await ReadAsync(o => o.BoxesTurn = true);
        reader.Reads.ShouldBe(2, "turning the boxes turn on reads again");
        await ReadAsync(o => { o.BoxesTurn = true; o.BoxesMaxTokens = 1200; });
        await ReadAsync(o => { o.BoxesTurn = true; o.BoxesTimeoutSeconds = 30; });
        reader.Reads.ShouldBe(4, "on: each boxes setting is part of the key");
    }

    private static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();
}
