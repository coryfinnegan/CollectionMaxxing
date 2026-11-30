using CollectionMaxxing.Application.Evals;
using CollectionMaxxing.Application.Scanning.Identify;
using CollectionMaxxing.Domain.Catalog.Matching;

namespace CollectionMaxxing.Application.Scanning.ShelfReading;

// The guardrails of #877: further conditions of the per-read test of PcShelfUpgrade.Decide, each only able to leave a Vision read out.
// A kept copy (R2) and a server read are never asked. Measured on the eval: 11 wrong rows out, no right row lost.
public static partial class PcShelfUpgrade
{
    /// <summary>A word is a banner word when it is printed (read title or lines, loosely) on at least this many spines of the photo.</summary>
    public const int MinBannerSpines = 3;

    /// <summary>A word of fewer letters than this is never a banner word.</summary>
    public const int MinBannerLetters = 3;

    /// <summary>At least <see cref="NameSharePart"/> of every <see cref="NameShareOf"/> title words of a read must be a creator's name's words for the read to be that name.</summary>
    private const int NameShareOf = 3;

    private const int NameSharePart = 2;

    /// <summary>
    /// G1. The families with the most server reads on the photo (a server read's family is its release's kind, else the kind it was read as).
    /// Families tied for most all count; none when no server read has a family.
    /// </summary>
    private static HashSet<KindFamily> LeadingFamilies(IReadOnlyList<ShelfRead> server)
    {
        var counts = server.Select(read => FamilyOf(read.BestKind ?? read.ReadKind)).OfType<KindFamily>().GroupBy(family => family).ToList();
        if (counts.Count == 0)
        {
            return [];
        }

        var most = counts.Max(group => group.Count());
        return [.. counts.Where(group => group.Count() == most).Select(group => group.Key)];
    }

    /// <summary>
    /// G4c. The title words of a read that count towards <see cref="MinVisionWords"/>: distinct, with a letter, and not a roman numeral
    /// ("+1 10 56" has none, "Catch 22" has one).
    /// </summary>
    private static int RealDistinctWords(string? title) =>
        DistinctWords(title).Count(word => word.Any(char.IsLetter) && !RomanNumeral().IsMatch(word));

    /// <summary>
    /// The loose word match: the same word, or within one edit per <see cref="RunTogetherLettersPerEdit"/> letters of the longer word
    /// (the measure of <see cref="ReadsTheTitle"/>), so words under that many letters must be equal. Words come normalised.
    /// </summary>
    private static bool LooseMatch(string a, string b) =>
        a == b || EditDistance(a, b) <= Math.Max(a.Length, b.Length) / RunTogetherLettersPerEdit;

    private static bool HasLoose(IEnumerable<string> words, string word) => words.Any(other => LooseMatch(word, other));

    /// <summary>The words of a text, normalised (<see cref="TitleNormalizer"/>), stop words and short words out, numbers left out.</summary>
    private static List<string> WordsOf(string? text) =>
        string.IsNullOrWhiteSpace(text)
            ? []
            : [.. PrintSupport.TitleWords(TitleNormalizer.Normalize(text)).Where(word => !word.All(char.IsDigit))];

    /// <summary>The words of a release's title as its normalised title splits them (numbers are kept: "Contact 2" is two words).</summary>
    private static HashSet<string> ReleaseWords(string? title) =>
        string.IsNullOrWhiteSpace(title) ? [] : [.. PrintSupport.TitleWords(TitleNormalizer.Normalize(title))];

    /// <summary>What a read shows of itself: the words of its read title and of its lines.</summary>
    private static List<string> ShownWords(ShelfRead read) =>
        [.. WordsOf(read.ReadTitle), .. (read.Lines ?? []).SelectMany(WordsOf)];

    /// <summary>
    /// G2a, the banner words of a photo: the Vision reads are grouped into spines (boxes sharing at least half of the smaller box,
    /// <see cref="ReadBox.SamePlaceAs"/>, are one spine; a read with no box is its own), and a word of at least
    /// <see cref="MinBannerLetters"/> letters that is printed (loosely) on at least <see cref="MinBannerSpines"/> spines is a banner word.
    /// </summary>
    private static List<string> BannerWordsOf(IReadOnlyList<ShelfRead> vision)
    {
        var groups = new List<List<int>>();
        for (var i = 0; i < vision.Count; i++)
        {
            var box = vision[i].Box;
            var group = box is { } mine
                ? groups.FirstOrDefault(g => g.Any(j => vision[j].Box is { } other && mine.SamePlaceAs(other)))
                : null;
            if (group is null)
            {
                groups.Add([i]);
            }
            else
            {
                group.Add(i);
            }
        }

        var spines = groups.Select(g => g.SelectMany(i => ShownWords(vision[i])).ToHashSet(StringComparer.Ordinal)).ToList();
        return [.. spines.SelectMany(spine => spine).Where(word => word.Length >= MinBannerLetters).Distinct()
            .Where(word => spines.Count(spine => HasLoose(spine, word)) >= MinBannerSpines)];
    }

    /// <summary>G2a. Whether all of the read's title words (numbers left out; at least one) are banner words.</summary>
    private static bool IsBannerOnly(ShelfRead read, List<string> banner)
    {
        var words = WordsOf(read.ReadTitle);
        return words.Count > 0 && words.All(word => HasLoose(banner, word));
    }

    /// <summary>The word lists of every creator name a server read carries: the creator it read, and its best release's creators.</summary>
    private static List<List<string>> ServerCreatorNames(IReadOnlyList<ShelfRead> server) =>
        [.. server.SelectMany(read => (read.BestCreators ?? []).Prepend(read.ReadCreator)).Select(WordsOf).Where(words => words.Count > 0)];

    /// <summary>
    /// G4a. Whether the read is a creator's name a server read has: at least two thirds of its title words loosely match the name's words,
    /// and its best release's title shares a word loosely with the name (the catalogue matched the name to something about them).
    /// </summary>
    private static bool IsServersCreatorName(ShelfRead read, List<List<string>> names)
    {
        var words = WordsOf(read.ReadTitle);
        if (words.Count == 0)
        {
            return false;
        }

        var best = WordsOf(read.BestTitle);
        return names.Any(name =>
            words.Count(word => HasLoose(name, word)) * NameShareOf >= words.Count * NameSharePart
            && best.Any(word => HasLoose(name, word)));
    }

    /// <summary>
    /// G4b. Whether the read's best release is part of a server read's best release: its title words are a strict subset of the
    /// server's, or the server's are a strict subset of its own and none of the extra words is (loosely) in the read's title or lines.
    /// </summary>
    private static bool IsPartOfServerRelease(ShelfRead read, IReadOnlyList<ShelfRead> server)
    {
        var mine = ReleaseWords(read.BestTitle);
        if (mine.Count == 0)
        {
            return false;
        }

        var shown = ShownWords(read);
        foreach (var other in server)
        {
            var theirs = ReleaseWords(other.BestTitle);
            if (theirs.Count == 0 || theirs.SetEquals(mine))
            {
                continue;
            }

            if (mine.IsProperSubsetOf(theirs) || (theirs.IsProperSubsetOf(mine) && !mine.Except(theirs).Any(word => HasLoose(shown, word))))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The fewest letters the last word of a creator's name needs to stand for the name: a short one is a first name or a particle.</summary>
    public const int MinCreatorLastWordLetters = 4;

    /// <summary>
    /// D2. The base title of a release title: the text before its first colon or spaced dash, normalised, and the text after it. Null
    /// when it has no subtitle or nothing is left of the base.
    /// </summary>
    private static (string Base, string Subtitle)? SplitSubtitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        var cut = new[] { title.IndexOf(':', StringComparison.Ordinal), title.IndexOf(" - ", StringComparison.Ordinal), title.IndexOf(" – ", StringComparison.Ordinal), title.IndexOf(" — ", StringComparison.Ordinal) }
            .Where(index => index > 0).DefaultIfEmpty(-1).Min();
        if (cut < 0)
        {
            return null;
        }

        var baseTitle = TitleNormalizer.Normalize(title[..cut]);
        return baseTitle.Length == 0 ? null : (baseTitle, title[(cut + 1)..]);
    }

    /// <summary>
    /// D2. When one read's best title is the other's base title (they differ once normalised), both years are known and equal, and no
    /// subtitle word the server's read title lacks is (loosely) in the Vision read's read title: the shared base title. Otherwise null.
    /// A Vision read that shows the subtitle in what it read ("Highlander: Counterfeit" beside "Highlander") is another item.
    /// </summary>
    private static (string Base, IReadOnlyList<string> Subtitle)? SubtitlePair(ShelfRead server, ShelfRead vision)
    {
        if (server.BestTitle is not { } serverTitle || vision.BestTitle is not { } visionTitle
            || server.BestYear is not { } serverYear || vision.BestYear is not { } visionYear || serverYear != visionYear)
        {
            return null;
        }

        var serverNormal = TitleNormalizer.Normalize(serverTitle);
        var visionNormal = TitleNormalizer.Normalize(visionTitle);
        if (serverNormal.Length == 0 || visionNormal.Length == 0 || serverNormal == visionNormal)
        {
            return null;
        }

        (string Base, string Subtitle)? split =
            SplitSubtitle(visionTitle) is { } fromVision && fromVision.Base == serverNormal ? fromVision
            : SplitSubtitle(serverTitle) is { } fromServer && fromServer.Base == visionNormal ? fromServer
            : null;
        if (split is not { } found)
        {
            return null;
        }

        var subtitle = WordsOf(found.Subtitle);
        var serverShown = WordsOf(server.ReadTitle);
        var visionShown = WordsOf(vision.ReadTitle);
        return subtitle.Any(word => !HasLoose(serverShown, word) && HasLoose(visionShown, word)) ? null : (found.Base, subtitle);
    }

    /// <summary>The word lists of every creator name a read carries: the creator it read, and its best release's creators.</summary>
    private static List<List<string>> CreatorNamesOf(ShelfRead read) =>
        [.. (read.BestCreators ?? []).Prepend(read.ReadCreator).Select(WordsOf).Where(words => words.Count > 0)];

    /// <summary>
    /// D5. Whether a piece reads one of the read's creators' names: at least two thirds of the piece's words loosely match the name's words,
    /// and the name's last word (at least <see cref="MinCreatorLastWordLetters"/> letters) is loosely among them.
    /// </summary>
    private static bool ReadsCreatorOf(ShelfRead read, ShelfRead piece)
    {
        var words = WordsOf(piece.ReadTitle);
        return words.Count > 0 && CreatorNamesOf(read).Any(name =>
            words.Count(word => HasLoose(name, word)) * NameShareOf >= words.Count * NameSharePart
            && name[^1].Length >= MinCreatorLastWordLetters && HasLoose(words, name[^1]));
    }

    /// <summary>
    /// D5, after the title pairing: a server read with no box takes the box of an unused donor that reads its creator's name
    /// (<see cref="ReadsCreatorOf"/>), when the name fits exactly one server read on the photo (<paramref name="photo"/>: placed or not,
    /// folded included) and exactly one read still unplaced, and the read has exactly one such donor. A donor at whose place a longer
    /// read names another book lends to nobody, as in the title pairing.
    /// </summary>
    private static void PlaceByCreator(
        IReadOnlyList<ShelfRead> server, IReadOnlyList<PlaceDonor> donors, IReadOnlyList<ShelfRead> photo, int?[] places, HashSet<int> used)
    {
        for (var s = 0; s < server.Count; s++)
        {
            if (places[s] is not null || server[s].Box is not null)
            {
                continue;
            }

            var fitting = Enumerable.Range(0, donors.Count).Where(d => !used.Contains(d) && ReadsCreatorOf(server[s], donors[d].Read)).ToList();
            if (fitting.Count != 1)
            {
                continue;
            }

            var donor = donors[fitting[0]];
            var unplaced = Enumerable.Range(0, server.Count).Count(i => places[i] is null && server[i].Box is null && ReadsCreatorOf(server[i], donor.Read));
            var disagrees = donor.SamePlace.Any(other =>
                DistinctWords(other.ReadTitle).Count >= MinPlaceWords && !ReadsCreatorOf(server[s], other) && PlaceShare(server[s], other) is null);
            if (unplaced == 1 && photo.Count(read => ReadsCreatorOf(read, donor.Read)) == 1 && !disagrees)
            {
                places[s] = fitting[0];
                used.Add(fitting[0]);
            }
        }
    }
}
