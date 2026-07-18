using System.Text;
using System.Text.RegularExpressions;
using FastXImageBridge.Core;
using FastXImageBridge.Diagnostics;
using FastXImageBridge.UI;

namespace FastXImageBridge.SelfTests;

internal static class LoggerTests
{
    internal static void LoggingApiDoesNotAcceptFreeFormStrings()
    {
        bool acceptsString = typeof(RollingFileLogger)
            .GetMethods()
            .Where(method => method.Name == nameof(RollingFileLogger.Log))
            .SelectMany(method => method.GetParameters())
            .Any(parameter => parameter.ParameterType == typeof(string));

        AssertEx.Equal(false, acceptsString);

        Type[] metadataTypes = [typeof(BridgeLogMetadata), typeof(LogDigest)];
        bool exposesStringField = metadataTypes.Any(type =>
            type.GetFields().Any(field => field.FieldType == typeof(string)) ||
            type.GetProperties().Any(property => property.PropertyType == typeof(string)));
        AssertEx.Equal(false, exposesStringField);
    }

    internal static void RotationKeepsExactlyFiveBackups()
    {
        string directory = CreateTemporaryDirectory();
        string path = Path.Combine(directory, "bridge.log");
        try
        {
            using (var logger = new RollingFileLogger(path, maxBytes: 256))
            {
                for (int index = 0; index < 40; index++)
                {
                    logger.Log(
                        BridgeLogLevel.Info,
                        BridgeLogEvent.ImageQueued,
                        new BridgeLogMetadata(index));
                }
            }

            AssertEx.Equal(true, File.Exists(path));
            for (int backup = 1; backup <= 5; backup++)
            {
                AssertEx.Equal(true, File.Exists($"{path}.{backup}"));
                AssertFileAtMost(path: $"{path}.{backup}", maxBytes: 256);
            }

            AssertEx.Equal(false, File.Exists($"{path}.6"));
            AssertFileAtMost(path, maxBytes: 256);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    internal static void SensitiveValuesAreHashedBeforeLogging()
    {
        string directory = CreateTemporaryDirectory();
        string path = Path.Combine(directory, "bridge.log");
        try
        {
            using (var logger = new RollingFileLogger(path, maxBytes: 1024))
            {
                string[] sensitiveValues =
                [
                    "clipboard text with spaces",
                    "password=hunter2",
                    "-----BEGIN " + "PRIVATE KEY-----",
                    "iVBORw0KGgoAAAANSUhEUgAAAAEAAAAB",
                ];

                foreach (string sensitiveValue in sensitiveValues)
                {
                    logger.Log(
                        BridgeLogLevel.Warning,
                        BridgeLogEvent.RemoteDiagnostic,
                        new BridgeLogMetadata(
                            sensitiveValue.Length,
                            LogDigest.Compute(Encoding.UTF8.GetBytes(sensitiveValue))));
                }
            }

            string contents = File.ReadAllText(path);
            AssertEx.Equal(false, contents.Contains("clipboard text", StringComparison.Ordinal));
            AssertEx.Equal(false, contents.Contains("hunter2", StringComparison.Ordinal));
            AssertEx.Equal(false, contents.Contains("PRIVATE KEY", StringComparison.Ordinal));
            AssertEx.Equal(false, contents.Contains("iVBOR", StringComparison.Ordinal));
            AssertEx.Equal(true, contents.Contains("RemoteDiagnostic value=", StringComparison.Ordinal));
            AssertEx.Equal(true, Regex.IsMatch(contents, @" digest=[0-9a-f]{64}\r?$", RegexOptions.Multiline));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    internal static void OversizedFirstEntryIsRejected()
    {
        string directory = CreateTemporaryDirectory();
        string path = Path.Combine(directory, "bridge.log");
        try
        {
            using var logger = new RollingFileLogger(path, maxBytes: 64);
            var metadata = new BridgeLogMetadata(
                long.MaxValue,
                LogDigest.Compute([0x01, 0x02, 0x03]));

            AssertThrows<InvalidOperationException>(
                () => logger.Log(BridgeLogLevel.Error, BridgeLogEvent.RemoteDiagnostic, metadata));

            AssertEx.Equal(false, File.Exists(path));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    internal static void EntriesUseIso8601OffsetTimestamps()
    {
        string directory = CreateTemporaryDirectory();
        string path = Path.Combine(directory, "bridge.log");
        try
        {
            using (var logger = new RollingFileLogger(path, maxBytes: 1024))
            {
                logger.Log(BridgeLogLevel.Debug, BridgeLogEvent.ApplicationStarted);
            }

            string entry = File.ReadAllText(path);
            AssertEx.Equal(
                true,
                Regex.IsMatch(
                    entry,
                    @"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{7}(?:Z|[+-]\d{2}:\d{2}) \[Debug\] ApplicationStarted\r?\n$",
                    RegexOptions.CultureInvariant));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    internal static void TryLogReportsDegradationAndRecoveryWithoutThrowing()
    {
        string directory = CreateTemporaryDirectory();
        string path = Path.Combine(directory, "bridge.log");
        try
        {
            using var logger = new RollingFileLogger(path, maxBytes: 1024);
            AssertEx.Equal(true, logger.TryLog(BridgeLogLevel.Info, BridgeLogEvent.ApplicationStarted));
            var health = new List<RuntimeLogHealth>();
            logger.HealthChanged += (_, args) =>
            {
                health.Add(args.Health);
                throw new InvalidOperationException("A health observer must not escape TryLog.");
            };

            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                AssertEx.Equal(false, logger.TryLog(BridgeLogLevel.Info, BridgeLogEvent.ConnectionAttempt));
                AssertEx.Equal(false, logger.TryLog(BridgeLogLevel.Info, BridgeLogEvent.ConnectionAttempt));
            }

            AssertEx.Equal(true, logger.TryLog(BridgeLogLevel.Info, BridgeLogEvent.ConnectionEstablished));
            AssertEx.Equal("Unavailable,Available", string.Join(',', health));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    internal static void ClipboardRetrySerializesAttemptAndDelay()
    {
        string directory = CreateTemporaryDirectory();
        string path = Path.Combine(directory, "bridge.log");
        try
        {
            using (var logger = new RollingFileLogger(path, maxBytes: 1024))
            {
                AssertEx.Equal(
                    true,
                    logger.TryLog(
                        BridgeLogLevel.Debug,
                        BridgeLogEvent.ClipboardRetry,
                        new BridgeLogMetadata(3, DelayMilliseconds: 400)));
            }

            string contents = File.ReadAllText(path);
            AssertEx.Equal(true, contents.Contains("ClipboardRetry value=3 delay_ms=400", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    internal static void SnapshotRecoversDegradationBeforeTraySubscription()
    {
        string directory = CreateTemporaryDirectory();
        string path = Path.Combine(directory, "bridge.log");
        try
        {
            File.WriteAllText(path, string.Empty);
            using var logger = new RollingFileLogger(path, maxBytes: 1024);
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                AssertEx.Equal(false, logger.TryLog(BridgeLogLevel.Info, BridgeLogEvent.ApplicationStarted));
            }

            var uiContext = new QueuedSynchronizationContext();
            var applied = new List<RuntimeLogHealthSnapshot>();
            using var observer = new RuntimeLogHealthObserver(uiContext, logger, applied.Add);
            observer.Reconcile();

            AssertEx.Equal(RuntimeLogHealth.Unavailable, observer.Current.Health);
            AssertEx.Equal(1L, observer.Current.Generation);
            AssertEx.Equal(
                "FastX Image Bridge: Connecting - Logging unavailable",
                TrayPresentation.FormatTooltip(
                    BridgeState.Connecting,
                    "fastx.example.com",
                    observer.Current.Health));
            AssertEx.Equal("1", string.Join(',', applied.Select(snapshot => snapshot.Generation)));

            AssertEx.Equal(true, logger.TryLog(BridgeLogLevel.Info, BridgeLogEvent.ConnectionAttempt));
            AssertEx.Equal(1, uiContext.Count);
            AssertEx.Equal(RuntimeLogHealth.Unavailable, observer.Current.Health);

            RuntimeLogHealthSnapshot postStart = observer.Reconcile();
            AssertEx.Equal(RuntimeLogHealth.Available, postStart.Health);
            AssertEx.Equal(2L, postStart.Generation);
            AssertEx.Equal(
                "FastX Image Bridge: Connecting - fastx.example.com",
                TrayPresentation.FormatTooltip(
                    BridgeState.Connecting,
                    "fastx.example.com",
                    postStart.Health));

            uiContext.RunNext();
            AssertEx.Equal("1,2", string.Join(',', applied.Select(snapshot => snapshot.Generation)));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    internal static async Task HealthGenerationsRejectOutOfOrderObserverDeliveryAsync()
    {
        string directory = CreateTemporaryDirectory();
        string path = Path.Combine(directory, "bridge.log");
        try
        {
            using var logger = new RollingFileLogger(path, maxBytes: 1024);
            AssertEx.Equal(true, logger.TryLog(BridgeLogLevel.Info, BridgeLogEvent.ApplicationStarted));
            var unavailableObserverEntered = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseUnavailableObserver = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            logger.HealthChanged += (_, args) =>
            {
                if (args.Snapshot.Health == RuntimeLogHealth.Unavailable)
                {
                    unavailableObserverEntered.TrySetResult();
                    releaseUnavailableObserver.Task.GetAwaiter().GetResult();
                }
            };
            var uiContext = new QueuedSynchronizationContext();
            var applied = new List<RuntimeLogHealthSnapshot>();
            using var observer = new RuntimeLogHealthObserver(uiContext, logger, applied.Add);
            observer.Reconcile();

            using (var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Task<bool> unavailable = Task.Run(() =>
                    logger.TryLog(BridgeLogLevel.Info, BridgeLogEvent.ConnectionAttempt));
                await unavailableObserverEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

                AssertEx.Equal(false, logger.TryLog(BridgeLogLevel.Info, BridgeLogEvent.ConnectionAttempt));
                AssertEx.Equal(1L, logger.HealthSnapshot.Generation);
                locked.Dispose();

                AssertEx.Equal(true, logger.TryLog(BridgeLogLevel.Info, BridgeLogEvent.ConnectionEstablished));
                AssertEx.Equal(true, logger.TryLog(BridgeLogLevel.Info, BridgeLogEvent.ConnectionEstablished));
                AssertEx.Equal(RuntimeLogHealth.Available, logger.HealthSnapshot.Health);
                AssertEx.Equal(2L, logger.HealthSnapshot.Generation);

                releaseUnavailableObserver.TrySetResult();
                AssertEx.Equal(false, await unavailable);
            }

            AssertEx.Equal(2, uiContext.Count);
            uiContext.RunNext();
            AssertEx.Equal(RuntimeLogHealth.Available, observer.Current.Health);
            AssertEx.Equal(2L, observer.Current.Generation);
            uiContext.RunNext();
            AssertEx.Equal(RuntimeLogHealth.Available, observer.Current.Health);
            AssertEx.Equal(2L, observer.Current.Generation);
            AssertEx.Equal("2", string.Join(',', applied.Select(snapshot => snapshot.Generation)));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static void AssertFileAtMost(string path, long maxBytes)
    {
        long length = new FileInfo(path).Length;
        if (length > maxBytes)
        {
            throw new InvalidOperationException($"Expected {path} to be at most {maxBytes} bytes but found {length}.");
        }
    }

    private sealed class QueuedSynchronizationContext : SynchronizationContext
    {
        private readonly object gate = new();
        private readonly Queue<(SendOrPostCallback Callback, object? State)> callbacks = [];

        internal int Count
        {
            get
            {
                lock (gate)
                {
                    return callbacks.Count;
                }
            }
        }

        public override void Post(SendOrPostCallback callback, object? state)
        {
            lock (gate)
            {
                callbacks.Enqueue((callback, state));
            }
        }

        internal void RunNext()
        {
            (SendOrPostCallback Callback, object? State) callback;
            lock (gate)
            {
                if (!callbacks.TryDequeue(out callback))
                {
                    throw new InvalidOperationException("No posted callback is available.");
                }
            }

            callback.Callback(callback.State);
        }
    }

    private static void AssertThrows<TException>(Action action)
        where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException)
        {
            return;
        }

        throw new InvalidOperationException($"Expected {typeof(TException).Name} but no exception was thrown.");
    }

    private static string CreateTemporaryDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), $"FastXImageBridge-log-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }
}
