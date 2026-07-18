using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FastXImageBridge.Configuration;
using FastXImageBridge.Diagnostics;

namespace FastXImageBridge.Transport;

internal sealed class PlinkSession : ITransportSession
{
    private const int DiagnosticBufferCharacters = 4096;
    private const int StructuredDiagnosticCharacters = 2048;
    private static readonly TimeSpan GracefulStopTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan DefaultReadinessTimeout = TimeSpan.FromSeconds(30);
    private static readonly string[] AuthenticationFailurePhrases =
    [
        "No supported authentication methods available",
        "Access denied",
        "Authentication failed",
        "Unable to authenticate",
    ];
    private static readonly string[] HostKeyFailurePhrases =
    [
        "Host key not in manually configured list",
        "Host key did not appear in manually configured list",
        "Potential security breach",
        "Host key does not match",
        "Host key did not match",
        "Host key is not cached",
        "Host key fingerprint is",
    ];

    private readonly object gate = new();
    private readonly Process process;
    private readonly RollingFileLogger logger;
    private readonly CancellationTokenRegistration cancellationRegistration;
    private readonly StringBuilder recentDiagnostic = new(DiagnosticBufferCharacters);
    private readonly StringBuilder structuredDiagnostic = new(256);
    private readonly TaskCompletionSource readiness = new(
        TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task stderrDrain;
    private readonly Task completion;
    private Task? stopTask;
    private bool stopRequested;
    private bool structuredDiagnosticOverflow;

    private PlinkSession(
        Process process,
        RollingFileLogger logger,
        CancellationToken cancellationToken)
    {
        this.process = process;
        this.logger = logger;
        SendStream = process.StandardInput.BaseStream;
        ReceiveStream = process.StandardOutput.BaseStream;
        stderrDrain = DrainStandardErrorAsync();
        completion = WatchProcessAsync();
        cancellationRegistration = cancellationToken.Register(
            static state => ((PlinkSession)state!).RequestStop(),
            this);
    }

    public Stream SendStream { get; }

    public Stream ReceiveStream { get; }

    public Task Completion => completion;

    internal static Task<PlinkSession> StartAsync(
        BridgeSettings settings,
        RollingFileLogger logger,
        CancellationToken cancellationToken) =>
        StartAsync(settings, logger, cancellationToken, DefaultReadinessTimeout);

    internal static async Task<PlinkSession> StartAsync(
        BridgeSettings settings,
        RollingFileLogger logger,
        CancellationToken cancellationToken,
        TimeSpan readinessTimeout)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(logger);
        if (readinessTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(readinessTimeout));
        }

        cancellationToken.ThrowIfCancellationRequested();

        var process = new Process
        {
            StartInfo = CreateStartInfo(settings),
        };
        bool started = false;
        bool ownershipTransferred = false;

        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException("Plink did not start.");
            }

            started = true;
            cancellationToken.ThrowIfCancellationRequested();
            var session = new PlinkSession(process, logger, cancellationToken);
            ownershipTransferred = true;
            try
            {
                await session.WaitForReadinessAsync(readinessTimeout, cancellationToken)
                    .ConfigureAwait(false);
                return session;
            }
            catch
            {
                await session.StopAsync().ConfigureAwait(false);
                throw;
            }
        }
        catch
        {
            if (!ownershipTransferred && started && !process.HasExited)
            {
                process.Kill(entireProcessTree: false);
            }

            if (!ownershipTransferred)
            {
                process.Dispose();
            }

            throw;
        }
    }

    internal static ProcessStartInfo CreateStartInfo(BridgeSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        IReadOnlyList<string> arguments = PlinkArgumentBuilder.Build(settings);
        var startInfo = new ProcessStartInfo
        {
            FileName = settings.PlinkPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        return startInfo;
    }

    public Task StopAsync()
    {
        lock (gate)
        {
            stopRequested = true;
            return stopTask ??= StopOwnedProcessAsync();
        }
    }

    private async Task DrainStandardErrorAsync()
    {
        using var lineHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var reader = process.StandardError;
        char[] buffer = new char[256];
        long lineLength = 0;

        while (true)
        {
            int charactersRead = await reader.ReadAsync(buffer).ConfigureAwait(false);
            if (charactersRead == 0)
            {
                break;
            }

            int segmentStart = 0;
            for (int index = 0; index < charactersRead; index++)
            {
                char character = buffer[index];
                if (character != '\n')
                {
                    continue;
                }

                AppendDiagnosticSegment(buffer.AsSpan(segmentStart, index - segmentStart), lineHash, ref lineLength);
                CompleteDiagnosticLine(lineHash, lineLength);
                lineLength = 0;
                segmentStart = index + 1;
            }

            AppendDiagnosticSegment(buffer.AsSpan(segmentStart, charactersRead - segmentStart), lineHash, ref lineLength);
        }

        if (lineLength > 0)
        {
            CompleteDiagnosticLine(lineHash, lineLength);
        }
    }

    private void AppendDiagnosticSegment(
        ReadOnlySpan<char> segment,
        IncrementalHash lineHash,
        ref long lineLength)
    {
        if (segment.IsEmpty)
        {
            return;
        }

        byte[] encoded = Encoding.UTF8.GetBytes(segment.ToString());
        lineHash.AppendData(encoded);
        lineLength = checked(lineLength + encoded.Length);

        lock (gate)
        {
            int overflow = recentDiagnostic.Length + segment.Length - DiagnosticBufferCharacters;
            if (overflow > 0)
            {
                recentDiagnostic.Remove(0, Math.Min(overflow, recentDiagnostic.Length));
            }

            int remaining = DiagnosticBufferCharacters - recentDiagnostic.Length;
            if (remaining > 0)
            {
                ReadOnlySpan<char> retained = segment.Length <= remaining
                    ? segment
                    : segment[^remaining..];
                recentDiagnostic.Append(retained);
            }

            if (!structuredDiagnosticOverflow)
            {
                if (structuredDiagnostic.Length + segment.Length > StructuredDiagnosticCharacters)
                {
                    structuredDiagnostic.Clear();
                    structuredDiagnosticOverflow = true;
                }
                else
                {
                    structuredDiagnostic.Append(segment);
                }
            }
        }
    }

    private void CompleteDiagnosticLine(IncrementalHash lineHash, long lineLength)
    {
        string? structuredLine = null;
        lock (gate)
        {
            if (!structuredDiagnosticOverflow)
            {
                structuredLine = structuredDiagnostic.ToString().TrimEnd('\r');
            }

            structuredDiagnostic.Clear();
            structuredDiagnosticOverflow = false;
        }

        if (structuredLine is not null && IsReadyEvent(structuredLine))
        {
            readiness.TrySetResult();
        }

        logger.TryLog(
            BridgeLogLevel.Debug,
            BridgeLogEvent.RemoteDiagnostic,
            new BridgeLogMetadata(lineLength, LogDigest.FromHash(lineHash.GetHashAndReset())));
    }

    private async Task WaitForReadinessAsync(
        TimeSpan readinessTimeout,
        CancellationToken cancellationToken)
    {
        Task timeout = Task.Delay(readinessTimeout, cancellationToken);
        Task winner = await Task.WhenAny(readiness.Task, completion, timeout).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (readiness.Task.IsCompletedSuccessfully)
        {
            return;
        }

        if (winner == completion || completion.IsCompleted)
        {
            await completion.ConfigureAwait(false);
            throw new TransportStartupException(TransportStartupFailureKind.ProcessExitedBeforeReady);
        }

        throw new TransportStartupException(TransportStartupFailureKind.ReadinessTimeout);
    }

    private static bool IsReadyEvent(string diagnosticLine)
    {
        if (diagnosticLine.Length == 0 || diagnosticLine.Length > StructuredDiagnosticCharacters)
        {
            return false;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(diagnosticLine);
            JsonElement root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("event", out JsonElement eventName) &&
                eventName.ValueKind == JsonValueKind.String &&
                string.Equals(eventName.GetString(), "bridge_ready", StringComparison.Ordinal);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private async Task WatchProcessAsync()
    {
        await process.WaitForExitAsync().ConfigureAwait(false);
        await stderrDrain.ConfigureAwait(false);

        bool stopping;
        string diagnostic;
        lock (gate)
        {
            stopping = stopRequested;
            diagnostic = recentDiagnostic.ToString();
        }

        TransportFailureKind? fatalKind = ClassifyFatalFailure(diagnostic);
        if (fatalKind is TransportFailureKind kind)
        {
            logger.TryLog(
                BridgeLogLevel.Error,
                kind == TransportFailureKind.Authentication
                    ? BridgeLogEvent.AuthenticationFailed
                    : BridgeLogEvent.HostKeyRejected,
                new BridgeLogMetadata(process.ExitCode));
            throw new TransportFatalException(kind);
        }

        if (stopping || process.ExitCode == 0)
        {
            return;
        }

        throw new IOException($"Plink exited with code {process.ExitCode}.");
    }

    internal static TransportFailureKind? ClassifyFatalFailure(string diagnostic)
    {
        if (ContainsAny(diagnostic, HostKeyFailurePhrases))
        {
            return TransportFailureKind.HostKey;
        }

        if (ContainsAny(diagnostic, AuthenticationFailurePhrases))
        {
            return TransportFailureKind.Authentication;
        }

        return null;
    }

    private static bool ContainsAny(string diagnostic, IReadOnlyList<string> phrases)
    {
        foreach (string phrase in phrases)
        {
            if (diagnostic.Contains(phrase, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private void RequestStop()
    {
        _ = StopAsync();
    }

    private async Task StopOwnedProcessAsync()
    {
        try
        {
            process.StandardInput.Close();
        }
        catch (InvalidOperationException)
        {
        }

        if (!process.HasExited)
        {
            Task exited = process.WaitForExitAsync();
            Task winner = await Task.WhenAny(exited, Task.Delay(GracefulStopTimeout)).ConfigureAwait(false);
            if (winner != exited && !process.HasExited)
            {
                process.Kill(entireProcessTree: false);
            }
        }

        try
        {
            await completion.ConfigureAwait(false);
        }
        catch (Exception) when (stopRequested)
        {
        }

        cancellationRegistration.Dispose();
        process.Dispose();
    }
}
