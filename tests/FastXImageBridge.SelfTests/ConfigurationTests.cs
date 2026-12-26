using FastXImageBridge.Configuration;
using FastXImageBridge.Diagnostics;
using FastXImageBridge.Transport;
using System.Text.Json;

namespace FastXImageBridge.SelfTests;

internal static class ConfigurationTests
{
    private const string ConfigurationRequiredMessage =
        "FastX Image Bridge is not configured. Complete settings.json and set Configured to true.";

    internal static void NewSettingsAreUnconfiguredAndNetworkSafe()
    {
        string root = CreateTemporaryDirectory();
        try
        {
            BridgeSettings settings = BridgeSettings.LoadOrCreate(root);
            string settingsPath = Path.Combine(root, "FastXImageBridge", "settings.json");
            string json = File.ReadAllText(settingsPath);

            AssertEx.Equal(false, settings.Configured);
            AssertEx.Equal(@"C:\Program Files\PuTTY\plink.exe", settings.PlinkPath);
            AssertEx.Equal(string.Empty, settings.Host);
            AssertEx.Equal(string.Empty, settings.User);
            AssertEx.Equal(string.Empty, settings.HostKeyFingerprint);
            AssertEx.Equal(string.Empty, settings.RemotePython);
            AssertEx.Equal(string.Empty, settings.RemoteHelper);
            AssertEx.Equal(true, settings.AutoDiscoverDisplay);
            AssertEx.Equal(string.Empty, settings.RemoteDisplay);
            AssertEx.Equal(string.Empty, settings.RemoteXauthority);
            AssertEx.Equal(50 * 1024 * 1024, settings.MaxImageBytes);
            AssertEx.Equal(Path.Combine(root, "FastXImageBridge", "bridge.log"), settings.LogPath);
            AssertEx.Equal(Path.GetFullPath(settingsPath), settings.SettingsPath);
            AssertEx.Equal(true, File.Exists(settingsPath));
            AssertEx.Equal(0, Directory.GetFiles(Path.Combine(root, "FastXImageBridge"), "*.tmp").Length);

            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement rootElement = document.RootElement;
            AssertEx.Equal(false, rootElement.GetProperty("Configured").GetBoolean());
            AssertEx.Equal(string.Empty, rootElement.GetProperty("Host").GetString());
            AssertEx.Equal(string.Empty, rootElement.GetProperty("User").GetString());
            AssertEx.Equal(string.Empty, rootElement.GetProperty("HostKeyFingerprint").GetString());
            AssertEx.Equal(string.Empty, rootElement.GetProperty("RemotePython").GetString());
            AssertEx.Equal(string.Empty, rootElement.GetProperty("RemoteHelper").GetString());
            AssertEx.Equal(false, rootElement.TryGetProperty("SettingsPath", out _));
            AssertEx.Equal(false, rootElement.TryGetProperty("LogPath", out _));
            AssertEx.Equal(true, json.Contains(Environment.NewLine + "  \"Configured\"", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    internal static void ExistingSettingsAreLoadedAndValidated()
    {
        string root = CreateTemporaryDirectory();
        try
        {
            BridgeSettings configured = CreateConfiguredSettings();
            string settingsPath = Path.Combine(root, "FastXImageBridge", "settings.json");
            Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
            File.WriteAllText(
                settingsPath,
                JsonSerializer.Serialize(configured, new JsonSerializerOptions { WriteIndented = true }));

            BridgeSettings loaded = BridgeSettings.LoadOrCreate(root);

            AssertEx.Equal("fastx.example.com", loaded.Host);
            AssertEx.Equal(Path.GetFullPath(settingsPath), loaded.SettingsPath);
            AssertEx.Equal(Path.Combine(root, "FastXImageBridge", "bridge.log"), loaded.LogPath);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    internal static void UnconfiguredSettingsCannotBuildPlinkArguments()
    {
        InvalidOperationException exception = AssertThrows<InvalidOperationException>(
            () => PlinkArgumentBuilder.Build(new BridgeSettings()));

        AssertEx.Equal(ConfigurationRequiredMessage, exception.Message);
    }

    internal static void StartupGateBlocksUnconfiguredSettings()
    {
        StartupConfigurationAction action = StartupConfigurationGate.Evaluate(new BridgeSettings());

        AssertEx.Equal(StartupConfigurationAction.ShowConfigurationRequiredAndExit, action);
    }

    internal static void StartupGateAcceptsValidConfiguredSettings()
    {
        StartupConfigurationAction action = StartupConfigurationGate.Evaluate(CreateConfiguredSettings());

        AssertEx.Equal(StartupConfigurationAction.StartBridge, action);
    }

    internal static void ModernSha256HostFingerprintsAreAccepted()
    {
        string[] fingerprints =
        [
            "ssh-rsa 3072 SHA256:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA",
            "ecdsa-sha2-nistp256 256 SHA256:BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB",
            "ecdsa-sha2-nistp384 384 SHA256:CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC",
            "ecdsa-sha2-nistp521 521 SHA256:DDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDD",
            "ssh-ed25519 255 SHA256:EEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEE",
        ];

        foreach (string fingerprint in fingerprints)
        {
            BridgeSettings settings = CreateConfiguredSettings();
            settings.HostKeyFingerprint = fingerprint;
            settings.Validate();
        }
    }

    internal static void UnsafeHostFingerprintsAreRejected()
    {
        AssertValidationFails(settings => settings.HostKeyFingerprint = "ssh-ed25519 255 SHA256:too-short");
        AssertValidationFails(settings => settings.HostKeyFingerprint = "ssh-ed25519 255 SHA256:AAAAAAAAAAAAAAAA;command");
        AssertValidationFails(settings => settings.HostKeyFingerprint = "ssh-ed25519 255 AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA");
        AssertValidationFails(settings => settings.HostKeyFingerprint = "ssh-ed25519 255 SHA256:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=");
        AssertValidationFails(settings => settings.HostKeyFingerprint = "ssh-dss 1024 SHA256:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA");
        AssertValidationFails(settings => settings.HostKeyFingerprint = " ssh-rsa 3072 SHA256:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA");
        AssertValidationFails(settings => settings.HostKeyFingerprint = "ssh-rsa 3072 SHA256:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA ");
    }

    internal static void UnsafeHostAndUserValuesAreRejected()
    {
        AssertValidationFails(settings => settings.Host = "host name");
        AssertValidationFails(settings => settings.Host = "host;command");
        AssertValidationFails(settings => settings.User = "user name");
        AssertValidationFails(settings => settings.User = "user$(command)");
    }

    internal static void UnsafeRemotePathsAreRejected()
    {
        AssertValidationFails(settings => settings.RemotePython = "/safe/python --version");
        AssertValidationFails(settings => settings.RemoteHelper = "/safe/helper;command");
        AssertValidationFails(settings => settings.RemotePython = "relative/python");
        AssertValidationFails(settings => settings.RemoteXauthority = "/safe/authority|command");
    }

    internal static void UnsafeDisplayAndFingerprintValuesAreRejected()
    {
        AssertValidationFails(settings => settings.HostKeyFingerprint = "ssh-rsa 3072 SHA256:bad;command");
        AssertValidationFails(settings => settings.RemoteDisplay = ":103 --help");
        AssertValidationFails(settings => settings.RemoteDisplay = ":103;command");
    }

    internal static void TrailingLineBreaksAreRejected()
    {
        AssertValidationFails(settings => settings.PlinkPath += "\n");
        AssertValidationFails(settings => settings.Host += "\n");
        AssertValidationFails(settings => settings.User += "\n");
        AssertValidationFails(settings => settings.RemotePython += "\n");
        AssertValidationFails(settings => settings.RemoteHelper += "\n");
        AssertValidationFails(settings => settings.RemoteDisplay = ":103\n");
        AssertValidationFails(settings => settings.RemoteXauthority = "/tmp/fastx-authority\n");
    }

    internal static void LoadFailuresNameTheSettingWithoutItsValue()
    {
        BridgeSettings settings = CreateConfiguredSettings();
        settings.Host = "host;command";
        string? invalid = StartupConfigurationGate.DescribeLoadFailure(
            AssertThrows<InvalidDataException>(settings.Validate));
        string? malformed = StartupConfigurationGate.DescribeLoadFailure(
            AssertThrows<JsonException>(() => JsonSerializer.Deserialize<BridgeSettings>("{\n  \"Host\": oops\n}")));

        AssertEx.Equal("The Host setting contains an invalid value.", invalid);
        AssertEx.Equal("settings.json could not be parsed near line 2.", malformed);
        AssertEx.Null(StartupConfigurationGate.DescribeLoadFailure(new IOException("not a settings problem")));
    }

    internal static void ExplicitDisplayRequiresAuthority()
    {
        BridgeSettings settings = CreateConfiguredSettings();
        settings.AutoDiscoverDisplay = false;
        settings.RemoteDisplay = ":103";
        settings.RemoteXauthority = string.Empty;

        AssertThrows<InvalidDataException>(settings.Validate);
    }

    internal static void PlinkArgumentsUseFixedDistinctItems()
    {
        BridgeSettings settings = CreateConfiguredSettings();
        string[] expected =
        [
            "-batch", "-T", "-hostkey",
            "ssh-ed25519 255 SHA256:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA",
            "-l", "bridge-user", "fastx.example.com",
            "/usr/bin/python3",
            "/usr/local/bin/x11-image-bridge", "--stdio",
        ];

        IReadOnlyList<string> actual = PlinkArgumentBuilder.Build(settings);

        if (!expected.SequenceEqual(actual, StringComparer.Ordinal))
        {
            throw new InvalidOperationException(
                $"Expected [{string.Join(", ", expected)}] but found [{string.Join(", ", actual)}].");
        }
    }

    internal static void PlinkArgumentsIncludeValidatedExplicitDisplay()
    {
        BridgeSettings settings = CreateConfiguredSettings();
        settings.AutoDiscoverDisplay = false;
        settings.RemoteDisplay = ":103";
        settings.RemoteXauthority = "/tmp/fastx-authority";

        IReadOnlyList<string> actual = PlinkArgumentBuilder.Build(settings);

        AssertEx.Equal("--display", actual[^4]);
        AssertEx.Equal(":103", actual[^3]);
        AssertEx.Equal("--xauthority", actual[^2]);
        AssertEx.Equal(settings.RemoteXauthority, actual[^1]);
    }

    internal static void PlinkStartInfoRedirectsOnePersistentSession()
    {
        BridgeSettings settings = CreateConfiguredSettings();

        System.Diagnostics.ProcessStartInfo startInfo = PlinkSession.CreateStartInfo(settings);

        AssertEx.Equal(settings.PlinkPath, startInfo.FileName);
        AssertEx.Equal(false, startInfo.UseShellExecute);
        AssertEx.Equal(true, startInfo.CreateNoWindow);
        AssertEx.Equal(true, startInfo.RedirectStandardInput);
        AssertEx.Equal(true, startInfo.RedirectStandardOutput);
        AssertEx.Equal(true, startInfo.RedirectStandardError);
        AssertEx.Equal(PlinkArgumentBuilder.Build(settings).Count, startInfo.ArgumentList.Count);
        for (int index = 0; index < startInfo.ArgumentList.Count; index++)
        {
            AssertEx.Equal(PlinkArgumentBuilder.Build(settings)[index], startInfo.ArgumentList[index]);
        }
    }

    internal static void PlinkFatalDiagnosticsAreClassified()
    {
        AssertEx.Equal(
            TransportFailureKind.Authentication,
            PlinkSession.ClassifyFatalFailure("FATAL ERROR: No supported authentication methods available"));
        AssertEx.Equal(
            TransportFailureKind.HostKey,
            PlinkSession.ClassifyFatalFailure("WARNING - POTENTIAL SECURITY BREACH! The host key does not match"));
        AssertEx.Equal(
            TransportFailureKind.HostKey,
            PlinkSession.ClassifyFatalFailure("FATAL ERROR: Host key not in manually configured list"));
        AssertEx.Equal(
            TransportFailureKind.HostKey,
            PlinkSession.ClassifyFatalFailure("FATAL ERROR: Host key did not appear in manually configured list"));
        AssertEx.Null(PlinkSession.ClassifyFatalFailure("Remote authentication agent forwarding is enabled"));
        AssertEx.Null(PlinkSession.ClassifyFatalFailure("Remote helper exited after display disappeared"));
    }

    internal static async Task PlinkLaunchFailurePreservesSystemErrorAsync()
    {
        string root = CreateTemporaryDirectory();
        try
        {
            BridgeSettings settings = CreateConfiguredSettings();
            settings.PlinkPath = @"C:\FastXImageBridge-tests\missing-plink.exe";
            using var logger = new RollingFileLogger(Path.Combine(root, "bridge.log"));

            await AssertEx.ThrowsAsync<System.ComponentModel.Win32Exception>(
                () => PlinkSession.StartAsync(settings, logger, CancellationToken.None));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static void AssertValidationFails(Action<BridgeSettings> mutate)
    {
        BridgeSettings settings = CreateConfiguredSettings();
        mutate(settings);
        AssertThrows<InvalidDataException>(settings.Validate);
    }

    private static BridgeSettings CreateConfiguredSettings()
    {
        return new BridgeSettings
        {
            Configured = true,
            Host = "fastx.example.com",
            User = "bridge-user",
            HostKeyFingerprint = "ssh-ed25519 255 SHA256:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA",
            RemotePython = "/usr/bin/python3",
            RemoteHelper = "/usr/local/bin/x11-image-bridge",
        };
    }

    private static TException AssertThrows<TException>(Action action)
        where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException exception)
        {
            return exception;
        }

        throw new InvalidOperationException($"Expected {typeof(TException).Name} but no exception was thrown.");
    }

    private static string CreateTemporaryDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), $"FastXImageBridge-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }
}
