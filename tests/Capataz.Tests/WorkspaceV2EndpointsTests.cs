using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Workspaces;
using Capataz.Tests.Support;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Capataz.Tests;

/// <summary>The living-instructions and workspace-file endpoints, through the real HTTP pipeline.</summary>
public class WorkspaceV2EndpointsTests : IClassFixture<WorkspaceV2EndpointsTests.Host>
{
    /// <summary>The TestServer has no remote address; requests carrying this header pretend to come from loopback.</summary>
    private sealed class LocalStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, nxt) =>
            {
                if (context.Request.Headers.ContainsKey("X-Test-Local"))
                    context.Connection.RemoteIpAddress = System.Net.IPAddress.Loopback;
                await nxt();
            });
            next(app);
        };
    }

    public sealed class Host : IDisposable
    {
        private readonly CapatazFactory _root = new();
        public WebApplicationFactoryHandle Factory { get; }
        public HttpClient Client { get; }

        public Host()
        {
            Factory = new WebApplicationFactoryHandle(_root.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
            {
                services.AddSingleton<IStartupFilter, LocalStartupFilter>();
            })), _root);
            Client = Factory.Inner.CreateClient();
        }

        public void Dispose()
        {
            Client.Dispose();
            Factory.Inner.Dispose();
            _root.Dispose();
        }
    }

    public sealed record WebApplicationFactoryHandle(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> Inner, CapatazFactory Root);

    private readonly Host _host;
    private readonly CapatazFactory _root;
    private readonly HttpClient _client;

    public WorkspaceV2EndpointsTests(Host host)
    {
        _host = host;
        _root = host.Factory.Root;
        _client = host.Client;
        _root.Lead.Reset();
        _root.ResetWorkers();
    }

    private static HttpRequestMessage Local(HttpMethod method, string url, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Add("X-Test-Local", "1");
        if (body is not null)
            request.Content = JsonContent.Create(body);
        return request;
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>(CapatazJson.Options));

    [Fact]
    public async Task Refresh_accept_discard_and_revert_instructions_endpoints_work_end_to_end()
    {
        var id = await CreateWorkspaceAsync("Living Instructions");
        await AddNoteAsync(id, "Contexto inicial", "O projeto usa dotnet.");

        // Manual mode (default): the refresh only proposes, it does not apply.
        var response = await _client.SendAsync(Local(HttpMethod.Post, $"/workspaces/{id}/instructions/refresh"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var refresh = await JsonAsync(response);
        Assert.True(refresh.GetProperty("updated").GetBoolean());
        Assert.False(refresh.GetProperty("applied").GetBoolean());
        var pending = refresh.GetProperty("workspace").GetProperty("workspace").GetProperty("pendingInstructions");
        Assert.False(string.IsNullOrWhiteSpace(pending.GetString()));

        // Accept makes the proposal active and keeps the previous version for revert.
        response = await _client.SendAsync(Local(HttpMethod.Post, $"/workspaces/{id}/instructions/accept"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var accepted = await JsonAsync(response);
        var acceptedWorkspace = accepted.GetProperty("workspace");
        Assert.Equal(pending.GetString(), acceptedWorkspace.GetProperty("instructions").GetString());
        Assert.False(acceptedWorkspace.TryGetProperty("pendingInstructions", out var stillPending) && stillPending.GetString() is { Length: > 0 });

        // Revert restores the version before the acceptance.
        response = await _client.SendAsync(Local(HttpMethod.Post, $"/workspaces/{id}/instructions/revert"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var reverted = await JsonAsync(response);
        var revertedWorkspace = reverted.GetProperty("workspace");
        Assert.False(revertedWorkspace.TryGetProperty("instructions", out var restored) && restored.GetString() is { Length: > 0 });
        Assert.Equal(pending.GetString(), revertedWorkspace.GetProperty("previousInstructions").GetString());

        // A second refresh proposes again, and discard drops the proposal.
        response = await _client.SendAsync(Local(HttpMethod.Post, $"/workspaces/{id}/instructions/refresh"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        response = await _client.SendAsync(Local(HttpMethod.Post, $"/workspaces/{id}/instructions/discard"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var discarded = await JsonAsync(response);
        Assert.False(discarded.GetProperty("workspace").TryGetProperty("pendingInstructions", out var dropped) && dropped.GetString() is { Length: > 0 });

        // forceApply applies in the same call, without a proposal.
        response = await _client.SendAsync(Local(HttpMethod.Post, $"/workspaces/{id}/instructions/refresh", new { forceApply = true }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var forced = await JsonAsync(response);
        Assert.True(forced.GetProperty("applied").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(forced.GetProperty("workspace").GetProperty("workspace").GetProperty("instructions").GetString()));

        // Unknown workspace and conflicts.
        response = await _client.SendAsync(Local(HttpMethod.Post, "/workspaces/missing/instructions/refresh"));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        response = await _client.SendAsync(Local(HttpMethod.Post, "/workspaces/missing/instructions/accept"));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        response = await _client.SendAsync(Local(HttpMethod.Post, $"/workspaces/{id}/instructions/accept"));
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        response = await _client.SendAsync(Local(HttpMethod.Post, "/workspaces/missing/instructions/discard"));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        response = await _client.SendAsync(Local(HttpMethod.Post, "/workspaces/missing/instructions/revert"));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Upload_and_delete_workspace_file_endpoints_manage_disk_and_context_item()
    {
        var id = await CreateWorkspaceAsync("Arquivos");

        var response = await _client.SendAsync(Local(HttpMethod.Post, $"/workspaces/{id}/files", new
        {
            fileName = "guia.md",
            content = "# Guia\nConteúdo do projeto.",
            pinned = true,
        }));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var item = await JsonAsync(response);
        Assert.Equal(WorkspaceContextKinds.File, item.GetProperty("kind").GetString());
        Assert.Equal("guia.md", item.GetProperty("label").GetString());
        Assert.True(item.GetProperty("pinned").GetBoolean());
        var storedName = item.GetProperty("value").GetString()!;

        var storedPath = Path.Combine(_root.DataDirectory, "workspace-files", id, storedName);
        Assert.True(File.Exists(storedPath));
        Assert.Equal("# Guia\nConteúdo do projeto.", await File.ReadAllTextAsync(storedPath));

        // The item shows up in the workspace detail.
        response = await _client.SendAsync(Local(HttpMethod.Get, $"/workspaces/{id}"));
        var detail = await JsonAsync(response);
        var items = detail.GetProperty("contextItems").EnumerateArray().ToList();
        Assert.Single(items);
        Assert.Equal(WorkspaceContextKinds.File, items[0].GetProperty("kind").GetString());

        // Deleting the item removes the file from disk too.
        response = await _client.SendAsync(Local(HttpMethod.Delete, $"/workspaces/{id}/context/{item.GetProperty("id").GetString()}"));
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.False(File.Exists(storedPath));

        response = await _client.SendAsync(Local(HttpMethod.Get, $"/workspaces/{id}"));
        detail = await JsonAsync(response);
        Assert.Equal(0, detail.GetProperty("contextItems").GetArrayLength());

        // Unknown workspace.
        response = await _client.SendAsync(Local(HttpMethod.Post, "/workspaces/missing/files", new { fileName = "a.md", content = "x" }));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Upload_rejects_disallowed_extension_with_400()
    {
        var id = await CreateWorkspaceAsync("Arquivos Inválidos");

        var response = await _client.SendAsync(Local(HttpMethod.Post, $"/workspaces/{id}/files", new
        {
            fileName = "malware.exe",
            content = "MZ",
        }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await JsonAsync(response);
        Assert.Contains("not allowed", error.GetProperty("errors").GetProperty("fileName")[0].GetString());

        // Nothing was written to disk.
        var filesRoot = Path.Combine(_root.DataDirectory, "workspace-files", id);
        if (Directory.Exists(filesRoot))
            Assert.Empty(Directory.EnumerateFileSystemEntries(filesRoot));
    }

    // ==================== HELPERS ====================

    private async Task<string> CreateWorkspaceAsync(string name)
    {
        var response = await _client.SendAsync(Local(HttpMethod.Post, "/workspaces", new { name }));
        response.EnsureSuccessStatusCode();
        var detail = await JsonAsync(response);
        return detail.GetProperty("workspace").GetProperty("id").GetString()!;
    }

    private async Task AddNoteAsync(string id, string label, string value)
    {
        var response = await _client.SendAsync(Local(HttpMethod.Post, $"/workspaces/{id}/context", new
        {
            kind = "note",
            label,
            value,
        }));
        response.EnsureSuccessStatusCode();
    }
}