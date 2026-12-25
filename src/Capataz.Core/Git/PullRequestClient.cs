using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Capataz.Core.Processes;

namespace Capataz.Core.Git;

/// <summary>What `gh pr create` answered: <paramref name="Error"/> is null when the pull request was opened.</summary>
public sealed record PrCreated(int? Number, string? Url, string? Error);

/// <param name="Bucket">As `gh pr checks` groups it: pass, fail, pending, skipping or cancel.</param>
public sealed record PrCheck(string Name, string Bucket, string? Link);

/// <param name="State">OPEN, CLOSED or MERGED.</param>
public sealed record PrStatus(string State, string? HeadRefOid, IReadOnlyList<PrCheck> Checks)
{
    public bool IsOpen => State == "OPEN";
}

/// <summary>A review thread not resolved yet. Author, association and body are those of the comment that opened it.</summary>
public sealed record PrThread(string Id, string Path, int? Line, string Author, string AuthorAssociation, string Body,
    string LastCommentId);

public sealed record PrIssue(int Number, string Title, string Body, string? Url, string Author);

/// <summary>
/// Pull requests and issues through the <c>gh</c> CLI, run in the repository. A failure of gh, also a missing one, is part
/// of the result (an error or null), never an exception.
/// </summary>
public sealed partial class PullRequestClient(ICommandRunner runner)
{
    private const int PendingExitCode = 8;
    private const int MaxThreadPages = 20;
    private const int MaxLogChars = 8000;
    private const int MaxIssues = 50;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);

    private const string ThreadsQuery = """
        query($owner: String!, $name: String!, $number: Int!, $cursor: String) {
          repository(owner: $owner, name: $name) {
            pullRequest(number: $number) {
              reviewThreads(first: 50, after: $cursor) {
                pageInfo { hasNextPage endCursor }
                nodes {
                  id isResolved path line
                  first: comments(first: 1) { nodes { id body authorAssociation author { login } } }
                  last: comments(last: 1) { nodes { id } }
                }
              }
            }
          }
        }
        """;

    [GeneratedRegex(@"https?://\S+/pull/(\d+)")]
    private static partial Regex PullUrl();

    [GeneratedRegex(@"/actions/runs/(\d+)")]
    private static partial Regex RunLink();

    public async Task<PrCreated> CreateAsync(string repo, string head, string? @base, string title, string body, bool draft,
        CancellationToken ct)
    {
        var bodyFile = Path.Combine(Path.GetTempPath(), $"capataz-pr-{Guid.NewGuid():N}.md");
        try
        {
            await File.WriteAllTextAsync(bodyFile, body, new UTF8Encoding(false), ct).ConfigureAwait(false);
            List<string> args = ["pr", "create", "--head", head, "--title", title, "--body-file", bodyFile];
            if (!string.IsNullOrWhiteSpace(@base))
                args.AddRange(["--base", @base]);
            if (draft)
                args.Add("--draft");

            var result = await RunAsync(repo, args, ct).ConfigureAwait(false);
            if (result.ExitCode != 0 || result.TimedOut)
                return new PrCreated(null, null, Why(result));
            return PullUrl().Matches(result.StdOut).LastOrDefault() is { } url
                ? new PrCreated(int.Parse(url.Groups[1].Value), url.Value, null)
                : new PrCreated(null, null, "gh did not say which pull request it created.");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new PrCreated(null, null, e.Message);
        }
        finally
        {
            try
            {
                File.Delete(bodyFile);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // A temporary file left behind does not change the answer.
            }
        }
    }

    /// <summary>State, head commit and checks of a pull request; null when gh could not tell.</summary>
    public async Task<PrStatus?> StatusAsync(string repo, int number, CancellationToken ct)
    {
        var view = await RunAsync(repo, ["pr", "view", number.ToString(), "--json", "state,headRefOid"], ct).ConfigureAwait(false);
        if (view.ExitCode != 0 || view.TimedOut || Parse(view.StdOut, ReadView) is not { } head)
            return null;

        // gh exits with 1 for a failed check and 8 for a pending one, and still writes the list.
        var checks = await RunAsync(repo, ["pr", "checks", number.ToString(), "--json", "name,bucket,link"], ct).ConfigureAwait(false);
        if (checks.TimedOut)
            return null;
        if (Parse(checks.StdOut, ReadChecks) is { } list)
            return new PrStatus(head.State, head.Head, list);
        if (checks.ExitCode == PendingExitCode)
            return new PrStatus(head.State, head.Head, [new PrCheck("checks", "pending", null)]);
        return checks.StdErr.Contains("no checks reported", StringComparison.OrdinalIgnoreCase)
            ? new PrStatus(head.State, head.Head, [])
            : null;
    }

    /// <summary>The review threads not resolved yet; null when any page could not be read.</summary>
    public async Task<IReadOnlyList<PrThread>?> ThreadsAsync(string repo, int number, CancellationToken ct)
    {
        var threads = new List<PrThread>();
        string? cursor = null;
        for (var page = 0; page < MaxThreadPages; page++)
        {
            // gh fills {owner} and {repo} from the repository of the directory.
            List<string> args = ["api", "graphql", "-F", "owner={owner}", "-F", "name={repo}", "-F", $"number={number}",
                "-f", $"query={ThreadsQuery}"];
            if (cursor is not null)
                args.AddRange(["-f", $"cursor={cursor}"]);

            var result = await RunAsync(repo, args, ct).ConfigureAwait(false);
            if (result.ExitCode != 0 || result.TimedOut || Parse(result.StdOut, root => ReadThreads(root, threads)) is not { } next)
                return null;
            if (next.Cursor is null)
                break;
            cursor = next.Cursor;
        }
        return threads;
    }

    /// <summary>The end of the log of the failed steps of a GitHub Actions run; null for another kind of check.</summary>
    public async Task<string?> FailedLogAsync(string repo, string? checkLink, CancellationToken ct)
    {
        if (RunLink().Match(checkLink ?? "") is not { Success: true } run)
            return null;
        var result = await RunAsync(repo, ["run", "view", run.Groups[1].Value, "--log-failed"], ct).ConfigureAwait(false);
        if (result.ExitCode != 0 || result.TimedOut)
            return null;
        var log = result.StdOut.TrimEnd();
        return log.Length <= MaxLogChars ? log : "[... log cut]\n" + log[^MaxLogChars..];
    }

    /// <summary>The open issues with a label; null when gh could not list them.</summary>
    public async Task<IReadOnlyList<PrIssue>?> IssuesAsync(string repo, string label, CancellationToken ct)
    {
        var result = await RunAsync(repo, ["issue", "list", "--label", label, "--state", "open", "--limit", MaxIssues.ToString(),
            "--json", "number,title,body,url,author"], ct).ConfigureAwait(false);
        return result.ExitCode != 0 || result.TimedOut ? null : Parse(result.StdOut, ReadIssues);
    }

    private async Task<CommandResult> RunAsync(string repo, IReadOnlyList<string> arguments, CancellationToken ct)
    {
        try
        {
            var result = await runner.RunAsync("gh", arguments, repo, Limit, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return result;
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            return new CommandResult(-1, false, false, TimeSpan.Zero, "", $"gh could not be run: {e.Message}");
        }
    }

    private static string Why(CommandResult result) =>
        result.TimedOut ? "gh timed out."
        : result.StdErr.Trim() is { Length: > 0 } error ? error
        : $"gh exited with code {result.ExitCode}.";

    // Null for text that is not the JSON expected.
    private static T? Parse<T>(string json, Func<JsonElement, T?> read) where T : class
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return read(doc.RootElement);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            return null;
        }
    }

    private sealed record HeadInfo(string State, string? Head);

    private static HeadInfo ReadView(JsonElement root) =>
        new(root.GetProperty("state").GetString() ?? "", Text(root, "headRefOid") is { Length: > 0 } oid ? oid : null);

    private static IReadOnlyList<PrCheck> ReadChecks(JsonElement root) =>
        [.. root.EnumerateArray().Select(c => new PrCheck(Text(c, "name"), Text(c, "bucket"),
            Text(c, "link") is { Length: > 0 } link ? link : null))];

    private sealed record NextPage(string? Cursor);

    private static NextPage ReadThreads(JsonElement root, List<PrThread> into)
    {
        var threads = root.GetProperty("data").GetProperty("repository").GetProperty("pullRequest").GetProperty("reviewThreads");
        foreach (var thread in threads.GetProperty("nodes").EnumerateArray())
        {
            if (thread.GetProperty("isResolved").GetBoolean())
                continue;
            var first = thread.GetProperty("first").GetProperty("nodes").EnumerateArray().FirstOrDefault();
            if (first.ValueKind != JsonValueKind.Object)
                continue;
            var last = thread.GetProperty("last").GetProperty("nodes").EnumerateArray().FirstOrDefault();
            into.Add(new PrThread(
                Text(thread, "id"),
                Text(thread, "path"),
                thread.TryGetProperty("line", out var line) && line.ValueKind == JsonValueKind.Number ? line.GetInt32() : null,
                Login(first),
                Text(first, "authorAssociation"),
                Text(first, "body"),
                last.ValueKind == JsonValueKind.Object ? Text(last, "id") : Text(first, "id")));
        }

        var page = threads.GetProperty("pageInfo");
        return new NextPage(page.GetProperty("hasNextPage").GetBoolean() ? page.GetProperty("endCursor").GetString() : null);
    }

    private static IReadOnlyList<PrIssue> ReadIssues(JsonElement root) =>
        [.. root.EnumerateArray().Select(i => new PrIssue(i.GetProperty("number").GetInt32(), Text(i, "title"), Text(i, "body"),
            Text(i, "url") is { Length: > 0 } url ? url : null, Login(i)))];

    // A deleted account comes as a null author.
    private static string Login(JsonElement element) =>
        element.TryGetProperty("author", out var author) && author.ValueKind == JsonValueKind.Object ? Text(author, "login") : "";

    private static string Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
}
