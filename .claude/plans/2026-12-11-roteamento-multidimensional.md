# Plano: roteamento multidimensional (provider, modelo, esforço, ação, cota)
Execução: carregue a skill plano-paralelo e siga as Fases 2 e 3.
Slug: roteamento-multidimensional | Criado: 2026-12-11 | Limite de turnos: 35
Verificação final: `dotnet build Capataz.sln && dotnet test tests/Capataz.Tests/Capataz.Tests.csproj`
Sujos antes: docs/roteamento-multidimensional-spec.md, reports/Análise de UI e UX da interface do Capataz.md, reports/Roteamento de IA por provider, modelo, esforço, ação e cota.md

## Contexto
Segue `docs/roteamento-multidimensional-spec.md` (Fases 1–4 e a parte de código da 5). Hoje a decisão está espalhada (ClaudeRouter, ModelPolicy, TryPickFallbackAsync, DiffCritic), o esforço não entra no custo e a cota de assinatura pesa em degraus. Entrega: `IRouteSelector`/`UnifiedRouteSelector` com preço-sombra contínuo, política por ação, modo `legacy|shadow|active` com rollout por ação.
Decisões tomadas:
- Default em código `Mode = "legacy"`; `appsettings.json` liga `"shadow"` (registra divergências sem mudar rota). `active` vale só para as ações em `ActiveActions`.
- Fora do escopo: avaliação em golden set ao vivo e remoção do legado (`ProviderRanking`), pois dependem de dados de produção. `RuleAdvisor` (estático, sem DI) não muda: a sombra da triagem entra via `ModelPolicy` (CallRole.Route).
- Fatos já verificados: `CircuitOpen` nunca é re-elegibilizado em `WorkerCatalog.EligibleAsync` (:236-247); `PeakMultiplier` só vale para dsh em `ProviderRanking` (:18), mas `BanditSelector.cs:274` aplica a todo Money (bug a corrigir); `RepairStats` já tem decaimento.
- Testes novos sempre em classes `Routing*Tests` (filtro `FullyQualifiedName~Routing`). xUnit, fakes no padrão de `RouterTests.cs` (`FakeSignals` :553), `ProviderRankingTests.cs` (`Health` :17), `WorkerCatalogTests.cs` (`Catalog` :46), options via `Options.Create(new CapatazOptions{...})`.
- Após a verificação final: recompilar e reinstalar o binário conforme a memória do projeto (publish → `capataz.exe stop` → trocar em `%LOCALAPPDATA%\Capataz\bin` → `schtasks /run /tn Capataz`), checando antes se há jobs rodando; commit e push direto na main.

## Contratos
Namespace `Capataz.Core.Routing`, pasta `src/Capataz.Core/Routing/` (todos criados na Onda 0, T1).

`RouteAction.cs`
```csharp
public enum RouteAction { Triage, Scout, Answer, Plan, Direct, Subtask, Review, Repair }
public static class RouteActions {
  public static RouteAction From(CallRole role, string? exit = null); // Route+exit: answer→Answer, direct→Direct, plan→Plan, null→Triage; Lead→Plan; Subtask→Subtask; Repair→Repair
  public static bool IsProtected(RouteAction a, MultidimensionalRoutingOptions o);
}
```
`ActionRoutingPolicy.cs`
```csharp
public sealed record ActionRoutingPolicy(RouteAction Action, string DefaultEffort, string? MaxEffort, double MinQualityFloor,
  bool ProtectedUnderQuotaPressure, bool RequireDistinctFamilyFromAuthor, bool EscalateEffortBeforeFamily,
  double LatencyWeight, double CacheAffinityBonus);
public static class ActionRoutingPolicies {
  public static ActionRoutingPolicy For(RouteAction action, MultidimensionalRoutingOptions o); // defaults da tabela §5 da spec, sobrescritos por o.Actions[action.ToString()]
}
```
`RouteScoreModels.cs`: `RouteCandidate`, `QuotaPressureSnapshot`, `RouteScoreBreakdown`, `RouteSelectionRequest`, `RouteSelectionResult`, `IRouteSelector` exatamente como §3.2–3.4 da spec (WorkerExclusion/WorkerEntry/WorkerBilling vêm de `Capataz.Core.Workers`), mais:
```csharp
public static class RouteBlockReasons { public const string NoAvailableWorker = "no_available_worker", QuotaExhausted = "quota_exhausted"; }
public interface IRouteShadowSink { Task RecordAsync(RouteShadowComparison comparison, CancellationToken ct); }
public static class RoutingModes { public const string Legacy = "legacy", Shadow = "shadow", Active = "active"; }
```
`src/Capataz.Core/Events/RouteShadowComparison.cs`
```csharp
public sealed record RouteCandidateScore(string Worker, string? Model, string? Effort, double TotalScore, double Propensity, double ShadowPrice);
public sealed record RouteShadowComparison(string Action, string? JobId, string? SubtaskId, int Attempt,
  string LegacyWorker, string? LegacyModel, string? LegacyEffort,
  string? SelectedWorker, string? SelectedModel, string? SelectedEffort,
  bool Diverged, bool Applied, string? BlockReason, double? ShadowPrice, IReadOnlyList<RouteCandidateScore> Top);
```
`src/Capataz.Core/Events/RouteResolution.cs`: acrescentar parâmetros opcionais no fim, sem mexer nos existentes: `string? Action = null, double? ShadowPrice = null, IReadOnlyList<RouteCandidateScore>? Top = null`.
`src/Capataz.Core/Jobs/Routing.cs`: `QuotaSignal` ganha no fim `double? Elapsed = null, double? HeldPoints = null`.
`src/Capataz.Core/CapatazOptions.cs`: `RouterOptions.Multidimensional { get; set; } = new();` e
```csharp
public sealed class MultidimensionalRoutingOptions {
  public string Mode { get; set; } = "legacy";
  public List<string> ActiveActions { get; set; } = []; // nomes de RouteAction; vazio + Mode=active = todas
  public double CriticalReservePercent { get; set; } = 92;
  public double IdleShadowPrice { get; set; } = 0.08;
  public double BaseShadowPrice { get; set; } = 0.35;
  public double ShadowSteepness { get; set; } = 2.2;
  public double CacheAffinityBonus { get; set; } = 0.08;
  public double DefaultFiveHourPoints { get; set; } = 2.0;  // reserva conservadora sem QuotaWeightsFitted
  public double DefaultSevenDayPoints { get; set; } = 0.3;
  public Dictionary<string,double> EffortMultipliers { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    { ["none"]=0.8, ["minimal"]=0.8, ["low"]=1.0, ["medium"]=1.5, ["high"]=2.4, ["xhigh"]=3.5, ["max"]=3.5 };
  public double ImplicitEffortMultiplier { get; set; } = 1.15;
  public Dictionary<string,ActionPolicyOptions> Actions { get; set; } = new(StringComparer.OrdinalIgnoreCase);
  public bool IsActiveFor(RouteAction a);
}
public sealed class ActionPolicyOptions { public string? DefaultEffort; public string? MaxEffort; public double? MinQualityFloor;
  public bool? Protected; public bool? RequireDistinctFamily; public bool? EscalateEffortBeforeFamily; public double? LatencyWeight; } // propriedades get/set
```
`ShadowPriceCalculator` (criado em T2, `src/Capataz.Core/Routing/ShadowPriceCalculator.cs`), assinaturas fixas para T5:
```csharp
public static class ShadowPriceCalculator {
  public static double EffortMultiplier(string? effort, MultidimensionalRoutingOptions o);
  public static double SubscriptionLambda(double pacedPercent, double paceRatio, bool underPace, RouterOptions router);
  public static QuotaPressureSnapshot ForSubscription(string provider, double effectiveUsedPercent, double pacedPercent,
      double elapsedFraction, bool underPace, DateTimeOffset? resetsAt, RouterOptions router);
  public static QuotaPressureSnapshot ForMoney(string provider, decimal spentMonthUsd, decimal outstandingUsd,
      decimal? monthlyBudgetUsd, double lambdaPerUsd, RouterOptions router);
  public static QuotaPressureSnapshot Unknown(string provider, WorkerBilling billing, RouterOptions router); // λ = BaseShadowPrice
  public static IReadOnlyList<double> Softmax(IReadOnlyList<double> scores, double temperature = 0.1);
}
```
`UnifiedRouteSelector` (T5) ctor: `(IWorkerCatalog catalog, IOptions<CapatazOptions> options, IRouteSignals? signals = null, IQuotaReservations? reservations = null, IWorkerHealth? health = null, TimeProvider? time = null)`.
`RouteShadowRecorder` (T6, `src/Capataz.Core/Routing/RouteShadowRecorder.cs`):
```csharp
public sealed class EventStoreRouteShadowSink(IEventStore store, ILogger<EventStoreRouteShadowSink>? logger = null) : IRouteShadowSink; // grava em stream do job (ou "routing-shadow" sem JobId), tipo "RouteShadowComparison"
public static class RouteShadow {
  public static RouteShadowComparison Compare(RouteSelectionRequest req, RouteSelectionResult result, string? jobId, string? subtaskId,
      string legacyWorker, string? legacyModel, string? legacyEffort, bool applied);
  public static async Task<RouteSelectionResult?> TryRecordAsync(IRouteSelector? selector, IRouteShadowSink? sink, RouteSelectionRequest req,
      string? jobId, string? subtaskId, string legacyWorker, string? legacyModel, string? legacyEffort, bool applied, CancellationToken ct); // nunca lança; null em erro
}
```

## Ondas
- [x] Onda 0: T1 ✓ | verificação: `dotnet build Capataz.sln` | correções: 0
- [x] Onda 1: T2 ✓, T3 ✓, T4 ✓, T6 ✓ | verificação: `dotnet build Capataz.sln && dotnet test tests/Capataz.Tests/Capataz.Tests.csproj --filter "FullyQualifiedName~Routing|FullyQualifiedName~WorkerHealth|FullyQualifiedName~RouteSignals|FullyQualifiedName~BanditSelector|FullyQualifiedName~Gemini"` | correções: 1
- [x] Onda 2: T5 ✓ | verificação: `dotnet build Capataz.sln && dotnet test tests/Capataz.Tests/Capataz.Tests.csproj --filter "FullyQualifiedName~Routing"` | correções: 0
- [x] Onda 3: T7 ✓, T8 ✓, T9 ✓ | verificação: `dotnet build Capataz.sln && dotnet test tests/Capataz.Tests/Capataz.Tests.csproj --filter "FullyQualifiedName~Routing|FullyQualifiedName~ModelPolicy|FullyQualifiedName~Scheduler|FullyQualifiedName~DiffCritic|FullyQualifiedName~Repair|FullyQualifiedName~RouterTests|FullyQualifiedName~BudgetReservation"` | correções: 2
- [x] Onda 4: T10 ✓ | verificação: `dotnet build Capataz.sln && dotnet test tests/Capataz.Tests/Capataz.Tests.csproj` | correções: 1

## T1
- O que: criar todos os tipos da seção Contratos (exceto ShadowPriceCalculator, UnifiedRouteSelector e RouteShadowRecorder) e as extensões opcionais em RouteResolution, QuotaSignal e CapatazOptions. `IsActiveFor`: Mode=="active" e (ActiveActions vazio ou contém o nome). Sem lógica além de defaults e mapeamentos.
- Arquivos: src/Capataz.Core/Routing/RouteAction.cs, src/Capataz.Core/Routing/ActionRoutingPolicy.cs, src/Capataz.Core/Routing/RouteScoreModels.cs, src/Capataz.Core/Events/RouteShadowComparison.cs, src/Capataz.Core/Events/RouteResolution.cs, src/Capataz.Core/Jobs/Routing.cs, src/Capataz.Core/CapatazOptions.cs
- Depende de: —
- Pronto quando: `dotnet build Capataz.sln` passa; nenhum chamador existente alterado.
- modelo: sonnet | esforço: medium

## T2
- O que: `ShadowPriceCalculator` conforme spec §4 Fase C/D (paceRatio = used/max(100·elapsed,5); UnderPace→IdleShadowPrice; paced<EffectiveWarnAtPercent→base·(1+0.5·max(0,ratio−1)); senão exponencial até AvoidAtPercent; SoftBlocked quando used ≥ CriticalReservePercent; Money: LambdaPerUsd·(1+r²)). Testes `RoutingShadowPriceTests` (ocioso, nominal, exponencial, reserva crítica, Money com/sem orçamento, multiplicador de esforço incl. null=1.15, softmax soma 1) e `RoutingActionPolicyTests` (defaults por ação, override via options, `RouteActions.From`, `IsActiveFor`).
- Arquivos: src/Capataz.Core/Routing/ShadowPriceCalculator.cs, tests/Capataz.Tests/RoutingShadowPriceTests.cs, tests/Capataz.Tests/RoutingActionPolicyTests.cs
- Depende de: T1
- Pronto quando: testes novos passam.
- modelo: sonnet | esforço: medium

## T3
- O que: endurecimento (spec Fase 3). (a) `RouteSignalsProvider`: aplicar `QuotaScopes.HeldQuota` sempre que houver `reservations` (remover a condição `QuotaWeightsFitted`) e preencher `QuotaSignal.Elapsed` (QuotaPace.Elapsed da janela escolhida) e `HeldPoints`. (b) `WorkerHealth.OpenQuota`: reset vindo de telemetria confiável (NearestReset) também usa teto `QuotaKnownResetMaxSeconds`, sem truncar a 5h. (c) `BanditSelector.cs:274`: PeakMultiplier só para o arm dsh. Testes `RoutingHardeningTests`: held entra no UsedPercent sem pesos ajustados; circuito por QuotaExhausted com reset em 123h continua aberto após 5h; CircuitOpen não volta quando todos ficam em Quota/Budget (WorkerCatalog); pico não afeta Money não-dsh no bandit.
- Arquivos: src/Capataz.Core/Jobs/RouteSignalsProvider.cs, src/Capataz.Core/Workers/WorkerHealth.cs, src/Capataz.Core/Jobs/BanditSelector.cs, tests/Capataz.Tests/RoutingHardeningTests.cs
- Depende de: T1
- Pronto quando: testes novos e RouteSignals*/WorkerHealth*/BanditSelector* existentes passam (ajustar teste existente só se ele afirmava o comportamento antigo, citando no relatório).
- modelo: sonnet | esforço: high

## T4
- O que: propagar Effort nos workers que hoje o ignoram e que têm parâmetro: `GeminiWorker` mapeia effort→thinking level (minimal/low/medium/high; ver como `GeminiClient`/DiffCritic usa `thinkingLevel`). `AcpWorker`/Antigravity: se o protocolo aceitar, passar; se não, documentar no código que ignora. Dsh/OpenCode: manter ignorando. Testes `RoutingWorkerEffortTests`.
- Arquivos: src/Capataz.Core/Workers/GeminiWorker.cs, src/Capataz.Core/Workers/AcpWorker.cs, tests/Capataz.Tests/RoutingWorkerEffortTests.cs
- Depende de: T1
- Pronto quando: teste mostra Gemini recebendo o nível; nada quebra nos testes Gemini*.
- modelo: sonnet | esforço: medium

## T6
- O que: `RouteShadowRecorder.cs` conforme Contratos (`EventStoreRouteShadowSink` via `IEventStore.AppendAsync`, `RouteShadow.Compare` com Diverged por worker/model/effort e Top-3 do Ranked, `TryRecordAsync` engolindo exceção com log). Testes `RoutingShadowRecorderTests` com fake de IRouteSelector.
- Arquivos: src/Capataz.Core/Routing/RouteShadowRecorder.cs, tests/Capataz.Tests/RoutingShadowRecorderTests.cs
- Depende de: T1
- Pronto quando: testes novos passam.
- modelo: sonnet | esforço: low

## T5
- O que: `UnifiedRouteSelector : IRouteSelector`, fases A–D da spec §4. A: `catalog.EligibleAsync`; remover CannotRun/ContextTooSmall/CircuitOpen e `ExcludedProviders`; nada restou → `Found=false`, BlockReason quota_exhausted (com menor ResetsAt conhecido) ou no_available_worker; Review prefere família ≠ AuthorModelFamily (`ModelFamilies.Of(entry, model)`). B: expandir (provider, model, effort) por ação/tentativa (Models vazio→null; Efforts vazio→null; Direct/Subtask tentativa 1: DefaultEffort e low; Plan/Repair tentativa ≥2: todos os modelos, medium/high). C: por provider, `ShadowPriceCalculator` a partir de `IRouteSignals` (QuotaSignal por Worker ou QuotaSource; UsedPercent já inclui held) ou Money (`reservations.Outstanding(QuotaScopes.Money)` + gasto do mês se houver API em IBudgetGuard; senão só outstanding); sem sinal → Unknown. Remover SoftBlocked para ações não protegidas salvo ForceClaude. D: custo = CostRank/100 × pico (só dsh, preço como em RuleAdvisor/ClaudeRouter) × (1.0 primário, 1.6 demais modelos) × M_effort + LeadPlanPenalty/100 se NeedsPlan && !PlanSkipSignals && Direct/Subtask; Q̂ = prior por tier de modelo/esforço ajustado por HistorySignal (WilsonLow/High), piso MinQualityFloor; cache bonus por tupla Previous*; latência = LatencyWeight × (MedianDurationMs/60000 se houver); desempate e Propensity (softmax). Repair: tentativa 1 com EscalateEffortBeforeFamily prefere mesma família com effort acima de PreviousEffort; tentativa ≥2 penaliza família de PreviousModel/AuthorModelFamily. Testes `RoutingSelectorTests`: circuito aberto nunca volta; 4 reservas a 85% bloqueiam o 5º Direct e mantêm Plan/Repair; Review escolhe outra família; Repair sobe effort na tentativa 1 e troca família na 2; afinidade de cache; NeedsPlan encarece Direct; ociosidade atrai assinatura.
- Arquivos: src/Capataz.Core/Routing/UnifiedRouteSelector.cs, tests/Capataz.Tests/RoutingSelectorTests.cs
- Depende de: T1, T2
- Pronto quando: testes novos passam.
- modelo: opus | esforço: high

## T7
- O que: `ModelPolicy` ganha params opcionais `IRouteSelector? selector = null, IRouteShadowSink? shadowSink = null` no fim do ctor. Em `ChooseAsync`, após a escolha legada: action = `RouteActions.From(role, exit)` (Route sem exit = Triage); Mode=shadow → `RouteShadow.TryRecordAsync(..., applied:false)` sem mudar o resultado; Mode=active && IsActiveFor(action) → usar Selected (worker/model/effort) quando Found, mantendo os bloqueios de orçamento atuais; preencher `RouteResolution.Action/ShadowPrice/Top`. Repair: Attempt/PreviousModel/PreviousEffort/AuthorModelFamily a partir de PlannedModel/PlannedEffort; reason `CrossModelRepair` quando troca família. Legacy: zero mudança. Testes `RoutingModelPolicyTests` (legacy idêntico; shadow grava e não muda; active aplica por ação; Repair escala effort e depois família).
- Arquivos: src/Capataz.Core/Jobs/ModelPolicy.cs, tests/Capataz.Tests/RoutingModelPolicyTests.cs
- Depende de: T5, T6
- Pronto quando: novos testes e ModelPolicyTests existentes passam.
- modelo: sonnet | esforço: high

## T8
- O que: `JobScheduler` ganha params opcionais `IRouteSelector? selector = null, IRouteShadowSink? shadowSink = null` no fim do ctor. `TryPickFallbackAsync`: Mode=active && IsActiveFor(Subtask) → `SelectAsync(Action=Subtask, IsFailover=true, ExcludedProviders=tried+atual, Attempt=tried.Count+1, PromptTokens)`; Found → validar com `_policy.ChooseAsync` como hoje (passando Model/Effort do selecionado); não Found → retornar null sem re-elegibilizar (registrar BlockReason no motivo); shadow → registrar comparação com o escolhido pelo caminho legado. `RunReservedAsync`: quando `quotaWeights` não dá estimativa, reservar `QuotaEstimate(DefaultFiveHourPoints, DefaultSevenDayPoints) × EffortMultiplier(effort)` para workers Subscription. Falha de provedor continua indo a failover, nunca a reparo. Testes `RoutingFailoverTests` (failover ativo pula circuito aberto e não chama RepairEngine; reserva default ponderada por esforço).
- Arquivos: src/Capataz.Core/Jobs/JobScheduler.cs, tests/Capataz.Tests/RoutingFailoverTests.cs
- Depende de: T5, T6
- Pronto quando: novos testes e testes de scheduler/budget reservation existentes passam.
- modelo: sonnet | esforço: high

## T9
- O que: `DiffCritic` ganha params opcionais `IRouteSelector? selector = null, IRouteShadowSink? shadowSink = null, IWorkerCatalog? catalog = null`. Quando há selector e os providers do crítico (Provider, FallbackProvider) existem no catálogo: Action=Review, AuthorModelFamily = família do executor (`FamilyOf`), Candidates = esses providers. Mode=active && IsActiveFor(Review) → usar a ordem do selector antes de `FirstAvailableAsync`; shadow → só registrar. Sem catálogo/selector: comportamento atual. Testes `RoutingDiffCriticTests`.
- Arquivos: src/Capataz.Core/Jobs/DiffCritic.cs, tests/Capataz.Tests/RoutingDiffCriticTests.cs
- Depende de: T5, T6
- Pronto quando: novos testes e DiffCritic* existentes passam.
- modelo: sonnet | esforço: medium

## T10
- O que: integração. DI: `AddSingleton<IRouteSelector, UnifiedRouteSelector>()`, `AddSingleton<IRouteShadowSink, EventStoreRouteShadowSink>()`, passar ambos nas factories de `ModelPolicy` (:240-242) e `DiffCritic` (:303-313, mais o catálogo); `JobScheduler` resolve sozinho. `appsettings.json`: `Capataz:Router:Multidimensional:Mode = "shadow"`. Atualizar a seção "Plano de implementação" da spec marcando o que foi feito e o que ficou fora (golden set ao vivo, limpeza do legado).
- Arquivos: src/Capataz.Server/ServiceCollectionExtensions.cs, src/Capataz.Server/appsettings.json, docs/roteamento-multidimensional-spec.md
- Depende de: T7, T8, T9
- Pronto quando: build completo e suíte inteira passam.
- modelo: sonnet | esforço: low

## Bloqueios
(vazio)

## Resultado
Status: concluído
Turnos: 20 de 35
Correções por onda: Onda 0: 0, Onda 1: 1, Onda 2: 0, Onda 3: 2, Onda 4: 1
Tarefas que precisaram de correção: T3 (sonnet/high): Elapsed 0 em vez de null sem janela conhecida e teste do pico do dsh preso no piso de exploração; T8 (sonnet/high): faltou using Capataz.Core no teste; T9 (sonnet/medium): teste ativo usava dsh, que o fake de CLI não atende; T10 (sonnet/low): testes antigos (QuotaWeights, QuotaTaxonomy, JobFlow) afirmavam o comportamento que o plano mudou
Tarefas bloqueadas: nenhuma
