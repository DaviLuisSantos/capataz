# Plano: aplicar "reports/Análise do fluxo de decisão e ordem de provedores.md" (P0, P1, P2)
Execução: carregue a skill plano-paralelo e siga as Fases 2 e 3.
Slug: fluxo-decisao-provedores | Criado: 2026-12-11 | Limite de turnos: 30
Verificação final: `dotnet build Capataz.sln -v q --nologo && dotnet test Capataz.sln --no-build --nologo -v q`
Sujos antes: ?? reports/Análise do fluxo de decisão e ordem de provedores.md

Regras gerais para todo executor:
- Edite só a árvore principal `D:\Desenvolvimento\capataz` (ignore `.claude\worktrees\*`).
- Mudanças de construtor: só parâmetros novos opcionais no FIM (`= null`), para não quebrar DI nem testes.
- Cada tarefa atualiza/cria os testes listados e roda só o filtro dela: `dotnet test tests\Capataz.Tests --filter "FullyQualifiedName~<Classe>Tests"`.

## Contratos

### C1 — `src/Capataz.Core/Workers/ProviderRanking.cs` (novo, namespace `Capataz.Core.Workers`)
```csharp
public sealed record RankContext(ModelPrice? DshPrice = null, DateTimeOffset? At = null, IWorkerHealth? Health = null,
    IReadOnlyList<QuotaSignal>? Quotas = null, bool PreferIdle = false, bool PreferNonDirect = true, bool PlanSkipSignals = false);

public static class ProviderRanking
{
    public const int LeadPlanPenalty = 40;
    // CostRank × PeakMultiplier(DshPrice, At) só para o worker "dsh" (nunca para outros Money)
    // + LeadPlanPenalty se NeedsPlan && !PlanSkipSignals.
    public static double EffectiveCost(WorkerEntry worker, RankContext ctx);
    // Movido de RuleAdvisor.IdleQuota (mesma semântica).
    public static bool IdleQuota(WorkerEntry worker, IReadOnlyList<QuotaSignal> quotas);
    // Ordem: (PreferNonDirect && Direct ? 1 : 0), (Health?.IsAvailable(Name) == false ? 1 : 0),
    // (PreferIdle && IdleQuota ? 0 : 1), EffectiveCost, (Money ? 1 : 0), Name (OrdinalIgnoreCase). Não remove ninguém.
    public static IReadOnlyList<WorkerEntry> Rank(IEnumerable<WorkerEntry> candidates, RankContext ctx);
}
```
Tipos existentes: `WorkerEntry` (Workers/WorkerCatalog.cs:12), `ModelPrice` (CapatazOptions.cs:894), `PriceCalculator.PeakMultiplier(ModelPrice, DateTimeOffset)` (Workers/PriceCalculator.cs:17), `QuotaSignal` (Jobs/Routing.cs), `IWorkerHealth` (Workers/WorkerHealth.cs:17).

### C2 — opções novas em `src/Capataz.Core/CapatazOptions.cs`
- `BudgetOptions.MoneyWorkers` default = `["dsh", "copilot", "gemini"]`.
- `AntigravityProfileOptions`: `public string? QuotaSource { get; set; } = "antigravity";`
- `CircuitBreakerOptions`: `public int QuotaKnownResetMaxSeconds { get; set; } = 691200;` (8 dias; teto quando o reset é explícito: resetsAt/retryAfter/"Resets in"). `QuotaExhaustedMaxSeconds` (18000) continua para reset desconhecido.
- `RepairOptions`: `public double HalfLifeDays { get; set; } = 7;` e `public double RetestAfterDays { get; set; } = 3;`

### C3 — classificação (sem tipo novo)
- `FailureClassifier`: motivo `"worker_denied: <resto>"` → classifica `<resto>`; se der QuotaExhausted, RateLimited, ProviderAuthOrBilling, TransientInfra ou ContextOverflow, devolve essa classe; senão PermissionDenied (desvio aceito na T2: ProviderAuthOrBilling só quando o resto traz status HTTP 401/402/403). Os prefixos `worker_denied:` dos chamadores ficam como estão.
- `ParseRetryAfter` reconhece `Resets in 114h59m23s` / `Resets in 123h` (`\d+h(\d+m)?(\d+s)?`, também `\d+m`).

### C4 — `RepairHistory` (Stats/RepairStats.cs)
- `RepairArm` ganha no FIM: `string? Repo = null, DateTimeOffset? LastAt = null`.
- `CrediblyFails(string worker, string trigger, string? repo = null)`, `Probability(string worker, string trigger, string? repo = null)`: usa o arm do repo se tiver ≥ minRuns (ponderado), senão o global; `CrediblyFails` é false se `LastAt` for mais antigo que `RetestAfterDays`.

## Ondas
- [x] Onda 0: T1 ✓ | verificação: `dotnet build Capataz.sln -v q --nologo && dotnet test Capataz.sln --no-build --nologo -v q` | correções: 0
- [x] Onda 1: T2 ✓, T3 ✓, T4 ✓, T5 ✓, T6 ✓ | verificação: `dotnet build Capataz.sln -v q --nologo && dotnet test Capataz.sln --no-build --nologo -v q` | correções: 1
- [x] Onda 2: T7 ✓, T8 ✓, T9 ✓, T10 ✓, T11 ✓ | verificação: `dotnet build Capataz.sln -v q --nologo && dotnet test Capataz.sln --no-build --nologo -v q` | correções: 1
- [x] Onda 3: T12 ✓ | verificação: `dotnet build Capataz.sln -v q --nologo && dotnet test Capataz.sln --no-build --nologo -v q` | correções: 1

## T1
- O que: criar C1 e as opções de C2 (só as propriedades, sem uso).
- Arquivos: src/Capataz.Core/Workers/ProviderRanking.cs (novo), src/Capataz.Core/CapatazOptions.cs, tests/Capataz.Tests/ProviderRankingTests.cs (novo)
- Depende de: —
- Pronto quando: compila; testes cobrem: peak só no dsh, penalidade NeedsPlan (dsh 10+40 fica depois de codex 20), PlanSkipSignals anula a penalidade, Direct por último, health indisponível depois dos disponíveis, PreferIdle.
- modelo: sonnet | esforço: medium

## T2
- O que: (a) C3 em FailureClassifier/ClassOf e ParseRetryAfter; (b) GeminiWorker: erro HTTP no formato `"Gemini API HTTP {código} ({status}): ..."` para casar o regex HttpStatus; `"Gemini worker error:"` de exceção de rede/HttpRequestException/TaskCanceled sem cancelamento do usuário deve classificar como TransientInfra (ajuste a mensagem ou a lista Transient).
- Arquivos: src/Capataz.Core/Workers/FailureClass.cs, src/Capataz.Core/Workers/GeminiWorker.cs, tests/Capataz.Tests/FailureClassifierTests.cs, tests/Capataz.Tests/GeminiIntegrationTests.cs
- Depende de: —
- Pronto quando: `worker_denied: Gemini API HTTP 429 (...)` → RateLimited; `worker_denied: ⚠ Third-party quota reached ... Resets in 114h59m23s.` → QuotaExhausted com RetryAfter ≈ 115h; `worker_denied: permission check failed` → PermissionDenied; testes passam.
- modelo: sonnet | esforço: high

## T3
- O que: WorkerCatalog: (a) gemini é `CannotRun` (`Disabled`) quando `Gemini.Enabled == false` ou a variável `Gemini.ApiKeyVariable` está vazia no ambiente (injete um `Func<string,string?>? env = null` opcional no fim do ctor, padrão `Environment.GetEnvironmentVariable`); (b) EligibleAsync: quando `eligible` vazio, devolver só os `limited` por Quota/Budget — nunca os de `CircuitOpen` (ficam excluídos); (c) perfis do Antigravity (L83-94): `QuotaSource: profile.QuotaSource` em vez de null; (d) `All` ordena com `ProviderRanking.Rank(..., new RankContext(PreferNonDirect: false))` mantendo o mesmo resultado prático por CostRank.
- Arquivos: src/Capataz.Core/Workers/WorkerCatalog.cs, tests/Capataz.Tests/WorkerCatalogTests.cs
- Depende de: T1
- Pronto quando: testes novos para (a), (b), (c); `AgyExecutableDoesNotInferAQuotaSource` continua passando (trata de worker legado, não de perfil).
- modelo: sonnet | esforço: medium

## T4
- O que: (a) WorkerHealth.OpenQuota (L244-278): se `known` vem de resetsAt/retryAfter explícito, teto = `QuotaKnownResetMaxSeconds`; reset desconhecido continua com `QuotaExhaustedMaxSeconds`; (b) QuotaSignalParser.TryParse: antes do `return null` para linha que não começa com `{`, reconhecer texto do agy (`AGY_ERROR`, `Third-party quota reached`, `quota reached ... Resets in Xh[Ym][Zs]`) → `QuotaFailureSignal(QuotaExhausted, "agy: ...", RetryAfter, ResetsAt)`; JSON do agy com `"state":"ERROR"` e quota no texto também; (c) RecordFailure com motivo de cota que traga "Resets in" deve usar esse tempo (via `FailureClassifier.Classify(...).RetryAfter`) ao abrir o circuito.
- Arquivos: src/Capataz.Core/Workers/WorkerHealth.cs, src/Capataz.Core/Workers/QuotaSignalParser.cs, tests/Capataz.Tests/WorkerHealthTests.cs, tests/Capataz.Tests/QuotaSignalParserTests.cs, tests/Capataz.Tests/QuotaTaxonomyTests.cs
- Depende de: T1 (opção). (T2 muda ParseRetryAfter na mesma onda: não dependa do novo formato nos testes de T4; use resetsAt/retryAfter explícitos ou parse próprio no parser.)
- Pronto quando: reset de 115h explícito bloqueia ~115h (não 5h); reset desconhecido mantém 5h; linha de texto agy gera sinal; testes passam.
- modelo: sonnet | esforço: high

## T5
- O que: RepairStats conforme C4: (a) descartar do histórico falhas cuja classe (`FailureClassifier.Classify(reason)`) seja QuotaExhausted, RateLimited, ProviderAuthOrBilling, TransientInfra, ContextOverflow ou StuckOrMaxSteps (além de cancelled/sem crédito); (b) decaimento exponencial por idade com `HalfLifeDays` (use `ArmStatistics.Decay`/ArmStats.cs:122 se servir) — tentativas e sucessos viram pesos; (c) arm por repositório: obtenha o repo do payload de RepairStarted/RepairFinished se existir, senão do evento JobCreated do mesmo JobId (leia uma vez por GetAsync); (d) `LastAt` e piso de reteste `RetestAfterDays`.
- Arquivos: src/Capataz.Core/Stats/RepairStats.cs, tests/Capataz.Tests/RepairStatsTests.cs
- Depende de: T1
- Pronto quando: testes cobrem filtro de cota/stuck, decaimento (falhas antigas pesam menos), repo separado, reteste após RetestAfterDays; `Summarize` público continua compilando para chamadores existentes.
- modelo: sonnet | esforço: high

## T6
- O que: usar ProviderRanking em (a) RuleAdvisor.PickWorker (substitui o OrderBy L100-105; `RankContext(DshPrice: input.Price, At: input.At, Quotas: input.Signals.Quotas, PreferIdle: input.PreferIdle)`; IdleQuota passa a chamar ProviderRanking.IdleQuota); acrescente `bool PlanSkipSignals = false` no FIM de AdvisorInput e repasse; (b) RuleRouter: `Decide` usa `RuleAdvisor.Suggest` para Exit (Question = exit "answer", Plan = exit "plan", Exit preenchido) em vez de forçar Question=true; PickWorker via ProviderRanking; (c) BudgetGuard.AlternativeSubscriptionWorker: escolhe entre os allowed não-Money ordenados por CostRank (sem dependências novas obrigatórias).
- Arquivos: src/Capataz.Core/Jobs/RuleAdvisor.cs, src/Capataz.Core/Jobs/RuleRouter.cs, src/Capataz.Core/Budget/BudgetGuard.cs, tests/Capataz.Tests/RuleAdvisorTests.cs, tests/Capataz.Tests/BudgetGuardTests.cs, tests/Capataz.Tests/RuleRouterTests.cs (novo), tests/Capataz.Tests/RouterTests.cs, tests/Capataz.Tests/AdvisorShadowTests.cs, tests/Capataz.Tests/RoutingFlowTests.cs (correção da onda 1)
- Depende de: T1
- Pronto quando: peak do dsh não afeta gemini/copilot; dsh com NeedsPlan perde para codex; RuleRouter devolve Question=false para pedido de alteração; testes passam.
- modelo: sonnet | esforço: medium

## T7
- O que: ModelPolicy: (a) ctor ganha `IWorkerHealth? health = null` no fim; LeadAsync: se `health?.IsAvailable(planned) == false` e há fallback em AllowedWorkers disponível → `Go(..., RouteReasons.LeadFallback)`; na tentativa >1 com lead indisponível não escalona para opus, troca para o fallback; (b) degrau 2 (L325-326) e último degrau `claude`: NotWorth nunca corta o claude no degrau 2; (c) passe o repo do request para `CrediblyFails/Probability` (C4) quando disponível.
- Arquivos: src/Capataz.Core/Jobs/ModelPolicy.cs, tests/Capataz.Tests/ModelPolicyTests.cs, tests/Capataz.Tests/RepairStatsTests.cs (correção da onda 2)
- Depende de: T5
- Pronto quando: testes novos para (a) e (b); existentes passam.
- modelo: sonnet | esforço: high

## T8
- O que: JobRunner: ctor ganha `IWorkerHealth? health = null` no fim; falha do lead (exceção ou plano nulo com motivo de classe QuotaExhausted/RateLimited/ProviderAuthOrBilling/TransientInfra) → `health?.RecordFailure(lead.Name, motivo)` e a próxima tentativa usa `fallbackLead` (se houver); sucesso → `RecordSuccess`. Antes de usar `active`, se `health?.IsAvailable(active.Name) == false` e há fallbackLead disponível, troca.
- Arquivos: src/Capataz.Core/Jobs/JobRunner.cs, tests/Capataz.Tests/JobRunnerTests.cs
- Depende de: T2
- Pronto quando: teste: lead falha com 429 na tentativa 1 → tentativa 2 roda no fallbackLead; testes passam.
- modelo: sonnet | esforço: high

## T9
- O que: JobScheduler.TryPickFallbackAsync: ordenar candidatos com `ProviderRanking.Rank` (Health, Quotas dos sinais se disponíveis, DshPrice das opções, PreferNonDirect conforme hoje); quando a falha atual é de provedor (QuotaExhausted, RateLimited, ProviderAuthOrBilling, TransientInfra) e o pool `AllowedWorkers` explícito não tem candidato elegível, expandir para `catalog.All` (não-Direct). Conferir que `IsRepairable`/`ShouldFailover` com o C3 já fazem failover para `worker_denied: <erro de provedor>` e cobrir com teste.
- Arquivos: src/Capataz.Core/Jobs/JobScheduler.cs, tests/Capataz.Tests/JobSchedulerTests.cs, tests/Capataz.Tests/JobSchedulerCircuitTests.cs, tests/Capataz.Tests/OutOfCreditTests.cs (correção da onda 2)
- Depende de: T1, T2, T3
- Pronto quando: teste: job com AllowedWorkers=[antigravity] falhando por cota faz failover para codex; `worker_denied: Gemini API HTTP 429` faz failover e não vai para reparo; testes passam.
- modelo: sonnet | esforço: high

## T10
- O que: ClaudeRouter: o fallback final `Rules(...)` (L492) passa a usar `RuleAdvisor.Suggest` (exit answer/plan/direct → Question/Plan/Exit) com os candidatos elegíveis e sinais disponíveis, nunca forçar Question=true; manter Reason com o erro do primário.
- Arquivos: src/Capataz.Core/Jobs/ClaudeRouter.cs, tests/Capataz.Tests/ClaudeRouterFallbackTests.cs (novo), tests/Capataz.Tests/RouterTests.cs, tests/Capataz.Tests/RoutingFlowTests.cs, tests/Capataz.Tests/OllamaIntegrationTests.cs (correção da onda 2)
- Depende de: T6
- Pronto quando: teste: primário e fallback falham com pedido "altere X para Y" → Question=false; pergunta pura → Question=true.
- modelo: sonnet | esforço: medium

## T11
- O que: DiffCritic: após cada chamada de provider (L116-165), `health?.RecordSuccess(provider)` em resposta válida e `health?.RecordFailure(provider, motivo)` em exceção ou erro de provedor (429/cota/auth), sem reportar parse ruim de resposta como falha de provedor.
- Arquivos: src/Capataz.Core/Jobs/DiffCritic.cs, tests/Capataz.Tests/DiffCriticTests.cs
- Depende de: —
- Pronto quando: teste com health fake registra falha em exceção; testes passam.
- modelo: sonnet | esforço: medium

## T12
- O que: integração. (a) src/Capataz.Server/ServiceCollectionExtensions.cs: registrar GeminiWorker só se `Gemini.Enabled`; passar `IWorkerHealth` para ModelPolicy e JobRunner (novos parâmetros opcionais), e `Lead.PlanSkipSignals` onde AdvisorInput é montado se isso estiver neste arquivo (se estiver em JobService.cs, inclua-o); (b) `C:\Users\davil\AppData\Local\Capataz\config.json` (faça backup `config.json.bak-20261211` antes): migrar `Workers.antigravity` (CommandWorker) para `Antigravity.Profiles` (formato do README.md ~L1130-1145) com dois perfis `agy-claude` (Model atual `claude-sonnet-5-5-low`, QuotaScope "claude", QuotaSource "antigravity") e `agy-gemini` (modelo Gemini do agy, QuotaScope "gemini"), preservando Executable/Instructions/permissões que o perfil aceitar; Router: `AvoidAtPercent: 88`, `WarnAtPercent: 75`, `Fallback: "codex"`, e `Provider: "ollama"` só se `ollama list` mostrar `qwen3:8b` (senão mantenha o padrão); Lead: `Provider: "codex"`, `Fallback: "claude"`, `EscalationProvider: "claude"`, `PlanSkipSignals: true`. Valide que o JSON carrega (DiConfigTests ou `capataz` config check se existir). (c) a rota `/stats/repairs` (arquivo do servidor que a define) deve listar só arms globais (`Repo == null`), pois RepairHistory.Arms agora mistura globais e por repo; (d) README.md: documentar as opções novas de C2 e a ordem de provedores.
- Arquivos: src/Capataz.Server/ServiceCollectionExtensions.cs, arquivo da rota /stats/repairs, src/Capataz.Core/Jobs/JobService.cs (só se necessário para PlanSkipSignals), C:\Users\davil\AppData\Local\Capataz\config.json, README.md, tests/Capataz.Tests/DiConfigTests.cs
- Depende de: T1–T11
- Pronto quando: build e todos os testes passam; config.json válido com backup.
- modelo: sonnet | esforço: medium

## Bloqueios
(vazio)

## Resultado
Status: concluído
Turnos: 7 de 30
Correções por onda: Onda 0: 0, Onda 1: 1, Onda 2: 1, Onda 3: 1
Tarefas que precisaram de correção: T6 (sonnet/medium): testes de router/advisor fixavam dsh antes de codex; T7 (sonnet/high): regra do claude no degrau 2 cortava também o corte por custo; T9 (sonnet/high): OutOfCreditTests sem isolar outros workers; T10 (sonnet/medium): expectativa Question nos testes de fallback; T12 (sonnet/medium): RoutingFlowTests esperavam gemini registrado e modelo agy-gemini inexistente (corrigido para gemini-4-carbon-medium)
Tarefas bloqueadas: nenhuma
