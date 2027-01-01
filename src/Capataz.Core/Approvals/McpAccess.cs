using System.Text;
using Capataz.Core.Workers;

namespace Capataz.Core.Approvals;

/// <summary>Which MCP servers a worker may receive, and which of their tools run without asking the user.</summary>
public static class McpAccess
{
    /// <summary>Name of the Capataz MCP server itself when a worker receives it.</summary>
    public const string CapatazServer = "capataz";

    /// <summary>Set for the Capataz server of a run whose questions nobody would answer: it does not offer to ask.</summary>
    public const string CannotAskVariable = "CAPATAZ_CANNOT_ASK";

    /// <summary>Name of the MCP server Capataz itself adds to a run; no configured server may use it.</summary>
    public const string ApprovalServer = "capataz_approval";

    /// <summary>The only tool of <see cref="ApprovalServer"/>.</summary>
    public const string ApprovalTool = "approve";

    /// <summary>The tool name the Claude CLI calls to ask for a permission.</summary>
    public const string ApprovalToolFullName = "mcp__" + ApprovalServer + "__" + ApprovalTool;

    /// <summary>True when the worker may be given this server.</summary>
    public static bool CanUse(McpSupport support, bool trusted) =>
        support == McpSupport.Gated || (support == McpSupport.TrustedOnly && trusted);

    /// <summary>The servers of the list the worker may receive, in the same order.</summary>
    public static IReadOnlyList<ResolvedMcpServer> Usable(McpSupport support, IReadOnlyList<ResolvedMcpServer> servers) =>
        [.. servers.Where(s => CanUse(support, s.Trusted))];

    /// <summary>
    /// The tools that run without asking: every tool of a trusted server, and the <c>ReadTools</c> of the others.
    /// A wildcard inside <c>ReadTools</c> is ignored, so a typing mistake never allows a whole server.
    /// </summary>
    public static IReadOnlyList<string> PreApproved(IReadOnlyList<ResolvedMcpServer> servers)
    {
        var tools = new List<string>();
        foreach (var server in servers)
        {
            var prefix = $"mcp__{Normalize(server.Name)}__";
            if (server.Trusted)
            {
                tools.Add(prefix + "*");
                continue;
            }
            foreach (var tool in server.ReadTools ?? [])
            {
                if (string.IsNullOrWhiteSpace(tool) || tool.Contains('*'))
                    continue;
                tools.Add(prefix + Normalize(tool.Trim()));
            }
        }
        return tools;
    }


    // Trusted controls approval in edit jobs. It never grants a chat a wildcard or an approval channel.
    public static ResolvedMcpServer? ReadOnly(ResolvedMcpServer server)
    {
        var tools = (server.ReadTools ?? []).Select(t => t?.Trim())
            .Where(t => !string.IsNullOrEmpty(t) && t.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
            .OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        return tools.Length == 0 ? null : server with { Trusted = false, ReadTools = tools };
    }

    /// <summary>The server and the tool of a full name such as <c>mcp__mail__send_mail</c>.</summary>
    public static (string Server, string Tool) Split(string fullName)
    {
        const string start = "mcp__";
        if (!fullName.StartsWith(start, StringComparison.Ordinal))
            return ("", fullName);
        var rest = fullName[start.Length..];
        var cut = rest.IndexOf("__", StringComparison.Ordinal);
        return cut <= 0 ? ("", rest) : (rest[..cut], rest[(cut + 2)..]);
    }

    /// <summary>Letters, digits, '_' and '-' stay; anything else becomes '_'.</summary>
    private static string Normalize(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var c in name)
            sb.Append(char.IsAsciiLetterOrDigit(c) || c is '_' or '-' ? c : '_');
        return sb.ToString();
    }
}
