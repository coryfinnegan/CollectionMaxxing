using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace CollectionMaxxing.Infrastructure.ShelfReading;

/// <summary>
/// What tells a loading model from a stuck one, and how fast an answer came. llama-server (b12282) answers <c>/props</c> without waking the model:
/// <c>is_sleeping</c> is true while it is unloaded, and while it loads again it holds the lock that answer needs, so <c>/props</c> says nothing until the
/// load is done. <c>/health</c> says "ok" through both, so it is not asked. A busy card holds neither: <c>/props</c> answers at once, "not sleeping".
/// </summary>
public sealed partial class LlamaServerShelfReader
{
    /// <summary>How long <c>/props</c> may take to answer before the server counts as loading.</summary>
    private static readonly TimeSpan PropsPatience = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan LoadPoll = TimeSpan.FromSeconds(1);

    /// <summary>Fewer tokens than this say nothing about speed.</summary>
    private const int TokensToJudge = 16;

    /// <summary>Without the server's timings the time includes the picture and the network, so only a read at least this long is judged (a usual cover takes 1.4 s, a shelf 12 to 30 s at full speed).</summary>
    private static readonly TimeSpan TimeToJudge = TimeSpan.FromSeconds(8);

    private TimeProvider Time => time ?? TimeProvider.System;

    private sealed record TokenCount(int Tokens, double? Milliseconds);

    /// <summary>The answer's own <c>timings</c> (tokens written and the time writing them, no load in it), else its token count.</summary>
    private static TokenCount? TokensOf(JsonElement reply)
    {
        if (reply.TryGetProperty("timings", out var timings) && timings.ValueKind == JsonValueKind.Object
            && timings.TryGetProperty("predicted_n", out var n) && n.TryGetInt32(out var written)
            && timings.TryGetProperty("predicted_ms", out var ms) && ms.TryGetDouble(out var milliseconds) && milliseconds > 0)
        {
            return new TokenCount(written, milliseconds);
        }

        return reply.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object
            && usage.TryGetProperty("completion_tokens", out var c) && c.TryGetInt32(out var tokens)
                ? new TokenCount(tokens, null)
                : null;
    }

    /// <summary>Tokens a second, or null when the answer cannot be judged.</summary>
    private static double? Speed(TokenCount? count, TimeSpan elapsed, bool loaded)
    {
        if (count is null || count.Tokens < TokensToJudge)
        {
            return null;
        }

        if (count.Milliseconds is { } milliseconds)
        {
            return count.Tokens * 1000 / milliseconds;
        }

        return loaded && elapsed >= TimeToJudge ? count.Tokens / elapsed.TotalSeconds : null;
    }

    /// <summary>
    /// Holds a cover read to its own limit (<see cref="ShelfReaderOptions.CoverTimeoutSeconds"/>), counted from the moment the model is loaded: a read still
    /// unanswered after a few seconds asks whether the server is loading, and while it is, the read's clock has not started. It asks once more before it
    /// gives the read up. <paramref name="read"/> is cancelled when the limit passes. Never throws.
    /// </summary>
    private async Task WatchCoverAsync(ShelfReaderOptions settings, long started, CancellationTokenSource read, Action sawLoad, CancellationToken finished)
    {
        try
        {
            using var either = CancellationTokenSource.CreateLinkedTokenSource(finished, read.Token);
            var token = either.Token;
            var own = TimeSpan.FromSeconds(settings.CoverTimeoutSeconds);
            var from = started;
            var probe = TimeSpan.FromSeconds(Math.Min(settings.LoadProbeAfterSeconds, settings.CoverTimeoutSeconds));
            await Task.Delay(probe, Time, token);
            while (true)
            {
                if (await IsLoadingAsync(settings, token))
                {
                    sawLoad();
                    do
                    {
                        await Task.Delay(LoadPoll, Time, token);
                    }
                    while (await IsLoadingAsync(settings, token));

                    from = Time.GetTimestamp();
                }

                var left = own - Time.GetElapsedTime(from);
                if (left <= TimeSpan.Zero)
                {
                    await read.CancelAsync();
                    return;
                }

                await Task.Delay(left, Time, token);
            }
        }
        catch (OperationCanceledException)
        {
            // the read ended, or its whole limit passed
        }
        catch (ObjectDisposedException)
        {
            // the read is over
        }
    }

    private async Task<bool> IsLoadingAsync(ShelfReaderOptions settings, CancellationToken cancellationToken)
    {
        using var patience = new CancellationTokenSource(PropsPatience, Time);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, patience.Token);
        try
        {
            using var response = await http.GetAsync(new Uri(settings.Endpoint.TrimEnd('/') + "/props"), either.Token);
            if (response.StatusCode == System.Net.HttpStatusCode.ServiceUnavailable)
            {
                return true; // "Loading model": the server has only just started
            }

            if (!response.IsSuccessStatusCode)
            {
                return false;
            }

            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(either.Token));
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("is_sleeping", out var sleeping)
                && sleeping.ValueKind == JsonValueKind.True;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            LogPropsSilent();
            return true;
        }
        catch (Exception e) when (e is HttpRequestException or JsonException)
        {
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "The shelf reader did not answer /props in time, so it is loading its model.")]
    private partial void LogPropsSilent();
}
