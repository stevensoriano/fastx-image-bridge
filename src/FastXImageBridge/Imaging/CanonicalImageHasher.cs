using System.Buffers.Binary;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace FastXImageBridge.Imaging;

internal static class CanonicalImageHasher
{
    internal static byte[] Compute(Bitmap bitmap)
    {
        ArgumentNullException.ThrowIfNull(bitmap);

        using var normalized = new Bitmap(bitmap.Width, bitmap.Height, PixelFormat.Format32bppArgb);
        using (Graphics graphics = Graphics.FromImage(normalized))
        {
            graphics.CompositingMode = CompositingMode.SourceCopy;
            graphics.DrawImageUnscaled(bitmap, 0, 0);
        }

        var bounds = new Rectangle(0, 0, normalized.Width, normalized.Height);
        BitmapData pixels = normalized.LockBits(bounds, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Span<byte> dimensions = stackalloc byte[8];
            BinaryPrimitives.WriteInt32BigEndian(dimensions[..4], normalized.Width);
            BinaryPrimitives.WriteInt32BigEndian(dimensions[4..], normalized.Height);
            hash.AppendData(dimensions);

            int rowSize = checked(normalized.Width * 4);
            byte[] row = new byte[rowSize];
            for (int y = 0; y < normalized.Height; y++)
            {
                IntPtr rowStart = IntPtr.Add(pixels.Scan0, checked(y * pixels.Stride));
                Marshal.Copy(rowStart, row, 0, row.Length);
                hash.AppendData(row);
            }

            return hash.GetHashAndReset();
        }
        finally
        {
            normalized.UnlockBits(pixels);
        }
    }
}
