# Plano: Assertividade e troca de modelos e providers (Fases 0–2 do relatório)
Execução: carregue a skill plano-paralelo e siga as Fases 2 e 3.
Slug: assertividade-troca-modelos | Criado: 2026-12-08 | Limite de turnos: 30
Verificação final: `dotnet build Capataz.sln -c Release && dotnet test Capataz.sln && dotnet publish src/Capataz.Server -c Release -r win-x64`
Sujos antes: "reports/Assertividade e troca de modelos e providers.md" (não rastreado), PLAN.md

> Contexto: o relatório `reports/Assertividade e troca de modelos e providers.md` mostra quatro problemas. O pré-swap de circuito nunca dispara (bug em `JobScheduler.IsCircuitOpenAsync`). O circuit breaker é ingênuo: só em memória, só por worker e baseado em substring. Reparo e crítico não sabem a família do modelo. O roteamento não tem exploração nem avaliação contrafactual. Escopo aprovado: Fases 0 a 2. Ficam de fora valor esperado (EV), `--race N` e kNN. O bandit entra como modo `Advisor = "bandit"`, desligado por padrão (o padrão continua `shadow`). Em `shadow`, ele só grava o rastro. A avaliação off-policy (OPE) usa só as decisões em que o bandit escolheu de fato.

## Contratos
Todos criados ou alterados na Onda 0 (T1). Nomes e assinaturas são literais.

**`src/Capataz.Core/Workers/FailureClass.cs`** (novo)
```csharp
public enum FailureClass { None, UserCodeFailure, StuckOrMaxSteps, NoChanges, PermissionDenied, ContextOverflow,
    RateLimited, TransientInfra, ProviderAuthOrBilling, InvalidRequest }
public sealed record ClassifiedFailure(FailureClass Class, TimeSpan? RetryAfter = null);
public static class FailureClassifier
{
    public static ClassifiedFailure Classify(string? reason, bool timedOut = false);
    public static bool PunishesHealth(FailureClass c); // RateLimited | TransientInfra | ProviderAuthOrBilling
    public static TimeSpan? ParseRetryAfter(string? text); // "Retry-After: 30", "retry-after-ms: 1500", data HTTP
}
```
Regras do `Classify`:
- Status HTTP só por regex ancorada: `\b(?:HTTP/?[\d.]*\s+|status[:=\s]+|QUOTA\s*\(|code[:=\s]+)(401|402|403|429|5\d\d)\b`. Nunca por número solto.
- Mantém as palavras-chave atuais de `WorkerHealthTracker.IsImmediateFailure` e `IsHealthFailure`: `insufficient balance`, `insufficient_quota`, `billing`, `invalid api key`, `auth_failed`, `unauthorized`, `not found on PATH`, `rate limit`, `overloaded`, `service unavailable`, `econnrefused`, `connection refused`.
- Prefixos `WorkerFailures`: `Stuck`/`MaxSteps` → `StuckOrMaxSteps`; `Denied` → `PermissionDenied`; `NoChangesWarning` → `NoChanges`.
- `context_length_exceeded`/`context window`/`prompt is too long` → `ContextOverflow`.
- `timedOut` ou `worker timed out`/`worker error:` → `TransientInfra`.

**`src/Capataz.Core/Workers/WorkerHealth.cs`** (contrato; a implementação é da T2)
```csharp
public enum CircuitState { Closed, Open, HalfOpen }
public sealed record WorkerHealthStatus(string Worker, bool Healthy, int ConsecutiveFailures, DateTimeOffset? CircuitOpenUntil,
    string? LastFailureReason, string? Model = null, CircuitState State = CircuitState.Closed);
public interface IWorkerHealth
{
    bool IsAvailable(string worker, string? model = null);   // não altera estado
    WorkerHealthStatus GetStatus(string worker, string? model = null);
    bool TryAcquire(string worker, string? model = null);    // em HalfOpen reserva a sonda única; false = indisponível
    void RecordSuccess(string worker, string? model = null);
    void RecordFailure(string worker, string reason, string? model = null);
}
// ctor: WorkerHealthTracker(IOptions<CapatazOptions>? options = null, TimeProvider? time = null, IHealthStore? store = null)
// IsImmediateFailure/IsHealthFailure continuam estáticos públicos e passam a delegar ao FailureClassifier.
```
Chaves:
- Execução: `w:{worker}|m:{model ?? "*"}`.
- Cota: `q:{QuotaScope ?? QuotaSource ?? worker}`, via `WorkerDefaults.Resolve(worker, options)`.
- Destino das falhas:
  - `RateLimited` e `ProviderAuthOrBilling` vão para a chave de cota.
  - `TransientInfra` vai para a chave de execução.
  - O resto não pune a saúde.
- `IsAvailable` exige que as duas chaves estejam livres.

**`src/Capataz.Core/Workers/HealthStore.cs`** (novo; a T1 cria tipos e interface, a T2 implementa a classe)
```csharp
public sealed record PersistedOpen(string Key, DateTimeOffset OpenUntil, string Reason);
public interface IHealthStore { IReadOnlyList<PersistedOpen> Load(); void Save(IReadOnlyList<PersistedOpen> opens); }
public sealed class FileHealthStore(string path) : IHealthStore  // JSON via CapatazJson, escrita atômica (tmp + move)
```

**`src/Capataz.Core/Workers/WorkerCatalog.cs`**
- `WorkerEntry` ganha no fim: `string? ModelFamily = null, int? MaxContextTokens = null`.
- Defaults: dsh → `"deepseek"`, codex → `"openai"`, claude → `"anthropic"`.
- `Resolve` aplica `o.ModelFamily`/`o.MaxContextTokens`.

**`src/Capataz.Core/Workers/ModelFamilies.cs`** (novo)
```csharp
public static class ModelFamilies
{
    // Prefixo do modelo: claude|sonnet|opus|haiku→anthropic; gpt|o1|o3|o4|codex→openai; gemini→google; deepseek→deepseek; qwen→qwen
    // Sem casar: entry.ModelFamily ?? entry.Name (minúsculas)
    public static string Of(WorkerEntry entry, string? model);
}
```

**`src/Capataz.Core/CapatazOptions.cs`**
- `CircuitBreakerOptions` ganha: `int WindowSeconds = 900`, `int MinimumRequests = 4`, `double FailureRateThreshold = 0.5`, `int HalfOpenSuccessesToClose = 1`, `int RateLimitDefaultSeconds = 60`.
  - `CooldownSeconds` vira a base exponencial.
  - `FatalCooldownSeconds` vira o teto e a duração das falhas fatais.
- `StuckDetectionOptions` ganha `int PingPongWindow = 6` (0 desliga).
- `RepairOptions` ganha `bool CleanCrossFamilyReset = false`.
- `RouterOptions` ganha `double HalfLifeDays = 21` e `BanditOptions Bandit = new()`:
  ```csharp
  public sealed class BanditOptions { public double PriorKappa {get;set;} = 6; public double LambdaPerUsd {get;set;} = 1.5;
      public double MuPerSec {get;set;} = 0.0005; public double QuotaPenalty {get;set;} = 0.25;
      public double ExploreFloor {get;set;} = 0.05; public int Samples {get;set;} = 1000; public string PolicyVersion {get;set;} = "bandit-v1"; }
  ```
- O comentário de `Advisor` passa a listar `off, shadow, hybrid, on, bandit`.
- `WorkerEntryOptions` ganha `string? ModelFamily`, `int? MaxContextTokens`.

**`src/Capataz.Core/Jobs/Routing.cs`**
```csharp
public sealed record HistorySignal(string Worker, bool Question, bool ThisRepo, int Runs, int Succeeded, long MedianDurationMs,
    double WilsonLow = 0, double WilsonHigh = 1);
public sealed record BanditTrace(string PolicyVersion, IReadOnlyList<string> EligibleArms,
    IReadOnlyDictionary<string, double> Propensities, string SuggestedArm, double SuggestedPropensity, bool Applied,
    string TaskKind, string RepoKey, int PromptChars);
// RouteDecision ganha no fim: BanditTrace? Bandit = null
```

**`src/Capataz.Core/Jobs/ModelPolicy.cs`**: `PolicyRequest` ganha no fim `RepairKind? Kind = null` (só o record).

**`src/Capataz.Core/Stats/ArmStats.cs`** (novo; implementado na T1)
```csharp
public static class ArmIds { public static string Of(string worker, string? model); // "dsh", "antigravity:gemini-4" (minúsculas)
    public static (string Worker, string? Model) Parse(string armId); }
public sealed record ArmObservation(string ArmId, string Worker, string? Model, string TaskKind, string RepoKey,
    bool Success, decimal? CostUsd, long DurationMs, DateTimeOffset At);   // TaskKind: "question" | "change"
public interface IArmStatsSource { Task<IReadOnlyList<ArmObservation>> ObservationsAsync(DateTimeOffset since, CancellationToken ct); }
public sealed class ScopedArmStats   // decaimento 2^(-Δdias/H); escopos "global", "kind:{k}", "repo:{r}|kind:{k}"
{
    public static ScopedArmStats Build(IEnumerable<ArmObservation> obs, DateTimeOffset now, double halfLifeDays);
    public (double S, double F) Get(string armId, string scope);
    public double MeanCostUsd(string armId);
    public double MeanDurationSec(string armId);
}
public static class ArmStatistics
{
    public static double Decay(TimeSpan age, double halfLifeDays);
    public static (double Low, double High) Wilson(double successes, double n, double z = 1.96);
    public static string RepoKey(string repoPath); // caminho completo normalizado, minúsculas, sem barra final
}
```

**Contratos criados nas Ondas 1 e 2** (consumidos só por ondas seguintes):
- T8 cria `src/Capataz.Core/Jobs/BanditSelector.cs` com `HierarchicalBanditSelector` (seção 4.3 do relatório) e:
  ```csharp
  public sealed class BanditAdvisor(IArmStatsSource source, IOptions<CapatazOptions> options, TimeProvider time)
  { public Task<BanditTrace?> SuggestAsync(IReadOnlyList<WorkerEntry> eligible, RouteSignals signals, string repoKey,
        string taskKind, int promptChars, bool apply, Random rng, CancellationToken ct); }
  ```
  - Braços: elegíveis com `!Direct` × (`Models`, ou `null` se vazio).
  - Retorna `null` se não houver braço.
- T9 adiciona ao fim de `AdvisorReport`: `OffPolicyReport? OffPolicy = null`.
  ```csharp
  public sealed record ArmSummary(string Arm, int N, double Rate, double WilsonLow, double WilsonHigh, double MeanCostUsd);
  public sealed record PolicyEstimate(string Policy, double Snips, double DoublyRobust, double Ess);
  public sealed record OffPolicyReport(int Logged, IReadOnlyList<ArmSummary> Arms, IReadOnlyList<PolicyEstimate> Estimates);
  ```

## Ondas
- [x] Onda 0: T1 ✓ | verificação: `dotnet build Capataz.sln && dotnet test Capataz.sln --no-build` | correções: 0
- [x] Onda 1: T2 ✓, T3 ✓, T4 ✓, T5 ✓, T6 ✓ | verificação: `dotnet build Capataz.sln && dotnet test Capataz.sln --no-build` | correções: 1
- [x] Onda 2: T7 ✓, T8 ✓, T9 ✓ | verificação: `dotnet build Capataz.sln && dotnet test Capataz.sln --no-build` | correções: 1
- [x] Onda 3: T10 ✓ | verificação: `dotnet build Capataz.sln && dotnet test Capataz.sln --no-build` | correções: 1

## T1
- O que: criar todos os Contratos acima.
  - `FailureClassifier`, `ModelFamilies`, `ArmIds`, `ScopedArmStats` e `ArmStatistics` ficam completos.
  - Em `WorkerHealth.cs`, só a interface e os records mudam. `WorkerHealthTracker` passa a aceitar os parâmetros `model` e ignorá-los, e `TryAcquire` = `IsAvailable`. Nesta onda o comportamento não muda.
  - `HealthStore.cs`: tipos e interface. `FileHealthStore` lança `NotImplementedException`.
  - Ajuste os fakes de `IWorkerHealth` nos testes que deixarem de compilar.
  - Testes novos: `FailureClassifierTests.cs` (falso positivo: saída de teste com "401 tests passed" não vira auth), `ArmStatsTests.cs` (decay, Wilson 3/3 ≈ [0.44, 1.00], escopos).
- Arquivos:
  - `src/Capataz.Core/Workers/FailureClass.cs`, `src/Capataz.Core/Workers/ModelFamilies.cs`, `src/Capataz.Core/Workers/HealthStore.cs`, `src/Capataz.Core/Workers/WorkerHealth.cs`, `src/Capataz.Core/Workers/WorkerCatalog.cs`
  - `src/Capataz.Core/CapatazOptions.cs`, `src/Capataz.Core/Jobs/Routing.cs`, `src/Capataz.Core/Jobs/ModelPolicy.cs` (só `PolicyRequest`), `src/Capataz.Core/Stats/ArmStats.cs`
  - `tests/Capataz.Tests/FailureClassifierTests.cs`, `tests/Capataz.Tests/ArmStatsTests.cs`, mais fakes de `IWorkerHealth` em `tests/Capataz.Tests/**` se quebrarem
- Depende de: nada
- Pronto quando: a solução compila, a suíte existente passa e os testes novos passam.
- modelo: sonnet | esforço: medium

## T2
- O que: reescrever `WorkerHealthTracker` conforme a seção 4.2 do relatório e as chaves dos Contratos.
  - Circuito de 3 estados, com sonda única em HalfOpen via `TryAcquire`. Um outcome registrado com a chave em HalfOpen resolve a sonda.
  - Janela deslizante de `WindowSeconds` em baldes de 1 min. Abre por taxa (`MinimumRequests`, `FailureRateThreshold`), por `FailureThreshold` consecutivas ou na hora em `ProviderAuthOrBilling`.
  - Backoff exponencial a partir de `CooldownSeconds`, com jitter de ±20% e teto em `FatalCooldownSeconds`. `Retry-After` prevalece até o teto.
  - `RateLimited`: só bloqueia a chave de cota até `RetryAfter ?? RateLimitDefaultSeconds`. Não conta para a abertura por taxa.
  - Falhas que não punem a saúde não mexem em nada.
  - Persistência: as aberturas `ProviderAuthOrBilling` são salvas no `IHealthStore` e recarregadas no construtor (ignorar as vencidas).
  - Implementar `FileHealthStore`.
  - Testes cobrindo: HalfOpen com 2 `TryAcquire` concorrentes (só 1 passa), brownout alternado abrindo por taxa, 429 bloqueando todo worker/modelo da mesma chave de cota (e só ela) sem abrir circuito de execução, falha `TransientInfra` do modelo A não bloqueando o modelo B, persistência sobrevivendo a uma nova instância e falso positivo de "401".
- Arquivos: `src/Capataz.Core/Workers/WorkerHealth.cs`, `src/Capataz.Core/Workers/HealthStore.cs`, `tests/Capataz.Tests/WorkerHealthTests.cs`, `tests/Capataz.Tests/WorkerCatalogTests.cs`
- Depende de: T1
- Pronto quando: os testes de `WorkerHealthTests` passam (os antigos foram ajustados à nova semântica, com Stuck e Denied deixando de abrir o circuito).
- modelo: sonnet | esforço: high

## T3
- O que: detectar ping-pong A↔B em `StuckDetector.FeedActivity`.
  - Usar um ring buffer das últimas `PingPongWindow` assinaturas `(Tool, Target, Scope)`.
  - Dispara se a janela estiver cheia, tiver exatamente 2 assinaturas distintas e alternar estritamente: A,B,A,B,A,B.
  - Motivo: `"ping-pong: {A} <-> {B}"`.
  - Testes: alternância dispara; A,B,C,A,B,C não dispara; `PingPongWindow = 0` desliga.
- Arquivos: `src/Capataz.Core/Workers/StuckDetector.cs`, `tests/Capataz.Tests/StuckDetectorTests.cs`
- Depende de: T1
- Pronto quando: os testes novos e antigos de `StuckDetector` passam.
- modelo: sonnet | esforço: medium

## T4
- O que: reparo cross-family.
  - `ModelPolicy.PickCrossModelAsync`:
    - Entre os elegíveis, prefere `ModelFamilies.Of(e, null) != ModelFamilies.Of(catalog.Get(PlannedWorker), null)`. Se nenhum servir, cai na regra atual.
    - Em `CheapRepairAsync`, quando `Kind` é `SubtaskNoChanges`, `SubtaskMaxSteps` ou `IntegrationTest` e `CrossModelRung1` está ligado, a tentativa 1 já vai cross-family. Sem candidato, mantém o worker atual.
    - O rung 2 (Claude) evita a mesma família quando o worker que falhou já é anthropic. Nesse caso apenas registra o motivo `RouteReasons` existente. Não muda o worker de escalada.
  - `RepairEngine`:
    - Passa `Kind` no `PolicyRequest`.
    - Passa o model nas chamadas de `health` (`RecordFailure`/`RecordSuccess`).
    - Captura o SHA do branch antes de cada tentativa.
    - Com `Repair.CleanCrossFamilyReset = true` e a tentativa sendo cross-family depois de uma tentativa falha: reseta o worktree para o SHA anterior à tentativa falha e põe o diff dela no prompt só como diagnóstico. Isso exige os novos `WorktreeManager.ResetHardAsync(string worktreePath, string commit, CancellationToken ct)` e `DiffAsync(string worktreePath, string fromCommit, string toCommit, CancellationToken ct)`.
    - Atualizar os comentários de design em `RepairEngine.cs:15-16` e `215-216`.
  - Testes em `ModelPolicyTests` (preferência de família; pulo para cross em NoChanges) e `RepairEngineTests` (reset com `TempGitRepo`).
- Arquivos: `src/Capataz.Core/Jobs/ModelPolicy.cs`, `src/Capataz.Core/Jobs/RepairEngine.cs`, `src/Capataz.Core/Git/WorktreeManager.cs`, `tests/Capataz.Tests/ModelPolicyTests.cs`, `tests/Capataz.Tests/RepairEngineTests.cs`
- Depende de: T1
- Pronto quando: os testes novos passam e os antigos de reparo continuam passando com `CleanCrossFamilyReset = false`.
- modelo: sonnet | esforço: high

## T5
- O que: corrigir o pré-swap e ligar os chamadores à saúde por modelo.
  - `JobScheduler`:
    - Ganha `IWorkerHealth? health = null` no fim do construtor.
    - `IsCircuitOpenAsync` vira `!health.TryAcquire(worker, model)`. Sem `health`, retorna false.
    - `ShouldFailover` usa `FailureClassifier`: `ProviderAuthOrBilling`/`RateLimited`/`TransientInfra` fazem failover. `ContextOverflow` faz failover só para candidatos com `MaxContextTokens` maior que o do worker que falhou (`null` = desconhecido, aceito).
    - Em `TryPickFallbackAsync`, o filtro hard passa a usar também `health.IsAvailable(name)`.
  - `TaskOrchestrator` e `DirectAnswerer`: passam `state.Model` / o modelo da chamada para `RecordFailure`/`RecordSuccess`, e usam o classificador no lugar de `IsHealthFailure` onde houver.
  - Conferir se o registro DI de `JobScheduler` resolve o parâmetro novo sem mudar `ServiceCollectionExtensions` (é dono da T10; se precisar, reporte).
  - Teste novo `JobSchedulerCircuitTests.cs`: com o circuito do worker aberto, a subtarefa troca de worker antes de rodar.
- Arquivos: `src/Capataz.Core/Jobs/JobScheduler.cs`, `src/Capataz.Core/Orchestration/TaskOrchestrator.cs`, `src/Capataz.Core/Jobs/DirectAnswerer.cs`, `tests/Capataz.Tests/JobSchedulerCircuitTests.cs`
- Depende de: T1
- Pronto quando: o teste novo prova o pré-swap e `TaskFlowTests`/`RoutingFlowTests` passam.
- modelo: sonnet | esforço: high

## T6
- O que: `DiffCritic.ChooseProvider` ganha uma sobrecarga.
  ```csharp
  public static string ChooseProvider(string executedWorker, CriticOptions critic, Func<string, string> familyOf)
  ```
  - Se `familyOf(Provider) == familyOf(executed)` e o fallback é de outra família, usa o fallback. Senão, aplica a regra atual.
  - `JobRunner.cs:560` passa `w => ModelFamilies.Of(catalog.Get(w), null)`, com o catálogo já disponível no `JobRunner` (se não estiver, use a sobrecarga antiga e reporte).
  - Testes em `DiffCriticTests`.
- Arquivos: `src/Capataz.Core/Jobs/DiffCritic.cs`, `src/Capataz.Core/Jobs/JobRunner.cs`, `tests/Capataz.Tests/DiffCriticTests.cs`
- Depende de: T1
- Pronto quando: os testes de família passam.
- modelo: sonnet | esforço: low

## T7
- O que: histórico com decaimento e Wilson.
  - `WorkerHistory` implementa também `IArmStatsSource`: observações por tarefa executada (worker e model executados, kind, `ArmStatistics.RepoKey`, aprovado/falha, custo e duração de `worker.finished`). Falhas e erros de worker entram, para não haver viés de seleção.
  - `HistorySignal` passa a vir de contagens decaídas com `HalfLifeDays` (arredondadas para `Runs`/`Succeeded`) mais `WilsonLow`/`WilsonHigh`. `HistoryDays` vira só o corte de leitura.
  - `RuleAdvisor.OftenFails` vira `runs >= MinHistoryRuns && WilsonHigh < 0.5`, o que acaba com o banimento de 1/3.
  - `ClaudeRouter.AppendSignals` mostra `ok/total (Wilson lo–hi%)`.
  - Ajustar os testes.
- Arquivos: `src/Capataz.Core/Stats/WorkerHistory.cs`, `src/Capataz.Core/Jobs/RuleAdvisor.cs`, `src/Capataz.Core/Jobs/ClaudeRouter.cs`, `tests/Capataz.Tests/WorkerHistoryTests.cs`, `tests/Capataz.Tests/RuleAdvisorTests.cs`, `tests/Capataz.Tests/RouterTests.cs`
- Depende de: T1
- Pronto quando: os testes passam, incluindo um caso em que 1/3 deixa de ser OftenFails.
- modelo: sonnet | esforço: medium

## T8
- O que: criar `BanditSelector.cs` com `HierarchicalBanditSelector` e `BanditAdvisor`.
  - `HierarchicalBanditSelector`: Beta-TS hierárquico `global → kind → repo×kind` com prior κ, utilidade θ − λ·custo − μ·duração − ρ·pressão de cota, Monte Carlo com `Samples` sorteios, piso ε e sorteio categórico a partir de π0. Nunca argmax.
  - `BanditAdvisor`:
    - Lê `ObservationsAsync(now − HistoryDays)` e monta `ScopedArmStats`.
    - Pressão de cota a partir de `RouteSignals.Quotas` entre `WarnAtPercent` e `AvoidAtPercent`.
    - Devolve `BanditTrace` com `Applied = apply`.
  - Testes com `Random` de seed fixa:
    - As propensões somam 1 e cada uma é ≥ ε/K.
    - Um braço dominante recebe a maior propensão.
    - Um repo novo herda o global.
    - Sem observações, o resultado não é vazio.
- Arquivos: `src/Capataz.Core/Jobs/BanditSelector.cs`, `tests/Capataz.Tests/BanditSelectorTests.cs`
- Depende de: T1
- Pronto quando: os testes passam e o tempo de `Select` com K=8 e M=1000 fica abaixo de 5 ms no teste.
- modelo: sonnet | esforço: high

## T9
- O que: avaliação off-policy.
  - `Stats/OffPolicy.cs` (estático): `Snips`, `DoublyRobust` e `Ess` conforme a seção 4.5, com recorte de `w` em 20.
  - `AdvisorReportService` preenche `OffPolicy`:
    - Usa só `JobCreated.Decision.Bandit` com `Applied = true`. Recompensa = job concluído com sucesso. Jobs falhos e cancelados entram (remover o viés de sobrevivência, `AdvisorReport.cs:33-82`).
    - `Arms`: Wilson por braço.
    - `Estimates`: política "sempre {braço}" para cada braço e "greedy-média".
    - `r̂`: média Beta decaída.
  - `CliRunner.WriteAdvisor` imprime o bloco, com aviso quando `ESS < 30`.
  - Testes com um log sintético.
- Arquivos: `src/Capataz.Core/Stats/OffPolicy.cs`, `src/Capataz.Core/Stats/AdvisorReport.cs`, `src/Capataz.Cli/CliRunner.cs`, `tests/Capataz.Tests/OffPolicyTests.cs`, `tests/Capataz.Tests/AdvisorReportTests.cs`
- Depende de: T1
- Pronto quando: SNIPS de uma política igual à de log ≈ média observada, ESS correto num caso manual e os testes do relatório passam.
- modelo: sonnet | esforço: medium

## T10
- O que: integração.
  - `JobService`:
    - Nova constante e modo `"bandit"`: roda o caminho de `hybrid` para a decisão (Question/Plan). Depois, se `decision.AutoWorkers && !forceClaude` e o worker decidido não for `Direct`, o bandit substitui Worker/Model entre os elegíveis (`ArmIds.Parse`). Effort fica com o efetivo do worker escolhido, ou `null`.
    - Em `shadow`/`hybrid`/`on`, calcula o bandit com `apply: false` e grava só o rastro.
    - O rastro vai em `RouteDecision.Bandit`.
    - Uma falha do bandit nunca derruba a criação do job (try/catch → `null`).
  - `ServiceCollectionExtensions`:
    - `IHealthStore` = `FileHealthStore(<pasta do capataz.db>/health.json)`.
    - `WorkerHealthTracker` com store.
    - `IArmStatsSource` → a mesma instância de `WorkerHistory`.
    - `BanditAdvisor` singleton.
    - Conferir `JobScheduler` recebendo `IWorkerHealth`.
  - Testes em `AdvisorShadowTests`: o modo bandit troca o worker e grava `Applied = true`; o modo shadow grava o rastro sem trocar.
  - Atualizar `docs/PLANO.md` com uma linha sobre o modo bandit e o circuit breaker novo.
- Arquivos: `src/Capataz.Core/Jobs/JobService.cs`, `src/Capataz.Server/ServiceCollectionExtensions.cs`, `tests/Capataz.Tests/AdvisorShadowTests.cs`, `docs/PLANO.md`
- Depende de: T2, T5, T7, T8, T9
- Pronto quando: a verificação final passa.
- modelo: sonnet | esforço: high

## Bloqueios
(vazio)

## Resultado
Status: concluído
Turnos: 15 de 30
Correções por onda: Onda 0: 0, Onda 1: 1, Onda 2: 1, Onda 3: 1
Tarefas que precisaram de correção: T4 (sonnet/high): salto cross-family também após falha do claude impedia a escalada para job planejado; T2 (sonnet/high): teste do catálogo fora da lista dependia da semântica antiga (corrigido junto); T8 (sonnet/high): limite de 5 ms só se cumpre em Release (Debug ganhou folga de 50 ms); T10 (sonnet/high): avaliação off-policy contava jobs com plano, em que o lead escolhe o worker (agora só jobs diretos)
Tarefas bloqueadas: nenhuma
