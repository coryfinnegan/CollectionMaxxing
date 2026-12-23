using System.Buffers.Binary;

namespace CollectionMaxxing.TestSupport;

/// <summary>
/// The first bytes of a picture of a given format and size, padded to a length: enough for code that reads only the
/// header, so a test can say "a 575 x 750 PNG of 9 KB" without carrying anyone's picture.
/// </summary>
public static class PictureHeaders
{
    public static byte[] Png(int width, int height, int length = 20_000, byte mark = 0)
    {
        var bytes = new byte[length];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R' }.CopyTo(bytes, 0);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(16), width);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(20), height);
        bytes[^1] = mark;
        return bytes;
    }

    public static byte[] Jpeg(int width, int height, byte mark = 0)
    {
        var bytes = new byte[64];
        new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x04, 0x00, 0x00, 0xFF, 0xC0, 0x00, 0x11, 0x08 }.CopyTo(bytes, 0);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(13), (ushort)height);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(15), (ushort)width);
        bytes[^1] = mark;
        return bytes;
    }
}
