namespace Capataz.Core.Processes;

/// <summary>
/// A cheap check that a shell command can start: the program its first word names must exist. Nothing is run. Shell
/// builtins, variables and paths (a script the setup may create) are not checked.
/// </summary>
public static class CommandCheck
{
    // Builtins of cmd.exe and POSIX sh: they never resolve on PATH (some, like "echo", may also exist as programs).
    private static readonly HashSet<string> Builtins = new(StringComparer.OrdinalIgnoreCase)
    {
        "assoc", "break", "call", "cd", "chdir", "cls", "copy", "date", "del", "dir", "echo", "endlocal", "erase", "exit",
        "for", "ftype", "goto", "if", "md", "mkdir", "mklink", "move", "path", "pause", "popd", "prompt", "pushd", "rd",
        "rem", "ren", "rename", "rmdir", "set", "setlocal", "shift", "start", "time", "title", "type", "ver", "verify",
        "vol", ".", ":", "[", "alias", "command", "env", "eval", "exec", "export", "false", "source", "test", "true",
        "ulimit", "umask", "unset", "while", "until", "case", "function",
    };

    /// <summary>
    /// The program <paramref name="command"/> starts when it cannot be found (on PATH or in <paramref name="workingDirectory"/>);
    /// null when it can, or when the command is not something this check can judge.
    /// </summary>
    public static string? MissingProgram(string? command, string workingDirectory)
    {
        var program = FirstProgram(command);
        if (program is null || Builtins.Contains(program))
            return null;
        // A path is a script or a tool the repository (or its setup) provides: not judged here.
        if (program.Contains('/') || program.Contains('\\') || Path.IsPathRooted(program))
            return null;
        if (ExistsIn(workingDirectory, program) || ExecutableResolver.Resolve(program) is not null)
            return null;
        return program;
    }

    /// <summary>The first word of the command after leading <c>NAME=value</c> assignments; null when there is none to judge.</summary>
    public static string? FirstProgram(string? command)
    {
        var rest = (command ?? "").TrimStart();
        while (rest.Length > 0)
        {
            string word;
            if (rest[0] == '"')
            {
                var close = rest.IndexOf('"', 1);
                if (close < 0)
                    return null;
                word = rest[1..close];
                rest = rest[(close + 1)..].TrimStart();
            }
            else
            {
                var end = rest.IndexOfAny([' ', '\t', '&', '|', ';', '<', '>', '(', ')']);
                word = end < 0 ? rest : rest[..end];
                rest = end < 0 ? "" : rest[end..].TrimStart();
            }
            if (word.Length == 0)
                return null;
            // Variables, cmd's echo-off prefix and grouping cannot be resolved without running the shell.
            if (word[0] is '$' or '%' or '@' or '(' or '`' or '!')
                return null;
            var eq = word.IndexOf('=');
            if (eq > 0 && !word[..eq].Contains('/') && !word[..eq].Contains('\\'))
                continue; // an environment assignment before the program
            return word;
        }
        return null;
    }

    private static bool ExistsIn(string directory, string program)
    {
        if (string.IsNullOrWhiteSpace(directory))
            return false;
        try
        {
            var candidate = Path.Combine(directory, program);
            if (File.Exists(candidate))
                return true;
            if (!OperatingSystem.IsWindows())
                return false;
            var extensions = (System.Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD")
                .Split(';', StringSplitOptions.RemoveEmptyEntries);
            return extensions.Any(ext => File.Exists(candidate + ext));
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }
}
