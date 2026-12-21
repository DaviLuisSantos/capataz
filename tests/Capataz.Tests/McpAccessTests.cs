using Capataz.Core;
using Capataz.Core.Approvals;
using Capataz.Core.Workers;

namespace Capataz.Tests;

/// <summary>Which MCP servers a worker receives and which tools run without asking.</summary>
public class McpAccessTests
{
    private static readonly ResolvedMcpServer Mail = new("mail", "http", Url: "https://mail.test", ReadTools: ["list_mail", "read.mail"]);
    private static readonly ResolvedMcpServer Docs = new("docs", "http", Url: "https://docs.test", Trusted: true);

    [Fact]
    public void Only_read_tools_and_trusted_servers_run_without_asking()
    {
        Assert.Equal(["mcp__mail__list_mail", "mcp__mail__read_mail", "mcp__docs__*"], McpAccess.PreApproved([Mail, Docs]));
    }

    [Fact]
    public void Nothing_is_allowed_without_an_exact_tool_name()
    {
        Assert.Empty(McpAccess.PreApproved([Mail with { ReadTools = null }, Mail with { ReadTools = ["*", "send_*", " "] }]));
    }

    [Fact]
    public void Each_kind_of_worker_gets_only_the_servers_it_may_use()
    {
        Assert.Equal([Mail, Docs], McpAccess.Usable(McpSupport.Gated, [Mail, Docs]));
        Assert.Equal([Docs], McpAccess.Usable(McpSupport.TrustedOnly, [Mail, Docs]));
        Assert.Empty(McpAccess.Usable(McpSupport.None, [Mail, Docs]));
    }

    [Fact]
    public void Only_claude_can_ask_the_user()
    {
        Assert.Equal(McpSupport.Gated, WorkerDefaults.Resolve("claude", new CapatazOptions()).Mcp);
        Assert.Equal(McpSupport.None, WorkerDefaults.Resolve("gemini", new CapatazOptions()).Mcp);
    }
}
