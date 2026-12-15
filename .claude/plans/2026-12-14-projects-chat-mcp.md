# Plano: Projects (Workspaces) focados em Chat com MCPs e suporte opcional a `RepoPath == null`

**Data:** 2026-12-14  
**Baseado na pesquisa:** `research_notes/2026-12-14-projects-chat-mcp-pesquisa.md`  
**Escopo:** Fase 1 (MCPs por Workspace + Modo `Chat` em `ClaudeWorker` e `AcpWorker`) + Fase 2 (`RepoPath == null` no modo `Chat`), preservando 100% do comportamento atual para projetos de código sem MCP.

---

## Etapa 1 — Opções de MCP, `WorkspaceModels` e Migration EF Core

1. **`src/Capataz.Core/CapatazOptions.cs`:**
   - Adicionar `public sealed class McpServerConfig` com propriedades:
     - `Type` (`string`: `"http"`, `"sse"` ou `"stdio"`, default `"http"`)
     - `Url` (`string?`)
     - `Headers` (`Dictionary<string, string>?`)
     - `Command` (`string?`)
     - `Args` (`List<string>?`)
     - `Env` (`Dictionary<string, string>?`)
   - Adicionar em `CapatazOptions`:
     - `public Dictionary<string, McpServerConfig> McpServers { get; set; } = new(StringComparer.OrdinalIgnoreCase);`

2. **`src/Capataz.Core/Workspaces/WorkspaceModels.cs`:**
   - Adicionar `public static class WorkspaceModes`:
     - `Code = "code"`, `Chat = "chat"`, `IsValid(string? value)`.
   - Em `Workspace` e `WorkspaceUpsert`, adicionar ao final (com defaults para não quebrar chamadas existentes):
     - `string DefaultMode = WorkspaceModes.Code`
     - `IReadOnlyList<string>? McpServers = null`

3. **Persistência SQLite (`CapatazDbContext`, entidade de `workspaces`, `SqliteWorkspaceStore.cs`):**
   - Adicionar `DefaultMode` (`string`, default `"code"`) e `McpServersJson` (`string?`) na entidade de workspace.
   - Criar nova migration EF Core em `src/Capataz.Core/Persistence/Migrations/` seguindo o padrão de `20261214120000_AddWorkspaceV2Fields.cs` (incluindo `.Designer.cs` e atualização do `CapatazDbContextModelSnapshot`).
   - Atualizar `SqliteWorkspaceStore.cs` (`ListAsync`, `GetAsync`, `CreateAsync`, `UpdateAsync`) para ler/gravar `DefaultMode` e serializar/desserializar `McpServers` em `McpServersJson`.

---

## Etapa 2 — Suporte a MCP nos Workers (`IWorker`, `ClaudeWorker`, `AcpWorker`)

1. **`src/Capataz.Core/Workers/IWorker.cs`:**
   - Adicionar:
     ```csharp
     public sealed record ResolvedMcpServer(
         string Name,
         string Type,
         string? Url = null,
         IReadOnlyDictionary<string, string>? Headers = null,
         string? Command = null,
         IReadOnlyList<string>? Args = null,
         IReadOnlyDictionary<string, string>? Env = null);
     ```
   - Em `WorkerSettings`, adicionar ao final com defaults:
     - `IReadOnlyList<ResolvedMcpServer>? McpServers = null`
     - `bool ChatMode = false`

2. **`src/Capataz.Core/Workers/ClaudeWorker.cs`:**
   - Quando `settings?.McpServers is { Count: > 0 }`:
     - Em `RunAsync`: gerar arquivo JSON temporário no formato `{"mcpServers": { "<name>": ... }}` (`http`/`sse`: `type`, `url`, `headers`; `stdio`: `command`, `args`, `env`) e removê-lo em bloco `finally`.
     - Em `BuildArguments`: aceitar `string? mcpConfigPath = null` e `IReadOnlyList<ResolvedMcpServer>? mcpServers = null` (ou `WorkerSettings? settings`). Quando `mcpConfigPath` estiver presente, passar `--mcp-config <mcpConfigPath>`, `--strict-mcp-config`, e `--allowedTools` com `mcp__<name>__*` para cada servidor.
     - Quando `settings?.ChatMode == true`: manter `--tools Read,Glob,Grep` (disco local somente leitura) e não anexar `WorkerPrompts.EditOnly` ao `StandardInput`.
   - Quando `settings?.McpServers` for nulo ou vazio: manter comportamento 100% idêntico ao atual (`StablePrefix` intacto).

3. **`src/Capataz.Core/Workers/AcpWorker.cs`:**
   - Na chamada `session/new` (por volta da linha 318), substituir `mcpServers = Array.Empty<object>()` pelos servidores de `settings?.McpServers` serializados no formato ACP (`stdio`: `name, command, args, env`; `http`/`sse`: `type, name, url, headers`) quando presentes.

---

## Etapa 3 — Modo `Chat` (`JobModels`, `JobEvents`, `SubtaskPrompt`, `JobRunner`, `DirectAnswerer`)

1. **`src/Capataz.Core/Jobs/JobModels.cs` e `src/Capataz.Core/Events/JobEvents.cs`:**
   - Adicionar `bool? Chat = null` em `CreateJobRequest`.
   - Adicionar `bool Chat = false` em `JobCreated`.

2. **`src/Capataz.Core/Jobs/SubtaskPrompt.cs`:**
   - Adicionar `bool Chat = false` em `SubtaskRunRequest` (ou encaminhar em `SubtaskPrompt.Build`).
   - Criar `BuildChat(string message, string? context, string? projectContext)`:
     - Prompt neutro: **sem** `"Answer the question below about the code in this repository"`, **sem** `RepoMap` e **sem** `WorkerPrompts.ReadOnly` / `WorkerPrompts.EditOnly`.
     - Ordem dos blocos: `projectContext` (se houver), `Earlier conversation` (se houver), `## Message\n{message.Trim()}` e `WorkerStatus.Instruction`.

3. **`src/Capataz.Core/Jobs/JobRunner.cs` e `src/Capataz.Core/Jobs/DirectAnswerer.cs`:**
   - Em `JobRunner.RunCoreAsync` (linha 119): entrar no caminho de `answerer.TryAnswerAsync` quando `(job.Question || job.Chat) && !job.PlanOnly && ...` (ou garantir que `job.Chat` sempre passe pelo `DirectAnswerer` mesmo que `DirectAnswer` esteja desabilitado para perguntas de código, se apropriado).
   - Em `DirectAnswerer.TryAnswerAsync`:
     - Quando `job.Chat` for `true`:
       - Usar `SubtaskPrompt.BuildChat` (via `SubtaskRunRequest(..., Chat: true)`).
       - Resolver os `McpServers` do workspace cruzando `detail.Workspace.McpServers` com `options.Value.McpServers` e repassar em `WorkerSettings(..., McpServers: resolved, ChatMode: true)`.
       - **Pular** `SnapshotAsync` antes/depois (não falhar por `RepoChangedReason`).

---

## Etapa 4 — `RepoPath == null` no modo Chat e ordem de resolução do Workspace

1. **`src/Capataz.Core/Jobs/JobService.cs` (`ValidateAsync` e `PrepareAsync`):**
   - Resolver `workspaceId` **antes** da validação de `repoPath`, herdando `detail.Workspace.RepoPath`, `detail.Workspace.DefaultMode`, `detail.Workspace.DefaultWorker` e `detail.Workspace.DefaultModel` quando não vierem no request.
   - Calcular `isChat = request.Chat ?? string.Equals(detail?.Workspace.DefaultMode, WorkspaceModes.Chat, StringComparison.OrdinalIgnoreCase)`.
   - Quando `isChat == true`:
     - Fazer bypass do `ClaudeRouter`: montar `RouteDecision` direta (`Question: true`, `Plan: false`, worker = primeiro worker de `request.AllowedWorkers` ou `detail?.Workspace.DefaultWorker` ou fallback padrão elegível).
     - Se `repoPath` for nulo ou vazio, aceitar sem erro (`RepoRoot = ""`, `BaseRef = ""`, `BaseCommit = ""`).
   - Quando `isChat == false` e `repoPath` for nulo ou vazio: manter o erro de validação exigindo repositório Git.

2. **`src/Capataz.Core/Jobs/DirectAnswerer.cs`:**
   - Quando `string.IsNullOrEmpty(job.RepoPath)`:
     - Pular `git rev-parse HEAD`, `SnapshotAsync` e `RepoMapAsync`.
     - Definir `workingDirectory` como `Path.Combine(_paths.Root, "workspace-files", job.WorkspaceId ?? "chat")`, chamando `Directory.CreateDirectory` antes de executar o worker.

---

## Etapa 5 — Endpoints e UI mínima

1. **`src/Capataz.Server/WorkspaceEndpoints.cs`:**
   - Validar `request.DefaultMode` com `WorkspaceModes.IsValid` em `CreateWorkspaceAsync` e `UpdateWorkspaceAsync`.
   - Adicionar `GET /workspaces/mcp-servers` retornando apenas nomes e tipos configurados em `CapatazOptions.McpServers` (nunca expor `Headers`, `Env` ou credenciais).

2. **`src/Capataz.Web/src/types.ts`, `workspaces.ts` e `WorkspaceHub.tsx`:**
   - Adicionar `defaultMode?: 'code' | 'chat'` e `mcpServers?: string[]` nos tipos e no formulário de edição do Workspace (listando servidores via `GET /workspaces/mcp-servers`).
   - Ao enviar uma mensagem dentro de um Workspace, permitir alternar `Chat` vs `Code` (padrão = `workspace.defaultMode`), enviando `chat: true` em `POST /jobs` quando em modo `Chat`.

---

## Etapa 6 — Testes e Verificação

Adicionar testes unitários em `tests/Capataz.Tests/`:
1. **`ClaudeWorker`:** `BuildArguments` com `mcpConfigPath` + `McpServers` (valida `--mcp-config`, `--strict-mcp-config`, `--allowedTools`, `--tools Read,Glob,Grep` em `ChatMode`) e sem MCP (comportamento inalterado).
2. **`SubtaskPrompt`:** `BuildChat` inclui `projectContext` e mensagem, e **não** inclui `"about the code in this repository"` nem `WorkerPrompts.ReadOnly`.
3. **`SqliteWorkspaceStore`:** persistência e leitura de `DefaultMode` e `McpServers`.
4. **`JobService`:** `chat: true` + `workspaceId` sem `repoPath` é aceito; `chat: false` sem `repoPath` lança `JobValidationException`.
5. **`DirectAnswerer`:** execução em modo `Chat` sem `RepoPath` usando `workspace-files/{workspaceId}` e sem falha por `SnapshotAsync`.

Comandos de validação obrigatórios após implementar:
- `dotnet build Capataz.sln`
- `dotnet test tests/Capataz.Tests/Capataz.Tests.csproj --filter "FullyQualifiedName~Workspace|FullyQualifiedName~ClaudeWorker|FullyQualifiedName~SubtaskPrompt|FullyQualifiedName~DirectAnswerer"`
- `npm run build` em `src/Capataz.Web`

---

## Exemplo de configuração após implementação (`capataz.json`)

```json
{
  "McpServers": {
    "vault": {
      "Type": "http",
      "Url": "https://seu-homelab/vault/mcp",
      "Headers": { "Authorization": "Bearer ..." }
    },
    "vault-youtube": {
      "Type": "http",
      "Url": "https://seu-homelab/yt/mcp",
      "Headers": { "Authorization": "Bearer ..." }
    }
  }
}
```
