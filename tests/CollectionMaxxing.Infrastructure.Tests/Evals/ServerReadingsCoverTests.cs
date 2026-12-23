using CollectionMaxxing.Application.Evals;
using CollectionMaxxing.Application.ShelfReading;
using CollectionMaxxing.Infrastructure.Evals;
using CollectionMaxxing.Infrastructure.ShelfReading;
using CollectionMaxxing.TestSupport.Evals;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace CollectionMaxxing.Infrastructure.Tests.Evals;

/// <summary>
/// A golden photo of one item is read with the cover read, and its kept reading is its own: a shelf reading of the same picture never stands in
/// for it, and changing a cover setting reads covers again without reading a shelf again. A fake reader; no model, no network.
/// </summary>
public sealed class ServerReadingsCoverTests : IDisposable
{
    private readonly SyntheticGolden _golden = new();
    private readonly ShelfReadGate _gate = new(Options.Create(new ShelfReadQueueOptions { QueueWaitSeconds = 1, QueueMaxWaiting = 0 }));

    public void Dispose()
    {
        _gate.Dispose();
        _golden.Dispose();
    }

    private sealed class Reader(Func<ShelfReadResult>? cover = null) : IShelfReader
    {
        public int Shelves { get; private set; }

        public int Covers { get; private set; }

        public Task<ShelfReadResult> ReadAsync(byte[] jpeg, CancellationToken cancellationToken)
        {
            Shelves++;
            return Task.FromResult(new ShelfReadResult([new ShelfReadItem("Shelf Words", "", ShelfItemKind.Book)], ShelfReadStatus.Ok));
        }

        public Task<ShelfReadResult> ReadCoverAsync(byte[] jpeg, CancellationToken cancellationToken)
        {
            Covers++;
            return Task.FromResult(cover?.Invoke() ?? new ShelfReadResult([new ShelfReadItem("Cover Words", "", ShelfItemKind.Film)], ShelfReadStatus.Ok));
        }
    }

    private sealed class Stills : IShelfStillMaker
    {
        public int Covers { get; private set; }

        public byte[]? Make(byte[] picture) => picture;

        public byte[]? MakeCover(byte[] picture)
        {
            Covers++;
            return picture;
        }
    }

    private static ShelfReaderOptions Settings(Action<ShelfReaderOptions>? change = null)
    {
        var options = new ShelfReaderOptions { Endpoint = "http://127.0.0.1:1", Model = "example-vl" };
        change?.Invoke(options);
        return options;
    }

    private ServerReadings Readings(IShelfReader reader, ShelfReaderOptions? options = null, IShelfStillMaker? stills = null)
    {
        var evals = Options.Create(new EvalsOptions { Enabled = true, GoldenPath = _golden.Golden, ResultsPath = _golden.Results });
        return new(
            new FileGoldenSet(evals), reader, stills ?? new Stills(), _gate, Options.Create(options ?? Settings()), evals, new FakeTimeProvider(),
            NullLogger<ServerReadings>.Instance);
    }

    private static Task<ServerReading?> Read(ServerReadings readings, string photoId) => readings.ReadAsync(photoId, false, CancellationToken.None);

    [Theory]
    [InlineData(null)]
    [InlineData("single_cover")]
    [InlineData("loose_item")]
    public async Task A_single_photo_and_a_shelf_photo_labelled_one_item_are_read_as_covers(string? shelfShot)
    {
        var id = shelfShot is null ? "c1" : "s1";
        if (shelfShot is null)
        {
            _golden.AddSingle(id, null);
        }
        else
        {
            _golden.AddShelf(id, [new SyntheticGolden.ShelfItem("Quiet Harbor Atlas", "book", null, 2001)], shotKind: shelfShot);
        }

        var reader = new Reader();
        var stills = new Stills();

        var reading = await Read(Readings(reader, stills: stills), id);

        reading!.Cover.ShouldBeTrue();
        reading.Result.Items.Single().Title.ShouldBe("Cover Words");
        (reader.Covers, reader.Shelves, stills.Covers).ShouldBe((1, 0, 1));
    }

    [Fact]
    public async Task A_shelf_photo_is_still_read_as_a_shelf()
    {
        _golden.AddShelf("s1", [new SyntheticGolden.ShelfItem("Quiet Harbor Atlas", "book", null, 2001)]);
        var reader = new Reader();

        var reading = await Read(Readings(reader), "s1");

        reading!.Cover.ShouldBeFalse();
        (reader.Covers, reader.Shelves).ShouldBe((0, 1));
    }

    [Fact]
    public async Task A_cover_setting_reads_a_cover_again_and_a_kept_shelf_reading_stays_good()
    {
        _golden.AddSingle("c1", null);
        _golden.AddShelf("s1", [new SyntheticGolden.ShelfItem("Quiet Harbor Atlas", "book", null, 2001)]);
        var reader = new Reader();
        await Read(Readings(reader), "c1");
        await Read(Readings(reader), "s1");
        await Read(Readings(reader), "c1");
        (reader.Covers, reader.Shelves).ShouldBe((1, 1));

        foreach (var change in new Action<ShelfReaderOptions>[] { o => o.CoverPrompt = "Name it.", o => o.CoverMaxLongEdge = 512, o => o.CoverMaxTokens = 99 })
        {
            await Read(Readings(reader, Settings(change)), "c1");
            await Read(Readings(reader, Settings(change)), "s1");
        }

        (reader.Covers, reader.Shelves).ShouldBe((4, 1));
    }

    [Fact]
    public async Task A_shelf_reading_of_the_same_picture_is_not_reused_for_a_cover()
    {
        _golden.AddShelf("s1", [new SyntheticGolden.ShelfItem("Quiet Harbor Atlas", "book", null, 2001)]);
        var reader = new Reader();
        await Read(Readings(reader), "s1");
        _golden.AddShelf("s1", [new SyntheticGolden.ShelfItem("Quiet Harbor Atlas", "book", null, 2001)], shotKind: "single_cover");

        var reading = await Read(Readings(reader), "s1");

        reading!.Result.Items.Single().Title.ShouldBe("Cover Words");
        reader.Covers.ShouldBe(1);
    }

    /// <summary>The settings half of a kept reading's file name, for a picture read once with the settings below.</summary>
    private async Task<string> KeptKey(string photoId, Action<ShelfReaderOptions>? change = null)
    {
        var folder = Path.Combine(_golden.Results, "reader-cache");
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, recursive: true);
        }

        await Read(Readings(new Reader(), Settings(o =>
        {
            o.Prompt = "List the spines.";
            o.CoverPrompt = "Name the cover.";
            o.MaxTokens = 4000;
            o.MaxLongEdge = 2048;
            o.MaxRepeats = 3;
            o.SecondLook = true;
            o.SecondLookMaxTokens = 900;
            o.BoxesTurn = false;
            o.BoxesMaxTokens = 800;
            o.BoxesTimeoutSeconds = 20;
            o.CoverMaxTokens = 300;
            o.CoverMaxLongEdge = 1024;
            change?.Invoke(o);
        })), photoId);
        return Path.GetFileNameWithoutExtension(Directory.GetFiles(folder).Single()).Split('-')[1];
    }

    [Fact]
    public async Task A_cover_reading_is_keyed_by_the_model()
    {
        _golden.AddSingle("c1", null);

        (await KeptKey("c1", o => o.Model = "other-vl")).ShouldNotBe(await KeptKey("c1"));
    }

    /// <summary>The literal covers what no setting reaches: the cover schema and the cover reader version are in the key.</summary>
    [Fact]
    public async Task A_cover_reading_is_keyed_by_the_schema_and_the_cover_reader_version()
    {
        _golden.AddSingle("c1", null);

        (await KeptKey("c1")).ShouldBe("7c642e7972c2675d2555f1861b67e670a3ceba77e0a31df7c5c0028ad75ca9ee");
    }

    /// <summary>The literal is the key main makes with these settings, so a shelf reading kept before covers had their own read is still found.</summary>
    [Fact]
    public async Task A_shelf_reading_with_the_boxes_turn_on_keeps_its_key()
    {
        _golden.AddShelf("s1", [new SyntheticGolden.ShelfItem("Quiet Harbor Atlas", "book", null, 2001)]);

        (await KeptKey("s1", o => o.BoxesTurn = true)).ShouldBe("a3f26c7626c917c6c72fe91f49afe25ae62dc30127b21573e34571bf673e9718");
    }

    [Theory]
    [InlineData(ShelfReadStatus.TimedOut)]
    [InlineData(ShelfReadStatus.Unavailable)]
    public async Task A_cover_read_that_timed_out_or_failed_is_not_kept(ShelfReadStatus status)
    {
        _golden.AddSingle("c1", null);
        var reader = new Reader(() => ShelfReadResult.Empty(status));

        var first = await Read(Readings(reader), "c1");
        await Read(Readings(reader), "c1");

        first!.Result.Status.ShouldBe(status);
        reader.Covers.ShouldBe(2);
    }
}
