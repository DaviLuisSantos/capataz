using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Workspaces;
using Capataz.Tests.Support;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Capataz.Tests;

/// <summary>The /workspaces and /threads endpoints, through the real HTTP pipeline.</summary>
public class WorkspaceEndpointsTests : IClassFixture<WorkspaceEndpointsTests.Host>
{
    /// <summary>The TestServer has no remote address; requests carrying this header pretend to come from loopback.</summary>
    private sealed class LocalStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, nxt) =>
            {
                if (context.Request.Headers.ContainsKey("X-Test-Local"))
                    context.Connection.RemoteIpAddress = IPAddress.Loopback;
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

    public WorkspaceEndpointsTests(Host host)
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

    // ==================== WORKSPACES CRUD ====================

    [Fact]
    public async Task Create_workspace_returns_201_and_detail()
    {
        var response = await _client.SendAsync(Local(HttpMethod.Post, "/workspaces", new
        {
            name = "Projeto Teste",
            description = "Descrição do projeto",
            repoPath = "/tmp/repo",
            defaultBaseRef = "main",
            instructions = "# Instruções\nFaça isso.",
            memoryMode = "inherit",
            defaultWorker = "fake-a",
            defaultModel = "test-model",
            testCommand = "dotnet test",
            buildCommand = "dotnet build",
            autoMerge = true
        }));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var detail = await JsonAsync(response);
        var workspace = detail.GetProperty("workspace");
        Assert.Equal("Projeto Teste", workspace.GetProperty("name").GetString());
        Assert.Equal("inherit", workspace.GetProperty("memoryMode").GetString());
        Assert.Equal("/tmp/repo", workspace.GetProperty("repoPath").GetString());
        Assert.Equal("main", workspace.GetProperty("defaultBaseRef").GetString());
        Assert.Equal("# Instruções\nFaça isso.", workspace.GetProperty("instructions").GetString());
        Assert.Equal("fake-a", workspace.GetProperty("defaultWorker").GetString());
        Assert.Equal("test-model", workspace.GetProperty("defaultModel").GetString());
        Assert.Equal("dotnet test", workspace.GetProperty("testCommand").GetString());
        Assert.Equal("dotnet build", workspace.GetProperty("buildCommand").GetString());
        Assert.True(workspace.GetProperty("autoMerge").GetBoolean());
        // archivedAt is null initially and not serialized (WhenWritingNull)
        Assert.False(workspace.TryGetProperty("archivedAt", out var archivedAtProp) && archivedAtProp.GetString() is { Length: > 0 });
        Assert.Equal(0, detail.GetProperty("contextItems").GetArrayLength());
    }

    [Fact]
    public async Task Create_workspace_rejects_blank_name()
    {
        var response = await _client.SendAsync(Local(HttpMethod.Post, "/workspaces", new
        {
            name = "  ",
            description = "Desc"
        }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await JsonAsync(response);
        Assert.Equal("O nome do workspace é obrigatório.", error.GetProperty("errors").GetProperty("name")[0].GetString());
    }

    [Fact]
    public async Task Create_workspace_rejects_invalid_memory_mode()
    {
        var response = await _client.SendAsync(Local(HttpMethod.Post, "/workspaces", new
        {
            name = "Teste",
            memoryMode = "invalid_mode"
        }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await JsonAsync(response);
        Assert.Contains("MemoryMode inválido", error.GetProperty("errors").GetProperty("memoryMode")[0].GetString());
    }

    [Fact]
    public async Task Get_workspaces_lists_all_non_archived_by_default()
    {
        // Create two workspaces
        var ws1 = await CreateWorkspaceAsync("Workspace 1");
        var ws2 = await CreateWorkspaceAsync("Workspace 2");

        // Archive one
        await UpdateWorkspaceAsync(ws2, new { archived = true });

        // List without includeArchived
        var response = await _client.SendAsync(Local(HttpMethod.Get, "/workspaces"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var list = await JsonAsync(response);
        var items = list.EnumerateArray().ToList();
        Assert.Single(items);
        Assert.Equal("Workspace 1", items[0].GetProperty("workspace").GetProperty("name").GetString());

        // List with includeArchived
        response = await _client.SendAsync(Local(HttpMethod.Get, "/workspaces?includeArchived=true"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        list = await JsonAsync(response);
        items = list.EnumerateArray().ToList();
        Assert.Equal(2, items.Count);
    }

    [Fact]
    public async Task Get_workspace_by_id_returns_404_when_not_found()
    {
        var response = await _client.SendAsync(Local(HttpMethod.Get, "/workspaces/nonexistent-id"));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Update_workspace_changes_fields_and_archive_state()
    {
        var created = await CreateWorkspaceAsync("Original");
        var id = created.GetProperty("workspace").GetProperty("id").GetString()!;

        var response = await _client.SendAsync(Local(HttpMethod.Put, $"/workspaces/{id}", new
        {
            name = "Atualizado",
            description = "Nova descrição",
            instructions = "# Novas instruções",
            memoryMode = "project_only",
            archived = true
        }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var detail = await JsonAsync(response);
        var workspace = detail.GetProperty("workspace");
        Assert.Equal("Atualizado", workspace.GetProperty("name").GetString());
        Assert.Equal("Nova descrição", workspace.GetProperty("description").GetString());
        Assert.Equal("# Novas instruções", workspace.GetProperty("instructions").GetString());
        Assert.Equal("project_only", workspace.GetProperty("memoryMode").GetString());
        // archivedAt should be present and non-null when archived
        Assert.True(workspace.TryGetProperty("archivedAt", out var archivedAtProp));
        Assert.NotNull(archivedAtProp.GetString());

        // Unarchive
        response = await _client.SendAsync(Local(HttpMethod.Put, $"/workspaces/{id}", new
        {
            archived = false
        }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        detail = await JsonAsync(response);
        workspace = detail.GetProperty("workspace");
        // archivedAt should be null/absent when unarchived
        Assert.False(workspace.TryGetProperty("archivedAt", out archivedAtProp) && archivedAtProp.GetString() is { Length: > 0 });
    }

    [Fact]
    public async Task Delete_workspace_removes_it_and_preserves_threads()
    {
        var created = await CreateWorkspaceAsync("Para Deletar");
        var id = created.GetProperty("workspace").GetProperty("id").GetString()!;

        // Create a thread in this workspace (via thread metadata)
        using var repo = await TempGitRepo.CreateAsync();
        var job = await CreateSkipPlanJobAsync(repo.Path, "fake-a");
        var threadId = job.Id;

        // Patch thread to associate with workspace
        await _client.SendAsync(Local(HttpMethod.Patch, $"/threads/{threadId}", new
        {
            workspaceId = id
        }));

        // Delete workspace
        var response = await _client.SendAsync(Local(HttpMethod.Delete, $"/workspaces/{id}"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await JsonAsync(response);
        Assert.True(result.GetProperty("deleted").GetBoolean());

        // Workspace should be gone
        response = await _client.SendAsync(Local(HttpMethod.Get, $"/workspaces/{id}"));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);

        // Thread should still exist but with null workspaceId
        response = await _client.SendAsync(Local(HttpMethod.Get, $"/threads?workspaceId={id}"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var threads = await JsonAsync(response);
        Assert.Equal(0, threads.GetArrayLength());

        response = await _client.SendAsync(Local(HttpMethod.Get, $"/threads?includeArchived=true"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        threads = await JsonAsync(response);
        var thread = threads.EnumerateArray().Single(t => t.GetProperty("rootJobId").GetString() == threadId);
        // workspaceId may be absent (WhenWritingNull) or explicitly null
        Assert.False(thread.TryGetProperty("workspaceId", out var wsIdProp) && wsIdProp.GetString() is { Length: > 0 });
    }

    // ==================== CONTEXT ITEMS ====================

    [Fact]
    public async Task Add_context_item_repo_path_and_note()
    {
        var created = await CreateWorkspaceAsync("Com Contexto");
        var id = created.GetProperty("workspace").GetProperty("id").GetString()!;

        // Add repo_path
        var response = await _client.SendAsync(Local(HttpMethod.Post, $"/workspaces/{id}/context", new
        {
            kind = "repo_path",
            label = "Arquivo Principal",
            value = "src/Main.cs",
            pinned = true
        }));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var item = await JsonAsync(response);
        Assert.Equal("repo_path", item.GetProperty("kind").GetString());
        Assert.Equal("Arquivo Principal", item.GetProperty("label").GetString());
        Assert.Equal("src/Main.cs", item.GetProperty("value").GetString());
        Assert.True(item.GetProperty("pinned").GetBoolean());

        // Add note
        response = await _client.SendAsync(Local(HttpMethod.Post, $"/workspaces/{id}/context", new
        {
            kind = "note",
            label = "Nota Importante",
            value = "Esta é uma nota de teste.",
            pinned = false,
            sortOrder = 1
        }));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        item = await JsonAsync(response);
        Assert.Equal("note", item.GetProperty("kind").GetString());
        Assert.Equal("Nota Importante", item.GetProperty("label").GetString());
        Assert.Equal("Esta é uma nota de teste.", item.GetProperty("value").GetString());
        Assert.False(item.GetProperty("pinned").GetBoolean());
        Assert.Equal(1, item.GetProperty("sortOrder").GetInt32());

        // Verify they appear in workspace detail
        response = await _client.SendAsync(Local(HttpMethod.Get, $"/workspaces/{id}"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var detail = await JsonAsync(response);
        var items = detail.GetProperty("contextItems").EnumerateArray().ToList();
        Assert.Equal(2, items.Count);
        // Pinned first
        Assert.Equal("repo_path", items[0].GetProperty("kind").GetString());
        Assert.Equal("note", items[1].GetProperty("kind").GetString());
    }

    [Fact]
    public async Task Add_context_item_rejects_invalid_kind()
    {
        var created = await CreateWorkspaceAsync("Teste");
        var id = created.GetProperty("workspace").GetProperty("id").GetString()!;

        var response = await _client.SendAsync(Local(HttpMethod.Post, $"/workspaces/{id}/context", new
        {
            kind = "invalid_kind",
            label = "Teste",
            value = "valor"
        }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await JsonAsync(response);
        Assert.Contains("Kind inválido", error.GetProperty("errors").GetProperty("kind")[0].GetString());
    }

    [Fact]
    public async Task Add_context_item_rejects_blank_label_or_value()
    {
        var created = await CreateWorkspaceAsync("Teste");
        var id = created.GetProperty("workspace").GetProperty("id").GetString()!;

        var response = await _client.SendAsync(Local(HttpMethod.Post, $"/workspaces/{id}/context", new
        {
            kind = "note",
            label = "  ",
            value = "valor"
        }));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        response = await _client.SendAsync(Local(HttpMethod.Post, $"/workspaces/{id}/context", new
        {
            kind = "note",
            label = "Label",
            value = "  "
        }));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Remove_context_item_deletes_it()
    {
        var created = await CreateWorkspaceAsync("Teste Remoção");
        var id = created.GetProperty("workspace").GetProperty("id").GetString()!;

        var addResponse = await _client.SendAsync(Local(HttpMethod.Post, $"/workspaces/{id}/context", new
        {
            kind = "note",
            label = "Para Remover",
            value = "conteúdo"
        }));
        var item = await JsonAsync(addResponse);
        var itemId = item.GetProperty("id").GetString()!;

        var response = await _client.SendAsync(Local(HttpMethod.Delete, $"/workspaces/{id}/context/{itemId}"));
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        // Verify it's gone
        response = await _client.SendAsync(Local(HttpMethod.Get, $"/workspaces/{id}"));
        var detail = await JsonAsync(response);
        Assert.Equal(0, detail.GetProperty("contextItems").GetArrayLength());

        // Delete again returns 404
        response = await _client.SendAsync(Local(HttpMethod.Delete, $"/workspaces/{id}/context/{itemId}"));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // ==================== THREADS ====================

    [Fact]
    public async Task Get_threads_lists_by_workspace_and_archive_state()
    {
        using var repo = await TempGitRepo.CreateAsync();

        // Create workspace
        var ws = await CreateWorkspaceAsync("WS para Threads");
        var wsId = ws.GetProperty("workspace").GetProperty("id").GetString()!;

        // Create two jobs (threads)
        var job1 = await CreateSkipPlanJobAsync(repo.Path, "fake-a");
        var job2 = await CreateSkipPlanJobAsync(repo.Path, "fake-a");

        // Associate job1 with workspace
        await _client.SendAsync(Local(HttpMethod.Patch, $"/threads/{job1.Id}", new
        {
            workspaceId = wsId,
            title = "Sessão 1",
            pinned = true
        }));

        // Associate job2 with workspace and archive it
        await _client.SendAsync(Local(HttpMethod.Patch, $"/threads/{job2.Id}", new
        {
            workspaceId = wsId,
            title = "Sessão 2",
            archived = true
        }));

        // List active threads in workspace
        var response = await _client.SendAsync(Local(HttpMethod.Get, $"/threads?workspaceId={wsId}"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var threads = await JsonAsync(response);
        var items = threads.EnumerateArray().ToList();
        Assert.Single(items);
        Assert.Equal(job1.Id, items[0].GetProperty("rootJobId").GetString());
        Assert.Equal("Sessão 1", items[0].GetProperty("title").GetString());
        Assert.True(items[0].GetProperty("pinned").GetBoolean());
        Assert.False(items[0].GetProperty("archived").GetBoolean());

        // List with includeArchived
        response = await _client.SendAsync(Local(HttpMethod.Get, $"/threads?workspaceId={wsId}&includeArchived=true"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        threads = await JsonAsync(response);
        items = threads.EnumerateArray().ToList();
        Assert.Equal(2, items.Count);
        var archived = items.Single(t => t.GetProperty("rootJobId").GetString() == job2.Id);
        Assert.True(archived.GetProperty("archived").GetBoolean());

        // List threads without workspace - the two threads we created should not appear here
        response = await _client.SendAsync(Local(HttpMethod.Get, "/threads"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        threads = await JsonAsync(response);
        var itemsWithoutWorkspace = threads.EnumerateArray().ToList();
        // Neither job1 nor job2 should be in the "no workspace" list
        Assert.DoesNotContain(itemsWithoutWorkspace, t => t.GetProperty("rootJobId").GetString() == job1.Id);
        Assert.DoesNotContain(itemsWithoutWorkspace, t => t.GetProperty("rootJobId").GetString() == job2.Id);
    }

    [Fact]
    public async Task Patch_thread_moves_between_workspaces_and_clear_workspace_detaches()
    {
        using var repo = await TempGitRepo.CreateAsync();

        // Create two workspaces
        var ws1 = await CreateWorkspaceAsync("Workspace 1");
        var ws1Id = ws1.GetProperty("workspace").GetProperty("id").GetString()!;
        var ws2 = await CreateWorkspaceAsync("Workspace 2");
        var ws2Id = ws2.GetProperty("workspace").GetProperty("id").GetString()!;

        // Create a job
        var job = await CreateSkipPlanJobAsync(repo.Path, "fake-a");
        var threadId = job.Id;

        // Associate with ws1
        var response = await _client.SendAsync(Local(HttpMethod.Patch, $"/threads/{threadId}", new
        {
            workspaceId = ws1Id,
            title = "Minha Sessão"
        }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var thread = await JsonAsync(response);
        Assert.Equal(ws1Id, thread.GetProperty("workspaceId").GetString());
        // movedFromWorkspaceId should be null/absent initially
        Assert.False(thread.TryGetProperty("movedFromWorkspaceId", out var movedFromProp) && movedFromProp.GetString() is { Length: > 0 });

        // Move to ws2
        response = await _client.SendAsync(Local(HttpMethod.Patch, $"/threads/{threadId}", new
        {
            workspaceId = ws2Id
        }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        thread = await JsonAsync(response);
        Assert.Equal(ws2Id, thread.GetProperty("workspaceId").GetString());
        Assert.Equal(ws1Id, thread.GetProperty("movedFromWorkspaceId").GetString());

        // Clear workspace (detach)
        response = await _client.SendAsync(Local(HttpMethod.Patch, $"/threads/{threadId}", new
        {
            clearWorkspace = true
        }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        thread = await JsonAsync(response);
        // workspaceId may be absent or null
        Assert.False(thread.TryGetProperty("workspaceId", out var wsIdProp) && wsIdProp.GetString() is { Length: > 0 });
        Assert.Equal(ws2Id, thread.GetProperty("movedFromWorkspaceId").GetString());
    }

    [Fact]
    public async Task Patch_thread_rejects_unknown_workspace()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var job = await CreateSkipPlanJobAsync(repo.Path, "fake-a");
        var threadId = job.Id;

        var response = await _client.SendAsync(Local(HttpMethod.Patch, $"/threads/{threadId}", new
        {
            workspaceId = "unknown-workspace-id"
        }));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var error = await JsonAsync(response);
        Assert.Contains("not found", error.GetProperty("error").GetString()!);
    }

    [Fact]
    public async Task Split_thread_returns_checkpoint_and_suggested_branch()
    {
        using var repo = await TempGitRepo.CreateAsync();

        var ws = await CreateWorkspaceAsync("WS Split");
        var wsId = ws.GetProperty("workspace").GetProperty("id").GetString()!;

        // Create a job with some conversation
        var job = await CreateSkipPlanJobAsync(repo.Path, "fake-a");
        var threadId = job.Id;

        // Associate with workspace
        await _client.SendAsync(Local(HttpMethod.Patch, $"/threads/{threadId}", new
        {
            workspaceId = wsId
        }));

        // Wait for job to complete so it has events
        await _client.WaitForJobTerminalAsync(threadId);

        // Split the thread
        var response = await _client.SendAsync(Local(HttpMethod.Post, $"/threads/{threadId}/split"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var seed = await JsonAsync(response);
        Assert.Equal(threadId, seed.GetProperty("sourceRootJobId").GetString());
        Assert.Equal(wsId, seed.GetProperty("workspaceId").GetString());
        Assert.Equal(repo.Path, seed.GetProperty("repoPath").GetString());
        Assert.NotNull(seed.GetProperty("suggestedBaseRef").GetString());
        Assert.NotNull(seed.GetProperty("summaryCheckpoint").GetString());
        Assert.False(seed.GetProperty("contextCut").GetBoolean()); // Short conversation, no cut
    }

    [Fact]
    public async Task Split_thread_returns_404_for_nonexistent_thread()
    {
        var response = await _client.SendAsync(Local(HttpMethod.Post, "/threads/nonexistent/split"));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // ==================== HELPER METHODS ====================

    private async Task<JsonElement> CreateWorkspaceAsync(string name)
    {
        var response = await _client.SendAsync(Local(HttpMethod.Post, "/workspaces", new { name }));
        response.EnsureSuccessStatusCode();
        return await JsonAsync(response);
    }

    private async Task<JsonElement> UpdateWorkspaceAsync(JsonElement workspace, object update)
    {
        var id = workspace.GetProperty("workspace").GetProperty("id").GetString()!;
        var response = await _client.SendAsync(Local(HttpMethod.Put, $"/workspaces/{id}", update));
        response.EnsureSuccessStatusCode();
        return await JsonAsync(response);
    }

    private Task<JobState> CreateSkipPlanJobAsync(string repo, string worker, string testCommand = "git cat-file -e HEAD:README.md") =>
        _client.CreateJobAsync(new
        {
            repoPath = repo,
            prompt = "Build the thing",
            testCommand,
            buildCommand = testCommand,
            allowedWorkers = new[] { worker },
            skipPlan = true,
        });
}
