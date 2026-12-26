using FastXImageBridge.Clipboard;
using FastXImageBridge.Configuration;
using FastXImageBridge.Core;
using FastXImageBridge.Diagnostics;
using FastXImageBridge.UI;
using System.Diagnostics;

namespace FastXImageBridge;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();
        using var synchronizationContext = new WindowsFormsSynchronizationContext();
        SynchronizationContext.SetSynchronizationContext(synchronizationContext);

        SingleInstanceGuard? instanceGuard = SingleInstanceGuard.TryAcquireCurrentUser();
        if (instanceGuard is null)
        {
            return;
        }

        RollingFileLogger? logger = null;
        string? logPath = null;
        bool ownershipTransferred = false;
        try
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            BridgeSettings settings = BridgeSettings.LoadOrCreate(localAppData);
            if (StartupConfigurationGate.Evaluate(settings) ==
                StartupConfigurationAction.ShowConfigurationRequiredAndExit)
            {
                ShowConfigurationRequired(settings.SettingsPath);
                return;
            }

            logPath = settings.LogPath;
            logger = new RollingFileLogger(settings.LogPath);
            logger.TryLog(BridgeLogLevel.Info, BridgeLogEvent.ApplicationStarted);
            var clipboard = new ClipboardService(synchronizationContext);
            var controller = new BridgeController(settings, logger, clipboard);
            using var context = new TrayApplicationContext(
                synchronizationContext,
                settings,
                logger,
                clipboard,
                controller,
                instanceGuard);
            ownershipTransferred = true;

            try
            {
                Application.Run(context);
            }
            finally
            {
                context.ShutdownForHost();
            }
        }
        catch (Exception exception)
        {
            TryLogFailure(
                logPath,
                ownershipTransferred
                    ? BridgeLogEvent.ApplicationShutdownFailed
                    : BridgeLogEvent.ApplicationStartupFailed,
                exception);
            if (exception is AggregateException aggregate)
            {
                foreach (Exception failure in aggregate.Flatten().InnerExceptions)
                {
                    TryLogFailure(logPath, BridgeLogEvent.ApplicationCleanupDetail, failure);
                }
            }

            string? configurationFailure = ownershipTransferred
                ? null
                : StartupConfigurationGate.DescribeLoadFailure(exception);
            MessageBox.Show(
                configurationFailure is null
                    ? "FastX Image Bridge could not start. Check the local bridge log for details."
                    : $"FastX Image Bridge could not start. {configurationFailure}",
                "FastX Image Bridge",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }
        finally
        {
            if (!ownershipTransferred)
            {
                logger?.Dispose();
                instanceGuard.Dispose();
            }
        }
    }

    private static void ShowConfigurationRequired(string settingsPath)
    {
        DialogResult result = MessageBox.Show(
            "FastX Image Bridge is not configured. Complete settings.json and set Configured to true.\n\nOpen the settings folder now?",
            "FastX Image Bridge",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Information);

        if (result != DialogResult.Yes)
        {
            return;
        }

        string? settingsDirectory = Path.GetDirectoryName(settingsPath);
        if (string.IsNullOrEmpty(settingsDirectory))
        {
            return;
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = settingsDirectory,
            UseShellExecute = true,
        });
    }

    private static void TryLogFailure(
        string? logPath,
        BridgeLogEvent eventId,
        Exception exception)
    {
        try
        {
            if (logPath is null)
            {
                return;
            }

            using var failureLogger = new RollingFileLogger(logPath);
            failureLogger.TryLog(
                BridgeLogLevel.Error,
                eventId,
                new BridgeLogMetadata(exception.HResult));
        }
        catch
        {
            // Startup reporting must not conceal the generic visible error dialog.
        }
    }
}
