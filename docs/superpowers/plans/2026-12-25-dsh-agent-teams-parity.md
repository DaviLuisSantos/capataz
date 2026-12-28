# Plano de Implementação — Paridade `dsh-agent-teams` no Capataz

> **Origem:** Breakdown completo de `NanmiCoder/dsh-agent-teams` (`v0.1.34`) comparado ao estado atual do Capataz (após as Fases 1–6 de [`docs/superpowers/plans/2026-12-24-agent-swarm.md`](2026-12-24-agent-swarm.md)).
> **O que fica fora de escopo (específico de DSH/Cordis):** `cordis.patch.yml`, `dsh plugin`, `compatibility.json`, polling HTTP a cada 1s (Capataz já usa `IEventStore` + SSE) e licença `MITNC-1.0`.
> **Princípio de segurança:** Todos os novos comportamentos (`Approval=staged`, `MailboxEnabled`, `QualityGates`) entram configuráveis / opt-in via `SwarmOptions` ou `TeamProfile`, preservando o comportamento padrão dos jobs existentes.

---

## Situação em 28/12/2026

Conferida por leitura do código, dos testes e do `git log`; nenhum build ou teste foi rodado nesta conferência.

A tabela "Estado atual" abaixo é a de 25/12. As lacunas de ligação achadas depois foram fechadas em `9f89f2ce` (`TeamParityGapsTests`: acordar membro pelo mailbox, `MemberMaxDepth`, `JobMcp` por membro, `source` em `PATCH /jobs/{id}/plan`) e em `06335e18` (`McpServerContractGapsTests`).

| Tarefa | Situação | Evidência |
|---|---|---|
| 1.1 | Feita | `Options/SwarmOptions.cs`; `ConfigSchemaTests` |
| 1.2 | Feita | `plan.edited`, `PATCH /jobs/{id}/plan`, `staged` em `JobPlanner.cs`; `JobPlanExecutorTests`; `capataz_amend_task` |
| 1.3 | Feita | `panel/team/PlanReview.tsx`, `editPlan` em `store.ts`; `planEditing.test.ts` |
| 2.1 | Feita | `Contracts/TeamProfiles.cs`, `Swarm/TeamProfileResolver.cs`; `TeamProfileResolverTests` |
| 2.2 | Feita | modo `seed` em `JobPlanner.cs`, `RolePrompt` em `SubtaskPrompt.cs`; `LeadPlanningTests` |
| 2.3 | Feita | `--profile`, `/team`, `McpServer.TeamPolicy.cs`, seletor no `Composer.tsx`; `CliArgsTests`, `McpTeamPolicyTests` |
| 3.1 | Feita | `Swarm/SwarmBoard.cs`; `SwarmBoardTests` |
| 3.2 | Feita | `Swarm/TeamRoster.cs` (espera de 10 s), `captain` em `JobScheduler.cs`; `TeamRosterTests` |
| 3.3 | Feita | `JobEndpoints.Team.cs`, `McpTools.Team.cs`; `JobEndpointsTeamTests` |
| 4.1 | Feita | `Swarm/MemberPool.cs`, ligado no `JobScheduler.cs`; `MemberPoolTests` |
| 4.2 | Feita | `Swarm/TeamMailbox.cs`; `TeamMailboxTests` |
| 4.3 | Feita | `/jobs/{id}/messages`, `capataz_send_message`; `JobEndpointsTeamTests` |
| 5.1 | Feita | `Contracts/QualityGateContracts.cs`, `PlanValidator.cs`; `PlanValidatorTests` |
| 5.2 | Feita | `Swarm/QualityGateEngine.cs`; `QualityGateEngineTests` |
| 5.3 | Feita | `JobEndpoints.TeamStatus.cs`, `capataz_team_status`; `JobEndpointsTeamTests` |
| 6.1 | Feita | `panel/TeamTab.tsx`, `TeamRuntimePanel.tsx` (conversa e mensagens do membro) |
| 6.2 | Feita | não lidas, vereditos, cobertura e avisos `halted`/`escalated` em `TeamRuntimePanel.tsx` e `TeamGraph.tsx` |
| 6.3 | Feita | `panel/team/TeamConsoleHeader.tsx` |

---

## Estado atual: comece por aqui

Atualizado em 25/12/2026. **Ao iniciar uma sessão no `dsh`, leia esta tabela e execute a primeira tarefa `Pendente` cujas dependências já estejam `Feita`.**

| Tarefa | Fase | Descrição | Situação |
| :--- | :--- | :--- | :--- |
| **1.1** | Fase 1 | Opções em `SwarmOptions` + campos opcionais em `Subtask` e `CreateJobRequest` | Feita — ConfigSchemaTests; padrões e schema; suíte final OK |
| **1.2** | Fase 1 | Evento `plan.edited`, `PATCH /jobs/{id}/plan`, `POST /jobs/{id}/execute` estendido, `Approval=staged` e `capataz_amend_task` | Feita — JobPlanExecutorTests; PATCH/execute/MCP e staged; suíte final OK |
| **1.3** | Fase 1 | Editor interativo `staged` na Web UI (`PlanReview.tsx`) + i18n | Feita — planEditing.test.ts; editor completo pt/en; 695 testes web e build OK |
| **2.1** | Fase 2 | Contratos `TeamProfiles.cs`, `TeamOptions`, `.capataz.json` e `TeamProfileResolver` (herança + `toolPolicies`) | Feita — TeamProfileResolverTests; herança, merge e políticas; suíte final OK |
| **2.2** | Fase 2 | Execução dos modos `seed` e `captain` + injeção de `RolePrompt` | Feita — LeadPlanningTests; seed sem Lead e roster captain; suíte final OK |
| **2.3** | Fase 2 | Acionamento `--profile`, `/team`, MCP e filtro de `toolPolicies` por papel | Feita — CliArgsTests e McpTeamPolicyTests; CLI, /team, Composer e MCP; suíte final OK |
| **3.1** | Fase 3 | `attemptId`, estados `Claimed`/`Cancelled` e unicidade por membro no `SwarmBoard` | Feita — SwarmBoardTests; tokens revogados e exclusividade; suíte final OK |
| **3.2** | Fase 3 | Quiescência na reatribuição, `TeamRoster` (`AddMember`/`RemoveMember`) e takeover (`assignee = "captain"`) | Feita — TeamRosterTests; cancelamento, quiescência, handoff e captain; suíte final OK |
| **3.3** | Fase 3 | Endpoints HTTP e MCP tools de equipe/tarefas (`add_member`, `remove_member`, `create_task`, `claim_task`, `update_task`, `reassign_task`) | Feita — JobEndpointsTeamTests; HTTP/MCP e 409 para token revogado; suíte final OK |
| **4.1** | Fase 4 | Pool de membros duráveis (`MemberPool`) e reuso automático de sessões `IResumableWorker` | Feita — MemberPoolTests; sessão running/idle/reuso e integração no scheduler; suíte final OK |
| **4.2** | Fase 4 | Mailbox durável (`TeamMailbox`) com anti-spoofing, espelho JSONL e wakeup | Feita — TeamMailboxTests; identidade, JSONL, wakeup e leitura durável; suíte final OK |
| **4.3** | Fase 4 | Endpoints HTTP e MCP `capataz_send_message` | Feita — JobEndpointsTeamTests; envio/listagem e MCP; suíte final OK |
| **5.1** | Fase 5 | Contratos de Quality Gate (`QualityGateContracts.cs`) e validação contratual em `PlanValidator` | Feita — PlanValidatorTests; contratos obrigatórios opt-in; suíte final OK |
| **5.2** | Fase 5 | `QualityGateEngine` (veredito rígido, auto-spawn `repair` + `review`, `halted` vs `escalated`) | Feita — QualityGateEngineTests; reparo/revisão, limite e estados; suíte final OK |
| **5.3** | Fase 5 | `GET /jobs/{id}/team-status` e MCP `capataz_team_status` (rodadas, vereditos, matriz de cobertura) | Feita — JobEndpointsTeamTests; payload de status e MCP; suíte final OK |
| **6.1** | Fase 6 | Web UI: navegação cruzada tarefa ↔ membro e histórico de conversa/mensagens do membro | Feita — TeamTab/TeamGraph/TeamMembers e histórico; 695 testes web e build OK |
| **6.2** | Fase 6 | Web UI: badges de mailbox, `kind`/`verdict` de Quality Gates e banners `halted` vs `escalated` | Feita — Badges, cobertura, mailbox e banners halted/escalated; 695 testes web e build OK |
| **6.3** | Fase 6 | Web UI: `TeamConsoleHeader.tsx` (multi-workspace + arquivo) + i18n + build final | Feita — TeamConsoleHeader, workspaces/arquivo e i18n; 695 testes web, build e 4344 testes .NET OK |

### Protocolo obrigatório para modelos free (como executar cada tarefa)
1. **Escolha uma única tarefa por vez** na tabela acima (a primeira `Pendente` com dependências `Feita`).
2. **Leia apenas os arquivos listados na tarefa** — não faça varreduras amplas no repositório.
3. **Implemente exatamente os contratos, eventos, endpoints e testes** descritos na tarefa.
4. **Rode o comando de verificação da tarefa** e corrija todos os erros antes de prosseguir.
5. **Atualize a tabela "Estado atual"** marcando a tarefa como `Feita` (anote em 1 linha se algo diferiu) **editando apenas a linha da tarefa**, nunca sobrescrevendo o arquivo inteiro.
6. **Ao concluir a última tarefa de uma Fase**, rode a suíte completa indicada antes de iniciar a Fase seguinte.

---

## Regras invioláveis do repositório

- **Camadas (`tests/Capataz.Tests/ArchitectureTests.cs`):** `Contracts`, `Events`, `Workers` e `Completions` **não** podem depender de `Jobs`. `Contracts` e `Completions` **não** podem depender de `Events` nem de `Budget`. Tipos compartilhados entre camadas vão em `src/Capataz.Core/Contracts/`.
- **Eventos (`src/Capataz.Core/Events/JobEvents.cs`):** Nunca renomeie constantes ou campos existentes. Novos campos em records de eventos devem ser opcionais (`= null` ou `= false`) e adicionados sempre no **final** do construtor.
- **DI e Testes (`ConstructorDependencyTests`):** Todo serviço registrado em `src/Capataz.Server/ServiceCollectionExtensions.Jobs.cs` é parâmetro obrigatório de construtor. Sempre atualize `tests/Capataz.Tests/Support/Build.cs` quando alterar construtores de serviços existentes.
- **Opções novas:** Sempre atualizar em conjunto: `src/Capataz.Core/Options/`, `CapatazOptions`, `src/Capataz.Core/Config/ConfigSchema.cs`, `src/Capataz.Web/src/settings/meta/*.ts`, `src/Capataz.Web/src/settings/meta/en/*.ts` e `docs/config.md`.
- **i18n:** Nunca deixe texto visível hardcoded. Web usa `src/Capataz.Web/src/i18n/{pt,en}/<área>.ts`; CLI/Desktop usa `src/Capataz.Client/I18n/<área>.{pt,en}.json`.
- **Web build e LF:** Qualquer mudança em `src/Capataz.Web` exige `npm test` e `npm run build` dentro de `src/Capataz.Web` (que atualiza `src/Capataz.Server/wwwroot/`). Mantenha LF em `src/Capataz.Server/wwwroot/*.{html,js,css}` e `src/Capataz.Web/index.html`.
- **Testes:** 1 a 3 testes focados por tarefa chamando a classe direto. Sem `Thread.Sleep`/`Task.Delay` fixo. Datas em UTC fixo (`UsageEnv.Utc(...)`). Teste > 1s ou com git/processo real leva `[Trait("Category", "Slow")]`. **Nunca rode `npm test` em paralelo com `dotnet test`.**

---

## Fase 1 — Edição Pré-Execução Completa (`staged` → `Approve & Run`)

### Tarefa 1.1 — Opções de equipe e campos opcionais de `Subtask`
- **Depende de:** nenhuma.
- **Arquivos:**
  - `src/Capataz.Core/Options/SwarmOptions.cs`
  - `src/Capataz.Core/Config/ConfigSchema.cs`
  - `src/Capataz.Web/src/settings/meta/` e `src/Capataz.Web/src/settings/meta/en/`
  - `docs/config.md`
  - `src/Capataz.Core/Contracts/JobContracts.cs`
- **Contratos/Assinaturas exatas:**
  - Em `SwarmOptions`: adicionar ao final da classe:
    ```csharp
    public string Approval { get; set; } = "automatic"; // "automatic" | "staged"
    public int MaxMembers { get; set; } = 8;
    public int MemberMaxDepth { get; set; } = 0;
    public bool SlashCommand { get; set; } = true;
    public bool MailboxEnabled { get; set; } = false;
    public int MaxReviewRounds { get; set; } = 3;
    ```
  - Em `Subtask` (`JobContracts.cs`), adicionar **no final** do record:
    ```csharp
    string? Model = null,
    string? Effort = null,
    string? RolePrompt = null,
    string? Assignee = null,
    string? Kind = null,
    string? Objective = null,
    IReadOnlyList<string>? InScope = null,
    string? Verify = null
    ```
  - Em `CreateJobRequest` (`JobContracts.cs`), adicionar **no final** do record:
    ```csharp
    string? Profile = null,
    string? Approval = null
    ```
- **Testes obrigatórios:** 1 teste em `tests/Capataz.Tests/ConfigSchemaTests.cs` (ou equivalente) validando que as novas chaves de `SwarmOptions` aparecem no schema com os padrões esperados.
- **Comando de verificação:** `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~ConfigSchema"`
- **Armadilhas:** Não reordenar parâmetros existentes de `Subtask` ou `CreateJobRequest`.

### Tarefa 1.2 — Evento `plan.edited`, `PATCH /jobs/{id}/plan`, `ExecutePlanAsync` estendido e `Approval=staged`
- **Depende de:** Tarefa 1.1.
- **Arquivos:**
  - `src/Capataz.Core/Events/JobEvents.cs`
  - `src/Capataz.Core/Jobs/JobState.cs`
  - `src/Capataz.Core/Jobs/JobService/JobPlanExecutor.cs`
  - `src/Capataz.Core/Jobs/JobRunner/JobPlanner.cs`
  - `src/Capataz.Server/JobEndpoints.cs`
  - `src/Capataz.Cli/McpTools.cs` e `src/Capataz.Cli/McpServer.cs`
- **Contratos/Assinaturas exatas:**
  - `JobEventTypes.PlanEdited = "plan.edited"` e `public sealed record PlanEdited(Plan Plan, string Source);`.
  - Em `JobProjection` (`JobState.cs`): ao ler `plan.edited`, substituir `state.Plan` e recalcular `Subtasks` enquanto `Status == JobStatus.Planned`.
  - Em `JobPlanExecutor.cs`:
    - `Task<JobEditPlanResult> EditPlanAsync(string jobId, Plan plan, string source = "ui", CancellationToken ct = default)`: valida `Status == JobStatus.Planned` e executa `PlanValidator.Validate`; grava `plan.edited`.
    - Expandir `ExecutePlanRequest` em `JobEndpoints.cs`: `Dictionary<string, SubtaskOverride>? Overrides = null`, onde `SubtaskOverride(string? Worker = null, string? Model = null, string? Effort = null, string? RolePrompt = null, IReadOnlyList<string>? DependsOn = null)`.
    - Mapear `PATCH /jobs/{id}/plan` em `JobEndpoints.cs` (404 se não existir, 409 se não estiver `Planned`, 400 se `PlanValidator` falhar).
  - Em `JobPlanner.cs`: se `request.Approval == "staged"` (ou `options.Swarm.Approval == "staged"` quando swarm ativo), tratar como `PlanOnly = true` para pausar em `Planned`.
  - Em `McpTools.cs` / `McpServer.cs`: adicionar `capataz_amend_task` (chama `PATCH /jobs/{id}/plan` para editar uma subtarefa em `planned`) e atualizar `capataz_execute_plan` para aceitar `overrides`.
- **Testes obrigatórios:** 2 testes em `JobPlanExecutorTests.cs`: (1) editar modelo/dependência em `planned` via `EditPlanAsync` e executar; (2) rejeitar ciclo no `EditPlanAsync`.
- **Comando de verificação:** `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~JobPlanExecutor|PlanValidator"`
- **Armadilhas:** `PlanApproved` existente não pode perder compatibilidade com `Workers` (`Dictionary<string, string>?`).

### Tarefa 1.3 — Editor interativo `staged` na Web UI (`PlanReview.tsx`)
- **Depende de:** Tarefa 1.2.
- **Arquivos:**
  - `src/Capataz.Web/src/types.ts`
  - `src/Capataz.Web/src/store.ts`
  - `src/Capataz.Web/src/panel/team/PlanReview.tsx`
  - `src/Capataz.Web/src/i18n/pt/job.ts` e `src/Capataz.Web/src/i18n/en/job.ts`
- **Passos de implementação:**
  1. Adicionar `model?: string | null`, `effort?: string | null`, `rolePrompt?: string | null` em `Subtask` no `types.ts`.
  2. Adicionar `editPlan(jobId: string, plan: Plan)` em `store.ts` chamando `PATCH /jobs/${jobId}/plan`.
  3. Em `PlanReview.tsx` (quando `job.status === 'planned'`): renderizar lista editável das subtarefas com campos para `worker`, `model`, `effort`, `rolePrompt`, seleção de `dependsOn`, botão de remover subtarefa e botão de adicionar nova subtarefa. Salvar via `editPlan` antes de `executePlan` no botão **Approve & Run**.
  4. Adicionar todas as chaves de texto em `pt/job.ts` e `en/job.ts`.
- **Testes obrigatórios:** 1 teste em `src/Capataz.Web/src/panel/` validando a montagem do payload de edição.
- **Comando de verificação:** `cd src/Capataz.Web && npm test && npm run build`

---

## Fase 2 — Perfis Nomeados de Equipe (`seed` / `captain`), Papéis e `toolPolicies`

### Tarefa 2.1 — Contratos `TeamProfiles.cs`, `TeamOptions`, `.capataz.json` e `TeamProfileResolver`
- **Depende de:** Tarefa 1.1.
- **Arquivos:**
  - `src/Capataz.Core/Contracts/TeamProfiles.cs` (novo)
  - `src/Capataz.Core/Options/TeamOptions.cs` (novo) + `CapatazOptions.cs` + `ConfigSchema.cs` + `RepoConfig` + `docs/config.md`
  - `src/Capataz.Core/Events/JobEvents.cs` (`JobEventTypes.TeamCreated = "team.created"`)
  - `src/Capataz.Core/Jobs/Swarm/TeamProfileResolver.cs` (novo)
  - `src/Capataz.Server/ServiceCollectionExtensions.Jobs.cs` e `tests/Capataz.Tests/Support/Build.cs`
- **Contratos/Assinaturas exatas:**
  - `TeamModes`: `Seed = "seed"`, `Captain = "captain"`.
  - `TeamMemberSpec(string Id, string Role, string? RolePrompt = null, string? Worker = null, string? Model = null, string? Effort = null, string? Fallback = null, IReadOnlyList<string>? AllowedTools = null, IReadOnlyList<string>? DeniedTools = null, int? MaxDepth = null)`.
  - `TeamProfile(string Name, string Mode, string? Approval = null, IReadOnlyList<TeamMemberSpec>? Members = null, IReadOnlyList<CallerSubtaskRequest>? SeedTasks = null, bool QualityGates = false)`.
  - `TeamProfileResolver.Resolve(string profileName, LeadSnapshot lead, RepoConfig? repo)`: mescla perfis de `TeamOptions` e `.capataz.json`; membros sem `Worker`/`Model`/`Effort` herdam `lead`; resolve `ToolPolicies` efetivas.
- **Testes obrigatórios:** 2 testes em `TeamProfileResolverTests.cs`: herança de snapshot do Lead e mesclagem de perfil do repositório sobre global.
- **Comando de verificação:** `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~TeamProfileResolver"`

### Tarefa 2.2 — Execução dos modos `seed` e `captain` + injeção de `RolePrompt`
- **Depende de:** Tarefa 2.1.
- **Arquivos:**
  - `src/Capataz.Core/Jobs/JobRunner/JobPlanner.cs`
  - `src/Capataz.Core/Jobs/LeadPrompt.cs`
  - `src/Capataz.Core/Jobs/SubtaskPrompt.cs`
- **Passos de implementação:**
  1. Em `JobPlanner.cs`: se o perfil resolvido tiver `Mode == "seed"`, construir `Plan` diretamente a partir de `SeedTasks` (sem chamar o Lead) e gravar `team.created`; se `Mode == "captain"`, passar os membros/papéis para `LeadPrompt`.
  2. Em `SubtaskPrompt.cs`: se `subtask.RolePrompt` estiver preenchido, incluir seção dedicada no prompt do worker.
- **Testes obrigatórios:** 1 teste em `LeadPlanningTests.cs` verificando que modo `seed` gera plano sem chamar `ILead` e modo `captain` inclui elenco no prompt.
- **Comando de verificação:** `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~LeadPlanning|SubtaskPrompt"`

### Tarefa 2.3 — Acionamento `--profile`, `/team`, MCP e filtro de `toolPolicies`
- **Depende de:** Tarefa 2.2.
- **Arquivos:**
  - `src/Capataz.Cli/CliArgs.cs` (`--profile <nome>`)
  - `src/Capataz.Cli/InteractiveSession.cs` (`/team --profile <nome>` respeitando `SwarmOptions.SlashCommand`)
  - `src/Capataz.Cli/McpTools.cs` (`profile` e `approval` em `capataz_create_job`)
  - `src/Capataz.Cli/McpServer.cs` (filtrar tools por `ToolPolicies` do papel do membro)
  - `src/Capataz.Web/src/Composer.tsx` (seletor opcional de perfil)
- **Testes obrigatórios:** 1 teste validando parsing de `--profile` e filtragem de tools por `ToolPolicies`.
- **Comando de verificação:** `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~CliArgs|McpServer"`

**Fim da Fase 2 — Rodar:** `dotnet test tests/Capataz.Tests` e `cd src/Capataz.Web && npm test` (separados).

---

## Fase 3 — Máquina de Estados Segura (`attemptId`, Quiescência, Takeover e Gestão de Membros)

### Tarefa 3.1 — `attemptId`, `Claimed`/`Cancelled` e unicidade por membro no `SwarmBoard`
- **Depende de:** nenhuma (pode rodar em paralelo com Fase 2, mas siga a ordem da tabela).
- **Arquivos:**
  - `src/Capataz.Core/Jobs/Swarm/SwarmBoard.cs`
  - `tests/Capataz.Tests/SwarmBoardTests.cs`
- **Contratos/Assinaturas exatas:**
  - Adicionar estados `Claimed` e `Cancelled` ao enum interno de `SwarmBoard`.
  - Rastrear por subtarefa: `int Attempt`, `string AttemptId`, `string? Assignee`.
  - `Claim(string subtaskId, string assignee)`: falha (retorna `null`) se `assignee` já tiver outra tarefa `Claimed` ou `Running`; senão incrementa `Attempt`, gera novo `AttemptId`, marca `Claimed` e retorna `AttemptId`.
  - `Succeed(string id, string attemptId)` e `Fail(string id, string attemptId)`: retornam `bool` (`false` se `attemptId` não bater com o ativo, ignorando resposta tardia).
- **Testes obrigatórios:** 2 testes em `SwarmBoardTests.cs`: (1) resposta com `attemptId` revogado é ignorada; (2) membro não pode segurar 2 tarefas simultâneas.
- **Comando de verificação:** `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~SwarmBoardTests"`

### Tarefa 3.2 — Quiescência na reatribuição, `TeamRoster` e Takeover (`assignee = "captain"`)
- **Depende de:** Tarefa 3.1.
- **Arquivos:**
  - `src/Capataz.Core/Jobs/Swarm/TeamRoster.cs` (novo)
  - `src/Capataz.Core/Events/JobEvents.cs` (`team.member.added`, `team.member.removed`, `subtask.reassigned`)
  - `src/Capataz.Core/Jobs/JobScheduler.cs` e `src/Capataz.Core/Jobs/SubtaskSteerer.cs`
- **Passos de implementação:**
  1. `TeamRoster`: `AddMember(TeamMemberSpec)` e `RemoveMember(string memberId)` (revoga `attemptId` aberto do membro, devolve tarefa para `Pending` mantendo `PriorAttempt` e grava `team.member.removed`).
  2. Em `JobScheduler.cs`: ao reatribuir ou revogar uma subtarefa em execução, cancelar o `CancellationToken` da tentativa antiga e **aguardar** a task encerrar (quiescência com timeout de 10s) antes de iniciar a nova tentativa.
  3. Takeover: se `assignee == "captain"`, suspender despacho automático daquela subtarefa preservando o diff/handoff até conclusão manual ou nova reatribuição.
- **Testes obrigatórios:** 2 testes: `RemoveMember` revoga tentativa aberta; `Reassign` para `"captain"` pausa execução automática preservando estado.
- **Comando de verificação:** `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~TeamRoster|JobScheduler"`

### Tarefa 3.3 — Endpoints HTTP e MCP tools de gestão de equipe e tarefas
- **Depende de:** Tarefa 3.2.
- **Arquivos:**
  - `src/Capataz.Server/JobEndpoints.cs`
  - `src/Capataz.Cli/McpTools.cs` e `src/Capataz.Cli/McpServer.cs`
- **Endpoints e Tools:**
  - `POST /jobs/{id}/members` → `capataz_add_member`
  - `DELETE /jobs/{id}/members/{memberId}` → `capataz_remove_member`
  - `POST /jobs/{id}/subtasks` → `capataz_create_task`
  - `POST /jobs/{id}/subtasks/{sid}/claim` → `capataz_claim_task`
  - `PATCH /jobs/{id}/subtasks/{sid}` (exige `attemptId`) → `capataz_update_task`
  - `POST /jobs/{id}/subtasks/{sid}/reassign` → `capataz_reassign_task`
- **Testes obrigatórios:** 1 teste de endpoint validando `PATCH /jobs/{id}/subtasks/{sid}` retornando 409 quando `attemptId` está desatualizado.
- **Comando de verificação:** `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~JobEndpoints"`

---

## Fase 4 — Membros Duráveis (`Continuable`) e Mailbox Direto Peer-to-Peer

### Tarefa 4.1 — Pool de membros duráveis (`MemberPool`) e reuso automático
- **Depende de:** Tarefa 3.1.
- **Arquivos:**
  - `src/Capataz.Core/Contracts/MemberSession.cs` (novo)
  - `src/Capataz.Core/Jobs/Swarm/MemberPool.cs` (novo)
  - `src/Capataz.Core/Jobs/JobScheduler.cs`
- **Passos de implementação:**
  1. `MemberSession(string MemberId, string Worker, string SessionId, string Status, DateTimeOffset LastActiveAt)`.
  2. Ao concluir uma subtarefa em um worker `IResumableWorker`, registrar `SessionId` no `MemberPool` como `idle` (sem custo de LLM).
  3. Quando `JobScheduler` encontrar tarefa `Ready()` para o mesmo `memberId`, acordar a sessão existente via `followup` (atualizando base/worktree). Workers sem suporte a `IResumableWorker` seguem com execução nova recebendo resumo do turno anterior.
- **Testes obrigatórios:** 1 teste em `MemberPoolTests.cs` verificando transição `running` → `idle` → reuso em segunda tarefa.
- **Comando de verificação:** `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~MemberPool"`

### Tarefa 4.2 — Mailbox durável (`TeamMailbox`) com anti-spoofing e espelho JSONL
- **Depende de:** Tarefa 4.1.
- **Arquivos:**
  - `src/Capataz.Core/Contracts/TeamMessages.cs` (novo)
  - `src/Capataz.Core/Events/JobEvents.cs` (`team.message.sent`, `team.message.read`)
  - `src/Capataz.Core/Jobs/Swarm/TeamMailbox.cs` (novo)
  - `src/Capataz.Server/ServiceCollectionExtensions.Jobs.cs` e `tests/Capataz.Tests/Support/Build.cs`
- **Contratos/Assinaturas exatas:**
  - `TeamMessage(string Id, string From, string To, string Body, DateTimeOffset SentAt, DateTimeOffset? ReadAt = null)`.
  - `TeamMailbox.SendAsync(string jobId, string authenticatedSender, string to, string body, CancellationToken ct)`: ignora qualquer `from` enviado pelo cliente, usando `authenticatedSender` (anti-spoofing); grava `team.message.sent` no `IEventStore`; espelha em `<dataDir>/jobs/<jobId>/inbox/<to>.jsonl`; dispara wakeup (`SteerLive` se `running`, `MemberPool` se `idle`, ou anexa ao próximo prompt se `pending`).
- **Testes obrigatórios:** 2 testes em `TeamMailboxTests.cs`: (1) anti-spoofing garante `From == authenticatedSender`; (2) contagem de não lidas zera após `MarkReadAsync`.
- **Comando de verificação:** `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~TeamMailbox"`

### Tarefa 4.3 — Endpoints HTTP e MCP `capataz_send_message`
- **Depende de:** Tarefa 4.2.
- **Arquivos:**
  - `src/Capataz.Server/JobEndpoints.cs`
  - `src/Capataz.Cli/McpTools.cs` e `src/Capataz.Cli/McpServer.cs`
- **Endpoints e Tools:**
  - `POST /jobs/{id}/messages` (lê `X-Capataz-Member` ou `"captain"` como `authenticatedSender`) → `capataz_send_message`.
  - `GET /jobs/{id}/messages?to=<memberId>`
  - `POST /jobs/{id}/messages/{msgId}/read`
- **Testes obrigatórios:** 1 teste de endpoint validando envio e listagem de mensagens.
- **Comando de verificação:** `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~JobEndpoints"`

**Fim da Fase 4 — Rodar:** `dotnet test tests/Capataz.Tests`

---

## Fase 5 — Quality Gates Estruturados no DAG e Estados `halted` vs `escalated`

### Tarefa 5.1 — Contratos de Quality Gate (`QualityGateContracts.cs`) e validação
- **Depende de:** Tarefa 1.1.
- **Arquivos:**
  - `src/Capataz.Core/Contracts/QualityGateContracts.cs` (novo)
  - `src/Capataz.Core/Jobs/PlanValidator.cs`
- **Contratos/Assinaturas exatas:**
  - `SubtaskKinds`: `Work = "work"`, `Requirements = "requirements"`, `Implementation = "implementation"`, `Verification = "verification"`, `Review = "review"`, `Repair = "repair"`, `Integration = "integration"`.
  - `TaskVerdicts`: `Pass = "pass"`, `NeedsRevision = "needs_revision"`, `Reject = "reject"`.
  - `TaskFinding(string Severity, string File, int? Line, string Message)`.
  - `TaskVerdictReport(string Verdict, string Summary, IReadOnlyList<TaskFinding> Findings)`.
  - Em `PlanValidator.cs`: quando `QualityGates == true` no job/perfil, exigir `Objective`, `Acceptance`, `InScope` e `Verify` nas tarefas.
- **Testes obrigatórios:** 1 teste em `PlanValidatorTests.cs` rejeitando tarefa sem campos contratuais quando `QualityGates == true`.
- **Comando de verificação:** `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~PlanValidator"`

### Tarefa 5.2 — `QualityGateEngine`: veredito rígido, auto-spawn `repair` + `review` e `halted` vs `escalated`
- **Depende de:** Tarefa 5.1.
- **Arquivos:**
  - `src/Capataz.Core/Events/JobEvents.cs` (`team.escalated`, `team.halted`, `team.resumed`)
  - `src/Capataz.Core/Jobs/JobState.cs` (`TeamStatus`, `ReviewRound`, `Verdicts`)
  - `src/Capataz.Core/Jobs/Swarm/QualityGateEngine.cs` (novo)
  - `src/Capataz.Core/Jobs/JobScheduler.cs`
- **Regras exatas:**
  1. Tarefas `review` e `requirements` só fecham como `Succeeded` se `verdict == "pass"`.
  2. `needs_revision` ou `reject` exigem `Findings.Count >= 1` e falham a tarefa de revisão.
  3. Se `ReviewRound < SwarmOptions.MaxReviewRounds`: emitir `plan.amended` adicionando `repair` (com os `Findings`) + nova `review` dependente da `repair` (nunca dependente da revisão falha).
  4. Se `ReviewRound >= MaxReviewRounds`: emitir `team.escalated` (`TeamStatus = "escalated"`).
  5. Pausa manual humana (`POST /jobs/{id}/pause`) grava `team.halted` (`TeamStatus = "halted"`), exigindo `resume` explícito.
- **Testes obrigatórios:** 3 testes em `QualityGateEngineTests.cs`: (1) `needs_revision` sem `findings` é recusado; (2) `needs_revision` com `findings` gera `repair` + `review` sem ciclo; (3) atingir `MaxReviewRounds` marca `escalated` (não `halted`).
- **Comando de verificação:** `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~QualityGateEngine"`

### Tarefa 5.3 — `GET /jobs/{id}/team-status` e MCP `capataz_team_status`
- **Depende de:** Tarefa 5.2 e Tarefa 4.2.
- **Arquivos:**
  - `src/Capataz.Server/JobEndpoints.cs`
  - `src/Capataz.Cli/McpTools.cs` e `src/Capataz.Cli/McpServer.cs`
- **Retorno:** `{ teamStatus, reviewRound, maxReviewRounds, verdicts, coverageMatrix, members, unreadMessages }`.
- **Testes obrigatórios:** 1 teste de endpoint validando o payload de `GET /jobs/{id}/team-status`.
- **Comando de verificação:** `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~JobEndpoints"`

---

## Fase 6 — Web UI (`TeamTab`, Navegação Cruzada, Badges e `Team Console`)

### Tarefa 6.1 — Navegação cruzada tarefa ↔ membro e histórico de conversa/mensagens
- **Depende de:** Tarefa 4.3.
- **Arquivos:**
  - `src/Capataz.Web/src/panel/TeamTab.tsx`
  - `src/Capataz.Web/src/panel/team/TeamGraph.tsx`
  - `src/Capataz.Web/src/panel/team/TeamMembers.tsx`
  - `src/Capataz.Web/src/panel/ActivityTab.tsx`
- **Passos:** Compartilhar estado `highlightedMemberId` / `selectedTaskId` no `TeamTab.tsx`. Clicar em tarefa no DAG destaca o membro em `TeamMembers`; clicar no ícone do membro abre histórico de conversa + mensagens de mailbox daquele sub-agente.
- **Comando de verificação:** `cd src/Capataz.Web && npm test`

### Tarefa 6.2 — Badges de Mailbox, Quality Gates e banners `halted` vs `escalated`
- **Depende de:** Tarefa 5.3 e Tarefa 6.1.
- **Arquivos:**
  - `src/Capataz.Web/src/panel/team/TeamMembers.tsx`
  - `src/Capataz.Web/src/panel/team/TeamGraph.tsx`
  - `src/Capataz.Web/src/panel/team/TeamSummary.tsx`
  - `src/Capataz.Web/src/i18n/{pt,en}/job.ts`
- **Passos:** Exibir contador de mensagens não lidas por membro, badges de `kind` e `verdict` nas tarefas, matriz de cobertura no `TeamSummary` e banners distintos para `halted` (com botão **Retomar**) vs `escalated` (com resumo dos findings).
- **Comando de verificação:** `cd src/Capataz.Web && npm test`

### Tarefa 6.3 — `TeamConsoleHeader.tsx` (multi-workspace + equipes arquivadas) e build final
- **Depende de:** Tarefa 6.2.
- **Arquivos:**
  - `src/Capataz.Web/src/panel/team/TeamConsoleHeader.tsx` (novo)
  - `src/Capataz.Web/src/panel/TeamTab.tsx`
  - `src/Capataz.Web/src/i18n/{pt,en}/job.ts`
- **Passos:** Adicionar seletor no topo do `TeamTab` para alternar entre equipes ativas de outros workspaces e consultar equipes arquivadas. Rodar `npm test && npm run build` e depois `dotnet test tests/Capataz.Tests`.

---

## Prompt pronto para rodar no `dsh`

Copie e cole o bloco abaixo no `dsh` dentro do diretório `d:\Projetos\capataz`. Ele foi desenhado para **modelos gratuitos** (uma tarefa atômica por execução, sem estourar janela de contexto):

```text
Você está no repositório d:\Projetos\capataz.
Leia APENAS as seções "Estado atual: comece por aqui", "Regras invioláveis do repositório" e a PRIMEIRA tarefa com status "Pendente" (cujas dependências estejam "Feita") do arquivo:
docs/superpowers/plans/2026-12-25-dsh-agent-teams-parity.md

Execute SOMENTE essa única tarefa seguindo exatamente:
1. Leia apenas os arquivos listados na tarefa.
2. Implemente TODOS os contratos, propriedades, eventos, endpoints e os 1 a 3 testes obrigatórios especificados na tarefa (nunca escreva testes que validam apenas propriedades que já existiam).
3. Rode o comando de verificação da tarefa e corrija qualquer erro até passar 100%.
4. Rode `git diff --stat` e confirme que todos os arquivos exigidos pela tarefa foram realmente modificados.
5. Atualize APENAS a linha da tarefa concluída na tabela "Estado atual: comece por aqui" em docs/superpowers/plans/2026-12-25-dsh-agent-teams-parity.md marcando como "Feita" — NUNCA sobrescreva o arquivo inteiro do plano.
6. Pare ao concluir essa tarefa e me diga o que foi feito e o resultado do comando de verificação.
```
