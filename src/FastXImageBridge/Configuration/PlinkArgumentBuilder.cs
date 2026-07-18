namespace FastXImageBridge.Configuration;

public static class PlinkArgumentBuilder
{
    public static IReadOnlyList<string> Build(BridgeSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.Validate();

        var arguments = new List<string>
        {
            "-batch",
            "-T",
            "-hostkey",
            settings.HostKeyFingerprint,
            "-l",
            settings.User,
            settings.Host,
            settings.RemotePython,
            settings.RemoteHelper,
            "--stdio",
        };

        if (!string.IsNullOrEmpty(settings.RemoteDisplay))
        {
            arguments.Add("--display");
            arguments.Add(settings.RemoteDisplay);
        }

        if (!string.IsNullOrEmpty(settings.RemoteXauthority))
        {
            arguments.Add("--xauthority");
            arguments.Add(settings.RemoteXauthority);
        }

        return arguments;
    }
}
