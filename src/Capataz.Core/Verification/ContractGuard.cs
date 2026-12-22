using System.Text;
using Capataz.Core.Git;

namespace Capataz.Core.Verification;

/// <summary>Contract files a worker touched: written or added, and deleted (a rename deletes its old path).</summary>
public sealed record ContractGuardReport(IReadOnlyList<string> Modified, IReadOnlyList<string> Deleted);

/// <summary>Detects changes to the contract files of a delivery in what a subtask that does not own them produced.</summary>
public static class ContractGuard
{
    /// <summary>Reads <c>git diff --name-status -M</c>, looking only at paths where <paramref name="isContract"/> is true.</summary>
    public static ContractGuardReport Analyze(string nameStatus, Func<string, bool> isContract)
    {
        var modified = new List<string>();
        var deleted = new List<string>();

        foreach (var raw in (nameStatus ?? "").Split('\n'))
        {
            var parts = raw.TrimEnd('\r').Split('\t');
            if (parts.Length < 2 || parts[0].Length == 0)
                continue;

            var status = parts[0][0];
            var path = Unquote(parts[^1]);
            if (status == 'D')
            {
                if (isContract(path))
                    deleted.Add(path);
                continue;
            }
            if (status == 'R' && parts.Length >= 3)
            {
                var oldPath = Unquote(parts[1]);
                if (isContract(oldPath))
                    deleted.Add(oldPath);
            }
            if (isContract(path))
                modified.Add(path);
        }

        return new ContractGuardReport(modified, deleted);
    }

    public static async Task<ContractGuardReport> InspectAsync(
        WorktreeManager worktrees, string repo, string baseCommit, string head, Func<string, bool> isContract, CancellationToken ct)
    {
        var nameStatus = await worktrees.DiffNameStatusAsync(repo, baseCommit, head, ct).ConfigureAwait(false);
        return Analyze(nameStatus, isContract);
    }

    // Git quotes a path with non-ASCII or control characters C-style, with the bytes in octal.
    private static string Unquote(string path)
    {
        if (path.Length < 2 || path[0] != '"' || path[^1] != '"')
            return path;
        var bytes = new List<byte>();
        for (var i = 1; i < path.Length - 1; i++)
        {
            if (path[i] != '\\')
            {
                bytes.AddRange(Encoding.UTF8.GetBytes([path[i]]));
                continue;
            }
            var c = path[++i];
            if (c is >= '0' and <= '7' && i + 2 < path.Length - 1)
            {
                bytes.Add((byte)Convert.ToInt32(path.Substring(i, 3), 8));
                i += 2;
                continue;
            }
            bytes.Add((byte)(c switch { 't' => '\t', 'n' => '\n', 'r' => '\r', _ => c }));
        }
        return Encoding.UTF8.GetString([.. bytes]);
    }
}
