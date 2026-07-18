using System.Buffers.Binary;
using System.Security.Cryptography;

namespace FastXImageBridge.Protocol;

internal sealed record ImageFrame(byte[] PngBytes, byte[] PayloadDigest);

internal sealed class BridgeProtocolException : Exception
{
    internal BridgeProtocolException(string message)
        : base(message)
    {
    }
}

internal static class FrameCodec
{
    internal const int HeaderSize = 44;
    internal const int DefaultMaxBytes = 50 * 1024 * 1024;
    internal static readonly byte[] Magic = "FXIMG001"u8.ToArray();
    internal static readonly byte[] PngMagic = [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a];

    internal static byte[] Encode(ReadOnlySpan<byte> png)
    {
        byte[] frame = new byte[checked(HeaderSize + png.Length)];
        Magic.CopyTo(frame, 0);
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(8, 4), png.Length);
        SHA256.HashData(png, frame.AsSpan(12, 32));
        png.CopyTo(frame.AsSpan(HeaderSize));
        return frame;
    }

    internal static async ValueTask<ImageFrame?> ReadAsync(
        Stream stream,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        byte[] header = new byte[HeaderSize];
        int headerBytes = await ReadExactAsync(stream, header, cancellationToken).ConfigureAwait(false);
        if (headerBytes == 0)
        {
            return null;
        }

        if (headerBytes != HeaderSize)
        {
            throw new BridgeProtocolException("The frame header is truncated.");
        }

        if (!header.AsSpan(0, Magic.Length).SequenceEqual(Magic))
        {
            throw new BridgeProtocolException("The frame magic is invalid.");
        }

        int payloadLength = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(8, 4));
        if (payloadLength <= 0 || payloadLength > maxBytes)
        {
            throw new BridgeProtocolException("The frame payload length is invalid.");
        }

        byte[] png = new byte[payloadLength];
        int payloadBytes = await ReadExactAsync(stream, png, cancellationToken).ConfigureAwait(false);
        if (payloadBytes != payloadLength)
        {
            throw new BridgeProtocolException("The frame payload is truncated.");
        }

        if (png.Length < PngMagic.Length || !png.AsSpan(0, PngMagic.Length).SequenceEqual(PngMagic))
        {
            throw new BridgeProtocolException("The frame payload does not have a PNG signature.");
        }

        byte[] payloadDigest = SHA256.HashData(png);
        if (!CryptographicOperations.FixedTimeEquals(header.AsSpan(12, 32), payloadDigest))
        {
            throw new BridgeProtocolException("The frame payload digest is invalid.");
        }

        return new ImageFrame(png, payloadDigest);
    }

    private static async ValueTask<int> ReadExactAsync(
        Stream stream,
        Memory<byte> buffer,
        CancellationToken cancellationToken)
    {
        int totalBytes = 0;
        while (totalBytes < buffer.Length)
        {
            int bytesRead = await stream.ReadAsync(buffer[totalBytes..], cancellationToken).ConfigureAwait(false);
            if (bytesRead == 0)
            {
                break;
            }

            totalBytes += bytesRead;
        }

        return totalBytes;
    }
}
