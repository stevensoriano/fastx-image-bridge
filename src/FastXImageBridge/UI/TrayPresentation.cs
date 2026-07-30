using System.Text.RegularExpressions;
using FastXImageBridge.Core;
using FastXImageBridge.Diagnostics;

namespace FastXImageBridge.UI;

internal readonly record struct TrayMenuState(
    bool ReconnectEnabled,
    bool DisconnectEnabled,
    bool ExitEnabled);

internal readonly record struct ConnectionNotificationPresentation(
    string Title,
    string Message,
    int DurationMilliseconds);

internal static class TrayPresentation
{
    private static readonly Regex CryoHostPattern = new(
        @"^cryoterm(?<number>[0-9]+)(?:\.[a-z0-9-]+)*$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    internal static TrayMenuState GetMenuState(BridgeState state)
    {
        return state switch
        {
            BridgeState.Disconnected => new(true, false, true),
            BridgeState.Connecting => new(false, true, true),
            BridgeState.Connected => new(true, true, true),
            BridgeState.Reconnecting => new(true, true, true),
            BridgeState.Error => new(true, false, true),
            BridgeState.Stopping => new(false, false, false),
            _ => throw new ArgumentOutOfRangeException(nameof(state)),
        };
    }

    internal static string FormatTooltip(
        BridgeState state,
        string host,
        RuntimeLogHealth logHealth = RuntimeLogHealth.Available)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        string tooltip = logHealth == RuntimeLogHealth.Available
            ? $"FastX Image Bridge: {state} - {host}"
            : $"FastX Image Bridge: {state} - Logging unavailable";
        return tooltip.Length <= 63 ? tooltip : tooltip[..63];
    }

    internal static string FormatStatus(BridgeState state, RuntimeLogHealth logHealth)
    {
        return logHealth == RuntimeLogHealth.Available
            ? $"Status: {state}"
            : $"Status: {state} (logging unavailable)";
    }

    internal static ConnectionNotificationPresentation FormatConnectionNotification(string host)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        Match match = CryoHostPattern.Match(host);
        string displayHost = match.Success
            ? $"Cryo {match.Groups["number"].Value}"
            : host;

        return new ConnectionNotificationPresentation(
            "FastX Image Bridge connected",
            $"Connected to {displayHost}. Ready to transfer images.",
            4_000);
    }
}

internal sealed class ConnectionNotificationTracker
{
    private BridgeState currentState;

    internal ConnectionNotificationTracker(BridgeState initialState)
    {
        if (!Enum.IsDefined(initialState))
        {
            throw new ArgumentOutOfRangeException(nameof(initialState));
        }

        currentState = initialState;
    }

    internal bool Observe(BridgeState nextState)
    {
        if (!Enum.IsDefined(nextState))
        {
            throw new ArgumentOutOfRangeException(nameof(nextState));
        }

        bool shouldNotify =
            currentState != BridgeState.Connected &&
            nextState == BridgeState.Connected;
        currentState = nextState;
        return shouldNotify;
    }
}

internal sealed class RuntimeLogHealthTracker
{
    private readonly object gate = new();
    private RuntimeLogHealthSnapshot current;

    internal RuntimeLogHealthTracker(RuntimeLogHealthSnapshot initial)
    {
        Validate(initial);
        current = initial;
    }

    internal RuntimeLogHealthSnapshot Current
    {
        get
        {
            lock (gate)
            {
                return current;
            }
        }
    }

    internal bool TryApply(RuntimeLogHealthSnapshot candidate)
    {
        Validate(candidate);
        lock (gate)
        {
            if (candidate.Generation <= current.Generation)
            {
                return false;
            }

            current = candidate;
            return true;
        }
    }

    private static void Validate(RuntimeLogHealthSnapshot snapshot)
    {
        if (!Enum.IsDefined(snapshot.Health) || snapshot.Generation < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(snapshot));
        }
    }
}

internal sealed class RuntimeLogHealthObserver : IDisposable
{
    private readonly SynchronizationContext uiContext;
    private readonly RollingFileLogger logger;
    private readonly Action<RuntimeLogHealthSnapshot> onApplied;
    private readonly RuntimeLogHealthTracker tracker = new(
        new RuntimeLogHealthSnapshot(RuntimeLogHealth.Available, Generation: 0));
    private int disposed;

    internal RuntimeLogHealthObserver(
        SynchronizationContext uiContext,
        RollingFileLogger logger,
        Action<RuntimeLogHealthSnapshot> onApplied)
    {
        ArgumentNullException.ThrowIfNull(uiContext);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(onApplied);
        this.uiContext = uiContext;
        this.logger = logger;
        this.onApplied = onApplied;

        logger.HealthChanged += OnHealthChanged;
    }

    internal RuntimeLogHealthSnapshot Current => tracker.Current;

    internal RuntimeLogHealthSnapshot Reconcile()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        Apply(logger.HealthSnapshot);
        return tracker.Current;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        logger.HealthChanged -= OnHealthChanged;
    }

    private void OnHealthChanged(object? sender, RuntimeLogHealthChangedEventArgs eventArgs)
    {
        RuntimeLogHealthSnapshot snapshot = eventArgs.Snapshot;
        uiContext.Post(_ => Apply(snapshot), null);
    }

    private void Apply(RuntimeLogHealthSnapshot snapshot)
    {
        if (Volatile.Read(ref disposed) == 0 && tracker.TryApply(snapshot))
        {
            onApplied(snapshot);
        }
    }
}

internal sealed class NotificationRateLimiter
{
    private readonly TimeSpan minimumInterval;
    private readonly Dictionary<BridgeNotificationReason, DateTimeOffset> lastShown = [];

    internal NotificationRateLimiter(TimeSpan minimumInterval)
    {
        if (minimumInterval < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(minimumInterval));
        }

        this.minimumInterval = minimumInterval;
    }

    internal bool ShouldShow(BridgeNotificationReason reason, DateTimeOffset now)
    {
        if (!Enum.IsDefined(reason))
        {
            throw new ArgumentOutOfRangeException(nameof(reason));
        }

        if (lastShown.TryGetValue(reason, out DateTimeOffset previous) &&
            now - previous < minimumInterval)
        {
            return false;
        }

        lastShown[reason] = now;
        return true;
    }
}
