namespace FastXImageBridge.SelfTests;

internal static class Program
{
    private sealed record TestCase(string Suite, string Name, Func<Task> Run);

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Contains("delayed-auth.test", StringComparer.Ordinal))
        {
            return StateTests.RunDelayedAuthenticationChildProbe();
        }

        if (args.Contains("ready-fragment.test", StringComparer.Ordinal) ||
            args.Contains("hung-ready.test", StringComparer.Ordinal) ||
            args.Contains("hostkey-before-ready.test", StringComparer.Ordinal))
        {
            return StateTests.RunReadinessChildProbe(args);
        }

        if (args is ["--clipboard-smoke"])
        {
            return ClipboardTests.RunClipboardSmoke();
        }

        return RunTestsAsync(args).GetAwaiter().GetResult();
    }

    private static async Task<int> RunTestsAsync(string[] args)
    {
        var cases = new List<TestCase>();
        Add(cases, "protocol", "encode writes exact magic and length", ProtocolTests.EncodeWritesExactMagicAndLength);
        Add(cases, "protocol", "read handles partial header and payload reads", ProtocolTests.ReadHandlesPartialHeaderAndPayloadReadsAsync);
        Add(cases, "protocol", "read returns null for clean EOF", ProtocolTests.ReadReturnsNullForCleanEofAsync);
        Add(cases, "protocol", "read rejects bad magic", ProtocolTests.ReadRejectsBadMagicAsync);
        Add(cases, "protocol", "read rejects zero length", ProtocolTests.ReadRejectsZeroLengthAsync);
        Add(cases, "protocol", "read rejects oversized length", ProtocolTests.ReadRejectsOversizedLengthAsync);
        Add(cases, "protocol", "read rejects truncated header", ProtocolTests.ReadRejectsTruncatedHeaderAsync);
        Add(cases, "protocol", "read rejects truncated payload", ProtocolTests.ReadRejectsTruncatedPayloadAsync);
        Add(cases, "protocol", "read rejects bad PNG signature", ProtocolTests.ReadRejectsBadPngSignatureAsync);
        Add(cases, "protocol", "read rejects SHA mismatch", ProtocolTests.ReadRejectsShaMismatchAsync);
        Add(cases, "safety", "PNG inspector reads valid IHDR", ProtocolTests.PngInspectorReadsValidIhdr);
        Add(cases, "safety", "PNG inspector rejects invalid signature", ProtocolTests.PngInspectorRejectsInvalidSignature);
        Add(cases, "safety", "PNG inspector rejects invalid first chunk name", ProtocolTests.PngInspectorRejectsInvalidFirstChunkName);
        Add(cases, "safety", "PNG inspector rejects invalid width", ProtocolTests.PngInspectorRejectsInvalidWidth);
        Add(cases, "safety", "PNG inspector rejects invalid height", ProtocolTests.PngInspectorRejectsInvalidHeight);
        Add(cases, "safety", "PNG inspector rejects dimension over limit", ProtocolTests.PngInspectorRejectsDimensionOverLimit);
        Add(cases, "safety", "PNG inspector rejects pixel count over limit", ProtocolTests.PngInspectorRejectsPixelCountOverLimit);
        Add(cases, "safety", "PNG inspector rejects truncated IHDR", ProtocolTests.PngInspectorRejectsTruncatedIhdr);
        Add(cases, "safety", "PNG inspector rejects nonstandard IHDR length", ProtocolTests.PngInspectorRejectsNonstandardIhdrLength);
        Add(cases, "state", "remote echo is suppressed only once", StateTests.RemoteEchoIsSuppressedOnlyOnce);
        Add(cases, "state", "no image clears observed fingerprint", StateTests.NoImageClearsObservedFingerprint);
        Add(cases, "state", "repeated notification for current image is skipped", StateTests.RepeatedNotificationForCurrentImageIsSkipped);
        Add(cases, "state", "clear observed allows current image to be retried", StateTests.ClearObservedAllowsCurrentImageToBeRetried);
        Add(cases, "state", "remote write disarm requires matching fingerprint", StateTests.RemoteWriteDisarmRequiresMatchingFingerprint);
        Add(cases, "state", "latest image queue drops oldest at capacity", StateTests.LatestImageQueueDropsOldestAtCapacityAsync);
        Add(cases, "state", "latest image queue requeue keeps newer images last", StateTests.LatestImageQueueRequeueKeepsNewerImagesLastAsync);
        Add(cases, "state", "latest image queue cancellation unblocks dequeue", StateTests.LatestImageQueueCancellationUnblocksDequeueAsync);
        Add(cases, "state", "reconnect delays stay within jittered ranges", StateTests.ReconnectDelaysStayWithinJitteredRanges);
        Add(cases, "transport", "one persistent session carries duplex frames", StateTests.OnePersistentSessionCarriesDuplexFramesAsync);
        Add(cases, "transport", "remote EOF reconnects with one replacement session", StateTests.RemoteEofReconnectsWithOneReplacementSessionAsync);
        Add(cases, "transport", "stop cancels connection reader and writer", StateTests.StopCancelsConnectionReaderAndWriterAsync);
        Add(cases, "transport", "disconnect cancels pending session start", StateTests.DisconnectCancelsPendingSessionStartAsync);
        Add(cases, "transport", "authentication failure stops automatic retries", StateTests.AuthenticationFailureStopsAutomaticRetriesAsync);
        Add(cases, "transport", "delayed fatal exit after stdout EOF stops retries", StateTests.DelayedFatalExitAfterStdoutEofStopsRetriesAsync);
        Add(cases, "transport", "Plink start waits for fragmented structured ready", StateTests.PlinkStartWaitsForFragmentedStructuredReadyAsync);
        Add(cases, "transport", "hung helper stays connecting then retries", StateTests.HungHelperStaysConnectingThenRetriesAsync);
        Add(cases, "transport", "fatal exit before ready stops automatic retries", StateTests.FatalExitBeforeReadyStopsAutomaticRetriesAsync);
        Add(cases, "transport", "canceling readiness stops the owned child", StateTests.CancelingReadinessStopsOwnedChildAsync);
        Add(cases, "transport", "skipped incoming write disarms echo suppression", StateTests.SkippedIncomingWriteDisarmsEchoSuppressionAsync);
        Add(cases, "transport", "rejected incoming write disarms echo suppression", StateTests.RejectedIncomingWriteDisarmsEchoSuppressionAsync);
        Add(cases, "transport", "successful incoming write keeps echo suppression", StateTests.SuccessfulIncomingWriteKeepsEchoSuppressionAsync);
        Add(cases, "transport", "transparent incoming write keeps echo suppression", StateTests.TransparentIncomingWriteKeepsEchoSuppressionAsync);
        Add(cases, "transport", "successful write survives logger failure suppression", StateTests.SuccessfulWriteSurvivesLoggerFailureSuppressionAsync);
        Add(cases, "transport", "busy remote write interleaving preserves exact echo token", StateTests.BusyRemoteWriteInterleavingPreservesExactEchoTokenAsync);
        Add(cases, "transport", "runtime log failure does not stop transfer or reconnect", StateTests.RuntimeLogFailureDoesNotStopTransferOrReconnectAsync);
        Add(cases, "state", "stable connection resets reconnect attempt", StateTests.StableConnectionResetsReconnectAttemptAsync);
        Add(cases, "state", "reconnect restarts a completed controller once", StateTests.ReconnectRestartsCompletedControllerOnceAsync);
        Add(cases, "ui", "status states map to distinct tray colors", StateTests.StatusStatesMapToDistinctTrayColors);
        Add(cases, "ui", "tray menu enablement follows bridge state", StateTests.TrayMenuEnablementFollowsBridgeState);
        Add(cases, "ui", "tooltip contains only state and host", StateTests.TooltipContainsOnlyStateAndHost);
        Add(
            cases,
            "ui",
            "connection notification tracks only new connections",
            StateTests.ConnectionNotificationTracksOnlyNewConnections);
        Add(
            cases,
            "ui",
            "connection notification formats Cryo and fallback hosts",
            StateTests.ConnectionNotificationFormatsCryoAndFallbackHosts);
        Add(cases, "ui", "logging degradation uses fixed visible presentation", StateTests.LoggingDegradationUsesFixedVisiblePresentation);
        Add(cases, "ui", "generated status icons have required sizes", StateTests.GeneratedStatusIconsHaveRequiredSizes);
        Add(cases, "ui", "notifications are rate limited by closed reason", StateTests.NotificationsAreRateLimitedByClosedReason);
        Add(cases, "lifecycle", "second per-user mutex does not start controller", StateTests.SecondPerUserMutexDoesNotStartController);
        Add(cases, "lifecycle", "shutdown disposes resources before mutex release", StateTests.ShutdownDisposesResourcesBeforeMutexReleaseAsync);
        Add(cases, "lifecycle", "shutdown continues cleanup after resource failure", StateTests.ShutdownContinuesCleanupAfterResourceFailureAsync);
        Add(cases, "lifecycle", "shutdown marshals cleanup to owner context", StateTests.ShutdownMarshalsCleanupToOwnerContextAsync);
        Add(cases, "lifecycle", "host shutdown runs inline after message loop", StateTests.HostShutdownRunsInlineAfterMessageLoopAsync);
        Add(cases, "lifecycle", "host shutdown takes pending posted cleanup", StateTests.HostShutdownTakesPendingPostedCleanupAsync);
        Add(cases, "lifecycle", "pending controller stop does not require message pump", StateTests.PendingControllerStopDoesNotRequireMessagePumpAsync);
        Add(cases, "configuration", "new settings are unconfigured and network safe", ConfigurationTests.NewSettingsAreUnconfiguredAndNetworkSafe);
        Add(cases, "configuration", "existing settings are loaded and validated", ConfigurationTests.ExistingSettingsAreLoadedAndValidated);
        Add(cases, "configuration", "unconfigured settings cannot build Plink arguments", ConfigurationTests.UnconfiguredSettingsCannotBuildPlinkArguments);
        Add(cases, "configuration", "startup gate blocks unconfigured settings", ConfigurationTests.StartupGateBlocksUnconfiguredSettings);
        Add(cases, "configuration", "startup gate accepts valid configured settings", ConfigurationTests.StartupGateAcceptsValidConfiguredSettings);
        Add(cases, "configuration", "modern SHA-256 host fingerprints are accepted", ConfigurationTests.ModernSha256HostFingerprintsAreAccepted);
        Add(cases, "configuration", "unsafe host fingerprints are rejected", ConfigurationTests.UnsafeHostFingerprintsAreRejected);
        Add(cases, "configuration", "unsafe host and user values are rejected", ConfigurationTests.UnsafeHostAndUserValuesAreRejected);
        Add(cases, "configuration", "unsafe remote paths are rejected", ConfigurationTests.UnsafeRemotePathsAreRejected);
        Add(cases, "configuration", "unsafe display and fingerprint values are rejected", ConfigurationTests.UnsafeDisplayAndFingerprintValuesAreRejected);
        Add(cases, "configuration", "trailing line breaks are rejected", ConfigurationTests.TrailingLineBreaksAreRejected);
        Add(cases, "configuration", "load failures name the setting without its value", ConfigurationTests.LoadFailuresNameTheSettingWithoutItsValue);
        Add(cases, "configuration", "explicit display requires authority", ConfigurationTests.ExplicitDisplayRequiresAuthority);
        Add(cases, "configuration", "Plink arguments use fixed distinct items", ConfigurationTests.PlinkArgumentsUseFixedDistinctItems);
        Add(cases, "configuration", "Plink arguments include validated explicit display", ConfigurationTests.PlinkArgumentsIncludeValidatedExplicitDisplay);
        Add(cases, "configuration", "Plink start info redirects one persistent session", ConfigurationTests.PlinkStartInfoRedirectsOnePersistentSession);
        Add(cases, "configuration", "Plink fatal diagnostics are classified", ConfigurationTests.PlinkFatalDiagnosticsAreClassified);
        Add(cases, "configuration", "Plink launch failure preserves the system error", ConfigurationTests.PlinkLaunchFailurePreservesSystemErrorAsync);
        Add(cases, "logger", "rotation keeps exactly five backups", LoggerTests.RotationKeepsExactlyFiveBackups);
        Add(cases, "logger", "logging API does not accept free-form strings", LoggerTests.LoggingApiDoesNotAcceptFreeFormStrings);
        Add(cases, "logger", "sensitive values are hashed before logging", LoggerTests.SensitiveValuesAreHashedBeforeLogging);
        Add(cases, "logger", "oversized first entry is rejected", LoggerTests.OversizedFirstEntryIsRejected);
        Add(cases, "logger", "entries use ISO-8601 offset timestamps", LoggerTests.EntriesUseIso8601OffsetTimestamps);
        Add(cases, "logger", "TryLog reports degradation and recovery without throwing", LoggerTests.TryLogReportsDegradationAndRecoveryWithoutThrowing);
        Add(cases, "logger", "snapshot recovers a degradation before tray subscription", LoggerTests.SnapshotRecoversDegradationBeforeTraySubscription);
        Add(cases, "logger", "health generations reject out-of-order observer delivery", LoggerTests.HealthGenerationsRejectOutOfOrderObserverDeliveryAsync);
        Add(cases, "logger", "clipboard retry serializes attempt and delay", LoggerTests.ClipboardRetrySerializesAttemptAndDelay);
        Add(cases, "clipboard", "canonical hash matches across different PNG encodings", ClipboardTests.CanonicalHashMatchesAcrossDifferentPngEncodings);
        Add(cases, "clipboard", "canonical hash includes dimensions and BGRA pixels", ClipboardTests.CanonicalHashIncludesDimensionsAndBgraPixels);
        Add(cases, "clipboard", "debouncer coalesces signals and stops after dispose", ClipboardTests.DebouncerCoalescesSignalsAndStopsAfterDisposeAsync);
        Add(cases, "clipboard", "read rejects dimensions before encoding", ClipboardTests.ReadRejectsDimensionsBeforeEncodingAsync);
        Add(cases, "clipboard", "read rejects encoded images above limit", ClipboardTests.ReadRejectsEncodedImagesAboveLimitAsync);
        Add(cases, "clipboard", "read produces a bounded outgoing image on STA", ClipboardTests.ReadProducesBoundedOutgoingImageOnStaAsync);
        Add(cases, "clipboard", "set validates IHDR before changing clipboard", ClipboardTests.SetValidatesIhdrBeforeChangingClipboardAsync);
        Add(cases, "clipboard", "set flattens transparency before changing clipboard", ClipboardTests.SetFlattensTransparencyBeforeChangingClipboardAsync);
        Add(cases, "clipboard", "set retries clipboard busy with exact delays", ClipboardTests.SetRetriesClipboardBusyWithExactDelaysAsync);
        Add(cases, "clipboard", "set reports busy after exact retry exhaustion", ClipboardTests.SetReportsBusyAfterExactRetryExhaustionAsync);
        Add(cases, "clipboard", "write attempt hooks arm and disarm without yielding", ClipboardTests.WriteAttemptHooksArmAndDisarmWithoutYieldingAsync);
        Add(cases, "clipboard", "read failures use closed reasons", ClipboardTests.ReadFailuresUseClosedReasonsAsync);

        foreach (string requestedSuite in args)
        {
            if (!cases.Any(test => string.Equals(test.Suite, requestedSuite, StringComparison.OrdinalIgnoreCase)))
            {
                Console.Error.WriteLine($"Unknown self-test suite: {requestedSuite}");
                return 2;
            }
        }

        List<TestCase> selected = args.Length == 0
            ? cases
            : cases.Where(test => args.Contains(test.Suite, StringComparer.OrdinalIgnoreCase)).ToList();

        int failures = 0;
        foreach (TestCase test in selected)
        {
            try
            {
                await test.Run().ConfigureAwait(false);
                Console.WriteLine($"PASS {test.Suite}: {test.Name}");
            }
            catch (Exception exception)
            {
                failures++;
                Console.Error.WriteLine($"FAIL {test.Suite}: {test.Name}");
                Console.Error.WriteLine($"  {exception.GetType().Name}: {exception.Message}");
            }
        }

        Console.WriteLine($"Self-tests: {selected.Count - failures} passed, {failures} failed, {selected.Count} total.");
        return failures == 0 ? 0 : 1;
    }

    private static void Add(List<TestCase> cases, string suite, string name, Action run)
    {
        cases.Add(new TestCase(suite, name, () =>
        {
            run();
            return Task.CompletedTask;
        }));
    }

    private static void Add(List<TestCase> cases, string suite, string name, Func<Task> run)
    {
        cases.Add(new TestCase(suite, name, run));
    }
}
