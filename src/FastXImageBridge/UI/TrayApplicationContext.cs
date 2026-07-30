using System.Diagnostics;
using FastXImageBridge.Clipboard;
using FastXImageBridge.Configuration;
using FastXImageBridge.Core;
using FastXImageBridge.Diagnostics;

namespace FastXImageBridge.UI;

internal sealed class TrayApplicationContext : ApplicationContext
{
    private static readonly TimeSpan NotificationInterval = TimeSpan.FromSeconds(30);

    private readonly SynchronizationContext uiContext;
    private readonly BridgeSettings settings;
    private readonly RollingFileLogger logger;
    private readonly ClipboardService clipboard;
    private readonly BridgeController controller;
    private readonly NotificationRateLimiter notificationLimiter = new(NotificationInterval);
    private readonly ConnectionNotificationTracker connectionNotificationTracker =
        new(BridgeState.Disconnected);
    private readonly NotifyIcon notifyIcon;
    private readonly ToolStripMenuItem statusItem;
    private readonly ToolStripMenuItem reconnectItem;
    private readonly ToolStripMenuItem disconnectItem;
    private readonly ToolStripMenuItem exitItem;
    private readonly ClipboardMonitorWindow clipboardMonitor;
    private readonly ClipboardDebouncer clipboardDebouncer;
    private readonly ContextMenuStrip menu;
    private readonly ApplicationLifecycle lifecycle;
    private readonly RuntimeLogHealthObserver logHealthObserver;

    private StatusIconSet icons;
    private bool shuttingDown;
    private int exitDispatched;
    private BridgeState displayedState = BridgeState.Disconnected;

    internal TrayApplicationContext(
        SynchronizationContext uiContext,
        BridgeSettings settings,
        RollingFileLogger logger,
        ClipboardService clipboard,
        BridgeController controller,
        SingleInstanceGuard instanceGuard)
    {
        ArgumentNullException.ThrowIfNull(uiContext);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(clipboard);
        ArgumentNullException.ThrowIfNull(controller);
        ArgumentNullException.ThrowIfNull(instanceGuard);
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
        {
            throw new InvalidOperationException("The tray application must start on an STA thread.");
        }

        this.uiContext = uiContext;
        this.settings = settings;
        this.logger = logger;
        this.clipboard = clipboard;
        this.controller = controller;

        statusItem = new ToolStripMenuItem { Enabled = false };
        reconnectItem = new ToolStripMenuItem("Reconnect");
        disconnectItem = new ToolStripMenuItem("Disconnect");
        var openLogItem = new ToolStripMenuItem("Open log folder");
        exitItem = new ToolStripMenuItem("Exit");
        menu = new ContextMenuStrip();
        menu.Items.AddRange(
        [
            statusItem,
            new ToolStripSeparator(),
            reconnectItem,
            disconnectItem,
            openLogItem,
            new ToolStripSeparator(),
            exitItem,
        ]);

        icons = StatusIconFactory.Create(BridgeState.Disconnected);
        notifyIcon = new NotifyIcon
        {
            ContextMenuStrip = menu,
            Icon = icons.Small,
            Visible = false,
        };
        ClipboardMonitorWindow? createdMonitor = null;
        try
        {
            createdMonitor = new ClipboardMonitorWindow();
            clipboardMonitor = createdMonitor;
            clipboardDebouncer = new ClipboardDebouncer(ReadClipboardAsync);
        }
        catch
        {
            createdMonitor?.Dispose();
            notifyIcon.Dispose();
            menu.Dispose();
            icons.Dispose();
            throw;
        }

        controller.StateChanged += OnControllerStateChanged;
        controller.NotificationRaised += OnControllerNotificationRaised;
        logHealthObserver = new RuntimeLogHealthObserver(uiContext, logger, OnLogHealthApplied);
        logHealthObserver.Reconcile();
        clipboardMonitor.ClipboardChanged += OnClipboardChanged;
        reconnectItem.Click += OnReconnectClicked;
        disconnectItem.Click += OnDisconnectClicked;
        openLogItem.Click += OnOpenLogFolderClicked;
        exitItem.Click += OnExitClicked;

        lifecycle = new ApplicationLifecycle(
            StopControllerAsync,
            [
                new CallbackDisposable(UnsubscribeEvents),
                new CallbackDisposable(() => notifyIcon.Visible = false),
                clipboardDebouncer,
                clipboardMonitor,
                notifyIcon,
                menu,
                new CallbackDisposable(() => icons.Dispose()),
                logger,
            ],
            instanceGuard.Dispose,
            uiContext);

        UpdateState(BridgeState.Disconnected);
        try
        {
            controller.StartAsync().GetAwaiter().GetResult();
            RuntimeLogHealthSnapshot startupLogHealth = logHealthObserver.Reconcile();
            notifyIcon.Visible = true;
            if (startupLogHealth.Health == RuntimeLogHealth.Unavailable)
            {
                ShowNotification(BridgeNotificationReason.LoggingUnavailable);
            }
        }
        catch
        {
            lifecycle.ShutdownOnOwnerThread();
            throw;
        }
    }

    protected override void ExitThreadCore()
    {
        _ = ShutdownAndExitAsync();
    }

    internal void ShutdownForHost()
    {
        if (!shuttingDown)
        {
            shuttingDown = true;
            UpdateState(BridgeState.Stopping);
        }

        lifecycle.ShutdownOnOwnerThread();
    }

    private void OnClipboardChanged(object? sender, EventArgs eventArgs)
    {
        clipboardDebouncer.Signal();
    }

    private async void ReadClipboardAsync()
    {
        try
        {
            ClipboardReadResult result = await clipboard.TryReadImageAsync();
            switch (result)
            {
                case ClipboardReadResult.NoImage:
                    controller.QueueLocalImage(null);
                    break;
                case ClipboardReadResult.Ready ready:
                    controller.QueueLocalImage(ready.Image);
                    break;
                case ClipboardReadResult.Skipped skipped:
                    logger.TryLog(
                        BridgeLogLevel.Warning,
                        BridgeLogEvent.ImageRejected,
                        new BridgeLogMetadata((long)skipped.Failure));
                    ShowNotification(MapNotification(skipped.Failure));
                    break;
            }
        }
        catch (Exception exception)
        {
            LogUserActionFailure(exception);
        }
    }

    private void OnControllerStateChanged(object? sender, BridgeStateChangedEventArgs eventArgs)
    {
        uiContext.Post(_ =>
        {
            if (!shuttingDown)
            {
                bool showConnectionNotification =
                    connectionNotificationTracker.Observe(eventArgs.State);
                UpdateState(eventArgs.State);
                if (showConnectionNotification)
                {
                    ShowConnectionNotification();
                }
            }
        }, null);
    }

    private void OnControllerNotificationRaised(object? sender, BridgeNotificationEventArgs eventArgs)
    {
        uiContext.Post(_ =>
        {
            if (!shuttingDown)
            {
                ShowNotification(eventArgs.Reason);
            }
        }, null);
    }

    private void OnLogHealthApplied(RuntimeLogHealthSnapshot snapshot)
    {
        if (shuttingDown)
        {
            return;
        }

        UpdateState(displayedState);
        if (notifyIcon.Visible && snapshot.Health == RuntimeLogHealth.Unavailable)
        {
            ShowNotification(BridgeNotificationReason.LoggingUnavailable);
        }
    }

    private async void OnReconnectClicked(object? sender, EventArgs eventArgs)
    {
        try
        {
            await controller.ReconnectAsync();
        }
        catch (Exception exception)
        {
            LogUserActionFailure(exception);
            ShowNotification(BridgeNotificationReason.ConnectionActionFailed);
        }
    }

    private async void OnDisconnectClicked(object? sender, EventArgs eventArgs)
    {
        try
        {
            await controller.DisconnectAsync();
        }
        catch (Exception exception)
        {
            LogUserActionFailure(exception);
        }
    }

    private void OnOpenLogFolderClicked(object? sender, EventArgs eventArgs)
    {
        try
        {
            string directory = Path.GetDirectoryName(settings.LogPath)
                ?? throw new InvalidOperationException("The log directory is unavailable.");
            Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true });
        }
        catch (Exception exception)
        {
            LogUserActionFailure(exception);
        }
    }

    private void OnExitClicked(object? sender, EventArgs eventArgs)
    {
        _ = ShutdownAndExitAsync();
    }

    private void UpdateState(BridgeState state)
    {
        displayedState = state;
        StatusIconSet replacement = StatusIconFactory.Create(state);
        notifyIcon.Icon = replacement.Small;
        StatusIconSet previous = icons;
        icons = replacement;
        previous.Dispose();

        RuntimeLogHealth logHealth = logHealthObserver.Current.Health;
        notifyIcon.Text = TrayPresentation.FormatTooltip(state, settings.Host, logHealth);
        statusItem.Text = TrayPresentation.FormatStatus(state, logHealth);
        TrayMenuState menuState = TrayPresentation.GetMenuState(state);
        reconnectItem.Enabled = menuState.ReconnectEnabled;
        disconnectItem.Enabled = menuState.DisconnectEnabled;
        exitItem.Enabled = menuState.ExitEnabled;
    }

    private void ShowConnectionNotification()
    {
        try
        {
            ConnectionNotificationPresentation notification =
                TrayPresentation.FormatConnectionNotification(settings.Host);
            notifyIcon.ShowBalloonTip(
                notification.DurationMilliseconds,
                notification.Title,
                notification.Message,
                ToolTipIcon.Info);
        }
        catch (Exception exception)
        {
            LogUserActionFailure(exception);
        }
    }

    private void ShowNotification(BridgeNotificationReason reason)
    {
        if (!notificationLimiter.ShouldShow(reason, DateTimeOffset.UtcNow))
        {
            return;
        }

        string message = reason switch
        {
            BridgeNotificationReason.OversizedImage => "The image exceeds the configured safety limits.",
            BridgeNotificationReason.ClipboardBusy => "The Windows clipboard remained busy after bounded retries.",
            BridgeNotificationReason.RejectedImage => "The image was malformed or could not be decoded safely.",
            BridgeNotificationReason.ConnectionActionFailed => "The requested connection action could not be completed.",
            BridgeNotificationReason.LoggingUnavailable => "Bridge logging is unavailable. Clipboard synchronization will continue.",
            _ => throw new ArgumentOutOfRangeException(nameof(reason)),
        };
        string title = reason switch
        {
            BridgeNotificationReason.ConnectionActionFailed => "FastX Image Bridge: connection action failed",
            BridgeNotificationReason.LoggingUnavailable => "FastX Image Bridge: logging unavailable",
            _ => "FastX Image Bridge: image skipped",
        };
        notifyIcon.ShowBalloonTip(4_000, title, message, ToolTipIcon.Warning);
    }

    private Task StopControllerAsync()
    {
        return StopControllerAndLogAsync(
            controller.StopAsync,
            () => logger.TryLog(BridgeLogLevel.Info, BridgeLogEvent.ApplicationStopped));
    }

    internal static async Task StopControllerAndLogAsync(
        Func<Task> stopController,
        Action logStopped)
    {
        ArgumentNullException.ThrowIfNull(stopController);
        ArgumentNullException.ThrowIfNull(logStopped);
        await stopController().ConfigureAwait(false);
        logStopped();
    }

    private async Task ShutdownAndExitAsync()
    {
        if (Interlocked.Exchange(ref exitDispatched, 1) != 0)
        {
            return;
        }

        try
        {
            await ShutdownResourcesAsync();
        }
        catch
        {
            // Every cleanup stage is attempted by ApplicationLifecycle before it reports failure.
        }
        finally
        {
            base.ExitThreadCore();
        }
    }

    private Task ShutdownResourcesAsync()
    {
        if (!shuttingDown)
        {
            shuttingDown = true;
            UpdateState(BridgeState.Stopping);
        }

        return lifecycle.ShutdownAsync();
    }

    private void UnsubscribeEvents()
    {
        controller.StateChanged -= OnControllerStateChanged;
        controller.NotificationRaised -= OnControllerNotificationRaised;
        logHealthObserver.Dispose();
        clipboardMonitor.ClipboardChanged -= OnClipboardChanged;
        reconnectItem.Click -= OnReconnectClicked;
        disconnectItem.Click -= OnDisconnectClicked;
        exitItem.Click -= OnExitClicked;
    }

    private void LogUserActionFailure(Exception exception)
    {
        logger.TryLog(
            BridgeLogLevel.Warning,
            BridgeLogEvent.UserActionFailed,
            new BridgeLogMetadata(exception.HResult));
    }

    private static BridgeNotificationReason MapNotification(ClipboardReadFailure failure)
    {
        return failure switch
        {
            ClipboardReadFailure.TooLarge => BridgeNotificationReason.OversizedImage,
            ClipboardReadFailure.InvalidImage or ClipboardReadFailure.ResourceLimit =>
                BridgeNotificationReason.RejectedImage,
            _ => throw new ArgumentOutOfRangeException(nameof(failure)),
        };
    }

    private sealed class CallbackDisposable(Action callback) : IDisposable
    {
        private bool disposed;

        public void Dispose()
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            callback();
        }
    }
}
