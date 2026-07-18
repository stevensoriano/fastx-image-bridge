namespace FastXImageBridge.Transport;

internal interface ITransportSession
{
    Stream SendStream { get; }

    Stream ReceiveStream { get; }

    Task Completion { get; }

    Task StopAsync();
}

internal enum TransportFailureKind
{
    Authentication,
    HostKey,
}

internal sealed class TransportFatalException : Exception
{
    internal TransportFatalException(TransportFailureKind kind)
        : base(kind == TransportFailureKind.Authentication
            ? "Plink authentication failed."
            : "Plink rejected the configured host key.")
    {
        Kind = kind;
    }

    internal TransportFailureKind Kind { get; }
}

internal enum TransportStartupFailureKind
{
    ReadinessTimeout,
    ProcessExitedBeforeReady,
}

internal sealed class TransportStartupException : IOException
{
    internal TransportStartupException(TransportStartupFailureKind kind)
        : base(kind == TransportStartupFailureKind.ReadinessTimeout
            ? "The remote helper did not become ready within the bounded startup interval."
            : "Plink exited before the remote helper reported readiness.")
    {
        Kind = kind;
    }

    internal TransportStartupFailureKind Kind { get; }
}
