using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using FastXImageBridge.Protocol;

namespace FastXImageBridge.SelfTests;

internal static class ProtocolTests
{
    internal static void PngInspectorReadsValidIhdr()
    {
        byte[] png = MinimalPng(width: 640, height: 480);

        PngDimensions dimensions = PngInspector.Validate(png, 16_384, 16_384, 100_000_000);

        AssertEx.Equal(640, dimensions.Width);
        AssertEx.Equal(480, dimensions.Height);
    }

    internal static void PngInspectorRejectsInvalidSignature()
    {
        byte[] png = MinimalPng(width: 1, height: 1);
        png[0] ^= 0xff;

        AssertPngRejected(png);
    }

    internal static void PngInspectorRejectsInvalidFirstChunkName()
    {
        byte[] png = MinimalPng(width: 1, height: 1);
        "IDAT"u8.CopyTo(png.AsSpan(12, 4));

        AssertPngRejected(png);
    }

    internal static void PngInspectorRejectsInvalidWidth()
    {
        byte[] png = MinimalPng(width: 1, height: 1);
        BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(16, 4), 0);

        AssertPngRejected(png);
    }

    internal static void PngInspectorRejectsInvalidHeight()
    {
        byte[] png = MinimalPng(width: 1, height: 1);
        BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(20, 4), 0);

        AssertPngRejected(png);
    }

    internal static void PngInspectorRejectsDimensionOverLimit()
    {
        byte[] png = MinimalPng(width: 1, height: 1);
        BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(16, 4), 16_385);

        AssertPngRejected(png);
    }

    internal static void PngInspectorRejectsPixelCountOverLimit()
    {
        byte[] png = MinimalPng(width: 1, height: 1);
        BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(16, 4), 10_001);
        BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(20, 4), 10_000);

        AssertPngRejected(png);
    }

    internal static void PngInspectorRejectsTruncatedIhdr()
    {
        byte[] png = MinimalPng(width: 1, height: 1);

        AssertPngRejected(png[..23]);
    }

    internal static void PngInspectorRejectsNonstandardIhdrLength()
    {
        byte[] png = MinimalPng(width: 1, height: 1);
        BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(8, 4), 12);

        AssertPngRejected(png);
    }

    internal static void EncodeWritesExactMagicAndLength()
    {
        byte[] png = ProtocolTests.MinimalPng(width: 1, height: 1);
        byte[] encoded = FrameCodec.Encode(png);
        AssertEx.Equal("FXIMG001", Encoding.ASCII.GetString(encoded, 0, 8));
        AssertEx.Equal(png.Length, BinaryPrimitives.ReadInt32BigEndian(encoded.AsSpan(8, 4)));
    }

    internal static async Task ReadHandlesPartialHeaderAndPayloadReadsAsync()
    {
        byte[] png = ProtocolTests.MinimalPng(width: 1, height: 1);
        byte[] encoded = FrameCodec.Encode(png);

        await using var partial = new PartialReadStream(encoded, maxChunk: 3);
        ImageFrame? frame = await FrameCodec.ReadAsync(partial, FrameCodec.DefaultMaxBytes, CancellationToken.None);
        AssertEx.SequenceEqual(png, frame!.PngBytes);
        AssertEx.SequenceEqual(SHA256.HashData(png), frame.PayloadDigest);
    }

    internal static async Task ReadReturnsNullForCleanEofAsync()
    {
        await using var stream = new MemoryStream();

        ImageFrame? frame = await FrameCodec.ReadAsync(stream, FrameCodec.DefaultMaxBytes, CancellationToken.None);

        AssertEx.Null(frame);
    }

    internal static async Task ReadRejectsBadMagicAsync()
    {
        byte[] encoded = FrameCodec.Encode(MinimalPng(width: 1, height: 1));
        encoded[0] ^= 0xff;
        await using var stream = new MemoryStream(encoded);

        await AssertEx.ThrowsAsync<BridgeProtocolException>(
            () => FrameCodec.ReadAsync(stream, FrameCodec.DefaultMaxBytes, CancellationToken.None).AsTask());
    }

    internal static async Task ReadRejectsZeroLengthAsync()
    {
        byte[] encoded = CreateHeader(length: 0);
        await using var stream = new MemoryStream(encoded);

        await AssertEx.ThrowsAsync<BridgeProtocolException>(
            () => FrameCodec.ReadAsync(stream, FrameCodec.DefaultMaxBytes, CancellationToken.None).AsTask());
    }

    internal static async Task ReadRejectsOversizedLengthAsync()
    {
        byte[] encoded = CreateHeader(length: 52_428_801);
        await using var stream = new MemoryStream(encoded);

        await AssertEx.ThrowsAsync<BridgeProtocolException>(
            () => FrameCodec.ReadAsync(stream, FrameCodec.DefaultMaxBytes, CancellationToken.None).AsTask());
    }

    internal static async Task ReadRejectsTruncatedHeaderAsync()
    {
        byte[] encoded = FrameCodec.Encode(MinimalPng(width: 1, height: 1));
        await using var stream = new MemoryStream(encoded[..(FrameCodec.HeaderSize - 1)]);

        await AssertEx.ThrowsAsync<BridgeProtocolException>(
            () => FrameCodec.ReadAsync(stream, FrameCodec.DefaultMaxBytes, CancellationToken.None).AsTask());
    }

    internal static async Task ReadRejectsTruncatedPayloadAsync()
    {
        byte[] encoded = FrameCodec.Encode(MinimalPng(width: 1, height: 1));
        await using var stream = new MemoryStream(encoded[..^1]);

        await AssertEx.ThrowsAsync<BridgeProtocolException>(
            () => FrameCodec.ReadAsync(stream, FrameCodec.DefaultMaxBytes, CancellationToken.None).AsTask());
    }

    internal static async Task ReadRejectsBadPngSignatureAsync()
    {
        byte[] png = MinimalPng(width: 1, height: 1);
        png[0] ^= 0xff;
        byte[] encoded = CreateFrame(png);
        await using var stream = new MemoryStream(encoded);

        await AssertEx.ThrowsAsync<BridgeProtocolException>(
            () => FrameCodec.ReadAsync(stream, FrameCodec.DefaultMaxBytes, CancellationToken.None).AsTask());
    }

    internal static async Task ReadRejectsShaMismatchAsync()
    {
        byte[] encoded = FrameCodec.Encode(MinimalPng(width: 1, height: 1));
        encoded[12] ^= 0xff;
        await using var stream = new MemoryStream(encoded);

        await AssertEx.ThrowsAsync<BridgeProtocolException>(
            () => FrameCodec.ReadAsync(stream, FrameCodec.DefaultMaxBytes, CancellationToken.None).AsTask());
    }

    internal static byte[] MinimalPng(int width, int height)
    {
        if (width <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width));
        }

        if (height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(height));
        }

        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]);

        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr[..4], width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.Slice(4, 4), height);
        ihdr[8] = 8;
        ihdr[9] = 6;
        WriteChunk(png, "IHDR", ihdr);

        int rowSize = checked((width * 4) + 1);
        byte[] pixels = new byte[checked(rowSize * height)];
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            zlib.Write(pixels);
        }

        WriteChunk(png, "IDAT", compressed.ToArray());
        WriteChunk(png, "IEND", ReadOnlySpan<byte>.Empty);
        return png.ToArray();
    }

    private static byte[] CreateHeader(int length)
    {
        byte[] encoded = new byte[FrameCodec.HeaderSize];
        FrameCodec.Magic.CopyTo(encoded, 0);
        BinaryPrimitives.WriteInt32BigEndian(encoded.AsSpan(8, 4), length);
        return encoded;
    }

    private static void AssertPngRejected(byte[] png)
    {
        try
        {
            PngInspector.Validate(png, 16_384, 16_384, 100_000_000);
        }
        catch (BridgeProtocolException)
        {
            return;
        }

        throw new InvalidOperationException("Expected the malformed PNG to be rejected.");
    }

    private static byte[] CreateFrame(ReadOnlySpan<byte> png)
    {
        byte[] encoded = new byte[checked(FrameCodec.HeaderSize + png.Length)];
        FrameCodec.Magic.CopyTo(encoded, 0);
        BinaryPrimitives.WriteInt32BigEndian(encoded.AsSpan(8, 4), png.Length);
        SHA256.HashData(png, encoded.AsSpan(12, 32));
        png.CopyTo(encoded.AsSpan(FrameCodec.HeaderSize));
        return encoded;
    }

    private static void WriteChunk(Stream stream, string name, ReadOnlySpan<byte> data)
    {
        byte[] type = Encoding.ASCII.GetBytes(name);
        if (type.Length != 4)
        {
            throw new ArgumentException("PNG chunk names must contain four ASCII bytes.", nameof(name));
        }

        Span<byte> value = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(value, data.Length);
        stream.Write(value);
        stream.Write(type);
        stream.Write(data);
        BinaryPrimitives.WriteUInt32BigEndian(value, ComputeCrc(type, data));
        stream.Write(value);
    }

    private static uint ComputeCrc(ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        uint crc = uint.MaxValue;
        foreach (byte value in type)
        {
            crc = UpdateCrc(crc, value);
        }

        foreach (byte value in data)
        {
            crc = UpdateCrc(crc, value);
        }

        return crc ^ uint.MaxValue;
    }

    private static uint UpdateCrc(uint crc, byte value)
    {
        crc ^= value;
        for (int bit = 0; bit < 8; bit++)
        {
            crc = (crc & 1) != 0
                ? (crc >> 1) ^ 0xedb88320u
                : crc >> 1;
        }

        return crc;
    }
}

internal sealed class PartialReadStream : Stream
{
    private readonly MemoryStream inner;
    private readonly int maxChunk;

    internal PartialReadStream(byte[] bytes, int maxChunk)
    {
        if (maxChunk <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxChunk));
        }

        inner = new MemoryStream(bytes, writable: false);
        this.maxChunk = maxChunk;
    }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => inner.Length;

    public override long Position
    {
        get => inner.Position;
        set => inner.Position = value;
    }

    public override void Flush()
    {
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        return inner.Read(buffer, offset, Math.Min(count, maxChunk));
    }

    public override int Read(Span<byte> buffer)
    {
        return inner.Read(buffer[..Math.Min(buffer.Length, maxChunk)]);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        return inner.ReadAsync(buffer, offset, Math.Min(count, maxChunk), cancellationToken);
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        return inner.ReadAsync(buffer[..Math.Min(buffer.Length, maxChunk)], cancellationToken);
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        return inner.Seek(offset, origin);
    }

    public override void SetLength(long value)
    {
        throw new NotSupportedException();
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        throw new NotSupportedException();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
        }

        base.Dispose(disposing);
    }
}
