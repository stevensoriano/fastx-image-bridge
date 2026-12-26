using System.Text.Json;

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

    internal static string? DescribeLoadFailure(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception switch
        {
            InvalidDataException => exception.Message,
            JsonException { LineNumber: long line } => $"settings.json could not be parsed near line {line + 1}.",
            JsonException => "settings.json could not be parsed.",
            _ => null,
        };
    }
}
