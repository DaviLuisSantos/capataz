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
        var name = await git.RunAsync(directory, ["config", "user.name"], ct).ConfigureAwait(false);
        var email = await git.RunAsync(directory, ["config", "user.email"], ct).ConfigureAwait(false);
        return name.Success && email.Success && !string.IsNullOrWhiteSpace(name.StdOut) && !string.IsNullOrWhiteSpace(email.StdOut)
            ? new GitIdentity(name.StdOut.Trim(), email.StdOut.Trim())
            : Fallback;
    }
}
