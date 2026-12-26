using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace FastXImageBridge.Configuration;

public sealed class BridgeSettings
{
    public const int DefaultMaxImageBytes = 50 * 1024 * 1024;

    private const string ApplicationDirectoryName = "FastXImageBridge";
    private const string SettingsFileName = "settings.json";
    private const string LogFileName = "bridge.log";
    private const string ConfigurationRequiredMessage =
        "FastX Image Bridge is not configured. Complete settings.json and set Configured to true.";

    private static readonly Regex PlinkPathPattern = new(
        @"^[A-Za-z]:\\[A-Za-z0-9 ._()\\-]+\.exe\z",
        RegexOptions.CultureInvariant);

    private static readonly Regex HostPattern = new(
        @"^[A-Za-z0-9](?:[A-Za-z0-9.-]{0,251}[A-Za-z0-9])?\z",
        RegexOptions.CultureInvariant);

    private static readonly Regex UserPattern = new(
        @"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}\z",
        RegexOptions.CultureInvariant);

    private static readonly Regex RsaFingerprintPattern = new(
        @"^ssh-rsa\s+\d{3,5}\s+SHA256:[A-Za-z0-9+/]{43}\z",
        RegexOptions.CultureInvariant);

    private static readonly Regex EcdsaFingerprintPattern = new(
        @"^(?:ecdsa-sha2-nistp256\s+256|ecdsa-sha2-nistp384\s+384|ecdsa-sha2-nistp521\s+521)\s+SHA256:[A-Za-z0-9+/]{43}\z",
        RegexOptions.CultureInvariant);

    private static readonly Regex Ed25519FingerprintPattern = new(
        @"^ssh-ed25519\s+255\s+SHA256:[A-Za-z0-9+/]{43}\z",
        RegexOptions.CultureInvariant);

    private static readonly Regex RemotePathPattern = new(
        @"^/[A-Za-z0-9._/-]+\z",
        RegexOptions.CultureInvariant);

    private static readonly Regex DisplayPattern = new(
        @"^:[0-9]+(?:\.[0-9]+)?\z",
        RegexOptions.CultureInvariant);

    public bool Configured { get; set; }

    public string PlinkPath { get; set; } = @"C:\Program Files\PuTTY\plink.exe";

    public string Host { get; set; } = string.Empty;

    public string User { get; set; } = string.Empty;

    public string HostKeyFingerprint { get; set; } = string.Empty;

    public string RemotePython { get; set; } = string.Empty;

    public string RemoteHelper { get; set; } = string.Empty;

    public bool AutoDiscoverDisplay { get; set; } = true;

    public string RemoteDisplay { get; set; } = string.Empty;

    public string RemoteXauthority { get; set; } = string.Empty;

    [JsonIgnore]
    public int MaxImageBytes => DefaultMaxImageBytes;

    [JsonIgnore]
    public string SettingsPath { get; private set; } = string.Empty;

    [JsonIgnore]
    public string LogPath { get; private set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        ApplicationDirectoryName,
        LogFileName);

    public static BridgeSettings LoadOrCreate(string localAppDataRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(localAppDataRoot);

        string applicationDirectory = Path.Combine(Path.GetFullPath(localAppDataRoot), ApplicationDirectoryName);
        string settingsPath = Path.Combine(applicationDirectory, SettingsFileName);
        string logPath = Path.Combine(applicationDirectory, LogFileName);
        Directory.CreateDirectory(applicationDirectory);

        if (File.Exists(settingsPath))
        {
            BridgeSettings loaded = JsonSerializer.Deserialize<BridgeSettings>(File.ReadAllText(settingsPath))
                ?? throw new InvalidDataException("The settings file did not contain a settings object.");
            loaded.SettingsPath = settingsPath;
            loaded.LogPath = logPath;
            if (loaded.Configured)
            {
                loaded.Validate();
            }

            return loaded;
        }

        var settings = new BridgeSettings
        {
            SettingsPath = settingsPath,
            LogPath = logPath,
        };

        string temporaryPath = Path.Combine(applicationDirectory, $"{SettingsFileName}.{Guid.NewGuid():N}.tmp");
        try
        {
            string json = JsonSerializer.Serialize(
                settings,
                new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(temporaryPath, json);
            File.Move(temporaryPath, settingsPath);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }

        return settings;
    }

    public void Validate()
    {
        if (!Configured)
        {
            throw new InvalidOperationException(ConfigurationRequiredMessage);
        }

        RequireMatch(PlinkPath, PlinkPathPattern, nameof(PlinkPath));
        RequireMatch(Host, HostPattern, nameof(Host));
        if (Host.Contains("..", StringComparison.Ordinal))
        {
            throw Invalid(nameof(Host));
        }

        RequireMatch(User, UserPattern, nameof(User));
        ValidateFingerprint(HostKeyFingerprint);
        RequireMatch(RemotePython, RemotePathPattern, nameof(RemotePython));
        RequireMatch(RemoteHelper, RemotePathPattern, nameof(RemoteHelper));

        ValidateOptionalDisplay(RemoteDisplay);
        ValidateOptionalRemotePath(RemoteXauthority, nameof(RemoteXauthority));

        if (!AutoDiscoverDisplay &&
            (string.IsNullOrEmpty(RemoteDisplay) || string.IsNullOrEmpty(RemoteXauthority)))
        {
            throw new InvalidDataException(
                "RemoteDisplay and RemoteXauthority are required when display auto-discovery is disabled.");
        }
    }

    private static void ValidateFingerprint(string? fingerprint)
    {
        if (fingerprint is null ||
            (!RsaFingerprintPattern.IsMatch(fingerprint) &&
             !EcdsaFingerprintPattern.IsMatch(fingerprint) &&
             !Ed25519FingerprintPattern.IsMatch(fingerprint)))
        {
            throw Invalid(nameof(HostKeyFingerprint));
        }
    }

    private static void ValidateOptionalDisplay(string? display)
    {
        if (string.IsNullOrEmpty(display))
        {
            return;
        }

        RequireMatch(display, DisplayPattern, nameof(RemoteDisplay));
    }

    private static void ValidateOptionalRemotePath(string? path, string propertyName)
    {
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        RequireMatch(path, RemotePathPattern, propertyName);
    }

    private static void RequireMatch(string? value, Regex pattern, string propertyName)
    {
        if (value is null || !pattern.IsMatch(value))
        {
            throw Invalid(propertyName);
        }
    }

    private static InvalidDataException Invalid(string propertyName)
    {
        return new InvalidDataException($"The {propertyName} setting contains an invalid value.");
    }
}
