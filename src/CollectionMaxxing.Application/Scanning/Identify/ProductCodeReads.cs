using CollectionMaxxing.Application.GameSerials;
using CollectionMaxxing.Domain.Catalog;

namespace CollectionMaxxing.Application.Scanning.Identify;

/// <summary>
/// Identifies a read by the product code printed on the cartridge or disc (ADR-031). A label's stylised art defeats both the text
/// reader and the on-device model, but the code is plain print, and the bundled table says which game it belongs to. When the code
/// names exactly one game on the platform the read names (or any, when it names none), the read becomes that game: its title and
/// platform replace the read's, its kind is a game, and the search and the scorer go on as for any read. Everything else the read
/// claimed (year, studio, completeness) stays a claim to check. When the code names no game, several games or is not a code, the
/// read is returned untouched. Pure.
/// </summary>
public static class ProductCodeReads
{
    /// <summary>The most codes one read is looked up by: its own and the alternatives the phone sent.</summary>
    public const int MaxCodes = 4;

    /// <param name="facts">The read as the phone sent it.</param>
    /// <param name="productCode">The code the phone found in the picture's text; may be anything, or null.</param>
    /// <param name="serials">The table of codes.</param>
    /// <param name="alternatives">
    /// The other codes the cover printed, when it printed two or more and the phone could not tell which was misread. With several codes,
    /// the read becomes a game only when the codes that name a game all name the same one.
    /// </param>
    public static ReadFacts Resolve(ReadFacts facts, string? productCode, IGameSerialLookup serials, IReadOnlyList<string>? alternatives = null)
    {
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(serials);

        var codes = CodesOf(productCode, alternatives);
        if (codes.Count == 0)
        {
            return facts;
        }

        if (codes.Count == 1)
        {
            var games = Named(codes[0], facts, serials);
            return games.Count == 1 ? Become(facts, codes[0], games[0]) : facts;
        }

        // Several codes: a wrong one costs a wrong title, so the read changes only when every code that names a game names the same one.
        (string Code, GameSerialMatch Game)? found = null;
        foreach (var code in codes)
        {
            var games = Named(code, facts, serials);
            if (games.Count > 1)
            {
                return facts;
            }

            if (games.Count == 0)
            {
                continue;
            }

            if (found is { } first && (first.Game.Title, first.Game.Platform) != (games[0].Title, games[0].Platform))
            {
                return facts;
            }

            found ??= (code, games[0]);
        }

        return found is { } one ? Become(facts, one.Code, one.Game) : facts;
    }

    /// <summary>The normal forms of the read's code and its alternatives, in that order, without repeats and without what is not a code; at most <see cref="MaxCodes"/>.</summary>
    public static IReadOnlyList<string> CodesOf(string? productCode, IReadOnlyList<string>? alternatives) =>
        [.. new[] { productCode }.Concat(alternatives ?? [])
            .Select(ProductCode.Normalize)
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .Take(MaxCodes)];

    private static List<GameSerialMatch> Named(string code, ReadFacts facts, IGameSerialLookup serials) =>
        [.. serials.Find(code, facts.Platform).DistinctBy(m => (m.Title, m.Platform))];

    private static ReadFacts Become(ReadFacts facts, string code, GameSerialMatch game) => facts with
    {
        Title = game.Title,
        Platform = game.Platform,
        Kind = WorkKind.Game,

        // A film or book format cannot be a game's; one a game comes in (cartridge, disc) stays.
        Format = facts.Format is { } format && ReleaseFormats.Fits(format, WorkKind.Game) ? format : null,
        ProductCode = code,
        ReadAs = facts.SearchText,
    };
}
