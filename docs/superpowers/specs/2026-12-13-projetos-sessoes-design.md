# Projetos e separação de sessões (estilo Claude/ChatGPT Projects)

Data: 2026-12-13 · Status: proposta pronta para execução

## Por quê

Hoje, no Capataz, o conceito de "projeto" é sinônimo da pasta de um repositório git (`repoPath`):

- `ProjectStore` (`src/Capataz.Core/Projects/ProjectStore.cs`) guarda apenas pastas recentes (`Recent`), comandos por repositório (`Projects`), `autoMerge` e agrupamentos puramente visuais (`ProjectGroup`) em `<DataDirectory>/ui-state.json`.
- As sessões (`Thread`) são reconstruídas dinamicamente pelo encadeamento `continuesFrom` / `escalatedTo` (`src/Capataz.Web/src/derive.ts`) e listadas em ordem cronológica plana debaixo do repositório (`Sidebar.tsx`).
- A memória aprendida (`RepoMemory` em `src/Capataz.Core/Memory/RepoMemory.cs`) é compartilhada globalmente por `RepoKey`, sem isolamento por frente de trabalho.

Quando você trabalha em várias frentes no mesmo repositório (ex.: *Refatoração do Roteador*, *Nova Web UI*, *Correções Urgentes*), todas as sessões ficam misturadas sem instruções próprias, sem arquivos de referência fixos e sem controle de memória. Falta o modelo consagrado por **Claude Projects** e **ChatGPT Projects**: um contêiner persistente de contexto compartilhado (**Projeto**) com múltiplas **sessões estritamente isoladas** dentro dele.

## Metas

- **Desacoplar Projeto lógico (`Workspace`) de Repositório Git (`repoPath`) e Sessão (`Thread`):** permitir vários projetos diferentes apontando para o mesmo repositório (e projetos sem repo vinculado para planejamento/pesquisa pura, se desejado).
- **Fronteira clara entre o que isola e o que é compartilhado:**
  - *Isolado por sessão:* histórico de conversa (`ConversationBuilder`), worktree, branch `capataz/job-*`, diff e estado de merge/descarte.
  - *Compartilhado pelo projeto:* instruções persistentes (system prompt), base de conhecimento (caminhos vivos do repositório + notas Markdown), política de memória (`inherit` vs. `project_only`) e defaults operacionais (`defaultBaseRef`, `defaultWorker`, `testCommand`, `buildCommand`, `autoMerge`).
- **UX híbrida (Project Hub + Sidebar limpa):**
  - Tela dedicada **Project Hub** (`#/projeto/<id>`) com composer ancorado no projeto, abas de contexto (*Instruções*, *Conhecimento*, *Memória*, *Configuração*) e lista filtrável de sessões.
  - Sidebar com **Atenção**, **Projetos** (colapsáveis, com botão `+` para abrir sessão no projeto) e **Sessões soltas** (sem duplicar sessões já pertencentes a um projeto).
- **Ciclo de vida completo de sessões:** renomear, mover entre projetos (drag-and-drop, menu `...`, paleta `Ctrl+K`), fixar (`pinned`), arquivar (`archived`) e separar/bifurcar (`/separar`) quando uma thread cresce demais (`contextCut`).
- **Breakdown modular executável 100% com modelos free do OpenRouter** (`opencode` / `openrouter`): tarefas pequenas, arquivos disjuntos, contratos fechados na Onda 0 e testes automatizados determinísticos em cada etapa.

## Não-metas

- Orquestração multi-repositório dentro do mesmo job (cada job continua atuando em exatamente 1 `repoPath`).
- Banco vetorial / embeddings externos na v1 (usa estratégia determinística em 2 níveis estilo Claude Projects: in-context até o orçamento `MaxChars`, e índice de caminhos para leitura sob demanda pelas ferramentas dos workers).
- Colaboração multiusuário, controle de acesso ou sincronização remota entre máquinas.
- Quebrar ou remover `ProjectStore`, `ProjectGroup`, `ui-state.json` ou os endpoints `/ui/*` existentes.

## Antimetas (falharia mesmo funcionando)

- Quebrar o caráter **append-only** da tabela `events` (`CapatazDbContext.GuardAppendOnly` e triggers SQLite recusam `UPDATE`/`DELETE` em `events`).
- Colidir nomes com `ProjectStore`, `ProjectInfo`, `ProjectGroup` ou `ProjectEndpoints` já existentes no backend.
- Duplicar sessões movidas na lista "Sessões soltas" (dor clássica do *Recents Duplication* no ChatGPT).
- Permitir *path traversal* (`../` ou fuga via path absoluto/symlink) ao ler arquivos do repositório anexados ao contexto do projeto.
- Quebrar compatibilidade retroativa com eventos `job.created` antigos que não possuem `WorkspaceId`.

## Como funciona hoje (fatos verificados no código)

- `src/Capataz.Core/Projects/ProjectStore.cs`: persiste `Recent`, `Projects` (comandos), `Groups` (`ProjectGroup`) e `AutoMerge` em `<DataDirectory>/ui-state.json`.
- `src/Capataz.Server/ProjectEndpoints.cs`: mapeia `/ui/folders`, `/ui/groups`, `/ui/project`, `/ui/pick-folder`, `/ui/browse`, `/ui/repos`, `/ui/remote`, `/ui/workers`.
- `src/Capataz.Core/Persistence/EventStore.cs`: `CapatazDbContext` possui `Events` (`events`, append-only) e `RepoMemories` (`repo_memories`, mutável). As migrações EF Core ficam em `src/Capataz.Core/Persistence/Migrations/` (modelo mais recente: `20261209120000_AddRepoMemories.cs`) e são aplicadas na subida em `src/Capataz.Core/Orchestration/TaskService.cs:185` via `db.Database.MigrateAsync(ct)`.
- `src/Capataz.Core/Memory/RepoMemory.cs`, `SqliteRepoMemoryStore.cs` e `RepoMemoryConsolidator.cs`: armazenam lições aprendidas (`positive`/`negative`) indexadas apenas por `RepoKey` + arquivos.
- `src/Capataz.Core/Jobs/Conversation.cs`: `ConversationBuilder.BuildAsync` percorre `continuesFrom` (máximo 50 turnos, orçamento `ContextMaxChars = 60000`).
- `src/Capataz.Core/Jobs/LeadPrompt.cs`, `SubtaskPrompt.cs` e `DirectAnswerer.cs`: constroem prompts a partir de `LeadRequest` e `SubtaskRunRequest`. `LeadPrompt.StablePrefix` concentra regras fixas + `RepoMap` no início do prompt para aproveitar **prompt caching** (`Lead:Primer`).
- `src/Capataz.Web/src/`: interface Preact + `@preact/signals` (`store.ts` com ~1.247 linhas, `derive.ts`, `Sidebar.tsx`, `Pane.tsx`, `Composer.tsx`, `CommandPalette.tsx`, `App.tsx`, `styles.css`). O bundle compilado fica commitado em `src/Capataz.Server/wwwroot/app.js` e `app.css`.

## Decisão de Nomenclatura (Anti-colisão)

Para coexistir pacificamente com `Capataz.Core.Projects` (`ProjectStore` / `ProjectEndpoints` / `ui-state.json`):

- **Backend C#, SQLite e API REST:** usa o termo **`Workspace`** (`Capataz.Core.Workspaces`, tabelas `workspaces`, `workspace_context_items`, `thread_metadata`, rotas `/workspaces` e `/threads`).
- **Web UI (PT-BR):** apresenta ao usuário como **"Projetos"** (e os repositórios continuam sendo selecionáveis como o vínculo git opcional de cada projeto).

---

## Arquitetura & Breakdown por Camada

### Camada 1 — Persistência SQLite (tabelas mutáveis separadas de `events`)

Organizar projetos e sessões (renomear, fixar, mover, arquivar, editar instruções) é uma operação **mutável**, ao contrário do log de execução `events`. Seguindo o mesmo padrão de `repo_memories`, adicionamos 3 tabelas mutáveis e 1 coluna opcional na migração `20261213120000_AddWorkspacesAndThreads`:

1. **`workspaces`**
   - `Id` (`TEXT PK`, UUIDv7 `"N"`)
   - `Name` (`TEXT NOT NULL`)
   - `Description` (`TEXT NULL`)
   - `Icon` (`TEXT NULL`) / `Color` (`TEXT NULL`)
   - `RepoPath` (`TEXT NULL`) — caminho raiz do repositório vinculado (opcional)
   - `DefaultBaseRef` (`TEXT NULL`) — ex.: `main`, `feat/v2` (fallback `HEAD`)
   - `Instructions` (`TEXT NULL`) — instruções persistentes em Markdown (system prompt do projeto)
   - `MemoryMode` (`TEXT NOT NULL`, padrão `"inherit"`) — `"inherit"` ou `"project_only"`
   - `DefaultWorker` (`TEXT NULL`) / `DefaultModel` (`TEXT NULL`)
   - `TestCommand` (`TEXT NULL`) / `BuildCommand` (`TEXT NULL`)
   - `AutoMerge` (`INTEGER NULL`)
   - `ArchivedAt` (`TEXT NULL`)
   - `CreatedAt` (`TEXT NOT NULL`) / `UpdatedAt` (`TEXT NOT NULL`)
   - Índice: `(ArchivedAt, UpdatedAt)`.

2. **`workspace_context_items`**
   - `Id` (`TEXT PK`)
   - `WorkspaceId` (`TEXT NOT NULL`, FK → `workspaces.Id` `ON DELETE CASCADE`)
   - `Kind` (`TEXT NOT NULL`) — `"repo_path"` (caminho vivo no repositório) ou `"note"` (nota/especificação em texto livre)
   - `Label` (`TEXT NOT NULL`)
   - `Value` (`TEXT NOT NULL`) — caminho relativo no repo ou conteúdo Markdown da nota
   - `Pinned` (`INTEGER NOT NULL`, padrão `0`)
   - `SortOrder` (`INTEGER NOT NULL`, padrão `0`)
   - `CreatedAt` (`TEXT NOT NULL`)
   - Índice: `(WorkspaceId, SortOrder)`.

3. **`thread_metadata`**
   - `RootJobId` (`TEXT PK`) — mesmo identificador usado por `Thread.rootId` na UI
   - `WorkspaceId` (`TEXT NULL`, FK → `workspaces.Id` `ON DELETE SET NULL`)
   - `Title` (`TEXT NULL`) — título explícito editável da sessão
   - `Pinned` (`INTEGER NOT NULL`, padrão `0`)
   - `Archived` (`INTEGER NOT NULL`, padrão `0`)
   - `MovedFromWorkspaceId` (`TEXT NULL`) — preenchido automaticamente quando a sessão muda de um workspace para outro
   - `SummaryCheckpoint` (`TEXT NULL`) — resumo herdado quando a sessão nasceu de `/separar`
   - `CreatedAt` (`TEXT NOT NULL`) / `UpdatedAt` (`TEXT NOT NULL`)
   - Índice: `(WorkspaceId, Archived, Pinned, UpdatedAt)`.

4. **`repo_memories` (extensão retrocompatível)**
   - Coluna opcional `WorkspaceId` (`TEXT NULL`) + índice `(RepoKey, WorkspaceId, ExpiresAt)`.

Nos eventos (`JobCreated` em `JobEvents.cs`), adicionamos apenas `string? WorkspaceId = null` no final do record como snapshot imutável de auditoria; eventos antigos sem esse campo continuam desserializando normalmente.

---

### Camada 2 — Contexto Compartilhado, Prompt Caching e Memória Escopada

```text
┌─────────────────────────────────────────────────────────────────────────┐
│ WORKSPACE / PROJECT (Contêiner Compartilhado)                           │
│  ├─ Instructions (Markdown) + ContextItems (repo_path / note)           │
│  ├─ MemoryMode: "inherit" (repo + projeto) | "project_only" (isolada)   │
│  └─ Defaults: RepoPath, DefaultBaseRef, Worker, Model, Test, Build      │
│                                                                         │
│   ├── Sessão A (RootJobId 1) ← ConversationBuilder + worktree/branch A  │
│   ├── Sessão B (RootJobId 2) ← ConversationBuilder + worktree/branch B  │
│   └── Sessão C (RootJobId 3) ← ConversationBuilder + worktree/branch C  │
└─────────────────────────────────────────────────────────────────────────┘
```

1. **Injeção de contexto em 2 níveis (`WorkspaceContextBuilder`):**
   - Budget padrão de `16.000` caracteres (`MaxChars`).
   - Sempre inclui `## Project instructions` (quando `Instructions` não está vazio).
   - Em `## Project knowledge`, itera os itens (`Pinned` primeiro, depois `SortOrder`):
     - `note`: inclui o texto Markdown (truncando se exceder o orçamento).
     - `repo_path`: valida que o caminho é relativo e resolve estritamente dentro de `repoRoot` (`Path.GetFullPath` + prefix check com separador final — bloqueia `..`, caminhos absolutos e escape). Lê o arquivo do disco (truncado em `4.000` chars por arquivo). Se o orçamento acabar, adiciona os arquivos restantes numa seção final `"Additional project files (read on demand)"` apenas com os caminhos, exatamente no modelo híbrido *in-context + on-demand*.
2. **Alinhamento com Prompt Caching (`LeadPrompt` + `SubtaskPrompt`):**
   - `LeadRequest` e `SubtaskRunRequest` recebem `string? ProjectContext = null` ao final.
   - Em `LeadPrompt.StablePrefix`: o bloco `ProjectContext` entra logo após o `RepoMap` e antes de `DynamicSectionHeader` (`"Job-specific constraints:"`). Como instruções e arquivos do projeto não mudam entre sessões, `Lead:Primer` reaproveita o cache de prefixo entre sessões do mesmo projeto.
   - Em `SubtaskPrompt.Build` e `SubtaskPrompt.BuildQuestion`: entra antes de `ConversationBlock`, mantendo o histórico da sessão isolado logo abaixo do contexto do projeto.
   - Sem `ProjectContext` (nulo/vazio), os prompts permanecem **byte-a-byte idênticos** aos atuais.
3. **Memória Escopada (`SqliteRepoMemoryStore` + `RepoMemoryConsolidator`):**
   - `RepoMemoryItem` ganha `string? WorkspaceId = null`.
   - `IRepoMemoryStore.RelevantAsync` recebe parâmetros opcionais `string? workspaceId = null, string memoryMode = WorkspaceMemoryModes.Inherit`.
   - Modo `project_only`: retorna **apenas** memórias onde `x.WorkspaceId == workspaceId` (nunca vaza nem puxa lições globais do repo).
   - Modo `inherit`: retorna memórias globais (`x.WorkspaceId == null`) + memórias do próprio projeto (`x.WorkspaceId == workspaceId`).
   - `RepoMemoryConsolidator` grava `created.WorkspaceId` na memória consolidada ao fim do job.
4. **Herança em `JobService.ValidateAsync`:**
   - Quando `CreateJobRequest.WorkspaceId` é informado (ou herdado de `Previous.WorkspaceId` numa continuação):
     - Valida que o workspace existe (400 `workspaceId` caso contrário).
     - Se o request não explicitou `RepoPath`, `BaseRef`, `TestCommand`, `BuildCommand`, `AllowedWorkers` ou `Model`, herda respectivamente `Workspace.RepoPath`, `Workspace.DefaultBaseRef`, `Workspace.TestCommand`, `Workspace.BuildCommand`, `Workspace.DefaultWorker` e `Workspace.DefaultModel` (observando que `ContinuesFrom` continua tendo precedência de `RepoPath` e `IntegrationBranch` como já ocorre hoje).
     - Ao criar um job raiz (`ContinuesFrom == null`) associado a um workspace, garante a linha correspondente em `thread_metadata` via `IThreadMetadataStore.EnsureAsync`.

---

### Camada 3 — API REST (`WorkspaceEndpoints.cs`)

Endpoints dedicados sem alterar `/ui/*`:

| Método | Rota | Comportamento |
|---|---|---|
| `GET` | `/workspaces?includeArchived=false` | Lista `WorkspaceSummary` (com contagem de sessões ativas e itens de contexto) |
| `POST` | `/workspaces` | Cria workspace (`201 Created` + `WorkspaceDetail`) |
| `GET` | `/workspaces/{id}` | Retorna `WorkspaceDetail` com `contextItems` (`404` se ausente) |
| `PUT` | `/workspaces/{id}` | Atualiza nome, descrição, repo, branch base, instruções, `memoryMode`, defaults e `archivedAt` (`200` / `404`) |
| `DELETE` | `/workspaces/{id}` | Exclui o workspace (`200` / `404`); sessões ligadas recebem `WorkspaceId = null` (jobs preservados) |
| `POST` | `/workspaces/{id}/context` | Adiciona item `repo_path` ou `note` (`201 Created`) |
| `DELETE` | `/workspaces/{id}/context/{itemId}` | Remove item de contexto (`204` / `404`) |
| `GET` | `/threads?workspaceId=&includeArchived=false` | Lista `ThreadMetadata` |
| `PATCH` | `/threads/{rootId}` | Atualiza `workspaceId` (ou `clearWorkspace: true` para tornar solta), `title`, `pinned`, `archived`; registra `movedFromWorkspaceId` ao trocar de workspace |
| `POST` | `/threads/{rootId}/split` | Gera `ThreadSplitSeed` a partir de `ConversationBuilder` (condensando a conversa atual até ~4.000 chars) + `workspaceId` + `repoPath` + `suggestedBaseRef` |
| `POST` | `/jobs` | Passa a aceitar `workspaceId` opcional no corpo |

---

### Camada 4 — Web UI (Preact + Signals)

Para não inflar `store.ts` (que já tem 1.247 linhas), o estado de projetos e metadados de sessão fica isolado em `src/Capataz.Web/src/workspaces.ts`:

1. **`WorkspaceHub.tsx` (`#/projeto/<id>`):**
   - Cabeçalho com nome do projeto, repositório vinculado, branch base, modo de memória e botão de arquivar/excluir.
   - **Composer ancorado no projeto** no topo da visão para iniciar uma nova sessão já herdando contexto e defaults.
   - Painel/abas de contexto: *Instruções* (editor Markdown), *Conhecimento* (adicionar caminho do repo ou nota livre + lista removível), *Configuração* (repo, branch base, modo de memória `Herdar do repo` vs. `Isolada no projeto`, worker/comandos padrão).
   - Lista de sessões do projeto com abas/filtros: *Ativas*, *Fixadas*, *Arquivadas* + busca local.
2. **`Sidebar.tsx` (3 zonas sem duplicação):**
   - **Atenção / Inbox:** mantém o comportamento atual com badge de status e nome do projeto/repo.
   - **Projetos:** lista os `workspaces` ativos (colapsáveis). Clicar no nome abre o **Project Hub**; clicar no `+` abre uma nova sessão rascunho já vinculada ao projeto; sessões filhas aparecem indentadas (fixadas primeiro).
   - **Sessões soltas:** agrupa por repositório (ou lista solta) **apenas** as threads com `workspaceId == null` e `!archived`. Ao mover uma sessão para um projeto, ela **sai imediatamente** de "Sessões soltas" (evitando duplicação).
   - **Interações de movimentação:** drag-and-drop de qualquer sessão para cima de um projeto (com destaque visual e *auto-expand* após `500 ms` sobre projeto colapsado) + menu `...` na linha da sessão (*Renomear*, *Mover para projeto…*, *Fixar/Desafixar*, *Arquivar*, *Separar sessão*).
3. **`Pane.tsx`, `Composer.tsx` e `CommandPalette.tsx`:**
   - Badge do projeto no cabeçalho do `Pane` (clicável para abrir o Hub) + aviso discreto *"Movida de [Projeto]"* quando `movedFromWorkspaceId` estiver presente.
   - Em sessões rascunho (`draft:*`), seletor de Projeto no `Composer` (além do seletor de pasta para sessões soltas).
   - Comando `/separar` no composer (e botão no menu da sessão): chama `POST /threads/{rootId}/split` e abre uma nova sessão rascunho pré-preenchida no mesmo projeto com o resumo de contexto (`SummaryCheckpoint`).
   - `CommandPalette.tsx` (`Ctrl+K`): ações *Novo projeto*, *Abrir projeto…*, *Mover sessão atual para projeto…* e *Separar sessão atual*.

---

## Breakdown das 14 Tarefas em 7 Ondas

| Onda | ID | Tarefa | Arquivos Principais | Depende de | Porte (OpenRouter Free) |
|---|---|---|---|---|---|
| 0 | **T01** | Contratos e modelos de domínio (`WorkspaceModels`, `IWorkspaceStore`, `IThreadMetadataStore`) | `WorkspaceModels.cs`, `IWorkspaceStore.cs` | — | Pequeno |
| 0 | **T02** | Entidades EF, migração SQLite `AddWorkspacesAndThreads` e `RepoMemoryRecord.WorkspaceId` | `EventStore.cs`, `Migrations/*`, `WorkspaceMigrationTests.cs` | T01 | Médio |
| 1 | **T03** | Implementação `SqliteWorkspaceStore` + testes | `SqliteWorkspaceStore.cs`, `WorkspaceStoreTests.cs` | T02 | Médio |
| 1 | **T04** | Implementação `SqliteThreadMetadataStore` + testes | `SqliteThreadMetadataStore.cs`, `ThreadMetadataStoreTests.cs` | T02 | Médio |
| 1 | **T05** | `WorkspaceContextBuilder` (orçamento + anti-path-traversal) + testes | `WorkspaceContextBuilder.cs`, `WorkspaceContextBuilderTests.cs` | T01 | Pequeno |
| 1 | **T06** | Escopo `WorkspaceId` / `project_only` em `RepoMemory` e `RepoMemoryConsolidator` | `RepoMemory.cs`, `SqliteRepoMemoryStore.cs`, `RepoMemoryConsolidator.cs`, `WorkspaceMemoryTests.cs` | T02 | Médio |
| 2 | **T07** | Propagação de `WorkspaceId` em `CreateJobRequest`, `JobCreated`, `JobState`, `JobSummary`, `JobSummaryCache` | `JobModels.cs`, `JobEvents.cs`, `JobState.cs`, `ApiModels.cs`, `JobSummaryCache.cs`, `WorkspaceJobProjectionTests.cs` | T01 | Pequeno |
| 2 | **T08** | Injeção de `ProjectContext` em `LeadRequest`, `SubtaskRunRequest`, `LeadPrompt`, `SubtaskPrompt` | `ILead.cs`, `ISubtaskRunner.cs`, `LeadPrompt.cs`, `SubtaskPrompt.cs`, `WorkspacePromptTests.cs` | T01 | Pequeno |
| 2 | **T09** | Integração em `JobService`, `JobRunner` e `DirectAnswerer` | `JobService.cs`, `JobRunner.cs`, `DirectAnswerer.cs`, `WorkspaceJobFlowTests.cs` | T03–T08 | Médio |
| 3 | **T10** | `WorkspaceEndpoints` (`/workspaces`, `/threads`) + DI em `ServiceCollectionExtensions` e `Program.cs` | `WorkspaceEndpoints.cs`, `ServiceCollectionExtensions.cs`, `Program.cs`, `WorkspaceEndpointsTests.cs` | T03, T04, T09 | Médio |
| 4 | **T11** | Camada de estado frontend (`types.ts`, `workspaces.ts`, ganchos mínimos em `store.ts`) | `types.ts`, `workspaces.ts`, `store.ts` | T10 | Médio |
| 5 | **T12** | Tela `WorkspaceHub.tsx`, rota `#/projeto/<id>` em `App.tsx` e estilos em `styles.css` | `WorkspaceHub.tsx`, `App.tsx`, `styles.css` | T11 | Médio |
| 5 | **T13** | Sidebar, drag-and-drop, menu de sessão, badge no `Pane`, `/separar` e `CommandPalette` | `Sidebar.tsx`, `Pane.tsx`, `Composer.tsx`, `CommandPalette.tsx`, `store.ts` | T12 | Médio |
| 6 | **T14** | Build final da Web UI (`wwwroot`), atualização do `README.md` e suíte completa | `wwwroot/app.js`, `wwwroot/app.css`, `README.md` | T13 | Pequeno |

---

## Estratégia para Execução 100% com Modelos Free do OpenRouter

O plano em `docs/superpowers/plans/2026-12-13-projetos-sessoes.md` foi desenhado especificamente para que o worker **`opencode`** (usando os modelos free configurados no Capataz: `nvidia/nemotron-3-ultra-550b-a55b:free`, `google/gemma-4-31b-it:free`, `openrouter/free`) consiga executar **todas as 14 tarefas sem depender de Claude/Codex**:

1. **Escopo cirúrgico por tarefa (1 a 5 arquivos):** evita estouro de passos (`MaxSteps`) e perda de foco típico de modelos free em refatorações gigantes.
2. **Contratos fechados antes do código:** a Onda 0 trava nomes exatos de classes, records, colunas SQLite e interfaces; as Ondas 1–5 nunca precisam "adivinhar" assinaturas.
3. **Migração EF Core explícita sem CLI externa:** em vez de depender de `dotnet ef migrations add` (que pode faltar no ambiente do worker), **T02** fornece a estrutura da migration no padrão exato de `20261209120000_AddRepoMemories.cs`.
4. **Parâmetros opcionais no fim dos construtores e records:** mudanças em `JobService`, `JobRunner`, `DirectAnswerer`, `IRepoMemoryStore`, `LeadRequest` e `SubtaskRunRequest` nunca quebram os mais de 2.400 testes existentes no repositório.
5. **Respeito ao limite de 20 req/min e cota diária do OpenRouter:** execução recomendada **1 tarefa por vez** com `--workers opencode --skip-plan` (ou no máximo 2 tarefas paralelas na Onda 1), validando o filtro de testes a cada tarefa antes de avançar.
