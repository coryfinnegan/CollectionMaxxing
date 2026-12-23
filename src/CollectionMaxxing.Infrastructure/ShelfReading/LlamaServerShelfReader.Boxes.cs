using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using CollectionMaxxing.Application.ShelfReading;
using Microsoft.Extensions.Logging;

namespace CollectionMaxxing.Infrastructure.ShelfReading;

/// <summary>
/// The boxes turn: after the titles, one more turn on the same conversation asks where each listed title is, so a card can light its spine.
/// It never fails a read: a turn that errors, times out, is cut short or answers nonsense gives no boxes at all, and the titles stand.
/// </summary>
public sealed partial class LlamaServerShelfReader
{
    /// <summary>The boxes turn's question, word for word (the one that worked in the 2026-11-29 spike).</summary>
    internal const string BoxesPrompt =
        "For each item in your list, in the same order, give the bbox_2d [x1, y1, x2, y2] around its whole spine or cover in the photo, with its title copied exactly.";

    /// <summary>The model's boxes are integers 0 to 1000 relative to the picture sent, origin top left.</summary>
    private const double BoxScale = 1000;

    private static readonly object BoxesSchema = new
    {
        type = "object",
        properties = new
        {
            boxes = new
            {
                type = "array",
                items = new
                {
                    type = "object",
                    properties = new
                    {
                        bbox_2d = new { type = "array", items = new { type = "integer" }, minItems = 4, maxItems = 4 }, // the box before the title: the model places it better that way
                        title = new { type = "string" },
                    },
                    required = new[] { "bbox_2d", "title" },
                },
            },
        },
        required = new[] { "boxes" },
    };

    /// <summary>The messages before the boxes question: the first exchange unchanged, then the second look's when it added items (the list the model was asked about is then the whole one).</summary>
    private static object[] BoxesConversation(object firstMessage, string firstContent, string? secondContent) =>
        secondContent is null
            ? [firstMessage, new { role = "assistant", content = firstContent }]
            :
            [
                firstMessage,
                new { role = "assistant", content = firstContent },
                new { role = "user", content = SecondLookPrompt },
                new { role = "assistant", content = secondContent },
            ];

    private async Task<IReadOnlyList<ShelfBox?>> LocateAsync(ShelfReaderOptions settings, object[] before, IReadOnlyList<ShelfReadItem> items, CancellationToken caller)
    {
        var clock = Stopwatch.StartNew();
        var none = new ShelfBox?[items.Count];
        if (state?.IsStuck == true)
        {
            return none; // boxes are a nicety: they are never the trial
        }


        using var budget = CancellationTokenSource.CreateLinkedTokenSource(caller);
        budget.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, settings.BoxesTimeoutSeconds)));
        var outcome = "unavailable";
        try
        {
            object[] messages = [.. before, new { role = "user", content = BoxesPrompt }];
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(settings.Endpoint.TrimEnd('/') + "/v1/chat/completions"))
            {
                Content = JsonContent.Create(Body(settings, messages, settings.BoxesMaxTokens, "shelf_boxes", BoxesSchema)),
            };
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseContentRead, budget.Token);
            if (!response.IsSuccessStatusCode)
            {
                return Done(none, outcome);
            }

            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(budget.Token));
            var choices = doc.RootElement.GetProperty("choices");
            if (choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
            {
                return Done(none, "bad_answer");
            }

            var choice = choices[0];
            if (choice.TryGetProperty("finish_reason", out var finish) && string.Equals(finish.GetString(), "length", StringComparison.Ordinal))
            {
                return Done(none, "cut_short");
            }

            var boxes = MatchBoxes(choice.GetProperty("message").GetProperty("content").GetString() ?? "", items);
            return boxes is null ? Done(none, "bad_answer") : Done(boxes, "ok");
        }
        catch (OperationCanceledException) when (caller.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return Done(none, "timed_out");
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return Done(none, outcome);
        }

        ShelfBox?[] Done(ShelfBox?[] boxes, string ended)
        {
            var count = boxes.Count(b => b is not null);
            var milliseconds = (int)clock.ElapsedMilliseconds;
            LogBoxes(ended, count, items.Count, milliseconds);
            return boxes;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Shelf boxes turn ended {Outcome} with {Count} boxes for {Items} items in {Milliseconds} ms.")]
    private partial void LogBoxes(string outcome, int count, int items, int milliseconds);

    /// <summary>
    /// The boxes of an answer, one per item (null where an item has none), or null when the answer is nonsense: not the expected shape, too few
    /// usable boxes (fewer than half the items) or every box the same. A box is matched to the next unused answer with the item's title, so a title
    /// said twice takes its two boxes in order; a box outside the photo or with no size is no box. Coordinates are clamped to 0 to 1000 and divided by 1000.
    /// </summary>
    private static ShelfBox?[]? MatchBoxes(string content, IReadOnlyList<ShelfReadItem> items)
    {
        List<(string Title, ShelfBox? Box)> answered = [];
        using (var doc = JsonDocument.Parse(content))
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("boxes", out var list) || list.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            foreach (var entry in list.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object)
                {
                    answered.Add(("", null));
                    continue;
                }

                var title = entry.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() ?? "" : "";
                answered.Add((NormalisedTitle(title), entry.TryGetProperty("bbox_2d", out var b) ? BoxOf(b) : null));
            }
        }

        // Walk the answer beside the items. An answer entry that names the item takes its box; one that names none of the next items is that item's
        // entry with the title changed (the item has no box, the entry is used up); one that names a later item means this item was left out. One
        // mismatch therefore costs one item, never the items between it and a later entry that happens to read alike.
        var boxes = new ShelfBox?[items.Count];
        var titles = items.Select(item => NormalisedTitle(item.Title)).ToList();
        var next = 0;
        for (var i = 0; i < items.Count && next < answered.Count; i++)
        {
            if (answered[next].Title == titles[i])
            {
                boxes[i] = answered[next++].Box;
                continue;
            }

            var namesALaterItem = Enumerable.Range(i + 1, Math.Min(LookAhead, items.Count - i - 1)).Any(k => answered[next].Title == titles[k]);
            if (namesALaterItem)
            {
                continue; // the model left this item out
            }

            if (next + 1 < answered.Count && answered[next + 1].Title == titles[i])
            {
                boxes[i] = answered[next + 1].Box; // an extra entry came first
                next += 2;
                continue;
            }

            next++; // this item's entry, under a title that does not match: no box for it
        }

        var found = boxes.OfType<ShelfBox>().ToList();
        if (found.Count * 2 < items.Count || (found.Count > 1 && found.All(box => box == found[0])))
        {
            return null;
        }

        return boxes;
    }

    /// <summary>How many items after the current one an answer entry may name for the current item to count as left out.</summary>
    private const int LookAhead = 2;

    /// <summary>A title as letters and digits only, case-folded: punctuation, spacing and case the model changed do not matter.</summary>
    private static string NormalisedTitle(string title) =>
        new([.. title.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant)]);

    private static ShelfBox? BoxOf(JsonElement corners)
    {
        if (corners.ValueKind != JsonValueKind.Array || corners.GetArrayLength() != 4)
        {
            return null;
        }

        var v = new double[4];
        var i = 0;
        foreach (var corner in corners.EnumerateArray())
        {
            if (corner.ValueKind != JsonValueKind.Number || !corner.TryGetDouble(out var value) || !double.IsFinite(value))
            {
                return null;
            }

            v[i++] = Math.Clamp(value, 0, BoxScale);
        }

        var (x1, x2) = (Math.Min(v[0], v[2]), Math.Max(v[0], v[2]));
        var (y1, y2) = (Math.Min(v[1], v[3]), Math.Max(v[1], v[3]));
        return x2 - x1 > 0 && y2 - y1 > 0
            ? new ShelfBox(Round(x1 / BoxScale), Round(y1 / BoxScale), Round((x2 - x1) / BoxScale), Round((y2 - y1) / BoxScale))
            : null;
    }

    private static double Round(double value) => Math.Round(value, 4, MidpointRounding.AwayFromZero);
}
