using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Capataz.Core.Config;
using Capataz.Core.Processes;
using Capataz.Core.Workers;

namespace Capataz.Core.Git;

/// <summary>
/// The <c>environment</c> of <c>.capataz.json</c> for one worktree, so that two of them run their tests at the same time without
/// sharing a port, a database or a cache. In the values, <c>{port}</c> is a free port (<c>{port:name}</c> for more than one),
/// <c>{id}</c> is a name only this folder has, in letters and digits, and <c>{cache}</c> is a folder of its own.
/// Disposing it runs <c>teardownCommand</c> and gives the ports back.
/// </summary>
public sealed partial class WorktreeEnvironment : IAsyncDisposable
{
    /// <summary>Inside the worktree, which is what a confined worker may write to; git does not see it.</summary>
    public const string CacheFolder = ".capataz/cache";

    private static readonly TimeSpan TeardownTimeout = TimeSpan.FromSeconds(60);

    private readonly string _worktree;
    private readonly string? _teardown;
    private readonly IReadOnlyCollection<int> _ports;
    private readonly Func<string, ValueTask>? _onProblem;
    private int _closed;

    private WorktreeEnvironment(
        string worktree, IReadOnlyDictionary<string, string> variables, IReadOnlyCollection<int> ports, string? teardown, Func<string, ValueTask>? onProblem) =>
        (_worktree, Variables, _ports, _teardown, _onProblem) = (worktree, variables, ports, teardown, onProblem);

    public IReadOnlyDictionary<string, string> Variables { get; }

    /// <summary>
    /// Null when the repository asks for none, or when the folder already has its own. Throws <see cref="InvalidDataException"/>
    /// when the configuration sets a variable it may not.
    /// </summary>
    /// <param name="onProblem">Told why the teardown failed, which changes nothing else.</param>
    public static WorktreeEnvironment? Open(string worktree, RepoConfig? config, Func<string, ValueTask>? onProblem = null)
    {
        if (config is null || (config.Environment is not { Count: > 0 } && string.IsNullOrWhiteSpace(config.TeardownCommand)))
            return null;
        var templates = config.Environment ?? new Dictionary<string, string>();
        foreach (var name in templates.Keys)
            if (!ValidName().IsMatch(name) || IsReserved(name))
                throw new InvalidDataException($"{RepoConfig.FileName}: environment may not set '{name}'");

        var ports = new Dictionary<string, int>(StringComparer.Ordinal);
        try
        {
            var variables = templates.ToDictionary(t => t.Key, t => Placeholder().Replace(t.Value ?? "", m => m.Groups["what"].Value switch
            {
                "id" => IdOf(worktree),
                "cache" => Cache(worktree),
                _ => PortOf(m.Groups["name"].Value).ToString(CultureInfo.InvariantCulture),
            }), StringComparer.Ordinal);
            var opened = new WorktreeEnvironment(worktree, variables, ports.Values, config.TeardownCommand, onProblem);
            if (FolderEnvironment.TrySet(worktree, variables))
                return opened;
        }
        catch
        {
            GiveBack(ports.Values);
            throw;
        }
        GiveBack(ports.Values);
        return null;

        int PortOf(string name) => ports.TryGetValue(name, out var port) ? port : ports[name] = LocalPorts.Take();
    }

    /// <summary>What a worker is told: one whose process serves several folders does not have the variables in its shell.</summary>
    public string? Note() => Variables.Count == 0 ? null :
        "## Environment of this working copy\nOther copies of this repository run at the same time. Services and tests you start here must use these "
        + "values, which no other copy has. They are usually set in your shell already; where they are not, set them yourself:\n"
        + string.Join('\n', Variables.Select(v => $"- {v.Key}={v.Value}"));

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
            return;
        string? problem = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(_teardown) && Directory.Exists(_worktree))
            {
                var tail = new Queue<string>();
                var result = await ProcessRunner.RunAsync(Shell.Command(_teardown, _worktree, ToolEnvironment.Clean), line =>
                {
                    tail.Enqueue(line.Text);
                    if (tail.Count > 5)
                        tail.Dequeue();
                    return ValueTask.CompletedTask;
                }, TeardownTimeout, CancellationToken.None).ConfigureAwait(false);
                if (result.TimedOut || result.ExitCode != 0)
                    problem = $"teardownCommand {(result.TimedOut ? "timed out" : $"failed (exit {result.ExitCode})")}: {string.Join(" | ", tail)}";
            }
        }
        catch (Exception ex)
        {
            problem = $"teardownCommand failed: {ex.Message}";
        }
        finally
        {
            FolderEnvironment.Remove(_worktree);
            GiveBack(_ports);
        }
        if (problem is not null && _onProblem is not null)
            await _onProblem(problem).ConfigureAwait(false);
    }

    private static void GiveBack(IEnumerable<int> ports)
    {
        foreach (var port in ports)
            LocalPorts.Give(port);
    }

    /// <summary>The same for the same folder: a slot of the verification pool finds again the database it created.</summary>
    private static string IdOf(string worktree)
    {
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(worktree));
        return "w" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path)))[..10]
            .ToLowerInvariant();
    }

    private static string Cache(string worktree)
    {
        var folder = Path.Combine(Path.GetFullPath(worktree), CacheFolder.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, ".gitignore"), "*\n");
        return folder;
    }

    /// <summary>What decides which account, server or program a worker uses is not for the repository to choose.</summary>
    private static bool IsReserved(string name) =>
        WorkerEnvironment.KnownKeys.Contains(name, StringComparer.OrdinalIgnoreCase)
        || new[] { "PATH", "PATHEXT", "PWD", "HOME", "USERPROFILE", "COMSPEC" }.Contains(name, StringComparer.OrdinalIgnoreCase)
        || new[] { "CAPATAZ", "ANTHROPIC_", "CLAUDE_", "OPENAI_", "CODEX_", "GEMINI_", "GOOGLE_", "OPENROUTER_", "OPENCODE_", "GIT_" }
            .Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase));

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex ValidName();

    [GeneratedRegex(@"\{(?<what>port|id|cache)(?::(?<name>[A-Za-z0-9_-]+))?\}")]
    private static partial Regex Placeholder();
}
