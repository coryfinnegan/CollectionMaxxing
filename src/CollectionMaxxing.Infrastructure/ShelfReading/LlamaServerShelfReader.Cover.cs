using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using CollectionMaxxing.Application.ShelfReading;
using CollectionMaxxing.Domain.Catalog;
using Microsoft.Extensions.Logging;

namespace CollectionMaxxing.Infrastructure.ShelfReading;

public sealed partial class LlamaServerShelfReader
{
    private static readonly Dictionary<string, ReleaseFormat> CoverFormats = new(StringComparer.Ordinal)
    {
        ["hardcover"] = ReleaseFormat.Hardcover,
        ["paperback"] = ReleaseFormat.Paperback,
        ["vhs"] = ReleaseFormat.Vhs,
        ["dvd"] = ReleaseFormat.Dvd,
        ["bluray"] = ReleaseFormat.Bluray,
        ["uhd_bluray"] = ReleaseFormat.UhdBluray,
        ["game_disc"] = ReleaseFormat.GameDisc,
        ["game_cartridge"] = ReleaseFormat.GameCartridge,
    };

    internal static readonly object CoverSchema = new
    {
        type = "object",
        properties = new
        {
            title = new { type = "string" },
            creator = new { type = "string" },
            platform = new { type = "string" },
            edition = new { type = "string" },
            kind = new { type = "string", @enum = new[] { "book", "film", "tv", "game" } },
            format = new { type = "string", @enum = new[] { "hardcover", "paperback", "book_unknown", "vhs", "dvd", "bluray", "uhd_bluray", "game_disc", "game_cartridge", "unknown" } },
            shown = new { type = "string", @enum = new[] { "packaged", "loose" } },
        },
        required = new[] { "title", "creator", "platform", "edition", "kind", "format", "shown" },
    };

    /// <summary>One chat completion about one item: no second look, no boxes turn, no retry.</summary>
    public async Task<ShelfReadResult> ReadCoverAsync(byte[] jpeg, CancellationToken cancellationToken)
    {
        var (settings, status) = Settings();
        if (settings is null)
        {
            return ShelfReadResult.Empty(status);
        }

        using var attempt = state?.TryBegin();
        if (state is not null && attempt is null)
        {
            return ShelfReadResult.Empty(ShelfReadStatus.Busy);
        }

        var clock = Stopwatch.StartNew();
        var started = Time.GetTimestamp();
        // Two limits: the whole of it (the model may have to load) and, once it is loaded, the read's own (WatchCoverAsync).
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(1, settings.TimeoutSeconds)), Time);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
        using var finished = new CancellationTokenSource();
        var loaded = true;
        var watch = WatchCoverAsync(settings, started, timeout, () => loaded = false, finished.Token);
        var httpStatus = 0;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(settings.Endpoint.TrimEnd('/') + "/v1/chat/completions"))
            {
                Content = JsonContent.Create(Body(settings, [FirstMessage(jpeg, settings.CoverPrompt)], settings.CoverMaxTokens, "cover_item", CoverSchema)),
            };
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token);
            httpStatus = (int)response.StatusCode;
            var result = ShelfReadResult.Empty(ShelfReadStatus.Unavailable);
            if (response.IsSuccessStatusCode)
            {
                using var reply = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
                result = InterpretCover(reply.RootElement);
                if (result.Status != ShelfReadStatus.Unavailable)
                {
                    attempt?.Answered(Speed(TokensOf(reply.RootElement), Time.GetElapsedTime(started), loaded));
                }
            }

            LogCoverRead(result.Status, result.Items.Count, (int)clock.ElapsedMilliseconds, httpStatus);
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            attempt?.TimedOut(); // a load never ends the read's own limit; past the whole limit it is no ordinary load
            LogCoverRead(ShelfReadStatus.TimedOut, 0, (int)clock.ElapsedMilliseconds, 0);
            return ShelfReadResult.Empty(ShelfReadStatus.TimedOut);
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or InvalidOperationException or KeyNotFoundException)
        {
            LogCoverRead(ShelfReadStatus.Unavailable, 0, (int)clock.ElapsedMilliseconds, httpStatus);
            return ShelfReadResult.Empty(ShelfReadStatus.Unavailable);
        }
        finally
        {
            await finished.CancelAsync();
            await watch; // it uses the token sources above
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Cover read ended {Status} with {Count} items in {Milliseconds} ms (HTTP {HttpStatus}).")]
    private partial void LogCoverRead(ShelfReadStatus status, int count, int milliseconds, int httpStatus);

    /// <summary>The one item of a cover answer. A cut-short or unreadable answer is no answer; an empty title is an answer that read nothing.</summary>
    private static ShelfReadResult InterpretCover(JsonElement reply)
    {
        var none = ShelfReadResult.Empty(ShelfReadStatus.Unavailable);
        var choices = reply.GetProperty("choices");
        if (choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
        {
            return none;
        }

        using var content = JsonDocument.Parse(choices[0].GetProperty("message").GetProperty("content").GetString() ?? "");
        var item = content.RootElement;
        if (item.ValueKind != JsonValueKind.Object)
        {
            return none;
        }

        string Field(string name) =>
            item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()!.Trim() : "";

        var title = Field("title");
        if (title.Length == 0)
        {
            return ShelfReadResult.Empty(ShelfReadStatus.Ok);
        }

        var kind = Field("kind") switch
        {
            "book" => ShelfItemKind.Book,
            "film" => ShelfItemKind.Film,
            "tv" => ShelfItemKind.Tv,
            "game" => ShelfItemKind.Game,
            _ => ShelfItemKind.None,
        };
        ReleaseFormat? format = CoverFormats.TryGetValue(Field("format"), out var known) ? known : null;
        return new ShelfReadResult(
            [new ShelfReadItem(title, Field("creator"), kind, Format: format, Platform: Field("platform"), Edition: Field("edition"), Loose: Field("shown") == "loose")],
            ShelfReadStatus.Ok);
    }
}
