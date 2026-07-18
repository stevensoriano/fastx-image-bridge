namespace FastXImageBridge.Configuration;

internal enum StartupConfigurationAction
{
    StartBridge,
    ShowConfigurationRequiredAndExit,
}

internal static class StartupConfigurationGate
{
    internal static StartupConfigurationAction Evaluate(BridgeSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return settings.Configured
            ? StartupConfigurationAction.StartBridge
            : StartupConfigurationAction.ShowConfigurationRequiredAndExit;
    }
}
