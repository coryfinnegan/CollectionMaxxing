namespace CollectionMaxxing.Application.Scanning.ShelfReading;

/// <summary>What the catalogue lookup of a cover snap's row has come to.</summary>
public enum CoverLookup
{
    /// <summary>Still being looked up.</summary>
    Pending,

    /// <summary>Answered with a release (matched, or several to pick from).</summary>
    Named,

    /// <summary>Answered: nothing found.</summary>
    Nothing,

    /// <summary>The lookup gave up: an Error row, which names no release.</summary>
    GaveUp,
}

/// <summary>What a person has done with a row. The server's own default or skip is never the person's.</summary>
public enum CoverHand
{
    Untouched,

    /// <summary>Accepted, picked, edited, searched, put back, moved to another shot, or already added.</summary>
    Kept,

    Rejected,
}

/// <summary>
/// One picture row of a cover snap as <see cref="CoverCard.Pick"/> sees it. <paramref name="Release"/> is the release it shows first.
/// <paramref name="Ambiguous"/>: the lookup named several releases it could not choose between; it has no default, so no caller leaves it out.
/// <paramref name="Coded"/>: a printed product code or serial said which title it is. <paramref name="Aside"/>: the reading itself set it
/// aside (a repeat, a lost place, a fragment), so without a server read it would not show. <paramref name="Unfound"/>: a read scored as a
/// spine that found nothing. <paramref name="Titled"/>: it has a title the person could search from.
/// </summary>
public sealed record CoverRow(
    bool Server,
    CoverLookup Lookup,
    PcShelfUpgrade.ReleaseKey? Release,
    bool Ambiguous,
    bool Coded = false,
    CoverHand Hand = CoverHand.Untouched,
    bool Aside = false,
    bool Unconfirmed = false,
    bool Unfound = false,
    bool Titled = true);

/// <summary>
/// The one rule for which row or rows of a cover snap show as cards once the server has read it. It looks only at the rows as they are, so it
/// gives the same answer whatever order the lookups came back in, and is asked again whenever one of them does.
/// </summary>
public static class CoverCard
{
    /// <summary><see cref="Shown"/> says for each row whether it is a card. <see cref="MayAdd"/>: no person has touched a row, so a card may still be added by itself.</summary>
    public sealed record Verdict(IReadOnlyList<bool> Shown, bool MayAdd);

    /// <summary>
    /// In order: the rows the person kept; else a phone row a printed code identified; else the server's release (a phone row of the same
    /// release is the card in its place, unless it is ambiguous where the server's is sure); else the phone's rows as they stand without the server, and the server's row only when nothing
    /// of the phone's stands. A row the person rejected is never a card and no evidence, and a release they rejected is not offered again by
    /// the server. A spine read that found nothing gives way to the server's title, and a row that gave up to one that names a release.
    /// </summary>
    public static Verdict Pick(IReadOnlyList<CoverRow> rows)
    {
        var shown = new bool[rows.Count];
        var mayAdd = rows.All(row => row.Hand == CoverHand.Untouched);
        var every = Enumerable.Range(0, rows.Count).ToList();
        if (rows.Any(row => row.Hand == CoverHand.Kept))
        {
            every.ForEach(i => shown[i] = rows[i].Hand == CoverHand.Kept);
            return new Verdict(shown, mayAdd);
        }

        var live = every.Where(i => rows[i] is { Hand: CoverHand.Untouched, Aside: false }).ToList();
        var phone = live.Where(i => !rows[i].Server).ToList();
        int? server = live.Where(i => rows[i].Server).Select(i => (int?)i).FirstOrDefault();
        var named = server is { } at ? rows[at].Release : null;
        var refused = named is not null && rows.Any(row => row.Hand == CoverHand.Rejected && row.Release == named);

        var coded = phone.Where(i => rows[i].Coded && rows[i].Release is not null)
            .OrderBy(i => rows[i].Release != named).ThenBy(i => rows[i].Unconfirmed)
            .Select(i => (int?)i).FirstOrDefault();
        if (coded is { } card)
        {
            shown[card] = true;
        }
        else if (named is not null && !refused)
        {
            var sure = !rows[server!.Value].Ambiguous;
            var same = phone.Where(i => rows[i].Release == named && !(sure && rows[i].Ambiguous)).OrderBy(i => rows[i].Unconfirmed).ThenBy(i => rows[i].Ambiguous).Select(i => (int?)i).FirstOrDefault();
            shown[(same ?? server)!.Value] = true;
        }
        else
        {
            var standing = phone.Where(i => !rows[i].Unfound).ToList();
            if (standing.Count == 0 && !refused && server is { } own && rows[own].Titled)
            {
                shown[own] = true;
            }
            else
            {
                standing = standing.Count == 0 ? phone : standing;
                var anyNamed = standing.Any(i => rows[i].Release is not null);
                standing.ForEach(i => shown[i] = !(anyNamed && rows[i].Lookup == CoverLookup.GaveUp));
            }
        }

        return new Verdict(shown, mayAdd);
    }
}
