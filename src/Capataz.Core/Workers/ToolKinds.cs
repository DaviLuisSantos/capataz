namespace Capataz.Core.Workers;

/// <summary>Classifies a tool by its name, or by the ACP <c>kind</c> when the agent reports one.</summary>
public static class ToolKinds
{
    private static readonly HashSet<string> Reads = new(StringComparer.Ordinal)
    {
        "read", "read_file", "readfile", "read_many_files", "view", "view_file", "view_file_outline", "view_code_item",
        "notebookread", "cat", "open_file", "get_file_contents",
    };

    private static readonly HashSet<string> Searches = new(StringComparer.Ordinal)
    {
        "glob", "grep", "find", "find_by_name", "grep_search", "search", "search_file_content", "codebase_search",
        "list_files", "list_dir", "list_directory", "ls", "glob_files", "file_search", "toolsearch",
    };

    private static readonly HashSet<string> Commands = new(StringComparer.Ordinal)
    {
        "bash", "powershell", "pwsh", "shell", "sh", "cmd", "run_command", "command_execution", "exec", "exec_command",
        "execute", "execute_command", "run_shell_command", "run_terminal_cmd", "run_terminal_command", "terminal",
        "bashoutput", "killshell", "send_command_input", "command_status",
    };

    private static readonly HashSet<string> Edits = new(StringComparer.Ordinal)
    {
        "delete_file", "remove_file", "move_file", "rename_file", "replace", "replace_in_file", "str_replace", "insert_edit",
        "smart_apply", "apply_diff",
    };

    /// <summary>The kind of a call; an ACP <paramref name="acpKind"/> that says what it is wins over the name.</summary>
    public static ToolCallKind Of(string tool, string? acpKind = null)
    {
        switch (acpKind?.Trim().ToLowerInvariant())
        {
            case "read": return ToolCallKind.Read;
            case "search": return ToolCallKind.Search;
            case "edit" or "delete" or "move": return ToolCallKind.Edit;
            case "execute": return ToolCallKind.Command;
            case "fetch": return ToolCallKind.Web;
        }

        var name = (tool ?? "").Trim().ToLowerInvariant().Replace('-', '_').Replace(' ', '_');
        if (name.Length == 0)
            return ToolCallKind.Other;
        if (name.Contains("web") || name.Contains("fetch") || name.Contains("url") || name.Contains("browser") || name.Contains("http"))
            return ToolCallKind.Web;
        if (TrajectoryTracker.IsFileChange(name) || Edits.Contains(name))
            return ToolCallKind.Edit;
        if (Commands.Contains(name) || name.StartsWith("bash", StringComparison.Ordinal))
            return ToolCallKind.Command;
        if (Reads.Contains(name) || name.StartsWith("read_", StringComparison.Ordinal))
            return ToolCallKind.Read;
        if (Searches.Contains(name) || name.StartsWith("search_", StringComparison.Ordinal)
            || name.StartsWith("grep", StringComparison.Ordinal) || name.StartsWith("list_", StringComparison.Ordinal))
            return ToolCallKind.Search;
        return ToolCallKind.Other;
    }
}
