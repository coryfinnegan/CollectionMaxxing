using CollectionMaxxing.Application.Common;
using CollectionMaxxing.Application.Scanning.Identify;
using CollectionMaxxing.Application.ShelfReading;
using CollectionMaxxing.Domain.Scanning;
using Microsoft.EntityFrameworkCore;

namespace CollectionMaxxing.Application.Scanning.ShelfReading;

/// <summary>
/// The place rule for a box the reader's boxes turn found after the titles. A server row of the snap with no box of its own takes one:
/// <list type="bullet">
/// <item>a phone piece's box, when one in the same row has its centre within <see cref="CentreReach"/> of the photo's width of the reader's box's
/// centre (and inside its height) and no row that stands holds that piece's place (<see cref="ShelfSnapSettle.HeldByAStandingRow"/>): the
/// phone's lettering box is exact, so the row takes that piece's box, its source and, with none of its own, its segment;</item>
/// <item>otherwise the reader's own box, with no stored source (the contract calls it <see cref="BoxSource.Server"/>: approximate).</item>
/// </list>
/// A row that already has a box keeps it; a row that is gone from the shelf (skipped by the server, or rejected by a person) is left alone; a row a
/// person accepted or edited gets only its box. Nothing is ever removed, skipped or merged here: a raw server box is one spine off on a dense row.
/// </summary>
internal static class ServerBoxes
{
    /// <summary>How far, as a share of the photo's width, a phone piece's centre may be from the reader's box's centre for the row to take the piece's box.</summary>
    public const double CentreReach = 0.05;

    /// <summary>The idempotency key of the server row made for the n-th read (counting from 0) of a snap.</summary>
    public static string KeyOf(Guid snapId, int readIndex) => $"snap:{snapId:N}:server:{readIndex}";

    /// <summary>
    /// Gives the snap's server rows the boxes (by the index of the read each row was made for) and saves, in the caller's lock. The rows' change
    /// counter moves with the save, so the phone's change feed carries them. Returns how many rows gained a box.
    /// </summary>
    public static async Task<int> ApplyAsync(IAppDbContext db, Guid sessionId, Guid snapId, IReadOnlyDictionary<int, ShelfBox> boxes, CancellationToken cancellationToken)
    {
        if (boxes.Count == 0)
        {
            return 0;
        }

        // Read fresh and untracked (the caller's context may still hold the rows as the read made them, before a person acted on any). A box given to
        // one row in this call is kept in <given>, which the next row's check sees. Only a row that gains a box is loaded for writing.
        var rows = await db.ScanCandidates.AsNoTracking()
            .Where(c => c.SessionId == sessionId && c.SnapId == snapId)
            .OrderBy(c => c.Seq)
            .ToListAsync(cancellationToken);
        var given = new Dictionary<Guid, ReadBox>();
        ReadBox? BoxNow(ScanCandidate c) => given.TryGetValue(c.Id, out var box) ? box : ShelfSnapSettle.BoxOf(c);

        var phone = rows.Where(c => c.Source is CandidateSource.PictureText or CandidateSource.PictureAppleModel).Where(c => BoxNow(c) is not null).ToList();
        var keyed = rows.Where(c => c.Source == CandidateSource.PictureServerModel && c.IdempotencyKey is not null).ToDictionary(c => c.IdempotencyKey!, StringComparer.Ordinal);
        var gained = 0;
        foreach (var (index, box) in boxes.OrderBy(pair => pair.Key))
        {
            if (!keyed.TryGetValue(KeyOf(snapId, index), out var row) || BoxNow(row) is not null
                || ShelfSnapSettle.GoneFromTheShelf(row) || ShelfSnapSettle.RejectedByAPerson(row))
            {
                continue;
            }

            var standing = rows.Where(other => !ShelfSnapSettle.GoneFromTheShelf(other) && !ShelfSnapSettle.RejectedByAPerson(other))
                .Select(BoxNow).OfType<ReadBox>().ToList();
            var piece = phone
                .Where(p => BoxNow(p) is { } own && Reaches(box, own) && !ShelfSnapSettle.HeldByAStandingRow(own, standing))
                .OrderBy(p => Math.Abs(CentreOf(BoxNow(p)!.Value) - box.CentreX))
                .FirstOrDefault();

            if (await db.ScanCandidates.FirstOrDefaultAsync(c => c.Id == row.Id, cancellationToken) is not { } tracked)
            {
                continue;
            }

            var entry = db.ScanCandidates.Entry(tracked);
            await entry.ReloadAsync(cancellationToken); // the caller's context may hold the row as the read made it
            if (piece is { BoxX: { } x, BoxY: { } y, BoxW: { } w, BoxH: { } h })
            {
                entry.Property(c => c.BoxX).CurrentValue = x;
                entry.Property(c => c.BoxY).CurrentValue = y;
                entry.Property(c => c.BoxW).CurrentValue = w;
                entry.Property(c => c.BoxH).CurrentValue = h;
                entry.Property(c => c.BoxSource).CurrentValue = piece.BoxSource;
                if (tracked.SegmentId is null && piece.SegmentId is not null)
                {
                    entry.Property(c => c.SegmentId).CurrentValue = piece.SegmentId;
                }

                given[row.Id] = new ReadBox(x, y, w, h);
            }
            else
            {
                entry.Property(c => c.BoxX).CurrentValue = box.X;
                entry.Property(c => c.BoxY).CurrentValue = box.Y;
                entry.Property(c => c.BoxW).CurrentValue = box.Width;
                entry.Property(c => c.BoxH).CurrentValue = box.Height;
                // no stored source: the contract derives "server" (CandidateProjection)
                given[row.Id] = new ReadBox(box.X, box.Y, box.Width, box.Height);
            }

            gained++;
        }

        if (gained > 0)
        {
            await db.SaveChangesAsync(cancellationToken);
        }

        return gained;
    }

    /// <summary>Whether the phone piece is in the reader's box's row and column: its centre is within <see cref="CentreReach"/> of the box's centre across, and inside the box's height.</summary>
    private static bool Reaches(ShelfBox server, ReadBox piece) =>
        Math.Abs(CentreOf(piece) - server.CentreX) <= CentreReach
        && piece.Y + (piece.Height / 2) >= server.Y && piece.Y + (piece.Height / 2) <= server.Y + server.Height;

    private static double CentreOf(ReadBox box) => box.X + (box.Width / 2);
}
