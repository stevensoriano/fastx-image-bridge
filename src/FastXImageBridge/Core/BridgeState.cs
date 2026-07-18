namespace FastXImageBridge.Core;

public enum BridgeState
{
    Disconnected,
    Connecting,
    Connected,
    Reconnecting,
    Error,
    Stopping,
}

public sealed class BridgeStateChangedEventArgs : EventArgs
{
    internal BridgeStateChangedEventArgs(BridgeState state)
    {
        State = state;
    }

    public BridgeState State { get; }
}

internal enum BridgeNotificationReason
{
    OversizedImage,
    ClipboardBusy,
    RejectedImage,
    ConnectionActionFailed,
    LoggingUnavailable,
}

internal sealed class BridgeNotificationEventArgs : EventArgs
{
    internal BridgeNotificationEventArgs(BridgeNotificationReason reason)
    {
        Reason = reason;
    }

    internal BridgeNotificationReason Reason { get; }
}
