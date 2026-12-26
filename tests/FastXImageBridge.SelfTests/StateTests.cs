using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading.Channels;
using System.Windows.Forms;
using FastXImageBridge.Clipboard;
using FastXImageBridge.Configuration;
using FastXImageBridge.Core;
using FastXImageBridge.Diagnostics;
using FastXImageBridge.Imaging;
using FastXImageBridge.Protocol;
using FastXImageBridge.Transport;
using FastXImageBridge.UI;

namespace FastXImageBridge.SelfTests;

internal static class StateTests
{
    internal static void StatusStatesMapToDistinctTrayColors()
    {
        AssertEx.Equal(Color.LimeGreen.ToArgb(), StatusIconFactory.GetColor(BridgeState.Connected).ToArgb());
        AssertEx.Equal(Color.Goldenrod.ToArgb(), StatusIconFactory.GetColor(BridgeState.Connecting).ToArgb());
        AssertEx.Equal(Color.Goldenrod.ToArgb(), StatusIconFactory.GetColor(BridgeState.Reconnecting).ToArgb());
        AssertEx.Equal(Color.Firebrick.ToArgb(), StatusIconFactory.GetColor(BridgeState.Error).ToArgb());
        AssertEx.Equal(Color.Firebrick.ToArgb(), StatusIconFactory.GetColor(BridgeState.Disconnected).ToArgb());
        AssertEx.Equal(Color.Gray.ToArgb(), StatusIconFactory.GetColor(BridgeState.Stopping).ToArgb());
    }

    internal static void TrayMenuEnablementFollowsBridgeState()
    {
        AssertMenu(BridgeState.Disconnected, reconnect: true, disconnect: false, exit: true);
        AssertMenu(BridgeState.Connecting, reconnect: false, disconnect: true, exit: true);
        AssertMenu(BridgeState.Connected, reconnect: true, disconnect: true, exit: true);
        AssertMenu(BridgeState.Reconnecting, reconnect: true, disconnect: true, exit: true);
        AssertMenu(BridgeState.Error, reconnect: true, disconnect: false, exit: true);
        AssertMenu(BridgeState.Stopping, reconnect: false, disconnect: false, exit: false);
    }

    internal static void TooltipContainsOnlyStateAndHost()
    {
        const string host = "fastx.example.com";
        string tooltip = TrayPresentation.FormatTooltip(BridgeState.Connected, host);

        AssertEx.Equal("FastX Image Bridge: Connected - fastx.example.com", tooltip);
        AssertEx.Equal(false, tooltip.Contains("bridge-user", StringComparison.OrdinalIgnoreCase));
        AssertEx.Equal(false, tooltip.Contains('\\'));
        AssertEx.Equal(false, tooltip.Contains('/'));
        AssertEx.Equal(true, tooltip.Length <= 63);
    }

    internal static void ConnectionNotificationTracksOnlyNewConnections()
    {
        var tracker = new ConnectionNotificationTracker(BridgeState.Disconnected);

        AssertEx.Equal(false, tracker.Observe(BridgeState.Connecting));
        AssertEx.Equal(true, tracker.Observe(BridgeState.Connected));
        AssertEx.Equal(false, tracker.Observe(BridgeState.Connected));
        AssertEx.Equal(false, tracker.Observe(BridgeState.Reconnecting));
        AssertEx.Equal(true, tracker.Observe(BridgeState.Connected));
        AssertEx.Equal(false, tracker.Observe(BridgeState.Stopping));
    }

    internal static void ConnectionNotificationFormatsCryoAndFallbackHosts()
    {
        ConnectionNotificationPresentation cryo =
            TrayPresentation.FormatConnectionNotification("cryoterm4.example.test");
        ConnectionNotificationPresentation caseInsensitiveCryo =
            TrayPresentation.FormatConnectionNotification("CRYOTERM12.EXAMPLE.TEST");
        ConnectionNotificationPresentation fallback =
            TrayPresentation.FormatConnectionNotification("bridge.example.test");

        AssertEx.Equal("FastX Image Bridge connected", cryo.Title);
        AssertEx.Equal("Connected to Cryo 4. Ready to transfer images.", cryo.Message);
        AssertEx.Equal(4_000, cryo.DurationMilliseconds);
        AssertEx.Equal(
            "Connected to Cryo 12. Ready to transfer images.",
            caseInsensitiveCryo.Message);
        AssertEx.Equal("FastX Image Bridge connected", fallback.Title);
        AssertEx.Equal(
            "Connected to bridge.example.test. Ready to transfer images.",
            fallback.Message);
        AssertEx.Equal(4_000, fallback.DurationMilliseconds);
    }

    internal static void LoggingDegradationUsesFixedVisiblePresentation()
    {
        string tooltip = TrayPresentation.FormatTooltip(
            BridgeState.Connected,
            "fastx.example.com",
            RuntimeLogHealth.Unavailable);
        string status = TrayPresentation.FormatStatus(
            BridgeState.Connected,
            RuntimeLogHealth.Unavailable);

        AssertEx.Equal("FastX Image Bridge: Connected - Logging unavailable", tooltip);
        AssertEx.Equal("Status: Connected (logging unavailable)", status);
        AssertEx.Equal(false, tooltip.Contains("fastx.example", StringComparison.OrdinalIgnoreCase));
        AssertEx.Equal(true, tooltip.Length <= 63);
    }

    internal static void GeneratedStatusIconsHaveRequiredSizes()
    {
        using StatusIconSet icons = StatusIconFactory.Create(BridgeState.Connected);
        AssertEx.Equal(16, icons.Small.Width);
        AssertEx.Equal(16, icons.Small.Height);
        AssertEx.Equal(32, icons.Large.Width);
        AssertEx.Equal(32, icons.Large.Height);
    }

    internal static void NotificationsAreRateLimitedByClosedReason()
    {
        var limiter = new NotificationRateLimiter(TimeSpan.FromSeconds(30));
        DateTimeOffset now = new(2026, 7, 16, 12, 0, 0, TimeSpan.Zero);

        AssertEx.Equal(true, limiter.ShouldShow(BridgeNotificationReason.OversizedImage, now));
        AssertEx.Equal(false, limiter.ShouldShow(BridgeNotificationReason.OversizedImage, now.AddSeconds(29)));
        AssertEx.Equal(true, limiter.ShouldShow(BridgeNotificationReason.ClipboardBusy, now.AddSeconds(1)));
        AssertEx.Equal(true, limiter.ShouldShow(BridgeNotificationReason.OversizedImage, now.AddSeconds(30)));
    }

    internal static void SecondPerUserMutexDoesNotStartController()
    {
        string identity = $"self-test-{Guid.NewGuid():N}";
        using SingleInstanceGuard first = SingleInstanceGuard.TryAcquire(identity)
            ?? throw new InvalidOperationException("The first guard was not acquired.");
        int starts = 0;

        using SingleInstanceGuard? second = SingleInstanceGuard.TryAcquire(identity);
        if (second is not null)
        {
            starts++;
        }

        AssertEx.Equal<SingleInstanceGuard?>(null, second);
        AssertEx.Equal(0, starts);
    }

    internal static async Task ShutdownDisposesResourcesBeforeMutexReleaseAsync()
    {
        var order = new List<string>();
        var lifecycle = new ApplicationLifecycle(
            () =>
            {
                order.Add("controller");
                return Task.CompletedTask;
            },
            [
                new CallbackDisposable(() => order.Add("clipboard")),
                new CallbackDisposable(() => order.Add("logger")),
                new CallbackDisposable(() => order.Add("icons")),
            ],
            () => order.Add("mutex"));

        await lifecycle.ShutdownAsync();
        await lifecycle.ShutdownAsync();

        AssertEx.Equal("controller,clipboard,logger,icons,mutex", string.Join(',', order));
    }

    internal static async Task ShutdownContinuesCleanupAfterResourceFailureAsync()
    {
        var order = new List<string>();
        var lifecycle = new ApplicationLifecycle(
            () => Task.CompletedTask,
            [
                new CallbackDisposable(() =>
                {
                    order.Add("failed");
                    throw new InvalidOperationException("Synthetic disposal failure.");
                }),
                new CallbackDisposable(() => order.Add("remaining")),
            ],
            () => order.Add("mutex"));

        await AssertEx.ThrowsAsync<AggregateException>(lifecycle.ShutdownAsync);

        AssertEx.Equal("failed,remaining,mutex", string.Join(',', order));
    }

    internal static Task ShutdownMarshalsCleanupToOwnerContextAsync()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            using var ownerContext = new WindowsFormsSynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(ownerContext);
            using var applicationContext = new ApplicationContext();
            int ownerThread = Environment.CurrentManagedThreadId;
            var lifecycle = new ApplicationLifecycle(
                () => Task.CompletedTask,
                [new CallbackDisposable(() => AssertEx.Equal(ownerThread, Environment.CurrentManagedThreadId))],
                () => AssertEx.Equal(ownerThread, Environment.CurrentManagedThreadId),
                ownerContext);

            _ = Task.Run(lifecycle.ShutdownAsync).ContinueWith(task =>
            {
                ownerContext.Post(_ =>
                {
                    if (task.IsFaulted)
                    {
                        completion.TrySetException(task.Exception!.Flatten().InnerExceptions);
                    }
                    else
                    {
                        completion.TrySetResult();
                    }

                    applicationContext.ExitThread();
                }, null);
            }, TaskScheduler.Default);
            Application.Run(applicationContext);
        })
        {
            IsBackground = true,
            Name = "FastXImageBridge.LifecycleOwner",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    internal static Task HostShutdownRunsInlineAfterMessageLoopAsync()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                using var ownerContext = new WindowsFormsSynchronizationContext();
                SynchronizationContext.SetSynchronizationContext(ownerContext);
                int ownerThread = Environment.CurrentManagedThreadId;
                var lifecycle = new ApplicationLifecycle(
                    () => Task.Run(() => Thread.Sleep(10)),
                    [new CallbackDisposable(() => AssertEx.Equal(ownerThread, Environment.CurrentManagedThreadId))],
                    () => AssertEx.Equal(ownerThread, Environment.CurrentManagedThreadId),
                    ownerContext);

                SynchronizationContext.SetSynchronizationContext(null);
                lifecycle.ShutdownOnOwnerThread();
                completion.SetResult();
            }
            catch (Exception exception)
            {
                completion.SetException(exception);
            }
        })
        {
            IsBackground = true,
            Name = "FastXImageBridge.HostShutdownOwner",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    internal static Task HostShutdownTakesPendingPostedCleanupAsync()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var ownerContext = new QueuedSynchronizationContext();
                int ownerThread = Environment.CurrentManagedThreadId;
                int resourceDisposals = 0;
                int mutexReleases = 0;
                var lifecycle = new ApplicationLifecycle(
                    () => Task.CompletedTask,
                    [new CallbackDisposable(() =>
                    {
                        AssertEx.Equal(ownerThread, Environment.CurrentManagedThreadId);
                        Interlocked.Increment(ref resourceDisposals);
                    })],
                    () =>
                    {
                        AssertEx.Equal(ownerThread, Environment.CurrentManagedThreadId);
                        Interlocked.Increment(ref mutexReleases);
                    },
                    ownerContext);

                Task asynchronousShutdown = Task.Run(lifecycle.ShutdownAsync);
                ownerContext.WaitForPost(TimeSpan.FromSeconds(2));

                lifecycle.ShutdownOnOwnerThread();
                ownerContext.Drain();
                asynchronousShutdown.GetAwaiter().GetResult();

                AssertEx.Equal(1, resourceDisposals);
                AssertEx.Equal(1, mutexReleases);
                completion.SetResult();
            }
            catch (Exception exception)
            {
                completion.SetException(exception);
            }
        })
        {
            IsBackground = true,
            Name = "FastXImageBridge.HostCleanupTakeover",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    internal static Task PendingControllerStopDoesNotRequireMessagePumpAsync()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var ownerContext = new QueuedSynchronizationContext();
                SynchronizationContext.SetSynchronizationContext(ownerContext);
                int ownerThread = Environment.CurrentManagedThreadId;
                int stoppedLogs = 0;
                int resourceDisposals = 0;
                int mutexReleases = 0;
                var pendingControllerStop = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                var lifecycle = new ApplicationLifecycle(
                    () => TrayApplicationContext.StopControllerAndLogAsync(
                        () => pendingControllerStop.Task,
                        () => Interlocked.Increment(ref stoppedLogs)),
                    [new CallbackDisposable(() =>
                    {
                        AssertEx.Equal(ownerThread, Environment.CurrentManagedThreadId);
                        Interlocked.Increment(ref resourceDisposals);
                    })],
                    () =>
                    {
                        AssertEx.Equal(ownerThread, Environment.CurrentManagedThreadId);
                        Interlocked.Increment(ref mutexReleases);
                    },
                    ownerContext);

                Task asynchronousShutdown = lifecycle.ShutdownAsync();
                _ = Task.Run(() => pendingControllerStop.SetResult());
                ownerContext.WaitForPost(TimeSpan.FromSeconds(2));

                lifecycle.ShutdownOnOwnerThread();
                ownerContext.Drain();
                asynchronousShutdown.GetAwaiter().GetResult();

                AssertEx.Equal(1, stoppedLogs);
                AssertEx.Equal(1, resourceDisposals);
                AssertEx.Equal(1, mutexReleases);
                completion.SetResult();
            }
            catch (Exception exception)
            {
                completion.SetException(exception);
            }
        })
        {
            IsBackground = true,
            Name = "FastXImageBridge.PendingStopTakeover",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    internal static async Task ReconnectRestartsCompletedControllerOnceAsync()
    {
        await using var context = new ControllerTestContext();
        var first = new InMemoryTransportSession();
        var second = new InMemoryTransportSession();
        var sessions = new Queue<ITransportSession>([first, second]);
        int factoryCalls = 0;
        var controller = context.CreateController(_ =>
        {
            Interlocked.Increment(ref factoryCalls);
            return Task.FromResult(sessions.Dequeue());
        });

        await controller.StartAsync();
        await WaitUntilAsync(() => controller.State == BridgeState.Connected, "initial connection");
        await controller.StopAsync();
        AssertEx.Equal(BridgeState.Disconnected, controller.State);
        int connectingTransitions = 0;
        controller.StateChanged += (_, args) =>
        {
            if (args.State == BridgeState.Connecting)
            {
                Interlocked.Increment(ref connectingTransitions);
            }
        };

        await controller.ReconnectAsync();
        await WaitUntilAsync(() => controller.State == BridgeState.Connected, "restarted connection");

        AssertEx.Equal(1, connectingTransitions);
        AssertEx.Equal(2, factoryCalls);
        AssertEx.Equal(1, first.StopCount);
        AssertEx.Equal(0, second.StopCount);
        await controller.StopAsync();
    }

    private static void AssertMenu(
        BridgeState state,
        bool reconnect,
        bool disconnect,
        bool exit)
    {
        TrayMenuState menu = TrayPresentation.GetMenuState(state);
        AssertEx.Equal(reconnect, menu.ReconnectEnabled);
        AssertEx.Equal(disconnect, menu.DisconnectEnabled);
        AssertEx.Equal(exit, menu.ExitEnabled);
    }

    private sealed class CallbackDisposable(Action callback) : IDisposable
    {
        public void Dispose() => callback();
    }

    private sealed class QueuedSynchronizationContext : SynchronizationContext
    {
        private readonly object gate = new();
        private readonly Queue<(SendOrPostCallback Callback, object? State)> callbacks = [];
        private readonly ManualResetEventSlim posted = new();

        public override void Post(SendOrPostCallback callback, object? state)
        {
            lock (gate)
            {
                callbacks.Enqueue((callback, state));
                posted.Set();
            }
        }

        internal void WaitForPost(TimeSpan timeout)
        {
            if (!posted.Wait(timeout))
            {
                throw new TimeoutException("Cleanup was not posted to the owner context.");
            }
        }

        internal void Drain()
        {
            while (true)
            {
                (SendOrPostCallback Callback, object? State) work;
                lock (gate)
                {
                    if (callbacks.Count == 0)
                    {
                        return;
                    }

                    work = callbacks.Dequeue();
                }

                work.Callback(work.State);
            }
        }
    }
    private const int StdOutputHandle = -11;

    internal static async Task LatestImageQueueDropsOldestAtCapacityAsync()
    {
        var queue = new LatestImageQueue();
        OutgoingImage first = Image(1);
        OutgoingImage second = Image(2);
        OutgoingImage third = Image(3);
        OutgoingImage fourth = Image(4);

        AssertEx.Null(queue.Enqueue(first));
        AssertEx.Null(queue.Enqueue(second));
        AssertEx.Null(queue.Enqueue(third));
        AssertEx.Equal(first, queue.Enqueue(fourth));

        AssertEx.Equal(second, await queue.DequeueAsync(CancellationToken.None));
        AssertEx.Equal(third, await queue.DequeueAsync(CancellationToken.None));
        AssertEx.Equal(fourth, await queue.DequeueAsync(CancellationToken.None));
    }

    internal static async Task LatestImageQueueRequeueKeepsNewerImagesLastAsync()
    {
        var queue = new LatestImageQueue();
        OutgoingImage unsent = Image(1);
        OutgoingImage second = Image(2);
        OutgoingImage third = Image(3);
        OutgoingImage fourth = Image(4);

        AssertEx.Null(queue.Enqueue(second));
        AssertEx.Null(queue.Requeue(unsent));
        AssertEx.Null(queue.Enqueue(third));
        AssertEx.Equal(fourth, queue.Requeue(fourth));

        AssertEx.Equal(unsent, await queue.DequeueAsync(CancellationToken.None));
        AssertEx.Equal(second, await queue.DequeueAsync(CancellationToken.None));
        AssertEx.Equal(third, await queue.DequeueAsync(CancellationToken.None));
    }

    internal static async Task LatestImageQueueCancellationUnblocksDequeueAsync()
    {
        var queue = new LatestImageQueue();
        using var cancellation = new CancellationTokenSource();
        ValueTask<OutgoingImage> pending = queue.DequeueAsync(cancellation.Token);

        cancellation.Cancel();

        await AssertEx.ThrowsAsync<OperationCanceledException>(() => pending.AsTask());
    }

    internal static void ReconnectDelaysStayWithinJitteredRanges()
    {
        int[] baseSeconds = [1, 2, 5, 10, 20, 30];
        var random = new Random(1729);

        for (int attempt = 0; attempt < 8; attempt++)
        {
            int expectedBase = baseSeconds[Math.Min(attempt, baseSeconds.Length - 1)];
            for (int sample = 0; sample < 100; sample++)
            {
                double seconds = ReconnectSchedule.GetDelay(attempt, random).TotalSeconds;
                if (seconds < expectedBase * 0.9 || seconds > expectedBase * 1.1)
                {
                    throw new InvalidOperationException(
                        $"Attempt {attempt} produced {seconds} seconds outside the expected jitter range.");
                }
            }
        }
    }

    internal static void RemoteEchoIsSuppressedOnlyOnce()
    {
        var suppressor = new EchoSuppressor();
        byte[] a = [0x01, 0x02, 0x03];
        byte[] b = [0x04, 0x05, 0x06];

        suppressor.MarkRemoteWrite(a);

        AssertEx.Equal(false, suppressor.ShouldSendLocal(a));
        AssertEx.Equal(true, suppressor.ShouldSendLocal(b));
        AssertEx.Equal(true, suppressor.ShouldSendLocal(a));
    }

    internal static void NoImageClearsObservedFingerprint()
    {
        var suppressor = new EchoSuppressor();
        byte[] fingerprint = [0x10, 0x20, 0x30];

        AssertEx.Equal(true, suppressor.ShouldSendLocal(fingerprint));
        AssertEx.Equal(false, suppressor.ShouldSendLocal(fingerprint));
        AssertEx.Equal(false, suppressor.ShouldSendLocal(null));
        AssertEx.Equal(true, suppressor.ShouldSendLocal(fingerprint));
    }

    internal static void RepeatedNotificationForCurrentImageIsSkipped()
    {
        var suppressor = new EchoSuppressor();
        byte[] fingerprint = [0xaa, 0xbb, 0xcc];

        AssertEx.Equal(true, suppressor.ShouldSendLocal(fingerprint));
        AssertEx.Equal(false, suppressor.ShouldSendLocal(fingerprint));
    }

    internal static void ClearObservedAllowsCurrentImageToBeRetried()
    {
        var suppressor = new EchoSuppressor();
        byte[] fingerprint = [0xde, 0xad, 0xbe, 0xef];

        AssertEx.Equal(true, suppressor.ShouldSendLocal(fingerprint));
        AssertEx.Equal(false, suppressor.ShouldSendLocal(fingerprint));
        suppressor.ClearObserved();

        AssertEx.Equal(true, suppressor.ShouldSendLocal(fingerprint));
    }

    internal static void RemoteWriteDisarmRequiresMatchingFingerprint()
    {
        byte[] expected = [0x31, 0x41, 0x59];
        byte[] different = [0x26, 0x53, 0x58];
        var mismatched = new EchoSuppressor();
        mismatched.MarkRemoteWrite(expected);
        mismatched.DisarmRemoteWrite(different);
        AssertEx.Equal(false, mismatched.ShouldSendLocal(expected));

        var matched = new EchoSuppressor();
        matched.MarkRemoteWrite(expected);
        matched.DisarmRemoteWrite(expected);
        AssertEx.Equal(true, matched.ShouldSendLocal(expected));
    }

    internal static async Task OnePersistentSessionCarriesDuplexFramesAsync()
    {
        await using var context = new ControllerTestContext();
        var session = new InMemoryTransportSession();
        int factoryCalls = 0;
        var clipboardFrames = new List<ImageFrame>();
        var controller = context.CreateController(
            _ =>
            {
                Interlocked.Increment(ref factoryCalls);
                return Task.FromResult<ITransportSession>(session);
            },
            (frame, _) =>
            {
                lock (clipboardFrames)
                {
                    clipboardFrames.Add(frame);
                }

                return Task.FromResult<ClipboardWriteResult>(new ClipboardWriteResult.Written());
            });

        await controller.StartAsync();
        await WaitUntilAsync(() => controller.State == BridgeState.Connected);

        byte[] firstPng = EncodePattern(2, 2);
        byte[] secondPng = EncodePattern(3, 2);
        controller.QueueLocalImage(Outgoing(firstPng, marker: 0x11));
        controller.QueueLocalImage(Outgoing(secondPng, marker: 0x22));

        ImageFrame? firstSent = await FrameCodec.ReadAsync(
            session.SendStream,
            BridgeSettings.DefaultMaxImageBytes,
            context.Timeout.Token);
        ImageFrame? secondSent = await FrameCodec.ReadAsync(
            session.SendStream,
            BridgeSettings.DefaultMaxImageBytes,
            context.Timeout.Token);
        AssertEx.SequenceEqual(firstPng, firstSent!.PngBytes);
        AssertEx.SequenceEqual(secondPng, secondSent!.PngBytes);

        byte[] incomingPng = EncodePattern(4, 3);
        await session.ReceiveStream.WriteAsync(FrameCodec.Encode(incomingPng), context.Timeout.Token);
        await WaitUntilAsync(() =>
        {
            lock (clipboardFrames)
            {
                return clipboardFrames.Count == 1;
            }
        });

        AssertEx.Equal(1, factoryCalls);
        lock (clipboardFrames)
        {
            AssertEx.SequenceEqual(incomingPng, clipboardFrames[0].PngBytes);
        }

        await controller.StopAsync();
    }

    internal static async Task RemoteEofReconnectsWithOneReplacementSessionAsync()
    {
        await using var context = new ControllerTestContext();
        var first = new InMemoryTransportSession();
        var second = new InMemoryTransportSession();
        var sessions = new Queue<ITransportSession>([first, second]);
        int factoryCalls = 0;
        var states = new List<BridgeState>();
        var controller = context.CreateController(_ =>
        {
            Interlocked.Increment(ref factoryCalls);
            lock (sessions)
            {
                return Task.FromResult(sessions.Dequeue());
            }
        });
        controller.StateChanged += (_, args) =>
        {
            lock (states)
            {
                states.Add(args.State);
            }
        };

        await controller.StartAsync();
        await WaitUntilAsync(() => controller.State == BridgeState.Connected);
        AssertEx.Equal(1, factoryCalls);

        first.CloseRemote();

        await WaitUntilAsync(() => factoryCalls == 2 && controller.State == BridgeState.Connected);
        AssertEx.Equal(1, first.StopCount);
        lock (states)
        {
            AssertStateSubsequence(states, BridgeState.Connected, BridgeState.Reconnecting, BridgeState.Connected);
        }

        await controller.StopAsync();
        AssertEx.Equal(1, second.StopCount);
    }

    internal static async Task StopCancelsConnectionReaderAndWriterAsync()
    {
        await using var context = new ControllerTestContext();
        var session = new InMemoryTransportSession();
        var controller = context.CreateController(
            _ => Task.FromResult<ITransportSession>(session));

        await controller.StartAsync();
        await WaitUntilAsync(() =>
            controller.State == BridgeState.Connected && session.ReceivePipe.ActiveReads == 1);

        await controller.StopAsync();

        AssertEx.Equal(BridgeState.Disconnected, controller.State);
        AssertEx.Equal(0, session.ReceivePipe.ActiveOperations);
        AssertEx.Equal(0, session.SendPipe.ActiveOperations);
        AssertEx.Equal(1, session.StopCount);
        AssertEx.Equal(true, session.Completion.IsCompleted);
    }

    internal static async Task DisconnectCancelsPendingSessionStartAsync()
    {
        await using var context = new ControllerTestContext();
        var factoryEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var factoryCanceled = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var controller = context.CreateController(async cancellationToken =>
        {
            factoryEntered.TrySetResult();
            try
            {
                await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                factoryCanceled.TrySetResult();
                throw;
            }

            throw new InvalidOperationException("The pending factory unexpectedly completed.");
        });

        await controller.StartAsync();
        await factoryEntered.Task.WaitAsync(context.Timeout.Token);

        await controller.DisconnectAsync().WaitAsync(context.Timeout.Token);

        await factoryCanceled.Task.WaitAsync(context.Timeout.Token);
        AssertEx.Equal(BridgeState.Disconnected, controller.State);
        await controller.StopAsync();
    }

    internal static async Task AuthenticationFailureStopsAutomaticRetriesAsync()
    {
        await using var context = new ControllerTestContext();
        var session = new InMemoryTransportSession();
        int factoryCalls = 0;
        var controller = context.CreateController(_ =>
        {
            Interlocked.Increment(ref factoryCalls);
            return Task.FromResult<ITransportSession>(session);
        });

        await controller.StartAsync();
        await WaitUntilAsync(() => controller.State == BridgeState.Connected);
        session.FailRemote(new TransportFatalException(TransportFailureKind.Authentication));

        await WaitUntilAsync(() => controller.State == BridgeState.Error);
        await Task.Delay(50);
        AssertEx.Equal(1, factoryCalls);

        await controller.StopAsync();
    }

    internal static async Task DelayedFatalExitAfterStdoutEofStopsRetriesAsync()
    {
        await using var context = new ControllerTestContext();
        string probePath = Path.ChangeExtension(typeof(Program).Assembly.Location, ".exe");
        AssertEx.Equal(true, File.Exists(probePath));
        BridgeSettings settings = CreateConfiguredSettings("delayed-auth.test");
        settings.PlinkPath = probePath;
        int factoryCalls = 0;
        var enteredError = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retryScheduled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var controller = new BridgeController(
            settings,
            context.Logger,
            async cancellationToken =>
            {
                Interlocked.Increment(ref factoryCalls);
                return await PlinkSession.StartAsync(settings, context.Logger, cancellationToken);
            },
            (_, fingerprint, arm, _, _, _) =>
            {
                arm(fingerprint);
                return Task.FromResult<ClipboardWriteResult>(new ClipboardWriteResult.Written());
            },
            (_, cancellationToken) =>
            {
                retryScheduled.TrySetResult();
                return Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, cancellationToken);
            },
            cancellationToken => Task.Delay(
                System.Threading.Timeout.InfiniteTimeSpan,
                cancellationToken));
        controller.StateChanged += (_, args) =>
        {
            if (args.State == BridgeState.Error)
            {
                enteredError.TrySetResult();
            }
        };

        await controller.StartAsync();
        try
        {
            Task winner = await Task.WhenAny(enteredError.Task, retryScheduled.Task)
                .WaitAsync(context.Timeout.Token);

            AssertEx.Equal<Task>(enteredError.Task, winner);
            AssertEx.Equal(BridgeState.Error, controller.State);
            AssertEx.Equal(1, factoryCalls);
            string log = File.ReadAllText(context.LogPath);
            AssertEx.Equal(false, log.Contains("No supported authentication methods", StringComparison.Ordinal));
            AssertEx.Equal(true, log.Contains(nameof(BridgeLogEvent.AuthenticationFailed), StringComparison.Ordinal));
        }
        finally
        {
            await controller.StopAsync();
        }
    }

    internal static int RunDelayedAuthenticationChildProbe()
    {
        Console.Error.WriteLine("FATAL ERROR: No supported authentication methods available");
        Console.Error.Flush();
        IntPtr standardOutput = GetStdHandle(StdOutputHandle);
        if (standardOutput == IntPtr.Zero || standardOutput == new IntPtr(-1))
        {
            return 3;
        }

        if (!CloseHandle(standardOutput))
        {
            return 4;
        }

        Thread.Sleep(TimeSpan.FromMilliseconds(750));
        return 1;
    }

    internal static int RunReadinessChildProbe(string[] args)
    {
        if (args.Contains("hostkey-before-ready.test", StringComparer.Ordinal))
        {
            Console.Error.WriteLine("FATAL ERROR: Host key not in manually configured list");
            return 1;
        }

        if (args.Contains("ready-fragment.test", StringComparer.Ordinal))
        {
            Console.Error.WriteLine("{\"event\":\"bridge_ready\"");
            Console.Error.Write(new string('x', 5_000));
            Console.Error.WriteLine("{\"event\":\"bridge_ready\"}");
            Console.Error.Flush();
            Thread.Sleep(250);
            foreach (string fragment in new[] { "{\"eve", "nt\":\"bridge", "_ready\"}\n" })
            {
                Console.Error.Write(fragment);
                Console.Error.Flush();
                Thread.Sleep(30);
            }
        }

        while (Console.OpenStandardInput().ReadByte() >= 0)
        {
        }

        return 0;
    }

    internal static async Task PlinkStartWaitsForFragmentedStructuredReadyAsync()
    {
        await using var context = new ControllerTestContext();
        BridgeSettings settings = ProbeSettings("ready-fragment.test");
        Task<PlinkSession> starting = PlinkSession.StartAsync(
            settings,
            context.Logger,
            CancellationToken.None,
            TimeSpan.FromSeconds(3));

        await Task.Delay(150, context.Timeout.Token);
        AssertEx.Equal(false, starting.IsCompleted);
        PlinkSession session = await starting.WaitAsync(context.Timeout.Token);
        await session.StopAsync();
    }

    internal static async Task HungHelperStaysConnectingThenRetriesAsync()
    {
        await using var context = new ControllerTestContext();
        BridgeSettings settings = ProbeSettings("hung-ready.test");
        int factoryCalls = 0;
        bool connected = false;
        var controller = new BridgeController(
            settings,
            context.Logger,
            cancellationToken =>
            {
                Interlocked.Increment(ref factoryCalls);
                return PlinkSession.StartAsync(
                        settings,
                        context.Logger,
                        cancellationToken,
                        TimeSpan.FromMilliseconds(200))
                    .ContinueWith<ITransportSession>(
                        task => task.GetAwaiter().GetResult(),
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
            },
            (_, fingerprint, arm, _, _, _) =>
            {
                arm(fingerprint);
                return Task.FromResult<ClipboardWriteResult>(new ClipboardWriteResult.Written());
            },
            (_, _) => Task.CompletedTask,
            cancellationToken => Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken));
        controller.StateChanged += (_, args) => connected |= args.State == BridgeState.Connected;

        await controller.StartAsync();
        await WaitUntilAsync(() => Volatile.Read(ref factoryCalls) >= 2, "readiness timeout retry");
        AssertEx.Equal(false, connected);
        AssertEx.Equal(true, controller.State is BridgeState.Connecting or BridgeState.Reconnecting);
        await controller.StopAsync();
    }

    internal static async Task FatalExitBeforeReadyStopsAutomaticRetriesAsync()
    {
        await AssertFatalBeforeReadyAsync("delayed-auth.test", TransportFailureKind.Authentication);
        await AssertFatalBeforeReadyAsync("hostkey-before-ready.test", TransportFailureKind.HostKey);
    }

    internal static async Task CancelingReadinessStopsOwnedChildAsync()
    {
        await using var context = new ControllerTestContext();
        string probePath = Path.ChangeExtension(typeof(Program).Assembly.Location, ".exe");
        int baseline = CountExactProcesses(probePath);
        using var canceled = new CancellationTokenSource();
        Task<PlinkSession> starting = PlinkSession.StartAsync(
            ProbeSettings("hung-ready.test"),
            context.Logger,
            canceled.Token,
            TimeSpan.FromSeconds(5));
        await Task.Delay(150, context.Timeout.Token);
        AssertEx.Equal(false, starting.IsCompleted);

        canceled.Cancel();
        await AssertEx.ThrowsAsync<OperationCanceledException>(() => starting);
        await WaitUntilAsync(
            () => CountExactProcesses(probePath) == baseline,
            "owned readiness child cleanup");
    }

    internal static async Task BusyRemoteWriteInterleavingPreservesExactEchoTokenAsync()
    {
        await ClipboardTests.RunOnStaAsync(async () =>
        {
            await using var context = new ControllerTestContext();
            var session = new InMemoryTransportSession();
            byte[] remoteA = EncodePattern(5, 4);
            byte[] localB = EncodePattern(6, 4);
            byte[] fingerprintA = CanonicalFingerprint(remoteA);
            byte[] fingerprintB = CanonicalFingerprint(localB);
            BridgeController? controller = null;
            int setterAttempts = 0;
            var service = new ClipboardService(
                SynchronizationContext.Current!,
                () => null,
                (_, _) => throw new InvalidOperationException("The encoder must not be called."),
                _ =>
                {
                    if (++setterAttempts == 1)
                    {
                        throw new ExternalException("Synthetic clipboard busy.");
                    }
                },
                (_, _) =>
                {
                    controller!.QueueLocalImage(Outgoing(localB, fingerprintB));
                    return Task.CompletedTask;
                });
            controller = new BridgeController(
                CreateConfiguredSettings(),
                context.Logger,
                _ => Task.FromResult<ITransportSession>(session),
                (frame, fingerprint, arm, disarm, retry, cancellationToken) =>
                    service.SetImageAsync(frame, fingerprint, arm, disarm, retry, cancellationToken),
                (_, _) => Task.CompletedTask,
                cancellationToken => Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken));

            await controller.StartAsync();
            try
            {
                await WaitUntilAsync(() => controller.State == BridgeState.Connected);
                await session.ReceiveStream.WriteAsync(FrameCodec.Encode(remoteA), context.Timeout.Token);

                ImageFrame? sentB = await FrameCodec.ReadAsync(
                    session.SendStream,
                    BridgeSettings.DefaultMaxImageBytes,
                    context.Timeout.Token);
                AssertEx.SequenceEqual(localB, sentB!.PngBytes);
                await WaitUntilAsync(() => setterAttempts == 2, "second clipboard setter attempt");

                controller.QueueLocalImage(Outgoing(remoteA, fingerprintA));
                using (var noBounce = new CancellationTokenSource(TimeSpan.FromMilliseconds(300)))
                {
                    await AssertEx.ThrowsAsync<OperationCanceledException>(
                        () => FrameCodec.ReadAsync(
                                session.SendStream,
                                BridgeSettings.DefaultMaxImageBytes,
                                noBounce.Token)
                            .AsTask());
                }

                controller.QueueLocalImage(null);
                controller.QueueLocalImage(Outgoing(remoteA, fingerprintA));
                ImageFrame? resentA = await FrameCodec.ReadAsync(
                    session.SendStream,
                    BridgeSettings.DefaultMaxImageBytes,
                    context.Timeout.Token);
                AssertEx.SequenceEqual(remoteA, resentA!.PngBytes);
            }
            finally
            {
                await controller.StopAsync();
            }
        });
    }

    internal static async Task RuntimeLogFailureDoesNotStopTransferOrReconnectAsync()
    {
        await using var context = new ControllerTestContext();
        var first = new InMemoryTransportSession();
        var second = new InMemoryTransportSession();
        var sessions = new Queue<ITransportSession>([first, second]);
        var health = new List<RuntimeLogHealth>();
        context.Logger.HealthChanged += (_, args) =>
        {
            health.Add(args.Health);
            throw new InvalidOperationException("A UI health callback must not escape TryLog.");
        };
        var controller = context.CreateController(_ => Task.FromResult(sessions.Dequeue()));

        await controller.StartAsync();
        await WaitUntilAsync(() => controller.State == BridgeState.Connected);
        using (new FileStream(context.LogPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            byte[] png = EncodePattern(3, 3);
            controller.QueueLocalImage(Outgoing(png, marker: 0x71));
            ImageFrame? sent = await FrameCodec.ReadAsync(
                first.SendStream,
                BridgeSettings.DefaultMaxImageBytes,
                context.Timeout.Token);
            AssertEx.SequenceEqual(png, sent!.PngBytes);

            first.CloseRemote();
            await WaitUntilAsync(
                () => controller.State == BridgeState.Connected && sessions.Count == 0,
                "reconnect while log is locked");
        }

        AssertEx.Equal(
            true,
            context.Logger.TryLog(BridgeLogLevel.Info, BridgeLogEvent.ConnectionEstablished));
        AssertEx.Equal("Unavailable,Available", string.Join(',', health));
        await controller.StopAsync();
    }

    private static async Task AssertFatalBeforeReadyAsync(string host, TransportFailureKind expected)
    {
        await using var context = new ControllerTestContext();
        try
        {
            await PlinkSession.StartAsync(
                ProbeSettings(host),
                context.Logger,
                CancellationToken.None,
                TimeSpan.FromSeconds(3));
        }
        catch (TransportFatalException exception)
        {
            AssertEx.Equal(expected, exception.Kind);
            return;
        }

        throw new InvalidOperationException("Expected a fatal transport failure before readiness.");
    }

    private static BridgeSettings ProbeSettings(string host)
    {
        return CreateConfiguredSettings(host);
    }

    private static BridgeSettings CreateConfiguredSettings(string host = "controller.test")
    {
        return new BridgeSettings
        {
            Configured = true,
            PlinkPath = Path.ChangeExtension(typeof(Program).Assembly.Location, ".exe"),
            Host = host,
            User = "bridge-user",
            HostKeyFingerprint = "ssh-ed25519 255 SHA256:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA",
            RemotePython = "/usr/bin/python3",
            RemoteHelper = "/usr/local/bin/x11-image-bridge",
        };
    }

    private static int CountExactProcesses(string executablePath)
    {
        int count = 0;
        foreach (Process process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(executablePath)))
        {
            using (process)
            {
                try
                {
                    if (string.Equals(process.MainModule?.FileName, executablePath, StringComparison.OrdinalIgnoreCase))
                    {
                        count++;
                    }
                }
                catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // The process exited while it was being inspected.
                }
            }
        }

        return count;
    }

    internal static Task SkippedIncomingWriteDisarmsEchoSuppressionAsync()
    {
        return AssertIncomingWriteFailureAllowsSameLocalAsync(
            (_, _) => Task.FromResult<ClipboardWriteResult>(
                new ClipboardWriteResult.Skipped(ClipboardWriteFailure.Busy)));
    }

    internal static Task RejectedIncomingWriteDisarmsEchoSuppressionAsync()
    {
        return AssertIncomingWriteFailureAllowsSameLocalAsync(
            (_, _) => Task.FromException<ClipboardWriteResult>(new ImageTooLargeException()));
    }

    internal static async Task SuccessfulIncomingWriteKeepsEchoSuppressionAsync()
    {
        await using var context = new ControllerTestContext();
        var session = new InMemoryTransportSession();
        var controller = context.CreateController(
            _ => Task.FromResult<ITransportSession>(session));

        await controller.StartAsync();
        try
        {
            await WaitUntilAsync(() => controller.State == BridgeState.Connected);
            byte[] png = EncodePattern(5, 4);
            await session.ReceiveStream.WriteAsync(FrameCodec.Encode(png), context.Timeout.Token);
            await WaitUntilAsync(() => LogContains(context.LogPath, nameof(BridgeLogEvent.ImageReceived)));

            controller.QueueLocalImage(Outgoing(png, CanonicalFingerprint(png)));

            using var noFrame = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
            await AssertEx.ThrowsAsync<OperationCanceledException>(
                () => FrameCodec.ReadAsync(
                        session.SendStream,
                        BridgeSettings.DefaultMaxImageBytes,
                        noFrame.Token)
                    .AsTask());
        }
        finally
        {
            await controller.StopAsync();
        }
    }

    internal static async Task TransparentIncomingWriteKeepsEchoSuppressionAsync()
    {
        await using var context = new ControllerTestContext();
        var session = new InMemoryTransportSession();
        var controller = context.CreateController(
            _ => Task.FromResult<ITransportSession>(session));
        using var transparent = new Bitmap(4, 3, PixelFormat.Format32bppArgb);
        transparent.SetPixel(1, 1, Color.FromArgb(128, 0x20, 0x40, 0x60));
        using var encoded = new MemoryStream();
        transparent.Save(encoded, ImageFormat.Png);
        byte[] png = encoded.ToArray();
        using Bitmap clipboardImage = OpaqueBitmap.Create(transparent);

        await controller.StartAsync();
        try
        {
            await WaitUntilAsync(() => controller.State == BridgeState.Connected);
            await session.ReceiveStream.WriteAsync(FrameCodec.Encode(png), context.Timeout.Token);
            await WaitUntilAsync(() => LogContains(context.LogPath, nameof(BridgeLogEvent.ImageReceived)));

            controller.QueueLocalImage(Outgoing(png, CanonicalImageHasher.Compute(clipboardImage)));

            using var noFrame = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
            await AssertEx.ThrowsAsync<OperationCanceledException>(
                () => FrameCodec.ReadAsync(
                        session.SendStream,
                        BridgeSettings.DefaultMaxImageBytes,
                        noFrame.Token)
                    .AsTask());
        }
        finally
        {
            await controller.StopAsync();
        }
    }

    internal static async Task SuccessfulWriteSurvivesLoggerFailureSuppressionAsync()
    {
        await using var context = new ControllerTestContext();
        var session = new InMemoryTransportSession();
        FileStream? lockedLog = null;
        var clipboardWritten = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var controller = context.CreateController(
            _ => Task.FromResult<ITransportSession>(session),
            (_, _) =>
            {
                lockedLog = new FileStream(
                    context.LogPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.None);
                clipboardWritten.TrySetResult();
                return Task.FromResult<ClipboardWriteResult>(new ClipboardWriteResult.Written());
            });

        await controller.StartAsync();
        try
        {
            await WaitUntilAsync(() => controller.State == BridgeState.Connected);
            byte[] png = EncodePattern(5, 4);
            OutgoingImage matchingLocal = Outgoing(png, CanonicalFingerprint(png));
            await session.ReceiveStream.WriteAsync(FrameCodec.Encode(png), context.Timeout.Token);
            await clipboardWritten.Task.WaitAsync(context.Timeout.Token);
            await Task.Delay(100, context.Timeout.Token);
            AssertEx.Equal(BridgeState.Connected, controller.State);

            controller.QueueLocalImage(matchingLocal);
            lockedLog!.Dispose();
            lockedLog = null;
            AssertEx.Equal(
                true,
                context.Logger.TryLog(BridgeLogLevel.Info, BridgeLogEvent.ConnectionEstablished));
            controller.QueueLocalImage(null);
            controller.QueueLocalImage(matchingLocal);
            ImageFrame? resent = await FrameCodec.ReadAsync(
                session.SendStream,
                BridgeSettings.DefaultMaxImageBytes,
                context.Timeout.Token);
            AssertEx.SequenceEqual(png, resent!.PngBytes);
        }
        finally
        {
            lockedLog?.Dispose();
            await controller.StopAsync();
        }
    }

    internal static async Task StableConnectionResetsReconnectAttemptAsync()
    {
        await using var context = new ControllerTestContext();
        var first = new InMemoryTransportSession();
        var second = new InMemoryTransportSession();
        var third = new InMemoryTransportSession();
        var fourth = new InMemoryTransportSession();
        var sessions = new Queue<ITransportSession>([first, second, third, fourth]);
        var reconnectAttempts = new List<int>();
        var stable = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var controller = context.CreateController(
            _ => Task.FromResult(sessions.Dequeue()),
            waitBeforeReconnect: (attempt, _) =>
            {
                lock (reconnectAttempts)
                {
                    reconnectAttempts.Add(attempt);
                }

                return Task.CompletedTask;
            },
            waitForStable: cancellationToken => stable.Task.WaitAsync(cancellationToken));

        await controller.StartAsync();
        await WaitUntilAsync(() => controller.State == BridgeState.Connected, "first connection");
        first.CloseRemote();
        await WaitUntilAsync(
            () => controller.State == BridgeState.Connected && reconnectAttempts.Count == 1,
            "second connection");
        second.CloseRemote();
        await WaitUntilAsync(
            () => controller.State == BridgeState.Connected && reconnectAttempts.Count == 2,
            "third connection");

        stable.SetResult();
        await Task.Delay(20, context.Timeout.Token);
        third.CloseRemote();
        await WaitUntilAsync(
            () => controller.State == BridgeState.Connected && reconnectAttempts.Count == 3,
            "post-stability reconnect");

        lock (reconnectAttempts)
        {
            AssertEx.Equal(0, reconnectAttempts[0]);
            AssertEx.Equal(1, reconnectAttempts[1]);
            AssertEx.Equal(0, reconnectAttempts[2]);
        }

        await controller.StopAsync();
    }

    private static OutgoingImage Image(byte marker)
    {
        return new OutgoingImage([marker], [marker, marker], [marker, marker, marker]);
    }

    private static OutgoingImage Outgoing(byte[] png, byte marker)
    {
        return new OutgoingImage(png, SHA256.HashData(png), [marker]);
    }

    private static OutgoingImage Outgoing(byte[] png, byte[] fingerprint)
    {
        return new OutgoingImage(png, SHA256.HashData(png), fingerprint);
    }

    private static byte[] CanonicalFingerprint(byte[] png)
    {
        using var source = new MemoryStream(png, writable: false);
        using var bitmap = new Bitmap(source);
        return CanonicalImageHasher.Compute(bitmap);
    }

    private static byte[] EncodePattern(int width, int height)
    {
        using Bitmap bitmap = ClipboardTests.MakePatternBitmap(width, height);
        using var destination = new MemoryStream();
        bitmap.Save(destination, ImageFormat.Png);
        return destination.ToArray();
    }

    private static void AssertStateSubsequence(
        IReadOnlyList<BridgeState> actual,
        params BridgeState[] expected)
    {
        int expectedIndex = 0;
        foreach (BridgeState state in actual)
        {
            if (state == expected[expectedIndex])
            {
                expectedIndex++;
                if (expectedIndex == expected.Length)
                {
                    return;
                }
            }
        }

        throw new InvalidOperationException(
            $"Expected state subsequence [{string.Join(", ", expected)}] but found [{string.Join(", ", actual)}].");
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, string? condition = null)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            while (!predicate())
            {
                await Task.Delay(10, timeout.Token);
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            throw new InvalidOperationException($"Timed out waiting for {condition ?? "the condition"}.");
        }
    }

    private static async Task AssertIncomingWriteFailureAllowsSameLocalAsync(
        Func<ImageFrame, CancellationToken, Task<ClipboardWriteResult>> clipboardWrite)
    {
        await using var context = new ControllerTestContext();
        var session = new InMemoryTransportSession();
        var controller = context.CreateController(
            _ => Task.FromResult<ITransportSession>(session),
            clipboardWrite);

        await controller.StartAsync();
        try
        {
            await WaitUntilAsync(() => controller.State == BridgeState.Connected);
            byte[] png = EncodePattern(5, 4);
            await session.ReceiveStream.WriteAsync(FrameCodec.Encode(png), context.Timeout.Token);
            await WaitUntilAsync(() => LogContains(context.LogPath, nameof(BridgeLogEvent.ImageRejected)));

            controller.QueueLocalImage(Outgoing(png, CanonicalFingerprint(png)));

            ImageFrame? sent = await FrameCodec.ReadAsync(
                session.SendStream,
                BridgeSettings.DefaultMaxImageBytes,
                context.Timeout.Token);
            AssertEx.SequenceEqual(png, sent!.PngBytes);
        }
        finally
        {
            await controller.StopAsync();
        }
    }

    private static bool LogContains(string path, string value)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        // Share write access so polling never makes the logger drop the awaited entry.
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Contains(value, StringComparison.Ordinal);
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

    private sealed class ControllerTestContext : IAsyncDisposable
    {
        private readonly string directory = Path.Combine(
            Path.GetTempPath(),
            $"FastXImageBridge-controller-tests-{Guid.NewGuid():N}");

        internal ControllerTestContext()
        {
            Directory.CreateDirectory(directory);
            Logger = new RollingFileLogger(Path.Combine(directory, "bridge.log"));
            Timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        }

        internal RollingFileLogger Logger { get; }

        internal string LogPath => Path.Combine(directory, "bridge.log");

        internal CancellationTokenSource Timeout { get; }

        internal BridgeController CreateController(
            Func<CancellationToken, Task<ITransportSession>> sessionFactory,
            Func<ImageFrame, CancellationToken, Task<ClipboardWriteResult>>? clipboardWrite = null,
            Func<int, CancellationToken, Task>? waitBeforeReconnect = null,
            Func<CancellationToken, Task>? waitForStable = null)
        {
            Func<ImageFrame, CancellationToken, Task<ClipboardWriteResult>> write =
                clipboardWrite ?? ((_, _) =>
                    Task.FromResult<ClipboardWriteResult>(new ClipboardWriteResult.Written()));
            return new BridgeController(
                CreateConfiguredSettings(),
                Logger,
                sessionFactory,
                async (frame, fingerprint, arm, disarm, _, cancellationToken) =>
                {
                    arm(fingerprint);
                    try
                    {
                        ClipboardWriteResult result = await write(frame, cancellationToken);
                        if (result is not ClipboardWriteResult.Written)
                        {
                            disarm(fingerprint);
                        }

                        return result;
                    }
                    catch
                    {
                        disarm(fingerprint);
                        throw;
                    }
                },
                waitBeforeReconnect ?? ((_, _) => Task.CompletedTask),
                waitForStable ?? (cancellationToken =>
                    Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, cancellationToken)));
        }

        public ValueTask DisposeAsync()
        {
            Timeout.Dispose();
            Logger.Dispose();
            Directory.Delete(directory, recursive: true);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class InMemoryTransportSession : ITransportSession
    {
        private readonly TaskCompletionSource completion = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        private int stopCount;

        internal InMemoryTransportSession()
        {
            SendPipe = new AsyncBytePipe();
            ReceivePipe = new AsyncBytePipe();
        }

        public Stream SendStream => SendPipe;

        public Stream ReceiveStream => ReceivePipe;

        public Task Completion => completion.Task;

        internal AsyncBytePipe SendPipe { get; }

        internal AsyncBytePipe ReceivePipe { get; }

        internal int StopCount => Volatile.Read(ref stopCount);

        internal void CloseRemote()
        {
            ReceivePipe.CompleteWrites();
            completion.TrySetResult();
        }

        internal void FailRemote(Exception exception)
        {
            ReceivePipe.CompleteWrites();
            completion.TrySetException(exception);
        }

        public Task StopAsync()
        {
            if (Interlocked.Increment(ref stopCount) == 1)
            {
                SendPipe.Cancel();
                ReceivePipe.Cancel();
                completion.TrySetResult();
            }

            return Task.CompletedTask;
        }
    }

    private sealed class AsyncBytePipe : Stream
    {
        private readonly Channel<byte[]> chunks = Channel.CreateUnbounded<byte[]>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        private readonly CancellationTokenSource stopped = new();
        private byte[] current = [];
        private int currentOffset;
        private int activeReads;
        private int activeWrites;

        internal int ActiveReads => Volatile.Read(ref activeReads);

        internal int ActiveOperations => ActiveReads + Volatile.Read(ref activeWrites);

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        internal void CompleteWrites()
        {
            chunks.Writer.TryComplete();
        }

        internal void Cancel()
        {
            stopped.Cancel();
            chunks.Writer.TryComplete();
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref activeReads);
            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken,
                    stopped.Token);
                while (currentOffset == current.Length)
                {
                    if (!await chunks.Reader.WaitToReadAsync(linked.Token))
                    {
                        return 0;
                    }

                    if (chunks.Reader.TryRead(out byte[]? next))
                    {
                        current = next;
                        currentOffset = 0;
                    }
                }

                int count = Math.Min(buffer.Length, current.Length - currentOffset);
                current.AsMemory(currentOffset, count).CopyTo(buffer);
                currentOffset += count;
                return count;
            }
            finally
            {
                Interlocked.Decrement(ref activeReads);
            }
        }

        public override async ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref activeWrites);
            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken,
                    stopped.Token);
                await chunks.Writer.WriteAsync(buffer.ToArray(), linked.Token);
            }
            finally
            {
                Interlocked.Decrement(ref activeWrites);
            }
        }

        public override void Flush()
        {
        }

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Cancel();
                stopped.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int standardHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
