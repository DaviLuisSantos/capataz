namespace Capataz.Core.Git;

/// <summary>
/// Who signs the commits Capataz writes: the git identity configured for the repository (its own, else the user's
/// global one), so a delivered branch carries its owner's name. A machine without an identity gets a fallback, so the
/// commit can still be written.
/// </summary>
public sealed record GitIdentity(string Name, string Email)
{
    public static readonly GitIdentity Fallback = new("Capataz", "capataz@localhost");

    /// <summary>The <c>-c</c> arguments that make one git call commit as this identity.</summary>
    public string[] Config => ["-c", $"user.name={Name}", "-c", $"user.email={Email}"];

    /// <summary>The identity configured for <paramref name="directory"/>; <see cref="Fallback"/> when name or email is missing.</summary>
    public static async Task<GitIdentity> ResolveAsync(GitClient git, string directory, CancellationToken ct = default)
    {
        // One process for both, as this runs before every commit. With -z each entry is "key\nvalue\0", in order of
        // precedence: the last one wins.
        var result = await git.RunAsync(directory, ["config", "-z", "--get-regexp", @"^user\.(name|email)$"], ct).ConfigureAwait(false);
        string? name = null, email = null;
        foreach (var entry in result.Success ? result.StdOut.Split('\0') : [])
        {
            var end = entry.IndexOf('\n');
            if (end < 0)
                continue;
            var value = entry[(end + 1)..].Trim();
            if (entry[..end] == "user.name")
                name = value;
            else
                email = value;
        }
        return !string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(email) ? new GitIdentity(name, email) : Fallback;
    }
}
