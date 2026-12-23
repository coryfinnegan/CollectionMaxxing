using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CollectionMaxxing.Application.Evals;
using CollectionMaxxing.Application.ShelfReading;
using CollectionMaxxing.Infrastructure.ShelfReading;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CollectionMaxxing.Infrastructure.Evals;

/// <summary>
/// Reads the golden photos with the server's own shelf reader for the eval rows (ADR-033). The picture goes through the still maker, then the reader. The
/// answer is kept in <c>reader-cache/&lt;photo sha256&gt;-&lt;settings sha256&gt;.json</c> in <c>Evals:ResultsPath</c> (settings: the model, the prompt and the
/// reader's token, picture-size, repeat and boxes-turn limits), so a re-ground never reads a photo twice, while a new model, prompt, setting or picture reads again.
/// A picture of one item (<see cref="EvalShots.IsOneItem"/>) is read with the cover read, and its settings are its own (the cover prompt, schema, picture
/// size and token cap, and <see cref="CoverReaderVersion"/>), so neither kind of reading is ever served for the other. A
/// read that failed (unavailable, timed out) is not kept. Reads are taken one at a time: the reader has one slot, and each read takes its turn at
/// <see cref="ShelfReadGate"/>, the queue the scanner's own shelf reads wait in, so the two never read at once.
/// </summary>
public sealed class ServerReadings(
    IGoldenSet golden,
    IShelfReader reader,
    IShelfStillMaker stills,
    ShelfReadGate gate,
    IOptions<ShelfReaderOptions> reading,
    IOptions<EvalsOptions> evals,
    TimeProvider time,
    ILogger<ServerReadings> logger,
    int readerVersion = ServerReadings.ReaderVersion,
    ShelfReaderState? state = null) : IServerReadings
{
    private const string CacheFolder = "reader-cache";
    private const int MaxPictureBytes = 64 * 1024 * 1024;
    private const int MaxCacheBytes = 4 * 1024 * 1024;

    /// <summary>
    /// Part of the cache key. Bump it whenever the still maker (JPEG quality, orientation, resizing) or the reader's parsing of the model's answer or the turns it takes (the second look) changes, so a
    /// reading made by the older code is not served. The server file llama-server runs is identified by <c>ShelfReader:Model</c> only: a swapped model file needs a new name.
    /// </summary>
    public const int ReaderVersion = 2;

    /// <summary>As <see cref="ReaderVersion"/>, for cover reads only: bump it when the cover parsing changes, so no shelf is read again for it.</summary>
    public const int CoverReaderVersion = 1;

    /// <summary>After this many reads in a row that timed out, or as soon as the reader is stuck, no more are asked in this pass.</summary>
    public const int TimeoutsBeforeGivingUp = 3;

    private static readonly SemaphoreSlim OneAtATime = new(1, 1);

    // This class is made anew for each pass of the worker, so these are one pass's.
    private int _timeoutsInARow;
    private bool _gaveUp;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    public bool IsConfigured => evals.Value.Enabled && Settings() is { } s && !string.IsNullOrWhiteSpace(s.Endpoint);

    public string ReaderLabel => Settings() is { } s
        ? $"model {(string.IsNullOrWhiteSpace(s.Model) ? "(not named)" : s.Model)}, prompt hash {Hex(Sha(s.Prompt))[..12]}, cover prompt hash {Hex(Sha(s.CoverPrompt))[..12]}"
        : "reader settings not valid";

    public async Task<ServerReading?> ReadAsync(string photoId, bool cachedOnly, CancellationToken cancellationToken)
    {
        if (!IsConfigured || Settings() is not { } settings)
        {
            return null;
        }

        var picture = Load(photoId);
        if (picture is null)
        {
            return null;
        }

        var cover = EvalShots.IsOneItem(golden, photoId);
        var cachePath = CachePath(picture, settings, cover);
        await OneAtATime.WaitAsync(cancellationToken);
        try
        {
            if (cachePath is not null && Cached(cachePath, cover) is { } cached)
            {
                return cached;
            }

            if (cachedOnly)
            {
                return null;
            }

            if (_gaveUp || state?.RetryAfter is not null)
            {
                _gaveUp = true;
                return new ServerReading(ShelfReadResult.Empty(ShelfReadStatus.Busy), 0, cover);
            }

            var still = cover ? stills.MakeCover(picture) : stills.Make(picture);
            if (still is null)
            {
                return new ServerReading(ShelfReadResult.Empty(ShelfReadStatus.Unavailable), 0, cover);
            }

            // The reader is shared with the scanner's :read-shelf: one picture at a time, so this read takes the scanner's turn too.
            ShelfReadResult result;
            long elapsed;
            using (await gate.WaitTurnAsync(cancellationToken))
            {
                var started = time.GetTimestamp();
                result = cover ? await reader.ReadCoverAsync(still, cancellationToken) : await reader.ReadAsync(still, cancellationToken);
                elapsed = (long)time.GetElapsedTime(started).TotalMilliseconds; // the titles' time: the boxes turn is extra, and measured nowhere else
                if (result.Locate is { } locate && result.Status == ShelfReadStatus.Ok)
                {
                    result = result.WithBoxes(await locate(cancellationToken)); // never fails: no boxes on any trouble
                }
            }
            if (result.Status == ShelfReadStatus.Off)
            {
                return null;
            }

            _timeoutsInARow = result.Status == ShelfReadStatus.TimedOut ? _timeoutsInARow + 1 : 0;
            if (_timeoutsInARow >= TimeoutsBeforeGivingUp || result.Status == ShelfReadStatus.Busy || state?.IsStuck == true)
            {
                _gaveUp = true;
                logger.LogInformation("The server's reader is busy; no more photos are read in this pass.");
            }

            var served = new ServerReading(result, elapsed, cover);
            if (cachePath is not null && result.Status is ShelfReadStatus.Ok or ShelfReadStatus.CutShort)
            {
                Keep(cachePath, served);
            }

            return served;
        }
        finally
        {
            OneAtATime.Release();
        }
    }

    private ShelfReaderOptions? Settings()
    {
        try
        {
            return reading.Value;
        }
        catch (OptionsValidationException)
        {
            return null;
        }
    }

    private byte[]? Load(string photoId)
    {
        try
        {
            if (golden.OpenImage(photoId) is not { } image)
            {
                return null;
            }

            using var content = image.Content;
            if (image.Length > MaxPictureBytes)
            {
                return null;
            }

            using var memory = new MemoryStream((int)image.Length);
            content.CopyTo(memory);
            return memory.ToArray();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private string? CachePath(byte[] picture, ShelfReaderOptions settings, bool cover)
    {
        if (string.IsNullOrWhiteSpace(evals.Value.ResultsPath))
        {
            return null;
        }

        // With the boxes turn off the key is exactly what it was before the turn existed, so turning the code on re-reads nothing; its settings join only when it is on.
        var key = cover
            ? JsonSerializer.Serialize(new { Kind = "cover", ReaderVersion = readerVersion, CoverReaderVersion, settings.Model, Prompt = settings.CoverPrompt, Schema = LlamaServerShelfReader.CoverSchema, MaxTokens = settings.CoverMaxTokens, MaxLongEdge = settings.CoverMaxLongEdge })
            : settings.BoxesTurn
            ? JsonSerializer.Serialize(new { ReaderVersion = readerVersion, settings.Model, settings.Prompt, settings.MaxTokens, settings.MaxLongEdge, settings.MaxRepeats, settings.SecondLook, settings.SecondLookMaxTokens, settings.BoxesTurn, settings.BoxesMaxTokens, settings.BoxesTimeoutSeconds })
            : JsonSerializer.Serialize(new { ReaderVersion = readerVersion, settings.Model, settings.Prompt, settings.MaxTokens, settings.MaxLongEdge, settings.MaxRepeats, settings.SecondLook, settings.SecondLookMaxTokens });
        return Path.Combine(Path.GetFullPath(evals.Value.ResultsPath), CacheFolder, Hex(SHA256.HashData(picture)) + "-" + Hex(Sha(key)) + ".json");
    }

    private static ServerReading? Cached(string path, bool cover)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > MaxCacheBytes)
            {
                return null;
            }

            var entry = JsonSerializer.Deserialize<CacheEntry>(EvalFileIo.ReadAllText(path), Json);
            return entry is { Status: ShelfReadStatus.Ok or ShelfReadStatus.CutShort, Items: not null }
                ? new ServerReading(new ShelfReadResult([.. entry.Items], entry.Status), entry.LatencyMs, cover)
                : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return null; // read again
        }
    }

    private void Keep(string path, ServerReading read)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(temp, JsonSerializer.Serialize(new CacheEntry(read.Result.Status, [.. read.Result.Items], read.LatencyMs), Json));
            EvalFileIo.MoveReplace(temp, path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Only the type is logged: the message names a path.
            logger.LogWarning("A server reading could not be kept ({Failure}); it will be read again next time.", e.GetType().Name);
        }
        finally
        {
            try
            {
                if (File.Exists(temp))
                {
                    File.Delete(temp);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // a stray temp file is harmless
            }
        }
    }

    private static byte[] Sha(string text) => SHA256.HashData(Encoding.UTF8.GetBytes(text));

    private static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();

    private sealed record CacheEntry(ShelfReadStatus Status, List<ShelfReadItem> Items, long LatencyMs);
}
