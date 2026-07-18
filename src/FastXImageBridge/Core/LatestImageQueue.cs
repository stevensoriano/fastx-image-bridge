namespace FastXImageBridge.Core;

public sealed record OutgoingImage(byte[] PngBytes, byte[] PayloadDigest, byte[] ContentFingerprint);

public sealed class LatestImageQueue
{
    private const int Capacity = 3;

    private readonly object gate = new();
    private readonly Queue<OutgoingImage> images = new(Capacity);
    private readonly SemaphoreSlim available = new(0, Capacity);

    public OutgoingImage? Enqueue(OutgoingImage image)
    {
        ArgumentNullException.ThrowIfNull(image);

        OutgoingImage? dropped = null;
        bool countIncreased;
        lock (gate)
        {
            countIncreased = images.Count < Capacity;
            if (!countIncreased)
            {
                dropped = images.Dequeue();
            }

            images.Enqueue(image);
        }

        if (countIncreased)
        {
            available.Release();
        }

        return dropped;
    }

    public async ValueTask<OutgoingImage> DequeueAsync(CancellationToken cancellationToken)
    {
        await available.WaitAsync(cancellationToken).ConfigureAwait(false);
        lock (gate)
        {
            return images.Dequeue();
        }
    }
}
