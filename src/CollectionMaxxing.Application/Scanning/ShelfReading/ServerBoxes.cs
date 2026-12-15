using CollectionMaxxing.Application.Common;
using CollectionMaxxing.Application.Scanning.Identify;
using CollectionMaxxing.Application.ShelfReading;
using CollectionMaxxing.Domain.Scanning;
using Microsoft.EntityFrameworkCore;

namespace CollectionMaxxing.Application.Scanning.ShelfReading;

/// <summary>
/// The place rule for a box the reader's boxes turn found after the titles. A server row of the snap with no box of its own takes one:
/// <list type="bullet">
/// <item>a phone piece's exact box (with its source and, with none of its own, its segment) only when the piece's centre is inside the reader's box, it is
/// the only phone piece, held or free, whose centre is inside it, the two centres are at most <see cref="CentreReach"/> of the photo's width apart across,
/// and no standing row holds the piece's place. The reader is about one spine off on a dense row, so anything looser lights the neighbour. Lending goes by
/// distance, the closest pair first, and a piece lends once;</item>
/// <item>otherwise the reader's own box, source <see cref="BoxSource.Server"/>, except when a standing row already holds that place
/// (<see cref="ShelfSnapSettle.HeldByAStandingRow"/>): then the row gets no box.</item>
/// </list>
/// A row that already has a box keeps it; a row gone from the shelf (skipped by the server, or rejected by a person) is left alone; a row a person accepted
/// or edited gets only its box. Nothing is removed, skipped or merged here. Only exact boxes hold a place: the reader's own box never does.
/// </summary>
internal static class ServerBoxes
{
    /// <summary>The most, as a share of the photo's width, that a phone piece's centre may be from the reader's box's centre for the row to take the piece's box.</summary>
    public const double CentreReach = 0.02;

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

        // Read fresh and untracked (the caller's context may still hold the rows as the read made them, before a person acted on any). Only a row that gains
        // a box is loaded for writing.
        var rows = await db.ScanCandidates.AsNoTracking()
            .Where(c => c.SessionId == sessionId && c.SnapId == snapId)
            .OrderBy(c => c.Seq)
            .ToListAsync(cancellationToken);
        var keyed = rows.Where(c => c.Source == CandidateSource.PictureServerModel && c.IdempotencyKey is not null).ToDictionary(c => c.IdempotencyKey!, StringComparer.Ordinal);
        var eligible = boxes.OrderBy(pair => pair.Key)
            .Where(pair => keyed.TryGetValue(KeyOf(snapId, pair.Key), out var row) && ShelfSnapSettle.AnyBoxOf(row) is null
                && !ShelfSnapSettle.GoneFromTheShelf(row) && !ShelfSnapSettle.RejectedByAPerson(row))
            .Select(pair => (Row: keyed[KeyOf(snapId, pair.Key)], Box: pair.Value))
            .ToList();
        if (eligible.Count == 0)
        {
            return 0;
        }

        // What stands with an exact box, and the phone's pieces; a lent piece's box then stands on the row that took it.
        var exact = rows.Where(c => !ShelfSnapSettle.GoneFromTheShelf(c) && !ShelfSnapSettle.RejectedByAPerson(c)).Select(ShelfSnapSettle.BoxOf).OfType<ReadBox>().ToList();
        var pieces = rows.Where(c => c.Source is CandidateSource.PictureText or CandidateSource.PictureAppleModel).Where(c => ShelfSnapSettle.BoxOf(c) is not null).ToList();

        var lends = new List<(double Distance, int Order, ScanCandidate Row, ScanCandidate Piece)>();
        for (var order = 0; order < eligible.Count; order++)
        {
            var inside = pieces.Where(p => Inside(eligible[order].Box, ShelfSnapSettle.BoxOf(p)!.Value)).ToList();
            if (inside.Count == 1)
            {
                var distance = Math.Abs(CentreOf(ShelfSnapSettle.BoxOf(inside[0])!.Value) - eligible[order].Box.CentreX);
                if (distance <= CentreReach + 1e-9)
                {
                    lends.Add((distance, order, eligible[order].Row, inside[0]));
                }
            }
        }

        var gained = 0;
        var done = new HashSet<Guid>();
        var lent = new HashSet<Guid>();
        foreach (var (_, _, row, piece) in lends.OrderBy(l => l.Distance).ThenBy(l => l.Order))
        {
            var place = ShelfSnapSettle.BoxOf(piece)!.Value;
            if (lent.Contains(piece.Id) || ShelfSnapSettle.HeldByAStandingRow(place, exact))
            {
                continue;
            }

            await WriteAsync(db, row.Id, place, piece.BoxSource, piece.SegmentId, cancellationToken);
            exact.Add(place); // the row that took it stands there now
            lent.Add(piece.Id);
            done.Add(row.Id);
            gained++;
        }

        foreach (var (row, box) in eligible.Where(e => !done.Contains(e.Row.Id)))
        {
            var own = new ReadBox(box.X, box.Y, box.Width, box.Height);
            if (ShelfSnapSettle.HeldByAStandingRow(own, exact))
            {
                continue; // a standing row already lights this place
            }

            await WriteAsync(db, row.Id, own, BoxSource.Server, null, cancellationToken);
            gained++;
        }

        if (gained > 0)
        {
            await db.SaveChangesAsync(cancellationToken);
        }

        return gained;
    }

    private static async Task WriteAsync(IAppDbContext db, Guid rowId, ReadBox box, BoxSource? source, string? segmentId, CancellationToken cancellationToken)
    {
        if (await db.ScanCandidates.FirstOrDefaultAsync(c => c.Id == rowId, cancellationToken) is not { } tracked)
        {
            return;
        }

        var entry = db.ScanCandidates.Entry(tracked);
        await entry.ReloadAsync(cancellationToken); // the caller's context may hold the row as the read made it
        entry.Property(c => c.BoxX).CurrentValue = box.X;
        entry.Property(c => c.BoxY).CurrentValue = box.Y;
        entry.Property(c => c.BoxW).CurrentValue = box.Width;
        entry.Property(c => c.BoxH).CurrentValue = box.Height;
        entry.Property(c => c.BoxSource).CurrentValue = source;
        if (tracked.SegmentId is null && segmentId is not null)
        {
            entry.Property(c => c.SegmentId).CurrentValue = segmentId;
        }
    }

    /// <summary>Whether the phone piece's centre is inside the reader's box.</summary>
    private static bool Inside(ShelfBox server, ReadBox piece) =>
        CentreOf(piece) >= server.X && CentreOf(piece) <= server.X + server.Width
        && piece.Y + (piece.Height / 2) >= server.Y && piece.Y + (piece.Height / 2) <= server.Y + server.Height;

    private static double CentreOf(ReadBox box) => box.X + (box.Width / 2);
}
