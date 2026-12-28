# Projetos e separação de sessões (Workspaces) — Implementation Plan

> **For agentic workers:** Siga este plano tarefa por tarefa (T01 → T14), respeitando as dependências entre ondas. Use checkbox (`- [ ]`) para acompanhar o progresso.

**Goal:** Implementar projetos de primeira classe (`Workspace` no backend/SQLite, exibidos como **Projetos** na Web UI) com contexto compartilhado (instruções, arquivos do repo e notas, memória `inherit`/`project_only`, defaults operacionais) e sessões estritamente isoladas com ciclo de vida completo (renomear, mover, fixar, arquivar e `/separar`), no modelo de Claude Projects e ChatGPT Projects.

**Architecture:** Tabelas mutáveis (`workspaces`, `workspace_context_items`, `thread_metadata`) e coluna opcional `WorkspaceId` em `repo_memories` no `CapatazDbContext` (SQLite), mantendo `events` estritamente append-only; `WorkspaceContextBuilder` monta o bloco de contexto cacheável para `LeadPrompt.StablePrefix` e `SubtaskPrompt`; `WorkspaceEndpoints` expõe `/workspaces` e `/threads`; a Web UI ganha `workspaces.ts` + `WorkspaceHub.tsx` (`#/projeto/<id>`) + sidebar em 3 zonas sem duplicação.

**Tech Stack:** .NET 10 (Minimal API, EF Core SQLite, xUnit), Preact + `@preact/signals` + TypeScript (Vite).

**Spec:** `docs/superpowers/specs/2026-12-13-projetos-sessoes-design.md`

---

## Situação em 28/12/2026

Conferida por leitura do código, dos testes e do `git log`; nenhum build ou teste foi rodado nesta conferência.

| Tarefa | Situação | Evidência |
|---|---|---|
| T01 | Feita | `Workspaces/WorkspaceModels.cs`, `IWorkspaceStore.cs`; `eed681db` |
| T02 | Feita | migração `20261213120000_AddWorkspacesAndThreads`; `WorkspaceMigrationTests`; `1a49a9bc` |
| T03 | Feita | `SqliteWorkspaceStore.cs`; `WorkspaceStoreTests`; `17523a69` |
| T04 | Feita | `SqliteThreadMetadataStore.cs`; `ThreadMetadataStoreTests` |
| T05 | Feita | `WorkspaceContextBuilder.cs`; `WorkspaceContextBuilderTests`; `fa503baa` |
| T06 | Feita | `Memory/SqliteRepoMemoryStore.cs`; `WorkspaceMemoryTests`; `5bd42872` |
| T07 | Feita | `JobState.cs`, `ApiModels.cs`, `JobSummaryCache.cs`; `WorkspaceJobProjectionTests`; `e25c3834` |
| T08 | Feita | `LeadPrompt.cs`, `SubtaskPrompt.cs`; `WorkspacePromptTests` |
| T09 | Feita | `JobService/JobRequestValidator.cs`, `RepoMemoryConsolidator.cs`; `WorkspaceJobFlowTests`; `1c60f3b5` |
| T10 | Feita | `WorkspaceEndpoints.cs`, `ServiceCollectionExtensions.Workspaces.cs`; `WorkspaceEndpointsTests`; `93a0e9e6` |
| T11 | Feita | `src/Capataz.Web/src/workspaces.ts`; `1a3c75ae` |
| T12 | Feita | `WorkspaceHub.tsx`, rota `#/projeto/`; `b76e342b` |
| T13 | Feita | `sidebar/ProjectTree.tsx`, `sidebar/SessionRow.tsx`, `CommandPalette.tsx`, `/separar`; `23d9db13`, `6eef3655` |
| T14 | Feita | `9ce30e4f`; a documentação dos projetos está hoje em `docs/cli-ui-budget.md`, não no `README.md` |

---

## Guia de Execução 100% com Modelos Free do OpenRouter (`opencode`)

Este plano foi fatiado para rodar do início ao fim usando apenas os modelos gratuitos do OpenRouter configurados no `opencode` (`nvidia/nemotron-3-ultra-550b-a55b:free`, `google/gemma-4-31b-it:free`, `openrouter/free`), **sem exigir Claude ou Codex**:

### 1. Pré-requisitos
- `OPENROUTER_API_KEY` definida no ambiente.
- `Capataz:OpenCode:Enabled = true` na config da máquina ou `config/base.json`.
- Conferir saúde antes de começar:
  ```powershell
  capataz doctor
  ```

### 2. Comando padrão por tarefa
Execute **uma tarefa por vez** (ou no máximo **2 paralelas** na Onda 1) usando `--skip-plan` (este documento já é o plano detalhado; não gaste cota de Lead) e `--workers opencode`:

```powershell
capataz run --workers opencode --skip-plan --test "dotnet test tests/Capataz.Tests --filter <Filtro>" "<Prompt pronto da tarefa>"
```

Para tarefas puramente de frontend (T11–T13), passe o comando de build do Vite no `--test`:
```powershell
capataz run --workers opencode --skip-plan --test "npm run build --prefix src/Capataz.Web" "<Prompt pronto da tarefa>"
```

### 3. Boas práticas anti-429 / anti-falha com modelos free
- **Respeite o teto do OpenRouter free:** 20 req/min e limite diário de requisições. Se uma tarefa tomar 429/rate-limit, aguarde 30–60 s antes de disparar a próxima.
- **Não pule a ordem das ondas:** T01 e T02 travam todos os contratos C# e o schema SQLite. Quando T01/T02 estão corretas, T03–T08 exigem pouquíssimo raciocínio de design do modelo free.
- **Faça commit ao concluir cada tarefa:** se a tarefa seguinte desviar, `git reset --hard` volta limpo em segundos. Nunca inclua menção a IA/Claude nas mensagens de commit.
- **Fechamento de cada onda:** rode `dotnet build Capataz.sln && dotnet test tests/Capataz.Tests` antes de abrir a onda seguinte.
- **Recuperação em caso de falha:** se um worker atingir `MaxSteps` com trabalho parcial ou falhar num teste, continue a partir do branch/erro específico passando apenas os arquivos daquela tarefa (não reescreva contratos da Onda 0).

---

## Global Constraints

- **Compatibilidade total:** `ProjectStore`, `ProjectGroup`, `ProjectInfo`, `ProjectEndpoints`, `<DataDirectory>/ui-state.json` e rotas `/ui/*` continuam intactos e funcionando.
- **Event log imutável:** `events` continua estritamente append-only (`CapatazDbContext.GuardAppendOnly` continua bloqueando `Modified`/`Deleted` apenas em `EventRecord`). Eventos antigos sem `WorkspaceId` devem carregar normalmente.
- **Segurança:** `WorkspaceContextBuilder` nunca pode ler arquivos fora do `repoRoot` (bloquear `..`, caminhos absolutos, escapes de diretório).
- **Zero quebra de assinatura:** toda adição em construtores (`JobService`, `JobRunner`, `DirectAnswerer`), interfaces (`IRepoMemoryStore`) ou records (`JobCreated`, `CreateJobRequest`, `LeadRequest`, `SubtaskRunRequest`, `RepoMemoryItem`, `JobSummary`) usa **parâmetros opcionais com default `null` no final**.
- **Commits:** sem qualquer menção a Claude/IA.
- **Verificação final obrigatória:** `dotnet build Capataz.sln && dotnet test tests/Capataz.Tests && npm run build --prefix src/Capataz.Web`.

## Review Focus

1. **Path traversal em `WorkspaceContextBuilder`:** itens `repo_path` com `../`, `C:\...`, `/etc/passwd` ou caminho fora do repo devem ser rejeitados/ignorados sem lançar exceção não tratada nem ler fora do `repoRoot`. Testado em T05.
2. **Isolamento estrito em `project_only`:** um job em workspace `project_only` não lê memórias globais (`WorkspaceId == null`) nem memórias de outro workspace no mesmo repositório. Testado em T06.
3. **Retrocompatibilidade do event log:** `JobProjection.Fold` e `JobSummaryCache` continuam funcionando em payloads antigos de `job.created` sem o campo `workspaceId`. Testado em T07.
4. **`DELETE /workspaces/{id}` preserva histórico:** excluir um workspace remove seus `workspace_context_items` (`CASCADE`), mas mantém todas as sessões e jobs em `thread_metadata` com `WorkspaceId = null` (`SET NULL`). Testado em T03 e T10.
5. **Sem duplicação na Sidebar:** ao mover uma sessão solta para um projeto (`PATCH /threads/{rootId}`), ela passa a aparecer dentro do projeto e desaparece de "Sessões soltas". Verificado em T13.

---

## Checklist de Ondas

- [x] **Onda 0 (Contratos & Schema):** `T01` → `T02` | Verificação: `dotnet build Capataz.sln && dotnet test tests/Capataz.Tests --filter WorkspaceMigrationTests`
- [x] **Onda 1 (Stores, Contexto & Memória):** `T03`, `T04`, `T05`, `T06` | Verificação: `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~Workspace|FullyQualifiedName~ThreadMetadata"`
- [x] **Onda 2 (Eventos, Prompts & Pipeline de Jobs):** `T07`, `T08` → `T09` | Verificação: `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~Workspace"`
- [x] **Onda 3 (API HTTP & DI):** `T10` | Verificação: `dotnet test tests/Capataz.Tests --filter WorkspaceEndpointsTests`
- [x] **Onda 4 (Estado Frontend):** `T11` | Verificação: `npm run build --prefix src/Capataz.Web`
- [x] **Onda 5 (Web UI — Hub, Sidebar, Pane & Paleta):** `T12` → `T13` | Verificação: `npm run build --prefix src/Capataz.Web`
- [x] **Onda 6 (Acabamento, Docs & Suíte Completa):** `T14` | Verificação: `dotnet build Capataz.sln && dotnet test tests/Capataz.Tests && npm run build --prefix src/Capataz.Web`

---

### T01: Contratos e modelos de domínio (`WorkspaceModels` e `IWorkspaceStore`)

**Depende de:** —
**Arquivos:**
- Create: `src/Capataz.Core/Workspaces/WorkspaceModels.cs`
- Create: `src/Capataz.Core/Workspaces/IWorkspaceStore.cs`

**Arquivo-modelo de referência no repo:** `src/Capataz.Core/Memory/RepoMemory.cs`

**Contratos / Assinaturas exatas:**
```csharp
namespace Capataz.Core.Workspaces;

public static class WorkspaceMemoryModes
{
    public const string Inherit = "inherit";
    public const string ProjectOnly = "project_only";
    public static bool IsValid(string? value) =>
        string.Equals(value, Inherit, StringComparison.OrdinalIgnoreCase)
        || string.Equals(value, ProjectOnly, StringComparison.OrdinalIgnoreCase);
}

public static class WorkspaceContextKinds
{
    public const string RepoPath = "repo_path";
    public const string Note = "note";
    public static bool IsValid(string? value) =>
        string.Equals(value, RepoPath, StringComparison.OrdinalIgnoreCase)
        || string.Equals(value, Note, StringComparison.OrdinalIgnoreCase);
}

public sealed record Workspace(
    string Id,
    string Name,
    string? Description,
    string? Icon,
    string? Color,
    string? RepoPath,
    string? DefaultBaseRef,
    string? Instructions,
    string MemoryMode,
    string? DefaultWorker,
    string? DefaultModel,
    string? TestCommand,
    string? BuildCommand,
    bool? AutoMerge,
    DateTimeOffset? ArchivedAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record WorkspaceSummary(
    Workspace Workspace,
    int ActiveThreads,
    int ContextItemCount);

public sealed record WorkspaceContextItem(
    string Id,
    string WorkspaceId,
    string Kind,
    string Label,
    string Value,
    bool Pinned,
    int SortOrder,
    DateTimeOffset CreatedAt);

public sealed record WorkspaceDetail(
    Workspace Workspace,
    IReadOnlyList<WorkspaceContextItem> ContextItems);

public sealed record WorkspaceUpsert(
    string Name,
    string? Description = null,
    string? Icon = null,
    string? Color = null,
    string? RepoPath = null,
    string? DefaultBaseRef = null,
    string? Instructions = null,
    string? MemoryMode = null,
    string? DefaultWorker = null,
    string? DefaultModel = null,
    string? TestCommand = null,
    string? BuildCommand = null,
    bool? AutoMerge = null,
    bool? Archived = null);

public sealed record WorkspaceContextItemCreate(
    string Kind,
    string Label,
    string Value,
    bool Pinned = false,
    int? SortOrder = null);

public sealed record ThreadMetadata(
    string RootJobId,
    string? WorkspaceId,
    string? Title,
    bool Pinned,
    bool Archived,
    string? MovedFromWorkspaceId,
    string? SummaryCheckpoint,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record ThreadMetadataPatch(
    string? WorkspaceId = null,
    bool ClearWorkspace = false,
    string? Title = null,
    bool ClearTitle = false,
    bool? Pinned = null,
    bool? Archived = null,
    string? SummaryCheckpoint = null);

public sealed record ThreadSplitSeed(
    string SourceRootJobId,
    string? WorkspaceId,
    string? RepoPath,
    string? SuggestedBaseRef,
    string SummaryCheckpoint,
    bool ContextCut);
```

Em `IWorkspaceStore.cs`:
```csharp
namespace Capataz.Core.Workspaces;

public interface IWorkspaceStore
{
    Task<IReadOnlyList<WorkspaceSummary>> ListAsync(bool includeArchived = false, CancellationToken ct = default);
    Task<WorkspaceDetail?> GetAsync(string id, CancellationToken ct = default);
    Task<WorkspaceDetail> CreateAsync(WorkspaceUpsert input, CancellationToken ct = default);
    Task<WorkspaceDetail?> UpdateAsync(string id, WorkspaceUpsert input, CancellationToken ct = default);
    Task<bool> DeleteAsync(string id, CancellationToken ct = default);
    Task<WorkspaceContextItem?> AddContextItemAsync(string workspaceId, WorkspaceContextItemCreate input, CancellationToken ct = default);
    Task<bool> RemoveContextItemAsync(string workspaceId, string itemId, CancellationToken ct = default);
}

public interface IThreadMetadataStore
{
    Task<IReadOnlyList<ThreadMetadata>> ListAsync(string? workspaceId = null, bool includeArchived = false, CancellationToken ct = default);
    Task<ThreadMetadata?> GetAsync(string rootJobId, CancellationToken ct = default);
    Task<ThreadMetadata> EnsureAsync(string rootJobId, string? workspaceId = null, string? summaryCheckpoint = null, CancellationToken ct = default);
    Task<ThreadMetadata> PatchAsync(string rootJobId, ThreadMetadataPatch patch, CancellationToken ct = default);
    Task<bool> DeleteAsync(string rootJobId, CancellationToken ct = default);
}
```

**Verificação:** `dotnet build Capataz.sln`

**Prompt pronto para OpenRouter Free (`opencode`):**
> Crie apenas dois arquivos em `src/Capataz.Core/Workspaces/`: `WorkspaceModels.cs` e `IWorkspaceStore.cs` no namespace `Capataz.Core.Workspaces`, seguindo o estilo de `src/Capataz.Core/Memory/RepoMemory.cs`. Inclua `WorkspaceMemoryModes`, `WorkspaceContextKinds`, `Workspace`, `WorkspaceSummary`, `WorkspaceContextItem`, `WorkspaceDetail`, `WorkspaceUpsert`, `WorkspaceContextItemCreate`, `ThreadMetadata`, `ThreadMetadataPatch`, `ThreadSplitSeed`, `IWorkspaceStore` e `IThreadMetadataStore`. Apenas contratos e XML docs curtos, sem lógica de implementação.

---

### T02: Entidades EF Core e Migração SQLite `AddWorkspacesAndThreads`

**Depende de:** T01
**Arquivos:**
- Modify: `src/Capataz.Core/Persistence/EventStore.cs`
- Create: `src/Capataz.Core/Persistence/Migrations/20261213120000_AddWorkspacesAndThreads.cs`
- Create: `src/Capataz.Core/Persistence/Migrations/20261213120000_AddWorkspacesAndThreads.Designer.cs`
- Modify: `src/Capataz.Core/Persistence/Migrations/CapatazDbContextModelSnapshot.cs`
- Test: `tests/Capataz.Tests/WorkspaceMigrationTests.cs`

**Arquivo-modelo de referência no repo:**
- `src/Capataz.Core/Persistence/EventStore.cs`
- `src/Capataz.Core/Persistence/Migrations/20261209120000_AddRepoMemories.cs`
- `src/Capataz.Core/Persistence/Migrations/20261209120000_AddRepoMemories.Designer.cs`

**Contratos / Assinaturas exatas:**
- Em `EventStore.cs`:
  - Adicionar `public string? WorkspaceId { get; set; }` em `RepoMemoryRecord` + índice `(RepoKey, WorkspaceId, ExpiresAt)`.
  - Criar `WorkspaceRecord` (`workspaces`), `WorkspaceContextItemRecord` (`workspace_context_items` com FK `ON DELETE CASCADE` para `WorkspaceRecord`) e `ThreadMetadataRecord` (`thread_metadata` com PK `RootJobId` e FK `ON DELETE SET NULL` para `WorkspaceRecord`).
  - Adicionar `DbSet<WorkspaceRecord> Workspaces`, `DbSet<WorkspaceContextItemRecord> WorkspaceContextItems` e `DbSet<ThreadMetadataRecord> ThreadMetadata` em `CapatazDbContext`.
  - **Não alterar** `GuardAppendOnly()` (continua protegendo somente `EventRecord`).
- Criar a migration `20261213120000_AddWorkspacesAndThreads` + `.Designer.cs` + atualizar `CapatazDbContextModelSnapshot.cs` manualmente no padrão exato de `20261209120000_AddRepoMemories` (sem precisar de `dotnet ef`).

**Critérios de aceite e Testes obrigatórios (`WorkspaceMigrationTests.cs`):**
- `[Fact] public async Task MigrateAsync_creates_workspace_tables_and_repo_memory_column()` — aplica `MigrateAsync()` em SQLite em arquivo temporário, insere e lê `WorkspaceRecord`, `WorkspaceContextItemRecord`, `ThreadMetadataRecord` e `RepoMemoryRecord` com `WorkspaceId`.
- `[Fact] public async Task Deleting_workspace_cascades_context_items_and_nulls_thread_workspace()` — confirma `ON DELETE CASCADE` em `workspace_context_items` e `ON DELETE SET NULL` em `thread_metadata`.
- `[Fact] public async Task Events_table_remains_append_only_while_workspaces_are_mutable()` — confirma que atualizar/remover `WorkspaceRecord` funciona e atualizar `EventRecord` ainda lança `InvalidOperationException`.

**Verificação:** `dotnet test tests/Capataz.Tests --filter WorkspaceMigrationTests`

**Prompt pronto para OpenRouter Free (`opencode`):**
> Adicione as entidades mutáveis `WorkspaceRecord` (`workspaces`), `WorkspaceContextItemRecord` (`workspace_context_items`, FK cascade), `ThreadMetadataRecord` (`thread_metadata`, FK set null) e `WorkspaceId` nullable em `RepoMemoryRecord` dentro de `src/Capataz.Core/Persistence/EventStore.cs` (mantendo `GuardAppendOnly` apenas para `EventRecord`). Escreva a migration `20261213120000_AddWorkspacesAndThreads.cs`, `.Designer.cs` e atualize `CapatazDbContextModelSnapshot.cs` seguindo exatamente o modelo de `20261209120000_AddRepoMemories`. Crie `tests/Capataz.Tests/WorkspaceMigrationTests.cs` testando `MigrateAsync()`, cascade/set-null e `GuardAppendOnly()`.

---

### T03: `SqliteWorkspaceStore` + testes

**Depende de:** T02
**Arquivos:**
- Create: `src/Capataz.Core/Workspaces/SqliteWorkspaceStore.cs`
- Test: `tests/Capataz.Tests/WorkspaceStoreTests.cs`

**Arquivo-modelo de referência no repo:** `src/Capataz.Core/Memory/SqliteRepoMemoryStore.cs`

**Contratos / Assinaturas exatas:**
```csharp
namespace Capataz.Core.Workspaces;

public sealed class SqliteWorkspaceStore(
    IDbContextFactory<CapatazDbContext> factory,
    TimeProvider? time = null) : IWorkspaceStore
```
Regras:
- `SemaphoreSlim _writeLock = new(1, 1)` nas escritas.
- `CreateAsync`: valida `Name` não vazio (`ArgumentException` se vazio), valida `MemoryMode` (default `WorkspaceMemoryModes.Inherit`), gera `Id = Guid.CreateVersion7().ToString("N")`, retorna `WorkspaceDetail`.
- `UpdateAsync`: atualiza todos os campos mutáveis e `UpdatedAt`; `Archived == true` preenche `ArchivedAt` se nulo; `Archived == false` limpa `ArchivedAt`; `Archived == null` preserva estado atual. Retorna `null` se não existir.
- `ListAsync`: ordena por `UpdatedAt` decrescente, calcula `ActiveThreads` (`!Archived`) e `ContextItemCount`.
- `AddContextItemAsync`: valida `Kind` (`WorkspaceContextKinds`), valida `Label`/`Value` não vazios, gera `Id` UUIDv7 `"N"`, calcula próximo `SortOrder` quando omitido, atualiza `Workspace.UpdatedAt`. Retorna `null` se workspace não existir.
- `DeleteAsync`: remove workspace e retorna `true` (ou `false` se inexistente); `thread_metadata` mantém registros com `WorkspaceId = null`.

**Critérios de aceite e Testes obrigatórios (`WorkspaceStoreTests.cs`):**
- `[Fact] public async Task Create_and_get_workspace_roundtrips_all_fields()`
- `[Fact] public async Task List_filters_archived_and_counts_active_threads_and_items()`
- `[Fact] public async Task Update_changes_instructions_memory_mode_and_archive_state()`
- `[Fact] public async Task Add_and_remove_context_items_orders_pinned_and_sort_order()`
- `[Fact] public async Task Delete_workspace_preserves_threads_with_null_workspace()`

**Verificação:** `dotnet test tests/Capataz.Tests --filter WorkspaceStoreTests`

**Prompt pronto para OpenRouter Free (`opencode`):**
> Implemente `SqliteWorkspaceStore : IWorkspaceStore` em `src/Capataz.Core/Workspaces/SqliteWorkspaceStore.cs` usando `IDbContextFactory<CapatazDbContext>` e `SemaphoreSlim _writeLock` no padrão de `src/Capataz.Core/Memory/SqliteRepoMemoryStore.cs`. Implemente todos os métodos de `IWorkspaceStore` com validação de `Name`, `MemoryMode` e `Kind`. Crie `tests/Capataz.Tests/WorkspaceStoreTests.cs` cobrindo CRUD, arquivamento, contagens, itens de contexto e exclusão preservando `thread_metadata`.

---

### T04: `SqliteThreadMetadataStore` + testes

**Depende de:** T02
**Arquivos:**
- Create: `src/Capataz.Core/Workspaces/SqliteThreadMetadataStore.cs`
- Test: `tests/Capataz.Tests/ThreadMetadataStoreTests.cs`

**Arquivo-modelo de referência no repo:** `src/Capataz.Core/Memory/SqliteRepoMemoryStore.cs`

**Contratos / Assinaturas exatas:**
```csharp
namespace Capataz.Core.Workspaces;

public sealed class SqliteThreadMetadataStore(
    IDbContextFactory<CapatazDbContext> factory,
    TimeProvider? time = null) : IThreadMetadataStore
```
Regras:
- `EnsureAsync(rootJobId, workspaceId, summaryCheckpoint)`: se a linha já existe, preserva título/pin/arquivo existentes e preenche `WorkspaceId`/`SummaryCheckpoint` apenas se ainda nulos (ou se passados quando a linha é criada).
- `PatchAsync(rootJobId, patch)`: cria a linha sob demanda se o `rootJobId` ainda não tinha metadados (upsert).
  - Se `patch.ClearWorkspace` for `true`, define `WorkspaceId = null` e registra `MovedFromWorkspaceId = previousWorkspaceId` se havia um workspace anterior.
  - Se `patch.WorkspaceId` for não-nulo e diferente do atual, valida que o workspace destino existe (lança `KeyNotFoundException` se não existir), define `MovedFromWorkspaceId = previousWorkspaceId` (se o anterior não era nulo) e atualiza `WorkspaceId`.
  - Se `patch.ClearTitle` for `true`, limpa `Title = null`; senão se `patch.Title` != null, atualiza `Title` (trim).
  - Atualiza `Pinned`, `Archived`, `SummaryCheckpoint` quando informados, além de `UpdatedAt`.
- `ListAsync(workspaceId, includeArchived)`: ordena por `Pinned` desc, depois `UpdatedAt` desc.

**Critérios de aceite e Testes obrigatórios (`ThreadMetadataStoreTests.cs`):**
- `[Fact] public async Task Ensure_creates_metadata_idempotently()`
- `[Fact] public async Task Patch_creates_missing_row_and_sets_title_pinned_archived()`
- `[Fact] public async Task Moving_between_workspaces_records_moved_from_workspace_id()`
- `[Fact] public async Task ClearWorkspace_detaches_thread_to_null()`
- `[Fact] public async Task Moving_to_unknown_workspace_throws_KeyNotFoundException()`

**Verificação:** `dotnet test tests/Capataz.Tests --filter ThreadMetadataStoreTests`

**Prompt pronto para OpenRouter Free (`opencode`):**
> Implemente `SqliteThreadMetadataStore : IThreadMetadataStore` em `src/Capataz.Core/Workspaces/SqliteThreadMetadataStore.cs` seguindo `SqliteRepoMemoryStore.cs`. Suporte upsert em `EnsureAsync` e `PatchAsync`, `ClearWorkspace`/`ClearTitle`, validação de workspace destino existente (`KeyNotFoundException`), gravação de `MovedFromWorkspaceId` quando a sessão troca de workspace e ordenação `Pinned` desc + `UpdatedAt` desc em `ListAsync`. Crie `tests/Capataz.Tests/ThreadMetadataStoreTests.cs`.

---

### T05: `WorkspaceContextBuilder` (orçamento e proteção contra path traversal)

**Depende de:** T01
**Arquivos:**
- Create: `src/Capataz.Core/Workspaces/WorkspaceContextBuilder.cs`
- Test: `tests/Capataz.Tests/WorkspaceContextBuilderTests.cs`

**Arquivo-modelo de referência no repo:** `src/Capataz.Core/Jobs/Conversation.cs`

**Contratos / Assinaturas exatas:**
```csharp
namespace Capataz.Core.Workspaces;

public static class WorkspaceContextBuilder
{
    public const int DefaultMaxChars = 16_000;
    public const int MaxFileChars = 4_000;

    /// <summary>
    /// Monta o bloco Markdown estável do projeto (instruções + conhecimento), retornando null quando vazio.
    /// </summary>
    public static async Task<string?> BuildAsync(
        WorkspaceDetail detail,
        string? repoRoot,
        int maxChars = DefaultMaxChars,
        CancellationToken ct = default);
}
```
Regras:
- Se `Instructions` e `ContextItems` estiverem ambos vazios, retorna `null`.
- Bloco 1: `## Project instructions\n{instructions.Trim()}` (quando presente).
- Bloco 2: `## Project knowledge` iterando `detail.ContextItems` ordenado por `Pinned` desc, `SortOrder` asc:
  - `note`: inclui `### {item.Label}\n{item.Value.Trim()}` respeitando o orçamento restante.
  - `repo_path`: se `repoRoot` existir, normaliza e valida que `item.Value` é relativo (`!Path.IsPathRooted(value)`), combina `Path.GetFullPath(Path.Combine(repoRootFull, value))` e garante que inicia com `repoRootFull` seguido de separador de diretório (bloqueia `..` e fuga do root). Se o arquivo não existir ou escapar do root, ignora silenciosamente (ou anota `[file unavailable: ...]` se seguro, sem vazar conteúdo). Se existir e couber no orçamento restante, lê até `MaxFileChars` chars (adicionando `\n[... truncated]` se cortado); se o orçamento restante não comportar o conteúdo, acumula em `overflowPaths` para listar ao final em `### Additional project files (read on demand)`.

**Critérios de aceite e Testes obrigatórios (`WorkspaceContextBuilderTests.cs`):**
- `[Fact] public async Task Returns_null_when_no_instructions_and_no_items()`
- `[Fact] public async Task Includes_instructions_notes_and_repo_files_in_order()`
- `[Fact] public async Task Rejects_path_traversal_and_absolute_paths()` (testa `../secret.txt` e caminho absoluto fora do temp dir)
- `[Fact] public async Task Truncates_large_files_and_moves_overflow_to_read_on_demand_list()`

**Verificação:** `dotnet test tests/Capataz.Tests --filter WorkspaceContextBuilderTests`

**Prompt pronto para OpenRouter Free (`opencode`):**
> Implemente `WorkspaceContextBuilder` em `src/Capataz.Core/Workspaces/WorkspaceContextBuilder.cs` com `BuildAsync(WorkspaceDetail detail, string? repoRoot, int maxChars = 16000, CancellationToken ct = default)`. Renderize `## Project instructions` e `## Project knowledge` (notas e arquivos `repo_path` lidos com validação estrita anti-path-traversal via `Path.GetFullPath`, limite de 4000 chars por arquivo e fallback `### Additional project files (read on demand)` quando exceder `maxChars`). Crie `tests/Capataz.Tests/WorkspaceContextBuilderTests.cs`.

---

### T06: Memória escopada por Workspace (`inherit` vs. `project_only`)

**Depende de:** T02
**Arquivos:**
- Modify: `src/Capataz.Core/Memory/RepoMemory.cs`
- Modify: `src/Capataz.Core/Memory/SqliteRepoMemoryStore.cs`
- Modify: `src/Capataz.Core/Memory/RepoMemoryConsolidator.cs`
- Test: `tests/Capataz.Tests/WorkspaceMemoryTests.cs`

**Arquivo-modelo de referência no repo:** `src/Capataz.Core/Memory/SqliteRepoMemoryStore.cs`

**Contratos / Assinaturas exatas:**
- `RepoMemoryItem`: adicionar `string? WorkspaceId = null` como último parâmetro opcional.
- `IRepoMemoryStore.RelevantAsync`: manter assinatura compatível com parâmetros opcionais no final (ou default interface method delegando para a versão com `workspaceId`, sem quebrar implementações falsas em testes existentes!):
  ```csharp
  Task<IReadOnlyList<RepoMemoryItem>> RelevantAsync(
      string repoKey, string prompt, IReadOnlyList<string> files, int max, DateTimeOffset now, CancellationToken ct);

  Task<IReadOnlyList<RepoMemoryItem>> RelevantAsync(
      string repoKey, string prompt, IReadOnlyList<string> files, int max, DateTimeOffset now,
      string? workspaceId, string memoryMode, CancellationToken ct) =>
      RelevantAsync(repoKey, prompt, files, max, now, ct);
  ```
  *(Nota: usar DIM com overload preserva 100% de compatibilidade com eventuais mocks/fakes de `IRepoMemoryStore` nos testes existentes!)*
- Em `SqliteRepoMemoryStore`:
  - `AddAsync`: persiste `WorkspaceId = item.WorkspaceId` em `RepoMemoryRecord`.
  - `RelevantAsync(..., string? workspaceId, string memoryMode, CancellationToken ct)`:
    - Se `workspaceId` não é nulo e `memoryMode == WorkspaceMemoryModes.ProjectOnly`: filtra `x.WorkspaceId == workspaceId`.
    - Se `workspaceId` não é nulo e `memoryMode == WorkspaceMemoryModes.Inherit`: filtra `x.WorkspaceId == null || x.WorkspaceId == workspaceId`.
    - Se `workspaceId` é nulo (job fora de projeto): filtra `x.WorkspaceId == null` (ou todos se legado — mantenha `x.WorkspaceId == null` para que memórias `project_only` não vazem para sessões soltas!).
    - Verifique antes `tests/` para garantir que nenhum teste existente que cria `RepoMemoryItem` sem `WorkspaceId` quebre: como `WorkspaceId == null` é o padrão, jobs sem `workspaceId` continuam lendo todas as memórias com `WorkspaceId == null`.
- Em `RepoMemoryConsolidator`: ao criar `RepoMemoryItem`, passa `WorkspaceId: created.WorkspaceId` (quando T07 ainda não adicionou `WorkspaceId` em `JobCreated`, veja dependência: T06 pode usar `string? workspaceId = null` ou esperar `JobCreated.WorkspaceId` — **para manter Onda 1 independente de T07, em T06 adicione `WorkspaceId` em `RepoMemoryItem` e `SqliteRepoMemoryStore`, e passe `WorkspaceId` no `RepoMemoryConsolidator` em T09 ou já adicione `string? WorkspaceId = null` em `JobCreated` em T07**. Melhor ainda: deixe `RepoMemoryConsolidator` pronto via reflexão? Não — em T06 o `RepoMemoryConsolidator` recebe método ou lê `created` depois que T07 rodar, OU T06 apenas lê uma interface/helper, OU **T07 roda antes / T09 faz o fio de `created.WorkspaceId` no `RepoMemoryConsolidator`**! Vamos deixar explícito: T06 implementa `RepoMemory.cs` + `SqliteRepoMemoryStore.cs` + método interno/overload em `RepoMemoryConsolidator.cs`, e T09 liga `created.WorkspaceId` no `RepoMemoryConsolidator.cs`!).

**Critérios de aceite e Testes obrigatórios (`WorkspaceMemoryTests.cs`):**
- `[Fact] public async Task ProjectOnly_mode_returns_only_memories_of_that_workspace()`
- `[Fact] public async Task Inherit_mode_returns_global_and_workspace_memories_but_not_other_workspaces()`
- `[Fact] public async Task Global_job_does_not_read_workspace_scoped_memories()`

**Verificação:** `dotnet test tests/Capataz.Tests --filter WorkspaceMemoryTests`

**Prompt pronto para OpenRouter Free (`opencode`):**
> Estenda `RepoMemoryItem` em `src/Capataz.Core/Memory/RepoMemory.cs` adicionando `string? WorkspaceId = null` no final, e adicione um overload com default interface implementation em `IRepoMemoryStore` para `RelevantAsync(..., string? workspaceId, string memoryMode, CancellationToken ct)` sem quebrar implementações existentes. Atualize `SqliteRepoMemoryStore.cs` para gravar `WorkspaceId` e filtrar `project_only` (somente `WorkspaceId == workspaceId`), `inherit` (`WorkspaceId == null || WorkspaceId == workspaceId`) e jobs sem workspace (`WorkspaceId == null`). Crie `tests/Capataz.Tests/WorkspaceMemoryTests.cs`.

---

### T07: Propagar `WorkspaceId` nos modelos de Job, Eventos e Cache

**Depende de:** T01
**Arquivos:**
- Modify: `src/Capataz.Core/Jobs/JobModels.cs`
- Modify: `src/Capataz.Core/Events/JobEvents.cs`
- Modify: `src/Capataz.Core/Jobs/JobState.cs`
- Modify: `src/Capataz.Core/Api/ApiModels.cs`
- Modify: `src/Capataz.Server/JobSummaryCache.cs`
- Test: `tests/Capataz.Tests/WorkspaceJobProjectionTests.cs`

**Arquivo-modelo de referência no repo:** `src/Capataz.Core/Jobs/JobState.cs`

**Contratos / Assinaturas exatas:**
- `CreateJobRequest` (`JobModels.cs`): adicionar `string? WorkspaceId = null` no fim.
- `JobCreated` (`JobEvents.cs`): adicionar `string? WorkspaceId = null` no fim.
- `JobState` (`JobState.cs`): adicionar `public string? WorkspaceId { get; init; }` e preencher em `JobProjection.Fold` a partir de `JobAccepted.Request.WorkspaceId` (enquanto `Preparing`) e de `JobCreated.WorkspaceId`.
- `JobSummary` (`ApiModels.cs`): adicionar `string? WorkspaceId = null` no fim.
- `JobSummaryCache.ToSummary` (`JobSummaryCache.cs`): mapear `WorkspaceId: state.WorkspaceId`.

**Critérios de aceite e Testes obrigatórios (`WorkspaceJobProjectionTests.cs`):**
- `[Fact] public void Fold_preserves_workspace_id_from_accepted_and_created_events()`
- `[Fact] public void Fold_handles_legacy_job_created_json_without_workspace_id()`
- `[Fact] public void ToSummary_maps_workspace_id()`

**Verificação:** `dotnet test tests/Capataz.Tests --filter WorkspaceJobProjectionTests`

**Prompt pronto para OpenRouter Free (`opencode`):**
> Adicione `string? WorkspaceId = null` ao final de `CreateJobRequest` (`JobModels.cs`), `JobCreated` (`JobEvents.cs`), `JobSummary` (`ApiModels.cs`), `JobState` (`JobState.cs`) e propague em `JobProjection.Fold` (inclusive de `JobAccepted`) e `JobSummaryCache.ToSummary`. Garanta retrocompatibilidade total com eventos JSON antigos sem `workspaceId`. Crie `tests/Capataz.Tests/WorkspaceJobProjectionTests.cs`.

---

### T08: Injetar `ProjectContext` nos prompts do Lead e Workers

**Depende de:** T01
**Arquivos:**
- Modify: `src/Capataz.Core/Jobs/ILead.cs`
- Modify: `src/Capataz.Core/Jobs/ISubtaskRunner.cs`
- Modify: `src/Capataz.Core/Jobs/LeadPrompt.cs`
- Modify: `src/Capataz.Core/Jobs/SubtaskPrompt.cs`
- Test: `tests/Capataz.Tests/WorkspacePromptTests.cs`

**Arquivo-modelo de referência no repo:** `src/Capataz.Core/Jobs/LeadPrompt.cs`

**Contratos / Assinaturas exatas:**
- `LeadRequest` (`ILead.cs`): adicionar `string? ProjectContext = null` ao final.
- `SubtaskRunRequest` (`ISubtaskRunner.cs`): adicionar `string? ProjectContext = null` ao final.
- `LeadPrompt.StablePrefix`: se `!string.IsNullOrWhiteSpace(request.ProjectContext)`, acrescentar `request.ProjectContext.TrimEnd()` + linha em branco **após** o bloco `RepoMap` e **antes** de `DynamicSectionHeader` (preservando o cache de prefixo por projeto+commit).
- `SubtaskPrompt.Build`: se `!string.IsNullOrWhiteSpace(request.ProjectContext)`, acrescentar `request.ProjectContext.TrimEnd()` + linha em branco **antes** de `AppendConversation`.
- `SubtaskPrompt.BuildQuestion`: passar `request.ProjectContext` e inserir **após** `Repository map` e **antes** de `AppendConversation`.

**Critérios de aceite e Testes obrigatórios (`WorkspacePromptTests.cs`):**
- `[Fact] public void LeadPrompt_without_project_context_is_unchanged()`
- `[Fact] public void LeadPrompt_places_project_context_inside_stable_prefix_before_dynamic_header()`
- `[Fact] public void SubtaskPrompt_includes_project_context_for_change_and_question_modes()`

**Verificação:** `dotnet test tests/Capataz.Tests --filter WorkspacePromptTests`

**Prompt pronto para OpenRouter Free (`opencode`):**
> Adicione `string? ProjectContext = null` ao final de `LeadRequest` (`ILead.cs`) e `SubtaskRunRequest` (`ISubtaskRunner.cs`). Em `LeadPrompt.StablePrefix`, insira `ProjectContext` após `RepoMap` (antes de `DynamicSectionHeader`). Em `SubtaskPrompt.Build` e `BuildQuestion`, insira `ProjectContext` antes de `AppendConversation`. Quando nulo/vazio, o texto gerado deve permanecer idêntico ao atual. Crie `tests/Capataz.Tests/WorkspacePromptTests.cs`.

---

### T09: Integrar Workspaces e Threads no fluxo de `JobService`, `JobRunner`, `DirectAnswerer` e `RepoMemoryConsolidator`

**Depende de:** T03, T04, T05, T06, T07, T08
**Arquivos:**
- Modify: `src/Capataz.Core/Jobs/JobService.cs`
- Modify: `src/Capataz.Core/Jobs/JobRunner.cs`
- Modify: `src/Capataz.Core/Jobs/DirectAnswerer.cs`
- Modify: `src/Capataz.Core/Memory/RepoMemoryConsolidator.cs`
- Test: `tests/Capataz.Tests/WorkspaceJobFlowTests.cs`

**Arquivo-modelo de referência no repo:** `src/Capataz.Core/Jobs/JobService.cs`

**Contratos / Assinaturas exatas:**
- Adicionar `IWorkspaceStore? workspaces = null, IThreadMetadataStore? threads = null` ao **fim** dos construtores de `JobService` e `JobRunner`, e `IWorkspaceStore? workspaces = null` ao **fim** do construtor de `DirectAnswerer`.
- Em `JobService.ValidateAsync`:
  - Resolve `workspaceId = request.WorkspaceId?.Trim()` (se nulo e `previous != null`, tenta herdar `previous.WorkspaceId`, ou da `thread_metadata` da raiz se existir).
  - Se `workspaceId` não for nulo e `workspaces != null`: busca `detail = await workspaces.GetAsync(workspaceId, ct)`; se nulo, adiciona erro de validação `"workspaceId"` (`"Workspace '{workspaceId}' not found."`).
  - Se `detail != null`: herda `RepoPath` (quando não veio de `previous` nem do `request`), `BaseRef` (`detail.Workspace.DefaultBaseRef` quando `request.BaseRef` veio vazio e não há `previous`), `TestCommand`/`BuildCommand` (quando não vieram no `request` e não há `previous`), `AllowedWorkers` (quando `request.AllowedWorkers` é nulo, não há `previous` e `detail.Workspace.DefaultWorker` está configurado) e `Model` (quando `request.Model` é nulo e `detail.Workspace.DefaultModel` está configurado).
  - Grava `WorkspaceId` no `JobCreated` e no `JobAccepted`.
  - Quando o job é raiz (`ContinuesFrom == null`) e tem `workspaceId != null` + `threads != null`: chama `await threads.EnsureAsync(jobId, workspaceId, null, ct)` ao aceitar/criar o job.
- Em `JobRunner` e `DirectAnswerer`:
  - Helper para carregar `WorkspaceDetail` se `job.WorkspaceId != null && workspaces != null` e gerar `projectContext` via `WorkspaceContextBuilder.BuildAsync(detail, job.RepoPath, WorkspaceContextBuilder.DefaultMaxChars, ct)`.
  - Passar `ProjectContext: projectContext` para `LeadRequest` e `SubtaskRunRequest`.
  - Em `JobRunner.MemoryAsync`, se houver workspace, chamar o overload `memory.RelevantAsync(..., job.WorkspaceId, detail.Workspace.MemoryMode, ct)`.
- Em `RepoMemoryConsolidator.ConsolidateAsync`: preencher `WorkspaceId: created.WorkspaceId` nos `RepoMemoryItem` gravados.

**Critérios de aceite e Testes obrigatórios (`WorkspaceJobFlowTests.cs`):**
- `[Fact] public async Task CreateJob_with_workspace_inherits_repo_baseRef_commands_and_creates_thread_metadata()`
- `[Fact] public async Task CreateJob_with_unknown_workspace_throws_JobValidationException()`
- `[Fact] public async Task Continuation_inherits_workspace_id_and_context_without_cross_thread_leak()`
- `[Fact] public async Task RepoMemoryConsolidator_persists_workspace_id_from_job_created()`

**Verificação:** `dotnet test tests/Capataz.Tests --filter WorkspaceJobFlowTests`

**Prompt pronto para OpenRouter Free (`opencode`):**
> Conecte `IWorkspaceStore` e `IThreadMetadataStore` (como parâmetros opcionais no fim dos construtores) em `JobService.cs`, `JobRunner.cs`, `DirectAnswerer.cs`, e propague `created.WorkspaceId` em `RepoMemoryConsolidator.cs`. Em `JobService`, valide `WorkspaceId`, herde defaults (`RepoPath`, `DefaultBaseRef`, `TestCommand`, `BuildCommand`, `DefaultWorker`, `DefaultModel`) quando não explícitos no request, e crie `thread_metadata` via `EnsureAsync` para jobs raiz. Em `JobRunner` e `DirectAnswerer`, monte `ProjectContext` com `WorkspaceContextBuilder` e use `WorkspaceId` + `MemoryMode` ao consultar `IRepoMemoryStore`. Crie `tests/Capataz.Tests/WorkspaceJobFlowTests.cs`.

---

### T10: Endpoints HTTP (`/workspaces`, `/threads`) e registro em DI

**Depende de:** T03, T04, T09
**Arquivos:**
- Create: `src/Capataz.Server/WorkspaceEndpoints.cs`
- Modify: `src/Capataz.Server/ServiceCollectionExtensions.cs`
- Modify: `src/Capataz.Server/Program.cs`
- Test: `tests/Capataz.Tests/WorkspaceEndpointsTests.cs`

**Arquivo-modelo de referência no repo:**
- `src/Capataz.Server/ProjectEndpoints.cs`
- `tests/Capataz.Tests/UiEndpointsTests.cs`

**Contratos / Assinaturas exatas:**
- `WorkspaceEndpoints.MapWorkspaceEndpoints(this IEndpointRouteBuilder app)`:
  - `GET /workspaces?includeArchived=false` → `200` `IReadOnlyList<WorkspaceSummary>`
  - `POST /workspaces` → `201` `WorkspaceDetail` (`400` ProblemDetails se `name` vazio ou `memoryMode` inválido)
  - `GET /workspaces/{id}` → `200` `WorkspaceDetail` (`404` se ausente)
  - `PUT /workspaces/{id}` → `200` `WorkspaceDetail` (`404` / `400`)
  - `DELETE /workspaces/{id}` → `200` `{ deleted = true }` (`404`)
  - `POST /workspaces/{id}/context` → `201` `WorkspaceContextItem` (`404` / `400` se `kind` inválido ou `label`/`value` vazio)
  - `DELETE /workspaces/{id}/context/{itemId}` → `204` (`404`)
  - `GET /threads?workspaceId=&includeArchived=false` → `200` `IReadOnlyList<ThreadMetadata>`
  - `PATCH /threads/{rootId}` → `200` `ThreadMetadata` (`404` se `workspaceId` destino não existir)
  - `POST /threads/{rootId}/split` → `200` `ThreadSplitSeed` (`404` se o job raiz não existir): usa `ConversationBuilder.BuildAsync(store, lastJobId, 4000, ct)` para resumir a conversa atual e devolve `WorkspaceId`, `RepoPath`, `SuggestedBaseRef` (`lastState.IntegrationBranch ?? lastState.BaseRef`), `SummaryCheckpoint` e `ContextCut`.
- Em `ServiceCollectionExtensions.cs`: registrar `AddSingleton<IWorkspaceStore, SqliteWorkspaceStore>()` e `AddSingleton<IThreadMetadataStore, SqliteThreadMetadataStore>()` e garantir que o DI resolva em `JobService`, `JobRunner` e `DirectAnswerer` (automaticamente se injetados por construtor ou explícito onde há factory lambda!). *Atenção:* verificar todas as chamadas `new JobRunner(...)`, `new JobService(...)` e `new DirectAnswerer(...)` em `ServiceCollectionExtensions.cs` para passar `sp.GetService<IWorkspaceStore>()` e `sp.GetService<IThreadMetadataStore>()`.
- Em `Program.cs`: chamar `app.MapWorkspaceEndpoints();` ao lado de `app.MapProjectEndpoints();`.

**Critérios de aceite e Testes obrigatórios (`WorkspaceEndpointsTests.cs`):**
- `[Fact] public async Task Crud_workspaces_and_context_items_roundtrips_over_http()`
- `[Fact] public async Task Post_workspace_rejects_blank_name_and_invalid_memory_mode()`
- `[Fact] public async Task Patch_thread_moves_between_workspaces_and_clear_workspace_detaches()`
- `[Fact] public async Task Post_thread_split_returns_checkpoint_and_suggested_branch()`
- `[Fact] public async Task Delete_workspace_keeps_jobs_and_clears_thread_workspace_id()`

**Verificação:** `dotnet test tests/Capataz.Tests --filter WorkspaceEndpointsTests`

**Prompt pronto para OpenRouter Free (`opencode`):**
> Crie `src/Capataz.Server/WorkspaceEndpoints.cs` (`MapWorkspaceEndpoints`) no padrão de `ProjectEndpoints.cs` implementando `/workspaces`, `/workspaces/{id}`, `/workspaces/{id}/context`, `/workspaces/{id}/context/{itemId}`, `/threads`, `/threads/{rootId}` e `/threads/{rootId}/split`. Registre `IWorkspaceStore` e `IThreadMetadataStore` como singletons em `ServiceCollectionExtensions.cs` (passando-os também nas factories de `JobService`, `JobRunner` e `DirectAnswerer` quando existirem) e mapeie `app.MapWorkspaceEndpoints()` em `Program.cs`. Crie `tests/Capataz.Tests/WorkspaceEndpointsTests.cs` seguindo `UiEndpointsTests.cs`.

---

### T11: Camada de estado frontend (`types.ts`, `workspaces.ts` e ganchos em `store.ts`)

**Depende de:** T10
**Arquivos:**
- Modify: `src/Capataz.Web/src/types.ts`
- Create: `src/Capataz.Web/src/workspaces.ts`
- Modify: `src/Capataz.Web/src/store.ts`

**Arquivo-modelo de referência no repo:** `src/Capataz.Web/src/store.ts`

**Contratos / Assinaturas exatas:**
- `types.ts`:
  - `workspaceId?: string | null;` em `JobSummary` (e herdado por `JobState`).
  - Interfaces `Workspace`, `WorkspaceSummary`, `WorkspaceContextItem`, `WorkspaceDetail`, `WorkspaceUpsert`, `ThreadMetadata`, `ThreadMetadataPatch`, `ThreadSplitSeed`.
- `workspaces.ts`:
  - Signals: `workspaces = signal<WorkspaceSummary[]>([])`, `workspaceDetails = signal<Record<string, WorkspaceDetail>>({})`, `threadMetaMap = signal<Record<string, ThreadMetadata>>({})`, `activeWorkspaceId = signal<string | null>(null)`, `workspaceHubId = signal<string | null>(...)`.
  - Ações HTTP via `getJson`, `postJson`, `sendJson`, `api` de `./api`:
    `loadWorkspaces()`, `loadWorkspaceDetail(id)`, `createWorkspace(input)`, `updateWorkspace(id, input)`, `deleteWorkspace(id)`, `addWorkspaceContext(id, item)`, `removeWorkspaceContext(id, itemId)`, `loadThreadMeta()`, `patchThreadMeta(rootId, patch)`, `splitThread(rootId)`.
  - Helpers: `threadWorkspaceId(t: Thread): string | null` (olha `threadMetaMap[t.rootId]?.workspaceId` e fallback para `t.jobs[0].workspaceId ?? null`), `threadDisplayTitle(t: Thread): string` (`threadMetaMap[t.rootId]?.title || t.jobs[0].prompt`), `openWorkspaceHub(id: string | null)`.
- `store.ts`:
  - `Draft`: adicionar `workspaceId?: string | null; baseRef?: string | null; initialPrompt?: string | null;`.
  - `newSession(projectPath?: string | null, opts?: { workspaceId?: string | null; baseRef?: string | null; initialPrompt?: string | null })`: inicializa rascunho já associado ao projeto (e `draftTexts` quando houver `initialPrompt`).
  - `sendPrompt`: quando `!last || !canContinue(last)`, se `draft.workspaceId` estiver definido envia `body.workspaceId = draft.workspaceId` e permite `repoPath` opcional (herdado do workspace no backend quando configurado; ainda envia `repoPath`/`testCommand`/`buildCommand` se presentes).
  - `start()`: chama `loadWorkspaces()` e `loadThreadMeta()` sem bloquear a renderização inicial.

**Verificação:** `npm run build --prefix src/Capataz.Web`

**Prompt pronto para OpenRouter Free (`opencode`):**
> Adicione os tipos `Workspace*`, `ThreadMetadata`, `ThreadSplitSeed` e `workspaceId?: string | null` em `src/Capataz.Web/src/types.ts`. Crie `src/Capataz.Web/src/workspaces.ts` com os signals e chamadas REST (`/workspaces`, `/threads`) para CRUD de projetos, itens de contexto, metadados de sessão e `/split`. Faça alterações mínimas em `src/Capataz.Web/src/store.ts` para ligar `loadWorkspaces()`, `loadThreadMeta()`, `Draft.workspaceId`/`baseRef` e enviar `workspaceId` em `sendPrompt`. Rode `npm run build --prefix src/Capataz.Web` e garanta build sem erros TypeScript.

---

### T12: `WorkspaceHub.tsx`, rota `#/projeto/<id>` e estilos base

**Depende de:** T11
**Arquivos:**
- Create: `src/Capataz.Web/src/WorkspaceHub.tsx`
- Modify: `src/Capataz.Web/src/App.tsx`
- Modify: `src/Capataz.Web/src/styles.css`

**Arquivo-modelo de referência no repo:** `src/Capataz.Web/src/Settings.tsx`, `src/Capataz.Web/src/App.tsx`

**Contratos / Assinaturas exatas:**
- Rota de hash em `App.tsx`: `WORKSPACE_HASH_PREFIX = '#/projeto/'`. Quando `workspaceHubId.value` está definido (e `statsOpen`, `boardOpen`, `settingsOpen` estão fechados), o conteúdo principal renderiza `<WorkspaceHub id={workspaceHubId.value} />` e sincroniza `location.hash = '#/projeto/' + encodeURIComponent(id)`.
- `WorkspaceHub.tsx`:
  - Cabeçalho com nome editável, descrição, repositório vinculado (com botão para escolher via `openPicker`), branch base (`defaultBaseRef`), badge de contagem e ações (Arquivar/Desarquivar, Excluir com confirmação via `dialog`).
  - **Composer rápido no topo:** caixa de texto para iniciar uma nova sessão já dentro deste projeto (chama `newSession(ws.repoPath, { workspaceId: ws.id })` + `sendPrompt` ou abre o pane focado).
  - **Abas de contexto do projeto:**
    1. *Instruções*: `<textarea>` Markdown com botão Salvar para `instructions`.
    2. *Conhecimento*: formulário para adicionar caminho do repositório (`repo_path`) ou nota livre (`note`) + lista com botão remover.
    3. *Configurações*: `memoryMode` (`inherit` = "Herdar memória do repositório" vs. `project_only` = "Isolada neste projeto"), `defaultWorker`, `defaultModel`, `testCommand`, `buildCommand`, `autoMerge`.
  - **Lista de sessões do projeto:** filtro por texto + abas *Ativas*, *Fixadas*, *Arquivadas*; cada linha abre a sessão (`openSession`), permite renomear, fixar/desafixar, arquivar/desarquivar ou tirar do projeto.
- `styles.css`: adicionar estilos para `.hub-*`, `.proj-*`, `.thread-menu`, `.drop-active` respeitando as variáveis de tema (`Dracula`, `Slate`, `Claro`).

**Verificação:** `npm run build --prefix src/Capataz.Web`

**Prompt pronto para OpenRouter Free (`opencode`):**
> Crie `src/Capataz.Web/src/WorkspaceHub.tsx` para a rota `#/projeto/<id>`, seguindo o padrão visual de `Settings.tsx` e usando as variáveis CSS de `styles.css`. Inclua: cabeçalho do projeto, campo para iniciar nova sessão no projeto, abas/seções de Instruções, Conhecimento (`repo_path`/`note`), Configurações (`memoryMode` inherit/project_only, branch base, defaults) e lista filtrável de sessões (Ativas/Fixadas/Arquivadas). Integre a rota `#/projeto/` em `App.tsx` e adicione os estilos em `styles.css`. Verifique com `npm run build --prefix src/Capataz.Web`.

---

### T13: Sidebar sem duplicação, Drag-and-Drop, Menu de Sessão, Badge no `Pane`, `/separar` e `CommandPalette`

**Depende de:** T12
**Arquivos:**
- Modify: `src/Capataz.Web/src/Sidebar.tsx`
- Modify: `src/Capataz.Web/src/Pane.tsx`
- Modify: `src/Capataz.Web/src/Composer.tsx`
- Modify: `src/Capataz.Web/src/CommandPalette.tsx`
- Modify: `src/Capataz.Web/src/store.ts` (adicionar comando `separar` em `CMDS`)

**Arquivo-modelo de referência no repo:** `src/Capataz.Web/src/Sidebar.tsx`

**Contratos / Assinaturas exatas:**
- `Sidebar.tsx`:
  - Adicionar seção **Projetos (Workspaces)** no topo da navegação (acima dos repositórios/sessões soltas), com botão `+ Novo projeto` (modal/inline form chamando `createWorkspace`).
  - Cada projeto é colapsável: clicar no título abre `<WorkspaceHub>` (`openWorkspaceHub(w.id)`); botão `+` cria sessão nesse projeto (`newSession(w.repoPath, { workspaceId: w.id })`); lista as sessões não-arquivadas daquele projeto (fixadas primeiro, exibindo `threadDisplayTitle(t)`).
  - **Drag-and-drop de sessão:** cada `ThreadRow` tem `draggable={true}`; arrastar sobre um projeto destaca o alvo e após `500 ms` de hover expande automaticamente o projeto se estiver colapsado; ao soltar chama `patchThreadMeta(t.rootId, { workspaceId: w.id })`. Arrastar para a zona de sessões soltas chama `patchThreadMeta(t.rootId, { clearWorkspace: true })`.
  - **Sem duplicação:** `projectList` / sessões soltas por repositório filtram **fora** qualquer thread que já tenha `threadWorkspaceId(t) !== null` ou `archived === true`.
  - **Menu contextual (`...`)** em `ThreadRow`: ações *Renomear*, *Mover para projeto…*, *Fixar/Desafixar*, *Arquivar*, *Separar em nova sessão*.
- `Pane.tsx` e `Composer.tsx`:
  - Cabeçalho do pane mostra badge clicável do Projeto atual (abre `#/projeto/<id>`) e, se `movedFromWorkspaceId` estiver preenchido, badge discreto *"Movida de [Nome]"*.
  - Em `Composer.tsx` (quando rascunho): permite escolher o Projeto (além do repositório).
  - Comando `/separar` em `CMDS` (`store.ts`) e tratado em `Pane.tsx`: chama `splitThread(thread.rootId)` e abre `newSession(seed.repoPath, { workspaceId: seed.workspaceId, baseRef: seed.suggestedBaseRef, initialPrompt: seed.summaryCheckpoint })`.
- `CommandPalette.tsx`: adicionar ações *Novo projeto…*, *Abrir projeto…* (lista dos workspaces), *Mover sessão atual para projeto…* e *Separar sessão atual*.

**Verificação:** `npm run build --prefix src/Capataz.Web`

**Prompt pronto para OpenRouter Free (`opencode`):**
> Atualize `Sidebar.tsx`, `Pane.tsx`, `Composer.tsx`, `CommandPalette.tsx` e `CMDS` em `store.ts` usando `src/Capataz.Web/src/workspaces.ts`. Na sidebar, adicione a seção colapsável "Projetos" (abrir Hub, botão `+` nova sessão no projeto, drag-and-drop de sessão com auto-expand em 500ms, menu `...` com Renomear/Mover/Fixar/Arquivar/Separar) e remova das listas soltas qualquer sessão já vinculada a um projeto ou arquivada (zero duplicação). No `Pane.tsx`, exiba o badge do projeto e o aviso "Movida de X". Adicione `/separar` no composer e comandos rápidos no `CommandPalette.tsx`. Verifique com `npm run build --prefix src/Capataz.Web`.

---

### T14: Acabamento, Documentação e Verificação Final

**Depende de:** T13
**Arquivos:**
- Modify: `src/Capataz.Server/wwwroot/app.js` (gerado pelo build)
- Modify: `src/Capataz.Server/wwwroot/app.css` (gerado pelo build)
- Modify: `README.md`

**Contratos / Assinaturas exatas:**
- Rodar `npm run build --prefix src/Capataz.Web` para garantir que os assets embutidos em `src/Capataz.Server/wwwroot/` estejam atualizados.
- Documentar no `README.md` uma nova subseção **"Projetos e sessões (Workspaces)"** explicando:
  - Diferença entre Projeto (`Workspace`), Repositório (`repoPath`) e Sessão (`Thread`).
  - Endpoints `/workspaces` e `/threads` (`POST /threads/{rootId}/split`).
  - Modos de memória `inherit` vs. `project_only` e comando `/separar` na Web UI.
- Rodar a suíte completa de build e testes.

**Verificação:**
```powershell
npm run build --prefix src/Capataz.Web
dotnet build Capataz.sln
dotnet test tests/Capataz.Tests
```

**Prompt pronto para OpenRouter Free (`opencode`):**
> Gere o bundle final da Web UI (`npm run build --prefix src/Capataz.Web`) atualizando `src/Capataz.Server/wwwroot/app.js` e `app.css`. Adicione uma subseção concisa "Projetos e sessões (Workspaces)" no `README.md` documentando as rotas `/workspaces`, `/threads`, o isolamento de memória `project_only` vs. `inherit` e o comando `/separar`. Rode `dotnet build Capataz.sln` e `dotnet test tests/Capataz.Tests` garantindo 0 falhas.

---

## Resultado (preencher ao concluir)
- Status: concluído (`T01` → `T14`), ver "Situação em 28/12/2026"
- Ondas concluídas: 7 / 7
- Verificação final: não registrada neste plano (a suíte completa consta na v2)
