using System.Text;
using System.Text.Json;
using Capataz.Core.Processes;

namespace Capataz.Core.Workers;

/// <summary>What `claude auth status` says about the login; the account's e-mail and organization are not kept.</summary>
public sealed record ClaudeAuthStatus(bool LoggedIn, string? Method, string? Plan);

/// <summary>Reads `claude auth status --json`.</summary>
public static class ClaudeAuth
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Only <c>loggedIn</c>, <c>authMethod</c> and <c>subscriptionType</c> are read. Null when the output is not that JSON.
    /// </summary>
    public static ClaudeAuthStatus? Parse(string output)
    {
        var start = output.IndexOf('{');
        var end = output.LastIndexOf('}');
        if (start < 0 || end <= start) return null;
        try
        {
            using var doc = JsonDocument.Parse(output[start..(end + 1)]);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("loggedIn", out var logged)
                || logged.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return null;
            return new ClaudeAuthStatus(logged.ValueKind == JsonValueKind.True, Text(root, "authMethod"), Text(root, "subscriptionType"));
        }
        catch (JsonException)
        {
            return null;
        }

        static string? Text(JsonElement el, string name) =>
            el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString())
                ? v.GetString()!.Trim()
                : null;
    }

    /// <summary>
    /// Runs the command with the environment Capataz gives claude; null when it could not be run, took too long or its
    /// answer cannot be read.
    /// </summary>
    public static async Task<bool?> IsLoggedInAsync(string executable, string workingDirectory, CancellationToken ct)
    {
        try
        {
            if (ExecutableResolver.Resolve(executable) is not { } exe)
                return null;
            Directory.CreateDirectory(workingDirectory);
            var spec = new ProcessSpec
            {
                FileName = exe,
                Arguments = ["auth", "status", "--json"],
                WorkingDirectory = workingDirectory,
                StandardInput = "",
                Environment = ClaudeEnvironment.Overrides(),
            };
            var stdout = new StringBuilder();
            var result = await ProcessRunner.RunAsync(
                spec,
                line =>
                {
                    if (line.Stream == OutputStream.StdOut) stdout.AppendLine(line.Text);
                    return ValueTask.CompletedTask;
                },
                Timeout,
                ct).ConfigureAwait(false);
            return result.TimedOut ? null : Parse(stdout.ToString())?.LoggedIn;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return null;
        }
    }
}
