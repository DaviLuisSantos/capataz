using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Persistence;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public class JobMcpTests
{
    private sealed class OneJobStore(JobCreated job) : IEventStore
    {
        public Task<IReadOnlyList<TaskEvent>> ReadAsync(string taskId, int afterSeq = 0, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<TaskEvent>>([new TaskEvent(1, taskId, 1, JobEventTypes.JobCreated, DateTimeOffset.UnixEpoch,
                JsonSerializer.SerializeToElement(job, CapatazJson.Options))]);

        public Task<TaskEvent> AppendAsync<T>(string taskId, string type, T payload, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<TaskEvent> AppendAsync<T>(string streamId, string type, T payload, EventScope scope, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<TaskEvent>> ReadJobAsync(string jobId, long afterId = 0, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> ListJobIdsAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> ListTaskIdsAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<TaskEvent>> ReadByTypesAsync(IReadOnlyCollection<string> types, DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class OneWorkerCatalog(McpSupport support, bool network) : IWorkerCatalog
    {
        public IReadOnlyList<WorkerEntry> All => [Get("w")];
        public WorkerEntry Get(string name) => new(name, "", WorkerBilling.Free, false, network, [], [], 1, null, false, false, false, false, Mcp: support);
        public Task<Eligibility> EligibleAsync(IReadOnlyList<string> candidates, bool forceClaude, CancellationToken ct, int? promptTokens = null) => throw new NotSupportedException();
    }

    private static async Task<Capataz.Core.Jobs.JobTools> ToolsAsync(
        string? kind, McpSupport support = McpSupport.Gated, bool network = false)
    {
        var options = new CapatazOptions();
        foreach (var name in new[] { "assets", "mail", "global-only", "not-in-kind" })
            options.McpServers[name] = new McpServerConfig { Type = "http", Url = "http://mcp.test", Trusted = name == "assets" };
        options.Kinds.Motion.McpServers = ["assets", "mail", "global-only", "not-configured"];
        options.Kinds.Motion.Commands = ["ffprobe"];
        var job = new JobCreated("C:/repo", "do", null, null, ["w"], "main", "abc", false,
            McpServers: ["assets", "mail", "not-in-kind", "not-configured"], Kind: kind);
        return await Build.JobMcp(new OneJobStore(job), Options.Create(options), catalog: new OneWorkerCatalog(support, network))
            .ToolsAsync("job", "w", null, CancellationToken.None);
    }

    [Theory]
    [InlineData(true, JobOrigin.Mcp)]
    [InlineData(false, JobOrigin.Mcp)]
    [InlineData(true, "cli")]
    public async Task A_code_subtask_gets_the_capataz_server_only_when_turned_on_and_the_caller_is_an_ai_client(bool inject, string channel)
    {
        var options = new CapatazOptions();
        options.WorkerQuestions.InjectCapatazMcp = inject;
        var job = new JobCreated("C:/repo", "do", null, null, ["w"], "main", "abc", false, Origin: new JobOrigin(channel));

        var tools = await Build.JobMcp(new OneJobStore(job), Options.Create(options), catalog: new OneWorkerCatalog(McpSupport.Gated, false))
            .ToolsAsync("job", "w", "s1", CancellationToken.None);

        Assert.Null(tools.Commands);
        if (!inject || channel != JobOrigin.Mcp)
        {
            Assert.Empty(tools.Mcp.Servers);
            return;
        }
        var server = Assert.Single(tools.Mcp.Servers);
        Assert.Equal(("capataz", "stdio", true), (server.Name, server.Type, server.Trusted));
        Assert.Equal(["mcp"], server.Args!);
        Assert.Equal(("job", "s1"), (server.Env!["CAPATAZ_JOB_ID"], server.Env["CAPATAZ_SUBTASK_ID"]));
    }

    [Fact]
    public async Task A_code_job_gets_no_server_and_no_restriction()
    {
        var tools = await ToolsAsync(null);

        Assert.Empty(tools.Mcp.Servers);
        Assert.Null(tools.Commands);
    }

    [Fact]
    public async Task A_motion_job_gets_only_what_kind_job_and_configuration_share_and_an_untrusted_one_takes_the_commands_away()
    {
        var tools = await ToolsAsync(JobKinds.Motion);

        Assert.Equal(["assets", "mail"], tools.Mcp.Servers.Select(s => s.Name));
        Assert.False(tools.Commands!.Allows("ffprobe a.wav"));
    }

    [Theory]
    [InlineData(McpSupport.TrustedOnly, false)]
    [InlineData(McpSupport.Gated, true)]
    public async Task A_worker_that_cannot_ask_or_has_a_network_gets_only_the_trusted_server(McpSupport support, bool network)
    {
        var tools = await ToolsAsync(JobKinds.Motion, support, network);

        Assert.Equal(["assets"], tools.Mcp.Servers.Select(s => s.Name));
        Assert.Equal(["mail"], network ? tools.Networked : tools.Mcp.Unsupported);
        Assert.True(tools.Commands!.Allows("ffprobe a.wav"));
    }
}
