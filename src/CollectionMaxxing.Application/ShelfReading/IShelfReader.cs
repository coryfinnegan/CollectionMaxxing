using CollectionMaxxing.Domain.Catalog;

namespace CollectionMaxxing.Application.ShelfReading;

/// <summary>What kind of thing a shelf item is. <see cref="None"/> when the reader gave no kind, or one we do not know.</summary>
public enum ShelfItemKind
{
    None,
    Book,
    Film,
    Tv,
    Game,
}

/// <summary>How a read ended. Only <see cref="Ok"/> and <see cref="CutShort"/> can carry items.</summary>
public enum ShelfReadStatus
{
    Ok,
    CutShort,
    TimedOut,
    Unavailable,
    Off,

    /// <summary>The reader is stuck (<see cref="ShelfReaderState"/>), so it was not asked.</summary>
    Busy,
}

/// <summary>Where the reader says one item sits in the photo: x, y, width and height, each 0 to 1, origin top left. A hint, approximate on a dense shelf.</summary>
public sealed record ShelfBox(double X, double Y, double Width, double Height)
{
    public double CentreX => X + (Width / 2);

    public double CentreY => Y + (Height / 2);
}

/// <summary>
/// One item the reader saw. <see cref="Creator"/> is empty when none is printed. <see cref="Box"/> is where the reader's boxes turn put it (null: none said).
/// The rest is what a cover read says besides (<see cref="IShelfReader.ReadCoverAsync"/>); a shelf read leaves it empty: the release format it saw (null:
/// none it could tell), the platform and edition printed on the item (empty: none), and whether it is the bare disc, tape or cartridge (<see cref="Loose"/>).
/// </summary>
public sealed record ShelfReadItem(
    string Title, string Creator, ShelfItemKind Kind, ShelfBox? Box = null, ReleaseFormat? Format = null, string Platform = "", string Edition = "", bool Loose = false);

/// <summary>
/// The items a picture showed, in the order read, and how the read ended. <see cref="Locate"/> is the reader's boxes turn, not yet run: titles come first and the
/// caller asks for the boxes when it has what it needs (the reader holds the picture and the first answer for it). Null when the reader has no such turn (it is
/// off, the read failed or was cut short, or the settings turn it off). The delegate returns one entry per item, in order, null for an item with no box; it never
/// fails (a boxes turn that fails, times out or is nonsense returns no boxes at all), and only the caller's own cancellation propagates.
/// </summary>
public sealed record ShelfReadResult(IReadOnlyList<ShelfReadItem> Items, ShelfReadStatus Status)
{
    public Func<CancellationToken, Task<IReadOnlyList<ShelfBox?>>>? Locate { get; init; }

    public static ShelfReadResult Empty(ShelfReadStatus status) => new([], status);

    /// <summary>The same read with the boxes put on its items (a list as long as <see cref="Items"/>); the boxes turn is spent.</summary>
    public ShelfReadResult WithBoxes(IReadOnlyList<ShelfBox?> boxes) =>
        new([.. Items.Select((item, i) => i < boxes.Count && boxes[i] is { } box ? item with { Box = box } : item)], Status);
}

/// <summary>
/// Reads one shelf picture with a vision-language model (ADR-033). Failing to read is a status, never an exception;
/// only cancellation by the caller propagates.
/// </summary>
public interface IShelfReader
{
    Task<ShelfReadResult> ReadAsync(byte[] jpeg, CancellationToken cancellationToken);

    /// <summary>
    /// Reads a picture of one item (its cover or label): at most one item, no second look and no boxes turn. A reader that cannot read covers
    /// answers <see cref="ShelfReadStatus.Unavailable"/>.
    /// </summary>
    Task<ShelfReadResult> ReadCoverAsync(byte[] jpeg, CancellationToken cancellationToken) =>
        Task.FromResult(ShelfReadResult.Empty(ShelfReadStatus.Unavailable));
}

/// <summary>Turns any photo (HEIC or JPEG) into an upright, metadata-free JPEG small enough to send to the reader.</summary>
public interface IShelfStillMaker
{
    /// <summary>The JPEG, or null when the bytes are not a picture.</summary>
    byte[]? Make(byte[] picture);

    /// <summary>As <see cref="Make"/>, at the size a cover read is sent (<c>ShelfReader:CoverMaxLongEdge</c>).</summary>
    byte[]? MakeCover(byte[] picture) => Make(picture);
}
