using System.Globalization;
using CollectionMaxxing.Application.Scanning.Identify;
using CollectionMaxxing.Application.ShelfReading;

namespace CollectionMaxxing.Application.Evals;

/// <summary>
/// How well the server reader's boxes turn placed a photo's items, against the phone's own pieces (the <c>vision_pipeline</c> row's reads with a box,
/// whose lettering box is exact). Information only: it is not in <see cref="SliceMetrics"/>, the flattened metrics, the baseline or the regression check, and it
/// is kept on the run's <c>server_model</c> row. <see cref="Items"/> is how many items the reader listed, <see cref="Boxed"/> how many got a box,
/// <see cref="Matched"/> how many of those match one phone piece, <see cref="Contained"/> how many of those have the piece's centre inside the box,
/// and <see cref="MedianOffset"/> the median distance across the photo, as a share of its width, between the two centres.
/// </summary>
public sealed record ReaderBoxMeasure(int Items, int Boxed, int Matched, int Contained, double? MedianOffset)
{
    /// <summary>The share of a matched item's tokens (of the piece's words) the item's title must have for the two to be one spine.</summary>
    private const double MatchShare = 0.5;

    /// <summary>The measure of one photo, or null when the reader gave no box at all (the boxes turn was off, or it ended with none).</summary>
    public static ReaderBoxMeasure? Of(IReadOnlyList<ShelfReadItem> items, IReadOnlyList<EvalReadItemInput>? phone)
    {
        var boxed = items.Where(i => i.Box is not null).ToList();
        if (boxed.Count == 0)
        {
            return null;
        }

        var pieces = (phone ?? [])
            .Select(p => (Box: p.Read.Box?.Clamped(), Words: Words(p.Read.Title ?? p.Read.Text ?? string.Join(' ', p.Read.Lines ?? []))))
            .Where(p => p.Box is not null && p.Words.Count > 0)
            .Select(p => (Box: p.Box!.Value, p.Words))
            .ToList();

        var matched = 0;
        var contained = 0;
        var offsets = new List<double>();
        foreach (var item in boxed)
        {
            var box = item.Box!;
            var title = Words(item.Title);
            var scored = pieces.Select(p => (p.Box, Share: p.Words.Count(title.Contains) / (double)p.Words.Count)).Where(p => p.Share >= MatchShare).ToList();
            if (scored.Count == 0)
            {
                continue;
            }

            var best = scored.Max(p => p.Share);
            var winners = scored.Where(p => Math.Abs(p.Share - best) < 1e-9).ToList();
            if (winners.Count != 1)
            {
                continue; // two pieces read alike (a repeated title): which one is meant is not known, so it is not counted
            }

            var piece = winners[0].Box;
            var (cx, cy) = (piece.X + (piece.Width / 2), piece.Y + (piece.Height / 2));
            matched++;
            if (cx >= box.X && cx <= box.X + box.Width && cy >= box.Y && cy <= box.Y + box.Height)
            {
                contained++;
            }

            offsets.Add(Math.Abs(box.CentreX - cx));
        }

        return new ReaderBoxMeasure(items.Count, boxed.Count, matched, contained, Median(offsets));
    }

    /// <summary>One line for the report: ids and numbers only, never a title.</summary>
    public string Describe() =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{Boxed} of {Items} items boxed; {Contained} of {Matched} matched phone pieces have their centre inside the reader's box ({(Matched == 0 ? "n/a" : Math.Round(100.0 * Contained / Matched, 1) + "%")}); median horizontal offset {(MedianOffset is { } m ? m.ToString("0.###", CultureInfo.InvariantCulture) : "n/a")} of the photo's width");

    private static double? Median(List<double> values)
    {
        if (values.Count == 0)
        {
            return null;
        }

        values.Sort();
        var middle = values.Count / 2;
        return Math.Round(values.Count % 2 == 1 ? values[middle] : (values[middle - 1] + values[middle]) / 2, 4);
    }

    private static HashSet<string> Words(string text) =>
        [.. text.ToLowerInvariant().Split([' ', '\t', '\n', '\r', '.', ',', ':', ';', '-', '\'', '"', '!', '?', '(', ')', '&', '/'], StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length >= 3 || w.All(char.IsDigit))];
}
