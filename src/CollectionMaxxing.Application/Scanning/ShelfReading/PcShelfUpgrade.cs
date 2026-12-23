using CollectionMaxxing.Application.Evals;
using CollectionMaxxing.Application.Scanning.Identify;
using CollectionMaxxing.Application.ShelfReading;
using CollectionMaxxing.Domain.Catalog;
using CollectionMaxxing.Domain.Catalog.Matching;

namespace CollectionMaxxing.Application.Scanning.ShelfReading;

/// <summary>
/// The one rule for how the server's own shelf read and the phone's reads of the same shelf make one shelf (ADR-033, #814): the server
/// first. The endpoint that reads a shelf snap on the server and <see cref="EvalCombination.OfServerRead"/> (the <c>server_vision</c> row)
/// both ask it, so the eval measures exactly what the app shows, and the rule can be retuned by a deploy and a re-ground with no app build.
/// </summary>
/// <remarks>
/// <para>
/// The server's reads (S) all stand, in the server's order: no print check, nothing dropped. Then each of Vision's reads (V), in its
/// order, stands only when all of these hold: it found a release; its read title has at least two words (<see cref="PrintSupport.TitleWords"/>,
/// so no stop words and no one-letter words); the family of its release's kind (a book; a film or a TV show; a game) is one some
/// server read on the photo names (its release's kind, else the kind it was read as); and it is not the same item as any server read
/// (<see cref="SameItem"/>). The reads only the phone's own model made (M) are left out: the server's model reads the same picture better,
/// and they never added a right item once it had. The caller leaves them out; this rule is never given them.
/// </para>
/// <para>
/// A server read is confirmed (two engines agree, so it may be added by itself) only when a Vision read names the same release (its
/// normalised title and year); otherwise it waits for the person. A Vision read the rule keeps is unconfirmed. Measured on the owner's
/// PC (20 shelf photos, 358 items): 315 right of 373 shown, against 287 of 400 under the rule this one replaced. Pure.
/// </para>
/// </remarks>
public static partial class PcShelfUpgrade
{
    /// <summary>The fewest title words a Vision read needs to stand beside the server's reads: one word is a fragment, a name, a logo.</summary>
    public const int MinVisionWords = 2;

    /// <summary>The release a read's best option names: its normalised title and year. Equal keys are the same release.</summary>
    public readonly record struct ReleaseKey(string Title, int? Year)
    {
        /// <summary>The key of a release, or null when its title normalises to nothing (there is no release to compare).</summary>
        public static ReleaseKey? Of(string? title, int? year) =>
            title is not null && TitleNormalizer.Normalize(title) is { Length: > 0 } normal ? new ReleaseKey(normal, year) : null;
    }

    /// <summary>
    /// One read of the shelf as the rule sees it: the title it was read as (the text it was searched with), the kind it was read as,
    /// and its best release (title, year and kind), each null when there is none. A read with no best release title found nothing.
    /// <paramref name="Box"/> is where the read sits on the photo; null when the phone sent none. The guardrails (<see cref="Decide"/>) also
    /// read <paramref name="Lines"/> (the lines of the spine's piece, as OCR read them), <paramref name="ReadCreator"/> (the creator the read
    /// named) and <paramref name="BestCreators"/> (the creators of its best release); each is null or empty when there are none.
    /// <paramref name="FromCode"/> (used by <see cref="DecideCover"/> alone) is true when a printed product code or serial said which title this is.
    /// </summary>
    public sealed record ShelfRead(
        string? ReadTitle,
        WorkKind? ReadKind,
        string? BestTitle,
        int? BestYear,
        WorkKind? BestKind,
        ReadBox? Box = null,
        IReadOnlyList<string>? Lines = null,
        string? ReadCreator = null,
        IReadOnlyList<string>? BestCreators = null,
        bool FromCode = false)
    {
        /// <summary>The release its best option names; null when it found none.</summary>
        public ReleaseKey? Release => ReleaseKey.Of(BestTitle, BestYear);
    }

    /// <summary>
    /// What the rule decided for one photo. <see cref="ServerConfirmed"/>: for each server read, whether a Vision read names its release
    /// (it may then be added by itself). <see cref="VisionKept"/>: for each Vision read, whether it stands beside the server's reads.
    /// Every server read stands; no Vision read the rule keeps is confirmed. <see cref="PhoneStands"/>: no server read names a release (it read
    /// nothing, or the catalogue matched none of it), so the read is no evidence against the phone's rows: they all stand as they are, and the
    /// phone model's reads with them (<see cref="VisionKept"/> is then all true).
    /// </summary>
    public sealed record Decision(IReadOnlyList<bool> ServerConfirmed, IReadOnlyList<bool> VisionKept, bool PhoneStands = false);

    /// <summary>Whether a read the server's reader made can be used at all: it answered, or it was cut short with what it had read. Otherwise nothing changes.</summary>
    public static bool IsUsable(ShelfReadStatus status) => status is ShelfReadStatus.Ok or ShelfReadStatus.CutShort;

    /// <summary>The rule over one photo's reads: <paramref name="server"/> (the server's, skipped reads left out) and <paramref name="vision"/> (Vision's).</summary>
    public static Decision Decide(IReadOnlyList<ShelfRead> server, IReadOnlyList<ShelfRead> vision)
    {
        if (!server.Any(read => read.Release is not null))
        {
            return new Decision([.. server.Select(_ => false)], [.. vision.Select(_ => true)], PhoneStands: true);
        }

        var families = server.Select(read => FamilyOf(read.BestKind ?? read.ReadKind)).OfType<KindFamily>().ToHashSet();
        var leading = LeadingFamilies(server);
        var banner = BannerWordsOf(vision);
        var names = ServerCreatorNames(server);
        var confirmed = server.Select(read => read.Release is { } key && vision.Any(other => other.Release == key)).ToList();
        bool InServerFamily(ShelfRead read) => FamilyOf(read.BestKind) is { } family && families.Contains(family);
        bool InLeadingFamily(ShelfRead read) => FamilyOf(read.BestKind) is { } family && leading.Contains(family);

        // The per-read test and its guardrails (#877: G1 leading family, G4c real title words, G2a banner words, G4a a creator's name,
        // G4b part of a server release). The copies (R2) after it keep the family test they always had: some server read names it.
        var kept = vision.Select(read =>
                read.BestTitle is not null
                && (RealDistinctWords(read.ReadTitle) >= MinVisionWords || IsTitleRunTogether(read))
                && InLeadingFamily(read)
                && !server.Any(serverRead => SameItem(serverRead, read))
                && !IsBannerOnly(read, banner)
                && !IsServersCreatorName(read, names)
                && !IsPartOfServerRelease(read, server))
            .ToList();
        KeepCopies(server, vision, kept, InServerFamily);
        return new Decision(confirmed, kept);
    }

    /// <summary>
    /// <see cref="CoverCard.Pick"/> over a snap of one item nobody has touched, as a shelf-shaped decision: when the server's read is the card,
    /// no phone read stands beside it; when a phone read of the same release is the card in its place, it confirms the server's; otherwise the
    /// phone's reads all stand. A read a printed code identified is the card whatever the server read. Pure.
    /// </summary>
    public static Decision DecideCover(ShelfRead server, IReadOnlyList<ShelfRead> phone)
    {
        static CoverRow Row(ShelfRead read, bool server) => new(
            server, read.Release is null ? CoverLookup.Nothing : CoverLookup.Named, read.Release, Ambiguous: false, Coded: read.FromCode);

        var shown = CoverCard.Pick([.. phone.Select(read => Row(read, server: false)), Row(server, server: true)]).Shown;
        var serverStands = shown[^1];
        var standsIn = !serverStands && server.Release is { } key && phone.Where((_, i) => shown[i]).Any(read => read.Release == key);
        var phoneStands = server.Release is null || (!serverStands && !standsIn);
        return new Decision([standsIn], [.. phone.Select(_ => phoneStands)], phoneStands);
    }

    /// <summary>The fewest letters a one-word read needs to be taken for a title run together: a short word is a name or a logo.</summary>
    public const int MinRunTogetherLetters = 6;

    /// <summary>One edit (a letter changed, added or dropped) is allowed per this many letters of the read, and always at least one.</summary>
    public const int RunTogetherLettersPerEdit = 5;

    /// <summary>
    /// Whether a Vision read of one title word is a title of two or more words run together ("nextotKin" for "Next of Kin"): its best
    /// release's title has at least two real title words (<see cref="RealTitleWords"/>: a number or a roman numeral is not one, so
    /// "HALLOWEEN" is not "Halloween II" run together; R4 is about spaces lost between words); the read, folded
    /// (<see cref="TitleNormalizer.Normalize"/>, spaces dropped), has at least <see cref="MinRunTogetherLetters"/> letters; and it reads the
    /// title (<see cref="ReadsTheTitle"/>).
    /// </summary>
    private static bool IsTitleRunTogether(ShelfRead read) =>
        read.BestTitle is { } best && read.ReadTitle is { } readTitle
        && RealTitleWords(best) >= MinVisionWords
        && Fold(readTitle).Length >= MinRunTogetherLetters
        && ReadsTheTitle(read);

    /// <summary>The title words of a title that are neither a number nor a roman numeral up to XX ("2", "II", "XIV"): the words that say which title it is.</summary>
    private static int RealTitleWords(string title) =>
        PrintSupport.TitleWords(title).Count(word => !word.All(char.IsDigit) && !RomanNumeral().IsMatch(word));

    [System.Text.RegularExpressions.GeneratedRegex("^(i{1,3}|iv|vi{0,3}|ix|x{1,2}(i{1,3}|iv|vi{0,3}|ix)?)$")]
    private static partial System.Text.RegularExpressions.Regex RomanNumeral();

    /// <summary>
    /// Whether a read's title, folded (<see cref="TitleNormalizer.Normalize"/>, spaces dropped), is within one edit per
    /// <see cref="RunTogetherLettersPerEdit"/> letters (at least one) of its best release's title folded the same way.
    /// </summary>
    private static bool ReadsTheTitle(ShelfRead read)
    {
        if (read.BestTitle is not { } best || read.ReadTitle is null)
        {
            return false;
        }

        var folded = Fold(read.ReadTitle);
        return EditDistance(folded, Fold(best)) <= Math.Max(1, folded.Length / RunTogetherLettersPerEdit);
    }

    private static string Fold(string title) => TitleNormalizer.Normalize(title).Replace(" ", string.Empty, StringComparison.Ordinal);

    /// <summary>The fewest letters changed, added or dropped to make <paramref name="a"/> into <paramref name="b"/>.</summary>
    private static int EditDistance(string a, string b)
    {
        var previous = Enumerable.Range(0, b.Length + 1).ToArray();
        for (var i = 1; i <= a.Length; i++)
        {
            var current = new int[b.Length + 1];
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                current[j] = Math.Min(Math.Min(current[j - 1], previous[j]) + 1, previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            }

            previous = current;
        }

        return previous[b.Length];
    }

    /// <summary>
    /// The copies test, named for what it is: two Vision reads of one release are separate copies only when their boxes share nothing
    /// (<see cref="ReadBox.OverlapShare"/> is 0), not when they are apart by <see cref="ReadBox.SamePlaceAs"/> (half of the smaller box).
    /// One spine's two lines overlap partly (the Staub cookbook's title and its subtitle share 0.40 of the smaller box) and must not become a wrong extra copy.
    /// </summary>
    private static bool CopiesShareNothing(ReadBox first, ReadBox second) => first.OverlapShare(second) == 0;

    /// <summary>
    /// Copies (R2). A copy is a second read of the whole title, not a fragment that happened to find the same release. For each release the
    /// server read at least once (with no server read of it the per-read test alone decides), take the Vision reads that name it. When every
    /// pair of them has boxes sharing nothing (<see cref="CopiesShareNothing"/>), the copies to keep are the ones that read the title itself
    /// (<see cref="ReadsTheTitle"/>, and the family test), less the server's reads of the release, in Vision's order. A read with no box
    /// blocks the release. Only adds to <paramref name="kept"/>.
    /// </summary>
    /// <remarks>
    /// There is no "less those already kept" term: the server read the release, so every Vision read of it has the same best title as a
    /// server read and <see cref="SameItem"/> has already left it out; none of them is kept before this runs.
    /// </remarks>
    private static void KeepCopies(IReadOnlyList<ShelfRead> server, IReadOnlyList<ShelfRead> vision, List<bool> kept, Func<ShelfRead, bool> inServerFamily)
    {
        foreach (var key in vision.Select(read => read.Release).OfType<ReleaseKey>().Distinct())
        {
            var serverReads = server.Count(read => read.Release == key);
            var named = Enumerable.Range(0, vision.Count).Where(i => vision[i].Release == key).ToList();
            if (serverReads == 0 || named.Count < 2 || named.Any(i => vision[i].Box is null))
            {
                continue;
            }

            var apart = named.All(i => named.All(j => i == j || CopiesShareNothing(vision[i].Box!.Value, vision[j].Box!.Value)));
            if (!apart)
            {
                continue;
            }

            var readers = named.Where(i => ReadsTheTitle(vision[i]) && inServerFamily(vision[i])).ToList();
            foreach (var i in readers.Take(Math.Max(0, readers.Count - serverReads)))
            {
                kept[i] = true;
            }
        }
    }

    /// <summary>
    /// Whether a Vision read is the same item as a server read, with no place on the shelf to go on: their best releases' titles are
    /// the same once normalised (<see cref="TitleNormalizer.Normalize"/>, whatever the year), or at least two thirds of the Vision read's
    /// title words are among the server read's words (its read title and its best release's title).
    /// </summary>
    public static bool SameItem(ShelfRead server, ShelfRead vision)
    {
        if (server.BestTitle is { } serverTitle && vision.BestTitle is { } visionTitle
            && TitleNormalizer.Normalize(serverTitle) is { Length: > 0 } normal && normal == TitleNormalizer.Normalize(visionTitle))
        {
            return true;
        }

        if (SubtitlePair(server, vision) is not null)
        {
            return true;
        }

        var visionWords = DistinctWords(vision.ReadTitle);
        var serverWords = DistinctWords(server.ReadTitle);
        serverWords.UnionWith(PrintSupport.TitleWords(server.BestTitle));
        if (visionWords.Count == 0 || serverWords.Count == 0)
        {
            return false;
        }

        // D1: a Vision word that is a misreading of a server word (one edit per five letters) is a shared word.
        return visionWords.Count(word => HasLoose(serverWords, word)) * 3 >= visionWords.Count * 2;
    }

    /// <summary>The fewest words a server read and a phone read must share for the phone's box to be the server read's place: one shared word is a coincidence.</summary>
    public const int MinPlaceWords = 2;

    /// <summary>How far apart the shares of a donor's two best server reads must be for it to pick one: closer than this and it lends to neither.</summary>
    public const double PlaceMargin = 0.1;

    /// <summary>
    /// How well a phone read (<paramref name="donor"/>) names the same book as a server read, 0 to 1, or null when it is not a place for
    /// it: <see cref="SameItem"/> must say so and they must share at least <see cref="MinPlaceWords"/> words (or their best releases'
    /// titles are the same, of at least that many words; a share of 1). Otherwise the share of the words they have in common: twice the
    /// shared count over both word counts, so a full title beats a fragment. A one-word server title can never pass.
    /// </summary>
    public static double? PlaceShare(ShelfRead server, ShelfRead donor)
    {
        if (!SameItem(server, donor))
        {
            return null;
        }

        var serverWords = DistinctWords(server.ReadTitle);
        serverWords.UnionWith(PrintSupport.TitleWords(server.BestTitle));
        var words = DistinctWords(donor.ReadTitle);
        var shared = words.Count(serverWords.Contains);
        var sameTitle = server.BestTitle is { } a && donor.BestTitle is { } b
            && TitleNormalizer.Normalize(a) is { Length: > 0 } normal && normal == TitleNormalizer.Normalize(b)
            && PrintSupport.TitleWords(a).Distinct().Count() >= MinPlaceWords;
        // D2: a title and the same title with a subtitle are the same title when the base title has at least two words.
        sameTitle |= SubtitlePair(server, donor) is { } pair && PrintSupport.TitleWords(pair.Base).Distinct().Count() >= MinPlaceWords;
        if (shared < MinPlaceWords && !sameTitle)
        {
            return null;
        }

        return sameTitle ? 1.0 : 2.0 * shared / (words.Count + serverWords.Count);
    }

    /// <summary>
    /// A phone read with a box that will not keep showing, and every other phone read of the snap at its place (<c>ReadBox.SamePlaceAs</c>:
    /// standing, left out or skipped alike).
    /// </summary>
    public sealed record PlaceDonor(ShelfRead Read, IReadOnlyList<ShelfRead> SamePlace);

    /// <summary>
    /// Which donor (<paramref name="donors"/>) sits where each server read is, so the app can light it on the photo (#835). Returns, for
    /// each server read, the index of its donor or null. A donor does not lend to a server read when another read at its place, of at
    /// least <see cref="MinPlaceWords"/> title words of its own, is not itself a place for that server read: a longer read there that
    /// names another book wins over a fragment that agrees (a spine's full read and a fragment of it share a place, and the full read
    /// says which book it is). The best pairs go first across all server reads and donors (highest <see cref="PlaceShare"/>; a tie goes
    /// to the earlier donor, then the earlier server read), and each donor and each server read is used once. A donor whose two best
    /// server reads are within <see cref="PlaceMargin"/> of each other lends to neither: it cannot tell which of them it was (a wrong
    /// place is worse than none). After that pairing, a server read with no box may take the box of the one unused donor that reads its
    /// creator's name (<c>PlaceByCreator</c>); <paramref name="photo"/> is every server read of the photo (default: <paramref name="server"/>).
    /// Pure; it never changes which reads stand.
    /// </summary>
    public static IReadOnlyList<int?> PlacesOf(IReadOnlyList<ShelfRead> server, IReadOnlyList<PlaceDonor> donors, IReadOnlyList<ShelfRead>? photo = null)
    {
        var pairs = new List<(double Share, int Donor, int Server)>();
        for (var d = 0; d < donors.Count; d++)
        {
            var own = new List<(double Share, int Server)>();
            for (var s = 0; s < server.Count; s++)
            {
                var disagrees = donors[d].SamePlace.Any(other => DistinctWords(other.ReadTitle).Count >= MinPlaceWords && PlaceShare(server[s], other) is null);
                if (!disagrees && PlaceShare(server[s], donors[d].Read) is { } share)
                {
                    own.Add((share, s));
                }
            }

            var best = own.OrderByDescending(pair => pair.Share).ToList();
            if (best.Count >= 2 && best[0].Share - best[1].Share < PlaceMargin)
            {
                continue;
            }

            pairs.AddRange(best.Select(pair => (pair.Share, d, pair.Server)));
        }

        var places = new int?[server.Count];
        var used = new HashSet<int>();
        foreach (var (_, donor, serverIndex) in pairs.OrderByDescending(pair => pair.Share).ThenBy(pair => pair.Donor).ThenBy(pair => pair.Server))
        {
            if (places[serverIndex] is null && used.Add(donor))
            {
                places[serverIndex] = donor;
            }
        }

        PlaceByCreator(server, donors, photo ?? server, places, used);
        return places;
    }

    private static HashSet<string> DistinctWords(string? title) => [.. PrintSupport.TitleWords(title)];

    /// <summary>The kinds a shelf mixes as one: a book; a film or a TV show (both sit on the film shelf); a game; anything else.</summary>
    private enum KindFamily
    {
        Book,
        Screen,
        Game,
        Other,
    }

    private static KindFamily? FamilyOf(WorkKind? kind) => kind switch
    {
        WorkKind.Book => KindFamily.Book,
        WorkKind.Film or WorkKind.Tv => KindFamily.Screen,
        WorkKind.Game => KindFamily.Game,
        WorkKind.Other => KindFamily.Other,
        _ => null,
    };
}

/// <summary>
/// The server's skip of a phone row its own shelf read left out (<see cref="PcShelfUpgrade"/>): a Vision read the rule does not keep, or
/// a read only the phone's model made. The trace step <see cref="StepName"/> says so (<see cref="SkipReason.ServerDidNotSee"/>).
/// </summary>
public static class ServerDidNotSee
{
    public const string StepName = "server_read";
}
