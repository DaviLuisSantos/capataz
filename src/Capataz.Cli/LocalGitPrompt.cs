using Capataz.Client.I18n;
using Capataz.Core.Api;
using Capataz.Core.Git;
using Capataz.Core.Jobs;

namespace Capataz.Cli;

/// <summary>A request that is a commit or push of the checkout: shows what would be done, asks, and does it.</summary>
public static class LocalGitPrompt
{
    /// <returns>The exit code; null when the text is not about local Git and goes on as a job.</returns>
    public static async Task<int?> TryAsync(
        CapatazClient client, string folder, string prompt, bool confirmed, Func<Task<string?>> readLine,
        TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        // The server reads the text with this same rule: asking it is only worth it when there is something to do.
        if (LocalGitIntent.Refusal(prompt) is null)
            return null;

        var root = await new GitClient().RunAsync(folder, ["rev-parse", "--show-toplevel"], ct).ConfigureAwait(false);
        var request = new LocalGitRequest(root.Success ? Path.GetFullPath(root.StdOut.Trim()) : folder, prompt);
        var preview = await client.LocalGitAsync(request, ct).ConfigureAwait(false);
        if (!preview.Matched)
            return null;
        if (preview.Blocked is { } blocked)
            return Refuse(blocked, stderr);
        if (preview.Confirmation is null)
        {
            stdout.WriteLine(Text("nothing"));
            return 0;
        }

        var commits = preview.Files.Length > 0;
        stdout.WriteLine(Text(!commits ? "push" : preview.Staged ? "commitStaged" : preview.Chosen ? "commitFiles" : "commitAll", ("branch", preview.Branch), ("path", request.RepoPath)));
        foreach (var file in preview.Files)
            stdout.WriteLine($"  {file}");
        if (preview.Message is not null)
        {
            stdout.WriteLine(Text(preview.Suggested ? "suggested" : "message"));
            foreach (var line in preview.Message.ReplaceLineEndings("\n").Split('\n'))
                stdout.WriteLine($"  {line}".TrimEnd());
        }
        if (preview.Remote is not null)
        {
            stdout.WriteLine(Text("sends", ("remote", preview.Remote)));
            foreach (var commit in preview.Commits)
                stdout.WriteLine($"  {commit}");
        }
        if (!confirmed)
        {
            stdout.Write(Text("confirm"));
            stdout.Flush();
            if ((await readLine().ConfigureAwait(false))?.Trim().ToLowerInvariant() is not ("s" or "sim" or "y" or "yes"))
            {
                stdout.WriteLine(Text("cancelled"));
                return 1;
            }
        }

        var done = await client.LocalGitAsync(request with { Confirmation = preview.Confirmation }, ct).ConfigureAwait(false);
        if (done.Blocked is { } refused)
            return Refuse(refused, stderr);
        if (done.Commit is not null)
            stdout.WriteLine(Text("committed", ("commit", done.Commit)));
        if (done.Pushed)
            stdout.WriteLine(Text("pushed", ("remote", done.Remote)));
        if (done.Partial is null)
            return 0;
        stderr.WriteLine(Text("partial", ("message", done.Partial)));
        return 1;
    }

    private static int Refuse(LocalGitBlocked blocked, TextWriter stderr)
    {
        var key = "cli-run.localGit.blocked." + blocked.Code;
        var text = Texts.T(key, ("detail", blocked.Detail));
        stderr.WriteLine(text == key ? blocked.Message : text);
        return 1;
    }

    private static string Text(string name, params (string Name, object? Value)[] args) => Texts.T("cli-run.localGit." + name, args);
}
