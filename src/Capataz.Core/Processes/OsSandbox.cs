using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Capataz.Core.Processes;

/// <summary>What one sandboxed process may do; built from <see cref="SandboxOptions"/> by <see cref="OsSandbox.Policy"/>.</summary>
public sealed record SandboxPolicy
{
    /// <summary>Folders the process may write to besides its worktree; <c>~</c> is the home folder.</summary>
    public IReadOnlyList<string> WritablePaths { get; init; } = [];

    /// <summary>Folders the process may not read; <c>~</c> is the home folder.</summary>
    public IReadOnlyList<string> HiddenPaths { get; init; } = [];

    /// <summary>A read-only run: the worktree cannot be written either.</summary>
    public bool ReadOnly { get; init; }

    /// <summary>Whether the process reaches the network; only Linux can cut it.</summary>
    public bool Network { get; init; } = true;

    /// <summary>Files and folders outside the worktree the process must see, read only, even under /tmp.</summary>
    public IReadOnlyList<string> ReadablePaths { get; init; } = [];

    /// <summary>Secret variables the process still inherits, because it needs them.</summary>
    public IReadOnlyList<string> KeepVariables { get; init; } = [];
}

/// <summary>
/// The restriction each operating system offers for a worker process. Linux: the command runs under <c>bwrap</c>, which
/// confines writes to the worktree. Windows: no file restriction, only a <see cref="WindowsJob"/> that takes the process
/// tree down. Both lose the generic secret variables. Elsewhere there is no support, and the run fails.
/// </summary>
public static class OsSandbox
{
    /// <summary>True when the configuration asks for any restriction.</summary>
    public static bool IsOn(SandboxOptions? options) =>
        options?.Mode?.Trim() is { Length: > 0 } mode && !mode.Equals("off", StringComparison.OrdinalIgnoreCase);

    /// <summary>The policy of the configured mode; null when it is off. An unknown mode fails: it never runs open.</summary>
    public static SandboxPolicy? Policy(SandboxOptions? options)
    {
        if (options is null || !IsOn(options))
            return null;
        if (!options.Mode.Trim().Equals("os", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Sandbox:Mode '{options.Mode}' is unknown; use 'off' or 'os'.");
        return new SandboxPolicy
        {
            WritablePaths = [.. options.WritablePaths],
            HiddenPaths = [.. options.HiddenPaths],
            KeepVariables = [.. options.KeepVariables],
            Network = options.Network,
        };
    }

    private static OSPlatform CurrentPlatform =>
        OperatingSystem.IsWindows() ? OSPlatform.Windows : OperatingSystem.IsLinux() ? OSPlatform.Linux : OSPlatform.OSX;

    /// <summary>The command that runs <paramref name="executable"/> under the policy, confined to the worktree.</summary>
    public static (string FileName, IReadOnlyList<string> Arguments) Command(
        SandboxPolicy policy, string executable, IReadOnlyList<string> arguments, string worktree,
        OSPlatform? platform = null, Func<string, string?>? findExecutable = null)
    {
        var os = platform ?? CurrentPlatform;
        if (os == OSPlatform.Windows)
        {
            return policy.Network
                ? (executable, arguments)
                : throw new InvalidOperationException("Sandbox:Network off is only supported on Linux; turn it on.");
        }
        if (os != OSPlatform.Linux)
            throw new InvalidOperationException("Sandbox:Mode 'os' is not supported on this system; set it to 'off'.");

        findExecutable ??= ExecutableResolver.Resolve;
        var bwrap = findExecutable("bwrap")
            ?? throw new InvalidOperationException(
                "Sandbox:Mode is 'os' but 'bwrap' (bubblewrap) was not found on PATH; install it or set the mode to 'off'.");
        var home = System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile);
        return (bwrap, BubblewrapArguments(policy, worktree, executable, arguments, home));
    }

    /// <summary>The <c>bwrap</c> arguments; later mounts cover earlier ones, so the order matters.</summary>
    public static List<string> BubblewrapArguments(
        SandboxPolicy policy, string worktree, string executable, IReadOnlyList<string> arguments, string home,
        Func<string, bool>? isDirectory = null, Func<string, bool>? isFile = null)
    {
        isDirectory ??= Directory.Exists;
        isFile ??= File.Exists;
        string Expand(string path) =>
            path == "~" ? home
            : path.StartsWith("~/", StringComparison.Ordinal) ? home.TrimEnd('/') + path[1..]
            : path;

        // With processes of its own, what the command leaves running dies with it, also a child that left its session.
        List<string> result =
        [
            "--die-with-parent", "--unshare-pid", "--ro-bind", "/", "/", "--dev", "/dev", "--proc", "/proc", "--tmpfs", "/tmp",
            policy.ReadOnly ? "--ro-bind" : "--bind", worktree, worktree,
        ];
        if (!policy.Network)
            result.Insert(2, "--unshare-net");
        foreach (var path in policy.WritablePaths.Where(p => !string.IsNullOrWhiteSpace(p)).Select(Expand))
            result.AddRange(["--bind-try", path, path]);
        foreach (var path in policy.HiddenPaths.Where(p => !string.IsNullOrWhiteSpace(p)).Select(Expand))
        {
            if (isDirectory(path))
                result.AddRange(["--tmpfs", path]);
            else if (isFile(path))
                result.AddRange(["--ro-bind", "/dev/null", path]);
        }
        foreach (var path in policy.ReadablePaths)
        {
            if (isFile(path) || isDirectory(path))
                result.AddRange(["--ro-bind", path, path]);
        }
        result.AddRange(["--chdir", worktree, "--", executable, .. arguments]);
        return result;
    }

    /// <summary>The generic secret variables among <paramref name="names"/> that are not in <paramref name="keep"/>.</summary>
    public static List<string> SecretVariables(IEnumerable<string> names, IEnumerable<string>? keep = null)
    {
        var kept = new HashSet<string>(keep ?? [], StringComparer.OrdinalIgnoreCase);
        return names.Where(name => IsSecret(name) && !kept.Contains(name)).ToList();
    }

    private static readonly string[] SecretPrefixes = ["AWS_", "AZURE_"];

    private static readonly string[] SecretSuffixes =
        ["_TOKEN", "_SECRET", "_PASSWORD", "_API_KEY", "_APIKEY", "_SECRET_KEY", "_ACCESS_KEY", "_PRIVATE_KEY", "_CREDENTIALS"];

    // The sign-in of a worker, made for it alone.
    private const string CopilotToken = "COPILOT_GITHUB_TOKEN";

    private static bool IsSecret(string name)
    {
        const StringComparison any = StringComparison.OrdinalIgnoreCase;
        return !name.Equals(CopilotToken, any)
            && (SecretPrefixes.Any(p => name.StartsWith(p, any)) || SecretSuffixes.Any(s => name.EndsWith(s, any)));
    }

    /// <summary>Drops the inherited secrets; call it before the variables set on purpose are applied.</summary>
    internal static void RemoveSecrets(ProcessStartInfo psi, SandboxPolicy policy)
    {
        foreach (var name in SecretVariables(psi.Environment.Keys, policy.KeepVariables))
            psi.Environment.Remove(name);
    }
}
