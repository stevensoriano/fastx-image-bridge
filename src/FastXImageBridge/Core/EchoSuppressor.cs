namespace FastXImageBridge.Core;

internal sealed class EchoSuppressor
{
    private readonly object gate = new();
    private byte[]? observed;
    private byte[]? suppressOnce;

    internal bool ShouldSendLocal(byte[]? fingerprint)
    {
        lock (gate)
        {
            if (fingerprint is null)
            {
                observed = null;
                return false;
            }

            if (observed is not null && fingerprint.AsSpan().SequenceEqual(observed))
            {
                return false;
            }

            observed = fingerprint.ToArray();
            byte[]? token = suppressOnce;
            suppressOnce = null;
            return token is null || !fingerprint.AsSpan().SequenceEqual(token);
        }
    }

    internal void MarkRemoteWrite(ReadOnlySpan<byte> fingerprint)
    {
        lock (gate)
        {
            suppressOnce = fingerprint.ToArray();
            observed = null;
        }
    }

    internal void DisarmRemoteWrite(ReadOnlySpan<byte> fingerprint)
    {
        lock (gate)
        {
            if (suppressOnce is not null && fingerprint.SequenceEqual(suppressOnce))
            {
                suppressOnce = null;
            }
        }
    }

    internal void ClearObserved()
    {
        lock (gate)
        {
            observed = null;
        }
    }
}
