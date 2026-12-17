using System.Runtime.CompilerServices;

namespace Capataz.Tests.Support;

/// <summary>
/// The tests create bare repositories and run git inside them. An environment with
/// <c>safe.bareRepository=explicit</c> (agent sandboxes set it) would fail them for a reason unrelated to the code.
/// </summary>
internal static class HermeticGitConfig
{
    [ModuleInitializer]
    internal static void Initialize()
    {
        // Read by `capataz mcp` as the origin of a job: a run from inside Claude Code would otherwise leak its session.
        Environment.SetEnvironmentVariable("CLAUDE_CODE_SESSION_ID", null);
        Environment.SetEnvironmentVariable("GIT_CONFIG_PARAMETERS", null);
        Environment.SetEnvironmentVariable("GIT_CONFIG_COUNT", "1");
        Environment.SetEnvironmentVariable("GIT_CONFIG_KEY_0", "safe.bareRepository");
        Environment.SetEnvironmentVariable("GIT_CONFIG_VALUE_0", "all");
    }
}
