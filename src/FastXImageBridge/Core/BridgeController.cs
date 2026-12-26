using System.Drawing;
using System.Runtime.InteropServices;
using FastXImageBridge.Clipboard;
using FastXImageBridge.Configuration;
using FastXImageBridge.Diagnostics;
using FastXImageBridge.Imaging;
using FastXImageBridge.Protocol;
using FastXImageBridge.Transport;

namespace FastXImageBridge.Core;

internal sealed class BridgeController
{
    private static readonly TimeSpan StableConnectionDuration = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CompletionObservationTimeout = TimeSpan.FromMilliseconds(250);

    private readonly object gate = new();
    private readonly BridgeSettings settings;
    private readonly RollingFileLogger logger;
    private readonly Func<CancellationToken, Task<ITransportSession>> sessionFactory;
    private readonly RemoteClipboardWrite clipboardWrite;
    private readonly Func<int, CancellationToken, Task> waitBeforeReconnect;
    private readonly Func<CancellationToken, Task> waitForStable;
    private readonly LatestImageQueue outgoing = new();
    private readonly EchoSuppressor echoSuppressor = new();
    private readonly SemaphoreSlim wake = new(0, 1);

    private CancellationTokenSource? lifetimeCancellation;
    private CancellationTokenSource? activePhaseCancellation;
    private Task? runTask;
    private TaskCompletionSource? disconnectCompletion;
    private BridgeState state = BridgeState.Disconnected;
    private bool desiredConnected;
    private bool fatalError;
    private bool skipReconnectDelay;

    internal BridgeController(
        BridgeSettings settings,
        RollingFileLogger logger,
        ClipboardService clipboard)
        : this(
            settings,
            logger,
            cancellationToken => StartPlinkAsync(settings, logger, cancellationToken),
            clipboard.SetImageAsync,
            CreateReconnectWaiter(),
            cancellationToken => Task.Delay(StableConnectionDuration, cancellationToken))
    {
    }

    internal BridgeController(
        BridgeSettings settings,
        RollingFileLogger logger,
        Func<CancellationToken, Task<ITransportSession>> sessionFactory,
        RemoteClipboardWrite clipboardWrite,
        Func<int, CancellationToken, Task> waitBeforeReconnect,
        Func<CancellationToken, Task> waitForStable)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(sessionFactory);
        ArgumentNullException.ThrowIfNull(clipboardWrite);
        ArgumentNullException.ThrowIfNull(waitBeforeReconnect);
        ArgumentNullException.ThrowIfNull(waitForStable);
        settings.Validate();

        this.settings = settings;
        this.logger = logger;
        this.sessionFactory = sessionFactory;
        this.clipboardWrite = clipboardWrite;
        this.waitBeforeReconnect = waitBeforeReconnect;
        this.waitForStable = waitForStable;
    }

    internal event EventHandler<BridgeStateChangedEventArgs>? StateChanged;

    internal event EventHandler<BridgeNotificationEventArgs>? NotificationRaised;

    internal BridgeState State
    {
        get
        {
            lock (gate)
            {
                return state;
            }
        }
    }

    internal Task StartAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            if (runTask is { IsCompleted: false })
            {
                desiredConnected = true;
                fatalError = false;
                skipReconnectDelay = true;
                activePhaseCancellation?.Cancel();
                SignalWake();
                return Task.CompletedTask;
            }

            lifetimeCancellation?.Dispose();
            lifetimeCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            desiredConnected = true;
            fatalError = false;
            skipReconnectDelay = false;
            runTask = RunAsync(lifetimeCancellation.Token);
        }

        SetState(BridgeState.Connecting);
        return Task.CompletedTask;
    }

    internal void QueueLocalImage(OutgoingImage? image)
    {
        if (!echoSuppressor.ShouldSendLocal(image?.ContentFingerprint))
        {
            return;
        }

        OutgoingImage? dropped = outgoing.Enqueue(image!);
        logger.TryLog(
            BridgeLogLevel.Debug,
            BridgeLogEvent.ImageQueued,
            new BridgeLogMetadata(image!.PngBytes.Length, LogDigest.Compute(image.PayloadDigest)));
        LogDroppedImage(dropped);
    }

    internal Task ReconnectAsync(CancellationToken cancellationToken = default) =>
        StartAsync(cancellationToken);

    internal Task DisconnectAsync()
    {
        Task completion;
        lock (gate)
        {
            desiredConnected = false;
            fatalError = false;
            skipReconnectDelay = false;
            if (runTask is null || runTask.IsCompleted || state == BridgeState.Disconnected)
            {
                completion = Task.CompletedTask;
            }
            else
            {
                disconnectCompletion ??= new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                completion = disconnectCompletion.Task;
                activePhaseCancellation?.Cancel();
                SignalWake();
            }
        }

        if (completion.IsCompleted)
        {
            SetState(BridgeState.Disconnected);
        }

        return completion;
    }

    internal async Task StopAsync()
    {
        Task? running;
        lock (gate)
        {
            running = runTask;
            if (running is null || running.IsCompleted)
            {
                desiredConnected = false;
                fatalError = false;
                running = null;
            }
            else
            {
                desiredConnected = false;
                fatalError = false;
                activePhaseCancellation?.Cancel();
                lifetimeCancellation!.Cancel();
                SignalWake();
            }
        }

        if (running is null)
        {
            SetState(BridgeState.Disconnected);
            return;
        }

        SetState(BridgeState.Stopping);
        await running.ConfigureAwait(false);
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        int reconnectAttempt = 0;
        await Task.Yield();
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                if (!IsDesiredConnected())
                {
                    EnterSuspendedState();
                    await wake.WaitAsync(cancellationToken).ConfigureAwait(false);
                    if (IsDesiredConnected())
                    {
                        reconnectAttempt = 0;
                        SetState(BridgeState.Connecting);
                    }

                    continue;
                }

                logger.TryLog(BridgeLogLevel.Info, BridgeLogEvent.ConnectionAttempt);
                using var connectionCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                SetActivePhase(connectionCancellation);
                ITransportSession session;
                try
                {
                    session = await sessionFactory(connectionCancellation.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (connectionCancellation.IsCancellationRequested)
                {
                    ClearActivePhase(connectionCancellation);
                    if (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }

                    if (IsDesiredConnected() &&
                        await PrepareReconnectAsync(reconnectAttempt, cancellationToken).ConfigureAwait(false))
                    {
                        reconnectAttempt++;
                    }

                    continue;
                }
                catch (TransportFatalException exception)
                {
                    ClearActivePhase(connectionCancellation);
                    EnterFatalError(exception.Kind);
                    continue;
                }
                catch (Exception exception)
                {
                    ClearActivePhase(connectionCancellation);
                    logger.TryLog(
                        BridgeLogLevel.Warning,
                        BridgeLogEvent.ConnectionLost,
                        new BridgeLogMetadata(exception.HResult));
                    if (await PrepareReconnectAsync(reconnectAttempt, cancellationToken).ConfigureAwait(false))
                    {
                        reconnectAttempt++;
                    }

                    continue;
                }

                if (connectionCancellation.IsCancellationRequested || !IsDesiredConnected())
                {
                    connectionCancellation.Cancel();
                    await session.StopAsync().ConfigureAwait(false);
                    ClearActivePhase(connectionCancellation);
                    if (IsDesiredConnected() &&
                        await PrepareReconnectAsync(reconnectAttempt, cancellationToken).ConfigureAwait(false))
                    {
                        reconnectAttempt++;
                    }

                    continue;
                }

                logger.TryLog(BridgeLogLevel.Info, BridgeLogEvent.ConnectionEstablished);
                SetState(BridgeState.Connected);

                ConnectionOutcome outcome;
                try
                {
                    outcome = await RunConnectionAsync(
                        session,
                        connectionCancellation,
                        cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    connectionCancellation.Cancel();
                    await session.StopAsync().ConfigureAwait(false);
                    ClearActivePhase(connectionCancellation);
                }

                Exception? completionFailure = await ObserveFailureAsync(session.Completion).ConfigureAwait(false);
                Exception? failure = outcome.Failure ?? completionFailure;
                if (outcome.Stable)
                {
                    reconnectAttempt = 0;
                }

                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                if (!IsDesiredConnected())
                {
                    continue;
                }

                if (FindFatalFailure(failure) is TransportFatalException fatal)
                {
                    EnterFatalError(fatal.Kind);
                    continue;
                }

                logger.TryLog(
                    BridgeLogLevel.Warning,
                    BridgeLogEvent.ConnectionLost,
                    failure is null ? default : new BridgeLogMetadata(failure.HResult));
                if (await PrepareReconnectAsync(reconnectAttempt, cancellationToken).ConfigureAwait(false))
                {
                    reconnectAttempt++;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            lock (gate)
            {
                desiredConnected = false;
                fatalError = false;
                activePhaseCancellation = null;
                disconnectCompletion?.TrySetResult();
                disconnectCompletion = null;
            }

            SetState(BridgeState.Disconnected);
        }
    }

    private async Task<ConnectionOutcome> RunConnectionAsync(
        ITransportSession session,
        CancellationTokenSource connectionCancellation,
        CancellationToken lifetimeToken)
    {
        Task reader = ReadLoopAsync(session.ReceiveStream, connectionCancellation.Token);
        Task writer = WriteLoopAsync(session.SendStream, connectionCancellation.Token);
        Task stable = waitForStable(connectionCancellation.Token);
        Task<Task> ending = Task.WhenAny(reader, writer, session.Completion);
        Task firstMilestone = await Task.WhenAny(ending, stable).ConfigureAwait(false);
        bool stableConnection = firstMilestone == stable && stable.IsCompletedSuccessfully;
        Task ended = await ending.ConfigureAwait(false);

        if (ended == reader && reader.IsCompletedSuccessfully && !session.Completion.IsCompleted)
        {
            await Task.WhenAny(
                    session.Completion,
                    Task.Delay(CompletionObservationTimeout, lifetimeToken))
                .ConfigureAwait(false);
        }

        Exception? failure = await ObserveCompletedFailureAsync(ended).ConfigureAwait(false);
        if (failure is null && session.Completion.IsCompleted)
        {
            failure = await ObserveFailureAsync(session.Completion).ConfigureAwait(false);
        }

        connectionCancellation.Cancel();
        await IgnoreCancellationAsync(reader).ConfigureAwait(false);
        await IgnoreCancellationAsync(writer).ConfigureAwait(false);
        await IgnoreCancellationAsync(stable).ConfigureAwait(false);
        return new ConnectionOutcome(failure, stableConnection);
    }

    private async Task ReadLoopAsync(Stream receiveStream, CancellationToken cancellationToken)
    {
        while (true)
        {
            ImageFrame? frame = await FrameCodec.ReadAsync(
                    receiveStream,
                    settings.MaxImageBytes,
                    cancellationToken)
                .ConfigureAwait(false);
            if (frame is null)
            {
                return;
            }

            try
            {
                byte[] canonicalFingerprint = ComputeCanonicalFingerprint(frame.PngBytes);
                ClipboardWriteResult result = await clipboardWrite(
                        frame,
                        canonicalFingerprint,
                        fingerprint => echoSuppressor.MarkRemoteWrite(fingerprint),
                        fingerprint => echoSuppressor.DisarmRemoteWrite(fingerprint),
                        LogClipboardRetry,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (result is ClipboardWriteResult.Written)
                {
                    logger.TryLog(
                        BridgeLogLevel.Info,
                        BridgeLogEvent.ImageReceived,
                        new BridgeLogMetadata(frame.PngBytes.Length, LogDigest.Compute(frame.PayloadDigest)));
                }
                else if (result is ClipboardWriteResult.Skipped skipped)
                {
                    logger.TryLog(
                        BridgeLogLevel.Warning,
                        BridgeLogEvent.ImageRejected,
                        new BridgeLogMetadata((long)skipped.Failure));
                    RaiseNotification(BridgeNotificationReason.ClipboardBusy);
                }
            }
            catch (Exception exception) when (IsImageRejection(exception))
            {
                logger.TryLog(
                    BridgeLogLevel.Warning,
                    BridgeLogEvent.ImageRejected,
                    new BridgeLogMetadata(exception.HResult));
                RaiseNotification(
                    exception is ImageTooLargeException
                        ? BridgeNotificationReason.OversizedImage
                        : BridgeNotificationReason.RejectedImage);
            }
        }
    }

    private async Task WriteLoopAsync(Stream sendStream, CancellationToken cancellationToken)
    {
        while (true)
        {
            OutgoingImage image = await outgoing.DequeueAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                byte[] encoded = FrameCodec.Encode(image.PngBytes);
                await sendStream.WriteAsync(encoded, cancellationToken).ConfigureAwait(false);
                await sendStream.FlushAsync(cancellationToken).ConfigureAwait(false);
                logger.TryLog(
                    BridgeLogLevel.Info,
                    BridgeLogEvent.ImageSent,
                    new BridgeLogMetadata(image.PngBytes.Length, LogDigest.Compute(image.PayloadDigest)));
            }
            catch
            {
                LogDroppedImage(outgoing.Requeue(image));
                echoSuppressor.ClearObserved();
                throw;
            }
        }
    }

    private async Task<bool> PrepareReconnectAsync(int attempt, CancellationToken cancellationToken)
    {
        if (!IsDesiredConnected())
        {
            return false;
        }

        SetState(BridgeState.Reconnecting);
        if (ConsumeSkipReconnectDelay())
        {
            return false;
        }

        logger.TryLog(
            BridgeLogLevel.Info,
            BridgeLogEvent.ReconnectScheduled,
            new BridgeLogMetadata(attempt));
        using var delayCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        SetActivePhase(delayCancellation);
        try
        {
            await waitBeforeReconnect(attempt, delayCancellation.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (delayCancellation.IsCancellationRequested)
        {
            return false;
        }
        finally
        {
            ClearActivePhase(delayCancellation);
        }
    }

    private void EnterFatalError(TransportFailureKind kind)
    {
        lock (gate)
        {
            desiredConnected = false;
            fatalError = true;
        }

        logger.TryLog(
            BridgeLogLevel.Error,
            kind == TransportFailureKind.Authentication
                ? BridgeLogEvent.AuthenticationFailed
                : BridgeLogEvent.HostKeyRejected);
        SetState(BridgeState.Error);
    }

    private void LogDroppedImage(OutgoingImage? dropped)
    {
        if (dropped is not null)
        {
            logger.TryLog(
                BridgeLogLevel.Warning,
                BridgeLogEvent.ImageDropped,
                new BridgeLogMetadata(dropped.PngBytes.Length, LogDigest.Compute(dropped.PayloadDigest)));
        }
    }

    private void LogClipboardRetry(int attempt, TimeSpan delay)
    {
        logger.TryLog(
            BridgeLogLevel.Debug,
            BridgeLogEvent.ClipboardRetry,
            new BridgeLogMetadata(
                attempt,
                DelayMilliseconds: checked((long)delay.TotalMilliseconds)));
    }

    private void EnterSuspendedState()
    {
        TaskCompletionSource? completion;
        bool showError;
        lock (gate)
        {
            showError = fatalError;
            completion = showError ? null : disconnectCompletion;
            if (!showError)
            {
                disconnectCompletion = null;
            }
        }

        SetState(showError ? BridgeState.Error : BridgeState.Disconnected);
        completion?.TrySetResult();
    }

    private void SetActivePhase(CancellationTokenSource phase)
    {
        lock (gate)
        {
            activePhaseCancellation = phase;
        }
    }

    private void ClearActivePhase(CancellationTokenSource phase)
    {
        lock (gate)
        {
            if (ReferenceEquals(activePhaseCancellation, phase))
            {
                activePhaseCancellation = null;
            }
        }
    }

    private bool IsDesiredConnected()
    {
        lock (gate)
        {
            return desiredConnected;
        }
    }

    private bool ConsumeSkipReconnectDelay()
    {
        lock (gate)
        {
            bool skip = skipReconnectDelay;
            skipReconnectDelay = false;
            return skip;
        }
    }

    private void SetState(BridgeState next)
    {
        EventHandler<BridgeStateChangedEventArgs>? handlers;
        lock (gate)
        {
            if (state == next)
            {
                return;
            }

            state = next;
            handlers = StateChanged;
        }

        handlers?.Invoke(this, new BridgeStateChangedEventArgs(next));
    }

    private void RaiseNotification(BridgeNotificationReason reason)
    {
        NotificationRaised?.Invoke(this, new BridgeNotificationEventArgs(reason));
    }

    private void SignalWake()
    {
        if (wake.CurrentCount == 0)
        {
            wake.Release();
        }
    }

    private static Func<int, CancellationToken, Task> CreateReconnectWaiter()
    {
        var random = new Random();
        return (attempt, cancellationToken) =>
            Task.Delay(ReconnectSchedule.GetDelay(attempt, random), cancellationToken);
    }

    private static async Task<ITransportSession> StartPlinkAsync(
        BridgeSettings settings,
        RollingFileLogger logger,
        CancellationToken cancellationToken)
    {
        return await PlinkSession.StartAsync(settings, logger, cancellationToken).ConfigureAwait(false);
    }

    private static byte[] ComputeCanonicalFingerprint(byte[] png)
    {
        PngInspector.Validate(
            png,
            ClipboardService.MaxDimension,
            ClipboardService.MaxDimension,
            ClipboardService.MaxPixels);
        using var source = new MemoryStream(png, writable: false);
        using Image decoded = Image.FromStream(
            source,
            useEmbeddedColorManagement: false,
            validateImageData: true);
        using Bitmap clone = OpaqueBitmap.Create(decoded);
        return CanonicalImageHasher.Compute(clone);
    }

    private static bool IsImageRejection(Exception exception)
    {
        return exception is BridgeProtocolException or
            ImageTooLargeException or
            ArgumentException or
            ExternalException or
            OutOfMemoryException;
    }

    private static TransportFatalException? FindFatalFailure(Exception? exception)
    {
        if (exception is TransportFatalException fatal)
        {
            return fatal;
        }

        return exception?.InnerException is null
            ? null
            : FindFatalFailure(exception.InnerException);
    }

    private static async Task<Exception?> ObserveCompletedFailureAsync(Task task)
    {
        return task.IsCompleted
            ? await ObserveFailureAsync(task).ConfigureAwait(false)
            : null;
    }

    private static async Task<Exception?> ObserveFailureAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
            return null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    private static async Task IgnoreCancellationAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
    }

    private sealed record ConnectionOutcome(Exception? Failure, bool Stable);
}
