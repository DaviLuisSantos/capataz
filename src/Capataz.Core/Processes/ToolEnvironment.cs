namespace Capataz.Core.Processes;

/// <summary>Environment for tool commands (setup, verify, fix): a null value removes the variable.</summary>
public static class ToolEnvironment
{
    public static IReadOnlyDictionary<string, string?> Clean { get; } = new Dictionary<string, string?>
    {
        // Persistent MSBuild nodes outlive the command and keep our output pipes open.
        ["MSBUILDDISABLENODEREUSE"] = "1",
        ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
        // An inherited NODE_ENV=production makes installs skip devDependencies.
        ["NODE_ENV"] = null,
    };
}
