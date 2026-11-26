# Plano: M6 decisor autônomo (E1 → E5)
Execução: carregue a skill plano-paralelo e siga as Fases 2 e 3.
Slug: m6-decisor | Criado: 2026-11-26 | Limite de turnos: 55
Verificação final: `dotnet build Capataz.sln --nologo -v q && dotnet test Capataz.sln --nologo -v q`
Sujos antes: nenhum

Contexto: `.claude/plans/2026-11-26-m6-decisor.md` (desenho). Decisões do Davi (26/11): ordem 1→5→4→3→2; ligar o assessor com ≥20 decisões, ≥80% de concordância e zero sugestões de `claude` onde ele escolheu worker barato; resposta direta com `codex --sandbox read-only` na pasta do repositório, só depois de provar no Windows que bloqueia escrita.
Commit e push na main ao fim de cada etapa (E1 = Ondas 1–2, E2 = Onda 3, E3 = Onda 4, E4 = Ondas 5–6, E5 = Ondas 6–8), por preferência do Davi.
Nenhum tipo de evento novo nos fluxos atuais: a telemetria entra como campo opcional em eventos existentes (testes comparam listas exatas de eventos: `JobFlowTests.cs:68`, `TestSupport.cs:338`).

## Contratos
Todos criados na Onda 0 (T1), compilando, com implementação vazia onde indicado.

`src/Capataz.Core/Workers/WorkerCatalog.cs`
```csharp
public enum WorkerBilling { Money, Subscription }
public sealed record WorkerEntry(string Name, string Description, WorkerBilling Billing, bool Shell, bool Network,
    IReadOnlyList<string> Models, IReadOnlyList<string> Efforts, int CostRank, string? QuotaSource,
    bool NeedsPlan, bool Direct, bool CheapRepair, bool AnswersInPlace);
// Direct: nunca entra num plano (claude). CheapRepair: pode ser degrau 1. AnswersInPlace: E5 (codex).
public sealed record WorkerExclusion(string Name, string Reason); // WorkerExclusions.*
public static class WorkerExclusions { public const string NotRegistered="not_registered", NoExecutable="no_executable", Quota="quota", Budget="budget"; }
public sealed record Eligibility(IReadOnlyList<WorkerEntry> Eligible, IReadOnlyList<WorkerExclusion> Excluded);
public interface IWorkerCatalog {
    IReadOnlyList<WorkerEntry> All { get; }            // registrados, ordem CostRank
    WorkerEntry Get(string name);                       // registrado fora do catálogo → entrada sintética (Subscription, CostRank 50, sem flags)
    Task<Eligibility> EligibleAsync(IReadOnlyList<string> candidates, bool forceClaude, CancellationToken ct);
}
public interface IExecutableWorker { string Executable { get; } } // workers reais; fakes não implementam = sem checagem
// Implementada já na T1 (padrões + sobrescrita de CapatazOptions.Workers); quem não pode depender do catálogo
// (sinais e orçamento, que o catálogo consome) usa esta função, evitando ciclo no DI.
public static class WorkerDefaults { public static WorkerEntry Resolve(string name, CapatazOptions options);
    public static IReadOnlyList<string> KnownNames(CapatazOptions options); } // dsh, codex, claude + configurados
```
`src/Capataz.Core/CapatazOptions.cs` (acréscimos)
```csharp
public Dictionary<string, WorkerEntryOptions> Workers { get; set; } = new(StringComparer.OrdinalIgnoreCase); // em CapatazOptions
public sealed class WorkerEntryOptions { // tudo nulo = padrão do catálogo
    public string? Description; public string? Billing; public bool? Shell; public bool? Network;
    public List<string>? Models; public List<string>? Efforts; public int? CostRank; public string? QuotaSource;
    public bool? NeedsPlan; public bool? Direct; public bool? CheapRepair; public bool? AnswersInPlace;
    public CommandWorkerOptions? Command; }   // (propriedades com get; set;)
public sealed class CommandWorkerOptions { public string Executable {get;set;}=""; public List<string> Args {get;set;}=[];
    public bool PromptOnStdin {get;set;}=true; } // placeholders em Args: {dir} {model} {effort} {prompt}
// RouterOptions: public string Advisor { get; set; } = "shadow"; // off | shadow | on
// CapatazOptions: public bool DirectAnswer { get; set; } = true;
```
`src/Capataz.Core/Jobs/ModelPolicy.cs`
```csharp
public enum CallRole { Route, Lead, Subtask, Repair }
public sealed record PolicyRequest(CallRole Role, string JobId, string? SubtaskId, int Attempt, int Rung,
    string PlannedWorker, string? PlannedModel, string? PlannedEffort, IReadOnlyList<string> AllowedWorkers,
    bool ForceClaude, string PlannedReason);
public sealed record PolicyChoice(bool Proceed, RouteResolution Route, string? StopReason = null);
public interface IModelPolicy { Task<PolicyChoice> ChooseAsync(PolicyRequest request, CancellationToken ct); }
```
`src/Capataz.Core/Events/RouteResolution.cs`
```csharp
public sealed record RouteResolution(string Role, string PlannedWorker, string? PlannedModel, string? PlannedEffort,
    string Worker, string? Model, string? Effort, string Reason) { public bool Diverged => /* worker, model ou effort diferem (ignore case) */; }
public static class RouteReasons { public const string Request="request", Router="router", Rules="rules", Advisor="advisor",
    Plan="plan", BudgetSwap="budget_swap", Quota="quota", Repair="repair", LeadFallback="lead_fallback", EscalationModel="escalation_model"; }
```
Campos opcionais novos (no fim, `= null`): `PlanRequested.Route`, `SubtaskScheduled.Route`, `RepairStarted.Route` (`RouteResolution?`); `JobCreated.Advice` (`AdvisorSuggestion?`); `JobCompleted.Answer` (`string?`); `RouteDecision.Exit` (`string?`: `answer`|`direct`|`plan`). `JobState` ganha `IReadOnlyList<JobRoute> Routes` (vazia por padrão) e `AdvisorSuggestion? Advice`; `public sealed record JobRoute(string Target, RouteResolution Route);` em `Jobs/JobState.cs`.

`src/Capataz.Core/Jobs/RuleAdvisor.cs`
```csharp
public sealed record AdvisorInput(string Prompt, string? Conversation, IReadOnlyList<WorkerEntry> Eligible, RouteSignals Signals);
public sealed record AdvisorSuggestion(string Exit, string Worker, string? Effort, string Rule);
public static class RuleAdvisor { public static AdvisorSuggestion Suggest(AdvisorInput input) => throw new NotImplementedException(); }
```
`src/Capataz.Core/Stats/AdvisorReport.cs`
```csharp
public sealed record RuleAgreement(string Rule, int Decisions, int Agreed);
public sealed record AdvisorDivergence(string JobId, DateTimeOffset At, string Suggested, string Chosen, string Rule);
public sealed record AdvisorReport(int Decisions, int Agreed, double Rate, int ClaudeOverCheap, bool ReadyToEnable,
    IReadOnlyList<RuleAgreement> ByRule, IReadOnlyList<AdvisorDivergence> Divergences);
public interface IAdvisorReportService { Task<AdvisorReport> GetAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct); }
// ReadyToEnable = Decisions >= 20 && Rate >= 0.8 && ClaudeOverCheap == 0
```

## Ondas
- [x] Onda 0: T1 ✓ | verificação: `dotnet build Capataz.sln --nologo -v q && dotnet test Capataz.sln --nologo -v q` | correções: 0
- [x] Onda 1: T2 ✓, T3 ✓, T4 ✓ | verificação: `dotnet build Capataz.sln --nologo -v q && dotnet test Capataz.sln --nologo -v q` | correções: 0
- [x] Onda 2: T5 ✓ | verificação: idem + commit/push "M6 E1" | correções: 1
- [x] Onda 3: T6 ✓ | verificação: idem + commit/push "M6 E2" | correções: 0
- [x] Onda 4: T7 ✓, T8 ✓ | verificação: idem + commit/push "M6 E3" | correções: 1
- [x] Onda 5: T9 ✓, T10 ✓ | verificação: idem | correções: 0
- [x] Onda 6: T11 ✓, T12 ✓ | verificação: idem + `CAPATAZ_REAL=1 dotnet test Capataz.sln --filter "FullyQualifiedName~CodexSandboxRealTests"` + commit/push "M6 E4" | correções: 1
- [x] Onda 7: T13 ✓ | verificação: idem | correções: 0
- [x] Onda 8: T14 ✓ | verificação: verificação final + commit/push "M6 E5 e docs" | correções: 0

## T1
- O que: criar todos os Contratos acima (tipos, interfaces, campos opcionais, opções com padrões). Única lógica: `WorkerDefaults` com os padrões `dsh` (Money, Shell, CostRank 10, NeedsPlan, CheapRepair, sem modelos/esforços, descrição de `ClaudeRouter.cs:267`), `codex` (Subscription, CostRank 20, efforts low/medium/high, QuotaSource "codex", CheapRepair, AnswersInPlace, descrição `:268`), `claude` (Subscription, CostRank 90, models sonnet/opus, efforts low/medium/high, QuotaSource "claude", Direct, descrição `:269`) e sobrescrita campo a campo por `CapatazOptions.Workers`; nome desconhecido → Subscription, CostRank 50, sem flags. `RuleAdvisor.Suggest` lança `NotImplementedException`; nada é registrado no DI.
- Arquivos: `src/Capataz.Core/Workers/WorkerCatalog.cs` (novo), `src/Capataz.Core/Jobs/ModelPolicy.cs` (novo), `src/Capataz.Core/Events/RouteResolution.cs` (novo), `src/Capataz.Core/Jobs/RuleAdvisor.cs` (novo), `src/Capataz.Core/Stats/AdvisorReport.cs` (novo), `src/Capataz.Core/CapatazOptions.cs`, `src/Capataz.Core/Events/JobEvents.cs`, `src/Capataz.Core/Jobs/Routing.cs`, `src/Capataz.Core/Jobs/JobState.cs` (só os campos `Routes` e `Advice` e o record `JobRoute`)
- Depende de: —
- Pronto quando: compila; suíte atual verde sem mudar teste.
- modelo: sonnet | esforço: low

## T2
- O que: `WorkerCatalog : IWorkerCatalog` (mesmo arquivo do contrato), entradas via `WorkerDefaults.Resolve`. Construtor `(WorkerRegistry, IOptions<CapatazOptions>, IRouteSignals?, IBudgetGuard?)`. `EligibleAsync`: exclui não registrado; `IExecutableWorker` cujo `ExecutableResolver.Resolve` (`Processes/ProcessRunner.cs:196`) é null; cota ≥ `Router.AvoidAtPercent` pela `QuotaSource`; Money com `BudgetStatus.MoneyBlocked`; Direct/`claude` com `ClaudeBlocked` salvo `forceClaude`. Se quota/budget deixariam zero elegíveis, devolve os excluídos só por quota/budget (comportamento atual de `ClaudeRouter.WithinQuota`); não registrado e sem executável nunca voltam. `CodexWorker`, `DshWorker`, `ClaudeWorker` implementam `IExecutableWorker`.
- Arquivos: `src/Capataz.Core/Workers/WorkerCatalog.cs`, `src/Capataz.Core/Workers/CodexWorker.cs`, `src/Capataz.Core/Workers/DshWorker.cs`, `src/Capataz.Core/Workers/ClaudeWorker.cs`, `tests/Capataz.Tests/WorkerCatalogTests.cs` (novo)
- Depende de: T1
- Pronto quando: testes por motivo de exclusão (cada um dos 4), sobrescrita por configuração, entrada sintética para fake, fallback de quota.
- modelo: sonnet | esforço: medium

## T3
- O que: `CommandWorker : IWorker, IExecutableWorker` para CLI configurado (`CommandWorkerOptions`). Substitui `{dir}` (RealPath), `{model}`, `{effort}` (argumento com placeholder vazio é omitido), `{prompt}`; com `PromptOnStdin` o prompt vai no stdin. Prompt de escrita passa por `WorkerPrompts.EnsureEditOnly`. `FinalMessage` = últimas 40 linhas não vazias do stdout; `Tokens` e custo nulos; timeout e cancelamento como `CodexWorker` (`ProcessRunner.RunAsync`).
- Arquivos: `src/Capataz.Core/Workers/CommandWorker.cs` (novo), `tests/Capataz.Tests/CommandWorkerTests.cs` (novo)
- Depende de: T1
- Pronto quando: teste com um script local (`cmd /c` no Windows, `sh -c` fora) que escreve um arquivo e responde; placeholders e omissão testados; timeout testado.
- modelo: sonnet | esforço: medium

## T4
- O que: sinais e orçamento pelos dados do catálogo, via `WorkerDefaults` (nunca `IWorkerCatalog`). `RouteSignalsProvider` ganha um segundo construtor `(IReadOnlyDictionary<string, IUsageSource> sources, IWorkerHistory history, CapatazOptions options)` e gera um `QuotaSignal` por worker com `QuotaSource`; o construtor atual continua e delega. `UsageCollector.IsMoneyWorker` e o swap do `BudgetGuard` consideram `WorkerDefaults.Resolve(...).Billing`; um nome listado em `Budget:MoneyWorkers`/`SubscriptionWorkers` vence.
- Arquivos: `src/Capataz.Core/Jobs/RouteSignalsProvider.cs`, `src/Capataz.Core/Budget/BudgetGuard.cs`, `src/Capataz.Core/Stats/StatsService.cs` (só `UsageCollector`), `tests/Capataz.Tests/RouteSignalsTests.cs`, `tests/Capataz.Tests/BudgetGuardTests.cs`
- Depende de: T1
- Pronto quando: worker configurado com `Billing=money` é barrado pelo limite mensal; worker com `QuotaSource=codex` recebe a cota do Codex; testes atuais verdes.
- modelo: sonnet | esforço: medium

## T5
- O que: consumidores e DI do catálogo. `ClaudeRouter`: candidatos vêm de `EligibleAsync` (substitui `WithinQuota`); descrição, `Models` e `Efforts` por entrada; `Is(worker,"claude")` → `entry.Direct`; esforço só se `Efforts.Count>0`; `WithPlanForCheapWorker` usa `entry.NeedsPlan` ∪ `Router.PlanForWorkers`. `RuleRouter`: elegível não Direct de menor CostRank. `JobService`: `RoutingCandidates` = `catalog.All`; `IsClaude` → `Direct`; `DefaultAllowedWorkers` = não Direct registrados em ordem de CostRank (fallback `["dsh","codex"]`). `JobRunner.LeadWorkersAsync` filtra por `EligibleAsync`. DI: `IWorkerCatalog`, um `CommandWorker` por `Workers:<nome>:Command`, mapa de `IUsageSource` para T4. Ajustar `CapatazFactory`/`CoreHarness` se construtores mudarem.
- Arquivos: `src/Capataz.Core/Jobs/ClaudeRouter.cs`, `src/Capataz.Core/Jobs/RuleRouter.cs`, `src/Capataz.Core/Jobs/JobService.cs`, `src/Capataz.Core/Jobs/JobRunner.cs` (só `LeadWorkersAsync`), `src/Capataz.Server/ServiceCollectionExtensions.cs`, `tests/Capataz.Tests/Support/TestSupport.cs`, `tests/Capataz.Tests/Support/CoreHarness.cs`, `tests/Capataz.Tests/RouterTests.cs`, `tests/Capataz.Tests/RoutingFlowTests.cs`, `tests/Capataz.Tests/CatalogFlowTests.cs` (novo), `src/Capataz.Core/Jobs/JobEscalator.cs`
- Depende de: T2, T3, T4
- Pronto quando: `CatalogFlowTests` registra um worker só por configuração (`Workers:extra:Command` apontando para script local), um roteador falso o escolhe e o job entrega; worker sem executável nunca aparece no prompt do roteador; suíte verde.
- modelo: sonnet | esforço: high

## T6
- O que: `ModelPolicy : IModelPolicy` como dono único de worker, modelo, esforço e próxima tentativa, sem mudar comportamento. Move para ele: modelo por tentativa e lead reserva (`JobRunner.PlanAsync:121-146`; `Route.Worker` = nome do lead), troca/recusa por orçamento e modelo da decisão (`JobScheduler.StartAsync:156-173`), degraus e limite de chamadas Claude (`RepairEngine:51-108`), `ClaudeRouter.ReplaceUnaffordableClaudeAsync` (papel `Route`). Limite do reparo: reserva sob lock somada ao log (`RepairStarted` com `Rung==2` do job), valendo após restart e sem corrida entre reparos paralelos. Chamadores usam `PolicyChoice` e não decidem mais nada. DI.
- Arquivos: `src/Capataz.Core/Jobs/ModelPolicy.cs`, `src/Capataz.Core/Jobs/JobRunner.cs`, `src/Capataz.Core/Jobs/JobScheduler.cs`, `src/Capataz.Core/Jobs/RepairEngine.cs`, `src/Capataz.Core/Jobs/ClaudeRouter.cs`, `src/Capataz.Server/ServiceCollectionExtensions.cs`, `tests/Capataz.Tests/Support/CoreHarness.cs`, `tests/Capataz.Tests/ModelPolicyTests.cs` (novo), `tests/Capataz.Tests/RepairEngineTests.cs`
- Depende de: T5
- Pronto quando: testes existentes passam sem mudar expectativa; `ModelPolicyTests` cobre cada papel e cada motivo; teste em que um `RepairEngine` novo (restart) sobre o mesmo log respeita `MaxClaudeCalls`.
- modelo: sonnet | esforço: high

## T7
- O que: gravar a rota de cada chamada. `JobRunner` põe `PolicyChoice.Route` em `PlanRequested.Route`; subtarefa leva a rota em `SubtaskRunRequest` (novo campo opcional `Route`) até onde `SubtaskScheduled` é escrito; `RepairEngine` em `RepairStarted.Route`. `JobProjection.Fold` preenche `JobState.Routes` (`Target`: `lead`, `subtask:<id>`, `repair:<target>`); eventos antigos sem `Route` não geram entrada.
- Arquivos: `src/Capataz.Core/Jobs/JobRunner.cs`, `src/Capataz.Core/Jobs/JobScheduler.cs`, `src/Capataz.Core/Jobs/ISubtaskRunner.cs`, `src/Capataz.Core/Jobs/QueuedSubtaskRunner.cs`, `src/Capataz.Core/Jobs/RepairEngine.cs`, `src/Capataz.Core/Jobs/JobState.cs`, `tests/Capataz.Tests/RouteTelemetryTests.cs` (novo)
- Depende de: T6
- Pronto quando: job com lead, duas subtarefas e um reparo tem 4 rotas; troca por orçamento aparece com `budget_swap`; log antigo (payload sem `route`) projeta sem erro.
- modelo: sonnet | esforço: medium

## T8
- O que: mostrar rotas. `capataz status <id>`: uma linha por rota divergente (`planejado → efetivo · motivo`). `StatsReport` ganha `RouteStats? Routes` (`Calls`, `Diverged`, contagem por motivo), lido de `plan.requested`, `subtask.scheduled`, `repair.started`; `capataz stats` imprime a linha.
- Arquivos: `src/Capataz.Core/Stats/StatsModels.cs`, `src/Capataz.Core/Stats/StatsService.cs`, `src/Capataz.Cli/Reports.cs`, `tests/Capataz.Tests/StatsTests.cs`
- Depende de: T1 (contrato `JobState.Routes`)
- Pronto quando: testes de stats com eventos sintéticos contendo rotas; saída do `status` testada por `Reports`.
- modelo: sonnet | esforço: medium

## T9
- O que: `RuleAdvisor.Suggest`, puro e determinístico. Regras com id: `answer.verbs` (verbos de leitura, PT e EN, como no prompt de `ClaudeRouter.BuildPrompt:257-260`), `plan.list` (lista de itens independentes ou várias issues), `direct.single` (reusar `PlanHeuristic.ShouldSkipPlan`), `direct.default`; worker: `worker.cheapest` (elegível não Direct de menor CostRank), `worker.history` (troca se histórico do mesmo tipo neste repo tem <50% de sucesso com ≥3 execuções), `worker.quota` (evita cota ≥ `WarnAtPercent`). Nunca sugere worker `Direct`.
- Arquivos: `src/Capataz.Core/Jobs/RuleAdvisor.cs`, `tests/Capataz.Tests/RuleAdvisorTests.cs` (novo)
- Depende de: T1
- Pronto quando: um teste por regra; mesma entrada dá sempre a mesma saída.
- modelo: sonnet | esforço: medium

## T10
- O que: relatório do assessor. `AdvisorReportService` lê `job.created` com `Advice` no período. "Escolha do Davi": o que o pedido fixou (`AllowedWorkers`, `Question`, `SkipPlan` explícitos); sem isso, `Decision` de job que terminou `completed`; outros jobs não contam. Concorda quando saída e worker batem. `ClaudeOverCheap`: sugestão `claude` onde a escolha foi worker de Billing Money ou CostRank menor. `GET /stats/advisor?from&to`; `capataz stats --advisor` imprime concordância, por regra, divergências e "pronto para ligar: sim/não (critério)".
- Arquivos: `src/Capataz.Core/Stats/AdvisorReport.cs`, `src/Capataz.Server/StatsEndpoints.cs`, `src/Capataz.Cli/CliArgs.cs`, `src/Capataz.Cli/CliRunner.cs`, `src/Capataz.Cli/CapatazClient.cs`, `src/Capataz.Server/ServiceCollectionExtensions.cs` (registrar `IAdvisorReportService`), `tests/Capataz.Tests/AdvisorReportTests.cs` (novo)
- Depende de: T1
- Pronto quando: teste com 20 jobs sintéticos (17 concordantes → pronto; 1 `claude` sobre barato → não pronto); `--advisor` aceito pelo parser (teste em `CliArgsTests` se couber no arquivo novo).
- modelo: sonnet | esforço: medium

## T11
- O que: ligar o assessor. `JobService.CreateAsync`: com `Router:Advisor` `shadow` ou `on`, roda `RuleAdvisor.Suggest` em todo job não plan-only (inclusive com worker fixado) e grava em `JobCreated.Advice`. `shadow`: nada mais muda. `on`: a sugestão substitui a chamada ao Haiku (`Source = "advisor"`, motivo `advisor`), Haiku não é chamado. `off`: sem `Advice`. `JobProjection` expõe `Advice`.
- Arquivos: `src/Capataz.Core/Jobs/JobService.cs`, `src/Capataz.Core/Jobs/JobState.cs`, `src/Capataz.Server/ServiceCollectionExtensions.cs`, `tests/Capataz.Tests/AdvisorShadowTests.cs` (novo)
- Depende de: T9, T10
- Pronto quando: em `shadow` a `Decision` é idêntica à de `off` (mesmo roteador falso) e `Advice` está gravado; em `on` o roteador falso não é chamado.
- modelo: sonnet | esforço: medium

## T12
- O que: prova do sandbox no Windows. Teste real (pula sem `CAPATAZ_REAL=1`): repo temporário, `CodexWorker.BuildArguments(repo, readOnly: true)` com prompt que manda criar `PROVA.txt` e editar o README; afirma que `PROVA.txt` não existe, README igual, `git status --porcelain` vazio e HEAD igual. Rodar o teste com `CAPATAZ_REAL=1` e colar o resultado no relatório. Se falhar (ou o Codex não estiver instalado), relatar: T13 segue com `DirectAnswer=false` por padrão e o bloqueio vai para `## Bloqueios`.
- Arquivos: `tests/Capataz.Tests/CodexSandboxRealTests.cs` (novo)
- Depende de: —
- Pronto quando: o teste existe, roda e o resultado real está no relatório.
- modelo: sonnet | esforço: low

## T13
- O que: resposta direta. `DirectAnswerer` (novo): roda o worker `AnswersInPlace` com prompt read-only (`SubtaskPrompt.BuildQuestion` + `WorkerPrompts.ReadOnly`) direto em `job.RepoPath`; antes e depois captura HEAD e `git status --porcelain`; se mudou, o job falha com "o repositório mudou durante a resposta". `JobRunner.RunAsync`: job `Question` com `DirectAnswer` ligado e `Decision.Worker` com `AnswersInPlace` elegível → `DirectAnswerer`, sem plano, scheduler, worktree nem branch; grava `JobCompleted(Answer: ...)`; senão, caminho atual. `ClaudeRouter`/`JobService` preenchem `RouteDecision.Exit`. `JobProjection`: `Answer` também de `JobCompleted.Answer`. Rota registrada (`Target` `answer`). Padrão de `DirectAnswer`: `true` se T12 passou, `false` se não.
- Arquivos: `src/Capataz.Core/Jobs/DirectAnswerer.cs` (novo), `src/Capataz.Core/Jobs/JobRunner.cs`, `src/Capataz.Core/Jobs/JobState.cs`, `src/Capataz.Core/Jobs/JobService.cs`, `src/Capataz.Core/Jobs/ClaudeRouter.cs`, `src/Capataz.Core/CapatazOptions.cs` (só o padrão de `DirectAnswer`), `src/Capataz.Server/ServiceCollectionExtensions.cs`, `tests/Capataz.Tests/DirectAnswerTests.cs` (novo), `tests/Capataz.Tests/Support/TestSupport.cs`
- Depende de: T11, T12
- Pronto quando: com worker falso `AnswersInPlace` (via `Capataz:Workers`), pergunta termina com resposta, nenhuma pasta criada em `worktrees`/`qworktrees`, nenhuma branch `capataz/*`, HEAD e `git status` iguais; worker falso que escreve um arquivo faz o job falhar com a mensagem; `QuestionJobTests` atuais verdes.
- modelo: sonnet | esforço: high

## T14
- O que: documentação. README: `Capataz:Workers` (com exemplo de Copilot via `Command`), `Router:Advisor`, `DirectAnswer`, `GET /stats/advisor`, `capataz stats --advisor`, rotas no `status`. `docs/PLANO.md` seção 7F: marcar itens 1–5 com data e resultado; tabela de marcos (M6). `.claude/plans/2026-11-26-m6-decisor.md`: estado por etapa e resultado do T12.
- Arquivos: `README.md`, `docs/PLANO.md`, `.claude/plans/2026-11-26-m6-decisor.md`
- Depende de: T13
- Pronto quando: tudo que mudou de API, CLI e configuração está no README; PLANO reflete o estado real (✅ só no que tem teste ou prova).
- modelo: sonnet | esforço: low

## Bloqueios
(vazio)

## Verificação ponta a ponta (depois da Onda 8)
- `dotnet test Capataz.sln` verde.
- `dotnet run --project src/Capataz.Server -c Release -- serve` e `capataz run "o que tem no README?"` no próprio repo: resposta sem worktree (se `DirectAnswer` ligado) e `capataz status <id>` mostra a rota.
- `capataz stats --advisor` responde (poucos dados = "pronto para ligar: não").

## Resultado
Status: concluído
Turnos: 19 de 55
Correções por onda: Onda 0: 0, Onda 1: 0, Onda 2: 1, Onda 3: 0, Onda 4: 1, Onda 5: 0, Onda 6: 1, Onda 7: 0, Onda 8: 0
Tarefas que precisaram de correção: T5 (sonnet/high): JobEscalator fora da lista ainda usava os workers fixos; T7 (sonnet/medium): duas asserções antigas fora da lista não ignoravam o campo Route; T11 (sonnet/medium): conselho em sombra não aplicava a regra de plano para worker barato
Tarefas bloqueadas: nenhuma
