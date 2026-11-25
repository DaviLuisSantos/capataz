# Plano: lead mais barato (custo e cota do planner)
Execução: carregue a skill plano-paralelo e siga as Fases 2 e 3.
Slug: lead-barato | Criado: 2026-11-24 | Limite de turnos: 25
Verificação final: `dotnet build Capataz.sln && dotnet test Capataz.sln && node --check src/Capataz.Server/wwwroot/app.js`
Sujos antes: ?? reports/, ?? research_notes/

Contexto: o lead (`claude -p`, Opus padrão da conta) é 80–95% do custo de um job (US$ 0,32–0,50/plano). Pesquisa em
`reports/Custo do lead no Capataz.md`. Escopo aprovado: núcleo barato, worker primeiro, mapa do repo, lead reserva Codex.
Fora: reuso de planos.

## Contratos
Todos os campos novos são opcionais no fim de records posicionais (eventos antigos continuam desserializando).

- `src/Capataz.Core/CapatazOptions.cs` → `LeadOptions` (hoje: Executable="claude", Lean=true, Model, TimeoutSeconds=300) ganha:
  `Model = "sonnet"` (era null), `string? Effort = "medium"`, `string? EscalationModel = "opus"` (usado da 2ª tentativa
  de plano em diante), `int MaxTurns = 30` (0 = sem limite), `decimal? MaxBudgetUsd = null`,
  `string Provider = "claude"` ("claude" | "codex"), `string? Fallback = "codex"` (lead usado quando o orçamento recusa
  a chamada ao Claude; null = sem reserva), `string? CodexModel = null`, `bool RepoMap = true`, `int RepoMapMaxChars = 12000`,
  `bool AutoSkipPlan = true` (classificador decide quando o pedido não diz), `bool EscalateSkipPlanFailures = true`.
- `src/Capataz.Core/Jobs/ILead.cs`: `LeadRequest(string RepoPath, string Prompt, IReadOnlyList<string> AllowedWorkers,
  string? BuildCommand, string? PreviousError, string? Model = null, string? RepoMap = null, string? PriorFailure = null)`.
- `src/Capataz.Core/Events/JobEvents.cs`:
  - `LeadUsage(TokenUsage? Tokens, decimal? CostUsd, long DurationMs, string? Model, bool Lean, int? Turns = null, string? Provider = null)`
    (Provider null = "claude"; "codex" não conta como chamada Claude).
  - `JobCreated(..., bool SkipPlan = false, bool EscalateOnFailure = false, string? EscalatedFrom = null, string? PriorFailure = null)`.
  - novo `public sealed record JobEscalated(string NewJobId, string Reason);` e `JobEventTypes.JobEscalated = "job.escalated"`
    (gravado no job antigo ANTES do `job.failed`, para quem lê o job terminal já ver o `EscalatedTo`; ajuste da Onda 1).
- `src/Capataz.Core/Jobs/JobModels.cs`: `CreateJobRequest(..., bool? SkipPlan = null, bool? EscalateOnFailure = null)`.
  `SkipPlan == null` = automático (classificador, se `AutoSkipPlan`).
- `src/Capataz.Core/Jobs/JobState.cs`: `string? EscalatedTo`, `string? EscalatedFrom`, `bool EscalateOnFailure`;
  o fold trata `job.escalated` mesmo após o evento terminal (não muda Status).
- `src/Capataz.Core/Api/ApiModels.cs`: `JobSummary(..., bool Unverified = false, string? EscalatedTo = null)`.
- `src/Capataz.Core/Jobs/LeadPlanParser.cs` (novo; código movido de `ClaudeLead.FromPlanJson`/`StripFences`):
  `public static class LeadPlanParser { public static LeadResult FromJson(string json, LeadUsage usage); }`.
- `src/Capataz.Core/Jobs/PlanSchema.cs`: `public static string ForStrict(IReadOnlyCollection<string> allowedWorkers)`
  — igual a `For`, mas com todas as propriedades em `required` (`summary` incluído), exigência do schema estrito da OpenAI.
- `src/Capataz.Core/Jobs/IJobEscalator.cs` (novo): `public interface IJobEscalator { Task<string?> EscalateAsync(string jobId,
  JobCreated job, string reason, IReadOnlyList<string> lastOutput, CancellationToken ct); }` (devolve o id do job novo).
- `src/Capataz.Core/Jobs/PlanHeuristic.cs` (novo): `public static class PlanHeuristic { public static bool ShouldSkipPlan(string prompt, out string reason); }`.
- `src/Capataz.Core/Jobs/RepoMap.cs` (novo): `public static class RepoMap { public static Task<string?> BuildAsync(GitClient git,
  string repo, string commit, int maxChars, CancellationToken ct); }`.
- `src/Capataz.Core/Stats/StatsModels.cs`: novo `public sealed record LeadStats(int Plans, int Turns, long CacheReadTokens,
  long CacheWriteTokens, IReadOnlyDictionary<string, int> PlansByModel, int CodexPlans);` e
  `StatsReport(..., IReadOnlyList<DayStats> ByDay, LeadStats? Lead = null)`.

## Ondas
- [x] Onda 0: T1 ✓ | verificação: `dotnet build Capataz.sln` | correções: 0
- [x] Onda 1: T2 ✓, T3 ✓, T4 ✓, T5 ✓, T6 ✓ | verificação: `dotnet build Capataz.sln && dotnet test Capataz.sln --filter "FullyQualifiedName~ClaudeLead|FullyQualifiedName~CodexLead|FullyQualifiedName~RepoMap|FullyQualifiedName~PlanHeuristic|FullyQualifiedName~Stats|FullyQualifiedName~CliArgs"` | correções: 1
- [x] Onda 2: T7 ✓, T8 ✓ | verificação: `dotnet build Capataz.sln && dotnet test Capataz.sln && node --check src/Capataz.Server/wwwroot/app.js` | correções: 0

## T1
- O que: criar todos os Contratos em código. Mover `FromPlanJson`/`StripFences` de `ClaudeLead` para `LeadPlanParser.FromJson`
  (ClaudeLead passa a chamá-lo). `PlanSchema.ForStrict`. Interfaces/records/campos novos com defaults. Fold de `job.escalated`
  e campos novos em `JobState` (EscalateOnFailure/EscalatedFrom vêm do `JobCreated`). Sem lógica além disso.
- Arquivos: src/Capataz.Core/CapatazOptions.cs, src/Capataz.Core/Jobs/ILead.cs, src/Capataz.Core/Events/JobEvents.cs,
  src/Capataz.Core/Jobs/JobModels.cs, src/Capataz.Core/Jobs/JobState.cs, src/Capataz.Core/Api/ApiModels.cs,
  src/Capataz.Core/Jobs/LeadPlanParser.cs (novo), src/Capataz.Core/Jobs/ClaudeLead.cs, src/Capataz.Core/Jobs/PlanSchema.cs,
  src/Capataz.Core/Jobs/IJobEscalator.cs (novo), src/Capataz.Core/Jobs/PlanHeuristic.cs (novo, corpo `throw new NotImplementedException()`),
  src/Capataz.Core/Jobs/RepoMap.cs (novo, idem), src/Capataz.Core/Stats/StatsModels.cs
- Depende de: —
- Pronto quando: `dotnet build Capataz.sln` passa; suíte existente compila.
- modelo: sonnet | esforço: medium

## T2
- O que: `ClaudeLead` usa `request.Model ?? options.Model`, `--effort <Effort>` se definido, `--max-turns <MaxTurns>` se >0,
  `--max-budget-usd` se definido, `--exclude-dynamic-system-prompt-sections`. Lê `num_turns` → `LeadUsage.Turns`, Provider
  "claude"; `subtype` `error_max_turns` vira erro claro ("lead hit max turns"). `LeadPrompt` inclui `RepoMap` (seção
  "Repository map (files at the base commit) — use it instead of exploring; open only files you need") e `PriorFailure`
  (seção "A direct attempt without a plan already failed: ..."). `ClaudeEnvironment.Stripped` também remove
  `ANTHROPIC_AUTH_TOKEN`, `ANTHROPIC_BASE_URL` e `ANTHROPIC_MODEL` (o doctor já avisa via `PresentInEnvironment`).
- Arquivos: src/Capataz.Core/Jobs/ClaudeLead.cs, src/Capataz.Core/Jobs/LeadPrompt.cs, src/Capataz.Core/Workers/ClaudeEnvironment.cs,
  tests/Capataz.Tests/ClaudeLeadTests.cs
- Depende de: T1
- Pronto quando: testes cobrem argv (model/effort/max-turns), parse de num_turns, max-turns como erro, prompt com mapa e falha prévia, variáveis novas removidas.
- modelo: sonnet | esforço: medium

## T3
- O que: `CodexLead : ILead` (Name "codex"): grava `PlanSchema.ForStrict` num arquivo temporário; roda `codex exec --json -s read-only
  --skip-git-repo-check --ephemeral --output-schema <schema> -o <saida> -C <RealPath.Resolve(repo)> [-m CodexModel] -` com
  `LeadPrompt.Build(request)` no stdin (resolver exe com `ExecutableResolver.Resolve(options.Executable)`, padrão "codex");
  tokens via `CodexRunAccumulator` (src/Capataz.Core/Workers/CodexWorker.cs); lê o JSON do arquivo `-o` e chama
  `LeadPlanParser.FromJson`; `LeadUsage(..., CostUsd: 0, Provider: "codex")`; apaga temporários; erros viram `LeadResult` com Error.
  Opções em `CodexLeadOptions { Executable = "codex", string? Model, int TimeoutSeconds = 300 }` no mesmo arquivo.
- Arquivos: src/Capataz.Core/Jobs/CodexLead.cs (novo), tests/Capataz.Tests/CodexLeadTests.cs (novo; fake .cmd/.sh no padrão de
  ClaudeLeadTests.WriteFake/CodexParserTests, que grava args e escreve o plano no caminho após `-o`)
- Depende de: T1
- Pronto quando: testes cobrem argv (read-only, output-schema, -o), plano lido do arquivo, erro sem arquivo, uso com Provider "codex".
- modelo: sonnet | esforço: medium

## T4
- O que: `RepoMap.BuildAsync`: `git ls-tree -r --name-only <commit>` via `GitClient.RunCheckedAsync`; ignora pastas de build/vendor
  (bin, obj, node_modules, dist, .git, vendor) e binários comuns; agrupa por pasta (pasta: arquivos), corta em `maxChars`
  com linha "... (+N arquivos)"; null se falhar. `PlanHeuristic.ShouldSkipPlan`: pula plano se o pedido tem ≤ 300 caracteres,
  uma única linha/frase de ação, sem marcadores de lista, sem palavras de mudança ampla (pt/en: rename/renomear, refactor/refatorar,
  migrate/migrar, todo o projeto/whole project/all files, arquitetura/architecture, e depois/and then, também/also) e cita ≤ 2 arquivos;
  `reason` explica a decisão.
- Arquivos: src/Capataz.Core/Jobs/RepoMap.cs, src/Capataz.Core/Jobs/PlanHeuristic.cs, tests/Capataz.Tests/RepoMapTests.cs (novo),
  tests/Capataz.Tests/PlanHeuristicTests.cs (novo)
- Depende de: T1
- Pronto quando: testes com repo temporário (pastas ignoradas, corte) e casos pt/en do classificador.
- modelo: sonnet | esforço: medium

## T5
- O que: Stats: `StatsService.Lead()` marca `IsClaudeCall = false` quando `Provider == "codex"` (worker "codex-lead");
  agrega `LeadStats` (planos, soma de turnos, cache read/write de `Tokens.CachedInputTokens`/`CacheWriteInputTokens`, por modelo,
  planos codex) em `StatsReport.Lead`. `Reports.WriteStats` imprime linha do lead
  ("lead: N plans (codex M), avg T turns, cache read X, write Y; by model: sonnet 3, opus 1").
- Arquivos: src/Capataz.Core/Stats/StatsService.cs, src/Capataz.Cli/Reports.cs, tests/Capataz.Tests/StatsTests.cs
- Depende de: T1
- Pronto quando: testes: plano codex não conta como chamada Claude; LeadStats correto com eventos semeados.
- modelo: sonnet | esforço: medium

## T6
- O que: CLI: sem `--skip-plan`/`--plan`, envia `SkipPlan = null` (classificador decide); novo flag `--plan` força plano
  (incompatível com `--skip-plan`); `--skip-plan` envia `EscalateOnFailure = true`. Ao fim do job, se `EscalatedTo` existir, imprime
  "Escalated to planned job <id>" e segue o job novo com o mesmo `FollowAsync`, devolvendo o resultado dele. Web UI: com "Planejar antes"
  desmarcado envia `skipPlan: true, escalateOnFailure: true`; job falho com `escalatedTo` mostra "replanejado → abrir pedido" (link
  `#/job/<id>`) na lista e no cabeçalho; `JobEndpoints` preenche `EscalatedTo` no `JobSummary`.
- Arquivos: src/Capataz.Cli/CliArgs.cs, src/Capataz.Cli/CliConfig.cs, src/Capataz.Cli/CliRunner.cs, src/Capataz.Server/JobEndpoints.cs,
  src/Capataz.Server/wwwroot/app.js, tests/Capataz.Tests/CliArgsTests.cs
- Depende de: T1
- Pronto quando: testes de flags (`--plan`, conflito com `--skip-plan`, SkipPlan null por padrão); `node --check app.js` ok.
- modelo: sonnet | esforço: medium

## T7
- O que: integração no fluxo.
  - `JobRunner.PlanAsync`: tentativa 1 com `Lead.Model`, tentativas seguintes com `EscalationModel ?? Model`; mapa do repo
    (`RepoMap.BuildAsync` no `BaseCommit`, se `Lead.RepoMap`) e `job.PriorFailure` no `LeadRequest`; se o orçamento recusar a
    chamada Claude e houver lead reserva, usar a reserva em vez de falhar (`PlanRequested.Lead` = nome da reserva; a chamada à reserva vai com `LeadRequest.Model = null`, pois o CodexLead usa `request.Model` como `-m`). Construtor ganha
    `ILead? fallbackLead = null` e `IJobEscalator? escalator = null` (opcionais, no fim).
  - Escalonamento: job `SkipPlan && EscalateOnFailure && Lead.EscalateSkipPlanFailures` que termina falho (scheduler ou needs_human,
    não cancelado nem shutdown) → antes do `job.failed`, chama `escalator.EscalateAsync` e grava `job.escalated`; depois grava o `job.failed` normal.
  - `JobEscalator : IJobEscalator` (Core/Jobs, recebe `Lazy<JobService>`): cria job novo com mesmo repo/base/comandos/workers/forceClaude,
    `SkipPlan=false`, `EscalatedFrom=<antigo>`, `PriorFailure` = motivo + até 30 linhas finais da saída.
  - `JobService.CreateAsync` (ganha `IOptions<CapatazOptions>` opcional): `SkipPlan == null && AutoSkipPlan` → `PlanHeuristic`;
    skip automático liga `EscalateOnFailure`; `request.EscalateOnFailure` explícito vale; repassa os campos novos ao `JobCreated`.
    Novo método interno para o escalador criar o job a partir de um `JobCreated` (sem revalidar o repo).
  - DI (`ServiceCollectionExtensions`): `ClaudeLead`, `CodexLead` (`CodexLeadOptions` de `CodexExecutable` e `Lead.CodexModel`),
    `ILead` = provider escolhido, reserva = o outro se `Fallback` o nomear, `Lazy<JobService>`, `IJobEscalator`.
  - Testes: fakes/harness (TestSupport/CoreHarness) atualizados; JobRunnerTests: modelo da 2ª tentativa, reserva quando o orçamento
    recusa, mapa no request; SkipPlanTests: falha com escalonamento cria job planejado ligado (`EscalatedTo`/`EscalatedFrom`),
    sem escalonamento quando desligado; classificador no `CreateAsync`.
- Arquivos: src/Capataz.Core/Jobs/JobRunner.cs, src/Capataz.Core/Jobs/JobService.cs, src/Capataz.Core/Jobs/JobEscalator.cs (novo),
  src/Capataz.Server/ServiceCollectionExtensions.cs, src/Capataz.Core/Jobs/FakeLead.cs, tests/Capataz.Tests/Support/TestSupport.cs,
  tests/Capataz.Tests/Support/CoreHarness.cs, tests/Capataz.Tests/JobRunnerTests.cs, tests/Capataz.Tests/SkipPlanTests.cs,
  tests/Capataz.Tests/BudgetFlowTests.cs
- Depende de: T1–T6
- Pronto quando: suíte completa passa; nenhum teste antigo enfraquecido.
- modelo: sonnet | esforço: high

## T8
- O que: documentação: README (seção de lead: opções `Capataz:Lead:*`, provider/reserva Codex, mapa do repo, classificador e
  escalonamento, `--plan`/`--skip-plan`, stats do lead) e docs/PLANO.md (item "Lead selecionável e mais barato" com o que foi feito
  e o que falta medir: A/B Sonnet × Opus em T2–T4 e % de cota por job).
- Arquivos: README.md, docs/PLANO.md
- Depende de: T1–T6
- Pronto quando: textos batem com os nomes reais de opções e flags.
- modelo: sonnet | esforço: low

## Bloqueios
(vazio)

## Resultado
Status: concluído
Turnos: 11 de 25
Correções por onda: Onda 0: 0, Onda 1: 1, Onda 2: 0
Tarefas que precisaram de correção: T2 (sonnet/medium): string com quebra de linha literal no teste; T3 (sonnet/medium): fake .cmd usava %~dp0 depois de shift; T4 (sonnet/medium): classificador comparava palavras inteiras (renomear/refatorar) em vez de radicais
Tarefas bloqueadas: nenhuma
Verificação final: build ok; 342 testes passaram, 3 pulados (reais); node --check app.js ok.
