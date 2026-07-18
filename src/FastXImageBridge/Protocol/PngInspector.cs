using System.Buffers.Binary;

namespace FastXImageBridge.Protocol;

internal readonly record struct PngDimensions(int Width, int Height);

internal static class PngInspector
{
    private const int SignatureSize = 8;
    private const int ChunkLengthSize = 4;
    private const int ChunkTypeSize = 4;
    private const int IhdrDataSize = 13;
    private const int ChunkCrcSize = 4;
    private const int IhdrChunkSize = ChunkLengthSize + ChunkTypeSize + IhdrDataSize + ChunkCrcSize;

    internal static PngDimensions Validate(
        ReadOnlySpan<byte> png,
        int maxWidth,
        int maxHeight,
        long maxPixels)
    {
        if (png.Length < SignatureSize + IhdrChunkSize)
        {
            throw new BridgeProtocolException("The PNG IHDR chunk is truncated.");
        }

        if (!png[..SignatureSize].SequenceEqual(FrameCodec.PngMagic))
        {
            throw new BridgeProtocolException("The PNG signature is invalid.");
        }

        ReadOnlySpan<byte> firstChunk = png[SignatureSize..];
        uint chunkLength = BinaryPrimitives.ReadUInt32BigEndian(firstChunk[..ChunkLengthSize]);
        if (chunkLength != IhdrDataSize)
        {
            throw new BridgeProtocolException("The PNG IHDR chunk length is invalid.");
        }

        if (!firstChunk.Slice(ChunkLengthSize, ChunkTypeSize).SequenceEqual("IHDR"u8))
        {
            throw new BridgeProtocolException("The first PNG chunk is not IHDR.");
        }

        ReadOnlySpan<byte> ihdr = firstChunk.Slice(ChunkLengthSize + ChunkTypeSize, IhdrDataSize);
        int width = BinaryPrimitives.ReadInt32BigEndian(ihdr[..4]);
        int height = BinaryPrimitives.ReadInt32BigEndian(ihdr.Slice(4, 4));
        if (width <= 0 || width > maxWidth)
        {
            throw new BridgeProtocolException("The PNG width is invalid.");
        }

        if (height <= 0 || height > maxHeight)
        {
            throw new BridgeProtocolException("The PNG height is invalid.");
        }

        if ((long)width * height > maxPixels)
        {
            throw new BridgeProtocolException("The PNG pixel count exceeds the configured limit.");
        }

        return new PngDimensions(width, height);
    }
}
