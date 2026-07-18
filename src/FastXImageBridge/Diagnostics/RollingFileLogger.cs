using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace FastXImageBridge.Diagnostics;

public enum BridgeLogLevel
{
    Debug,
    Info,
    Warning,
    Error,
}

public enum BridgeLogEvent
{
    ApplicationStarted,
    ApplicationStopped,
    ApplicationStartupFailed,
    ApplicationShutdownFailed,
    ApplicationCleanupDetail,
    UserActionFailed,
    ConnectionAttempt,
    ConnectionEstablished,
    ConnectionLost,
    ReconnectScheduled,
    ImageQueued,
    ImageDropped,
    ImageSent,
    ImageReceived,
    ImageRejected,
    ClipboardRetry,
    RemoteDiagnostic,
    AuthenticationFailed,
    HostKeyRejected,
}

public readonly struct LogDigest
{
    private readonly byte[]? bytes;

    private LogDigest(byte[] bytes)
    {
        this.bytes = bytes;
    }

    internal bool HasValue => bytes is not null;

    public static LogDigest Compute(ReadOnlySpan<byte> data)
    {
        return new LogDigest(SHA256.HashData(data));
    }

    internal static LogDigest FromHash(byte[] hash)
    {
        ArgumentNullException.ThrowIfNull(hash);
        if (hash.Length != SHA256.HashSizeInBytes)
        {
            throw new ArgumentException("A SHA-256 digest must contain 32 bytes.", nameof(hash));
        }

        return new LogDigest(hash.ToArray());
    }

    internal string ToLowerHex()
    {
        return bytes is null
            ? throw new InvalidOperationException("An empty log digest has no serialized value.")
            : Convert.ToHexString(bytes).ToLowerInvariant();
    }
}

public readonly record struct BridgeLogMetadata(
    long? Value = null,
    LogDigest Digest = default,
    long? DelayMilliseconds = null);

internal enum RuntimeLogHealth
{
    Available,
    Unavailable,
}

internal readonly record struct RuntimeLogHealthSnapshot(
    RuntimeLogHealth Health,
    long Generation);

internal sealed class RuntimeLogHealthChangedEventArgs : EventArgs
{
    internal RuntimeLogHealthChangedEventArgs(RuntimeLogHealthSnapshot snapshot)
    {
        Snapshot = snapshot;
    }

    internal RuntimeLogHealthSnapshot Snapshot { get; }

    internal RuntimeLogHealth Health => Snapshot.Health;
}

public sealed class RollingFileLogger : IDisposable
{
    public const long DefaultMaxBytes = 5L * 1024 * 1024;

    private const int BackupCount = 5;
    private readonly object gate = new();
    private readonly string logPath;
    private readonly long maxBytes;
    private bool disposed;
    private RuntimeLogHealth health = RuntimeLogHealth.Available;
    private long healthGeneration;

    public RollingFileLogger(string logPath, long maxBytes = DefaultMaxBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(logPath);
        if (maxBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBytes));
        }

        this.logPath = Path.GetFullPath(logPath);
        this.maxBytes = maxBytes;
        Directory.CreateDirectory(Path.GetDirectoryName(this.logPath)!);
    }

    public void Log(
        BridgeLogLevel level,
        BridgeLogEvent eventId,
        BridgeLogMetadata metadata = default)
    {
        (string entry, int entryBytes) = PrepareEntry(level, eventId, metadata);

        lock (gate)
        {
            WriteEntryLocked(entry, entryBytes);
        }
    }

    internal event EventHandler<RuntimeLogHealthChangedEventArgs>? HealthChanged;

    internal RuntimeLogHealthSnapshot HealthSnapshot
    {
        get
        {
            lock (gate)
            {
                return new RuntimeLogHealthSnapshot(health, healthGeneration);
            }
        }
    }

    public bool TryLog(
        BridgeLogLevel level,
        BridgeLogEvent eventId,
        BridgeLogMetadata metadata = default)
    {
        (string entry, int entryBytes) = PrepareEntry(level, eventId, metadata);
        EventHandler<RuntimeLogHealthChangedEventArgs>? handlers = null;
        RuntimeLogHealthChangedEventArgs? transition = null;
        bool succeeded;
        lock (gate)
        {
            try
            {
                WriteEntryLocked(entry, entryBytes);
                succeeded = true;
            }
            catch (Exception exception) when (IsExpectedRuntimeStorageFailure(exception))
            {
                succeeded = false;
            }

            RuntimeLogHealth nextHealth = succeeded
                ? RuntimeLogHealth.Available
                : RuntimeLogHealth.Unavailable;
            if (health != nextHealth)
            {
                health = nextHealth;
                healthGeneration = checked(healthGeneration + 1);
                transition = new RuntimeLogHealthChangedEventArgs(
                    new RuntimeLogHealthSnapshot(health, healthGeneration));
                handlers = HealthChanged;
            }
        }

        NotifyHealthChanged(handlers, transition);
        return succeeded;
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
        }
    }

    private static string Serialize(
        BridgeLogLevel level,
        BridgeLogEvent eventId,
        BridgeLogMetadata metadata)
    {
        var entry = new StringBuilder(capacity: 192);
        entry.Append(DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture));
        entry.Append(" [");
        entry.Append(level);
        entry.Append("] ");
        entry.Append(eventId);

        if (metadata.Value is long value)
        {
            entry.Append(" value=");
            entry.Append(value.ToString(CultureInfo.InvariantCulture));
        }

        if (metadata.Digest.HasValue)
        {
            entry.Append(" digest=");
            entry.Append(metadata.Digest.ToLowerHex());
        }

        if (metadata.DelayMilliseconds is long delayMilliseconds)
        {
            entry.Append(" delay_ms=");
            entry.Append(delayMilliseconds.ToString(CultureInfo.InvariantCulture));
        }

        entry.Append(Environment.NewLine);
        return entry.ToString();
    }

    private static bool IsExpectedRuntimeStorageFailure(Exception exception)
    {
        return exception is IOException or UnauthorizedAccessException or ObjectDisposedException;
    }

    private static (string Entry, int EntryBytes) PrepareEntry(
        BridgeLogLevel level,
        BridgeLogEvent eventId,
        BridgeLogMetadata metadata)
    {
        if (!Enum.IsDefined(level))
        {
            throw new ArgumentOutOfRangeException(nameof(level));
        }

        if (!Enum.IsDefined(eventId))
        {
            throw new ArgumentOutOfRangeException(nameof(eventId));
        }

        string entry = Serialize(level, eventId, metadata);
        return (entry, Encoding.UTF8.GetByteCount(entry));
    }

    private void WriteEntryLocked(string entry, int entryBytes)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (entryBytes > maxBytes)
        {
            throw new InvalidOperationException(
                $"The structured log entry requires {entryBytes} bytes and cannot fit the {maxBytes}-byte limit.");
        }

        if (File.Exists(logPath) && new FileInfo(logPath).Length + entryBytes > maxBytes)
        {
            Rotate();
        }

        File.AppendAllText(logPath, entry, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private void NotifyHealthChanged(
        EventHandler<RuntimeLogHealthChangedEventArgs>? handlers,
        RuntimeLogHealthChangedEventArgs? args)
    {
        if (handlers is null || args is null)
        {
            return;
        }

        foreach (EventHandler<RuntimeLogHealthChangedEventArgs> handler in handlers.GetInvocationList())
        {
            try
            {
                handler(this, args);
            }
            catch
            {
                // Runtime health observers are never allowed to break bridge control flow.
            }
        }
    }

    private void Rotate()
    {
        string oldestBackup = $"{logPath}.{BackupCount}";
        if (File.Exists(oldestBackup))
        {
            File.Delete(oldestBackup);
        }

        for (int backup = BackupCount - 1; backup >= 1; backup--)
        {
            string source = $"{logPath}.{backup}";
            if (File.Exists(source))
            {
                File.Move(source, $"{logPath}.{backup + 1}");
            }
        }

        File.Move(logPath, $"{logPath}.1");
    }
}
