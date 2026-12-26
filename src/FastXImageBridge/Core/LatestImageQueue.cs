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

    /// <summary>
    /// Returns an unsent image to the front of the queue, ahead of anything newer.
    /// A full queue already holds newer images, so the unsent image is the one dropped.
    /// </summary>
    public OutgoingImage? Requeue(OutgoingImage image)
    {
        ArgumentNullException.ThrowIfNull(image);

        lock (gate)
        {
            if (images.Count >= Capacity)
            {
                return image;
            }

            OutgoingImage[] newer = [.. images];
            images.Clear();
            images.Enqueue(image);
            foreach (OutgoingImage item in newer)
            {
                images.Enqueue(item);
            }
        }

        available.Release();
        return null;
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
