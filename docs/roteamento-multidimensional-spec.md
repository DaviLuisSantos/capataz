# Especificação Técnica: Roteamento Multidimensional por Provider, Modelo, Esforço, Ação e Cota Atual

## Situação em 28/12/2026

- Feito: fases 1 a 4 em `Capataz.Core/Routing/`; modo em `Router.Multidimensional.Mode` (`ConfigSchema.cs`). Há `Stats/OffPolicy.cs` e
- meia-vida no histórico (`HalfLifeDays`), parte da Fase 5.
- Falta (medição): golden set ao vivo para validar `active` (o plano de pendências o deixa fora).
- Falta (código, depois da medição): limpeza do legado. Fase 5 completa: não confirmado.

Data: 11/12/2026  
Base de código analisada: `src/Capataz.Core` (`HEAD`)  
Pesquisa de origem: Roteamento de IA por provider, modelo, esforço, ação e cota atual

---

## 1. Contexto e Diagnóstico da Arquitetura Atual (`HEAD`)

O `Capataz.Core` já possui os blocos fundamentais de um roteador consciente de custo e cota, distribuídos nos seguintes componentes:

- **Catálogo e elegibilidade:** [WorkerCatalog.cs](../src/Capataz.Core/Workers/WorkerCatalog.cs) (`WorkerEntry`, `WorkerBilling`, `WorkerExclusions`, `IWorkerCatalog`, `WorkerDefaults`).
- **Ordenação de provedores:** [ProviderRanking.cs](../src/Capataz.Core/Workers/ProviderRanking.cs) (`ProviderRanking.Rank`, `EffectiveCost`, `IdleQuota`, `LeadPlanPenalty`).
- **Pacing e reservas de cota:** [QuotaPace.cs](../src/Capataz.Core/Budget/QuotaPace.cs) (`Elapsed`, `PacedPercent`, `UnderPace`), [QuotaReservations.cs](../src/Capataz.Core/Budget/QuotaReservations.cs) (`IQuotaReservations`, `QuotaScopes.HeldQuota`) e [QuotaWeights.cs](../src/Capataz.Core/Budget/QuotaWeights.cs).
- **Sinais e decisão:** [Routing.cs](../src/Capataz.Core/Jobs/Routing.cs) (`RouteRequest`, `RouteDecision`, `QuotaSignal`, `HistorySignal`, `RouteSignals`, `BanditTrace`), [RouteSignalsProvider.cs](../src/Capataz.Core/Jobs/RouteSignalsProvider.cs) e [RuleAdvisor.cs](../src/Capataz.Core/Jobs/RuleAdvisor.cs).
- **Política de execução e reparo:** [ModelPolicy.cs](../src/Capataz.Core/Jobs/ModelPolicy.cs) (`CallRole`, `PolicyRequest`, `PolicyChoice`, `IModelPolicy`) e [JobScheduler.cs](../src/Capataz.Core/Jobs/JobScheduler.cs) (`TryPickFallbackAsync`).
- **Configuração e eventos:** [CapatazOptions.cs](../src/Capataz.Core/CapatazOptions.cs) (`RouterOptions`, `BanditOptions`) e [RouteResolution.cs](../src/Capataz.Core/Events/RouteResolution.cs).

### Lacunas identificadas no estado atual

1. **Decisão fragmentada em vários pontos:** `RuleAdvisor` escolhe o `Worker` (com `Effort: null` e sem `Model`), `ClaudeRouter` decide `Model`/`Effort` no roteamento inicial, `ModelPolicy` aplica regras separadas para `Route`/`Lead`/`Subtask`/`Repair` e `JobScheduler.TryPickFallbackAsync` ordena o failover usando apenas `ProviderRanking.Rank` sem considerar cota atual nem esforço.
2. **Ausência de `Action` granular como cidadão de primeira classe:** `CallRole` (`Route`, `Lead`, `Subtask`, `Repair`) e `RouteDecision.Exit` (`answer`, `direct`, `plan`) não distinguem estágios com perfis distintos como `Triage`, `Scout`, `Review` (que exige família disjunta) e tentativas progressivas de `Repair`.
3. **Esforço fora do cálculo de custo e da seleção conjunta:** `WorkerEntry.Efforts` existe no catálogo, mas `ProviderRanking.EffectiveCost` não pondera o multiplicador de custo/latência do nível de esforço, nem há escada unificada de escalonamento (`effort -> model -> provider/family`).
4. **Preço-sombra parcialmente desconectado da cota de assinatura em tempo real:** `BanditOptions` já possui `LambdaPerUsd` e `Pacing` para orçamento mensal `Money`, mas para assinaturas (`Subscription`) a pressão de cota ainda atua de forma majoritariamente binária/em degraus (`EffectiveWarnAtPercent`, `AvoidAtPercent`, `UnderPace`) sem um $\lambda_p$ contínuo que incorpore `QuotaPace` + `QuotaScopes.HeldQuota`.
5. **Re-elegibilização arriscada quando a lista esvazia e ausência de bônus de cache por tupla completa:** `WorkerCatalog.EligibleAsync` já preserva `CircuitOpen` fora de `limited`, mas `RuleAdvisor` mantém `WorkerAffinity` apenas por `PreviousWorker` (sem checar `(provider, model, effort)`), e falta um `RouteScoreBreakdown` estruturado para auditoria e avaliação *off-policy* por tupla.

---

## 2. Objetivos e Não-Objetivos

### Objetivos
- Unificar a seleção da tupla **`(Provider, Model, Effort)`** em função de **`(Action, QuotaState, Health, SessionAffinity)`** através de um único serviço (`IRouteSelector` / `UnifiedRouteSelector`).
- Introduzir **`RouteAction`** explícita e políticas declarativas por ação (`ActionRoutingPolicy`) cobrindo `Triage`, `Scout`, `Answer`, `Plan`, `Direct`, `Subtask`, `Review` e `Repair`.
- Substituir ordenações ad-hoc por uma função de pontuação Lagrangiana contínua (**`ShadowPriceCalculator`**) que integra cota de assinatura (janela rolante + reservas em voo `HeldQuota`), orçamento `Money`, multiplicador de esforço, custo induzido de `NeedsPlan`, afinidade de Prompt Cache e penalidade de latência.
- Garantir **rollout seguro e retrocompatível** via `Routing:Mode = "legacy" | "shadow" | "active"` em `CapatazOptions`, registrando divergências e propensidades antes da ativação em produção.

### Não-Objetivos
- Treinar encoders neurais ou classificadores pesados de texto (a literatura mostra platô de acurácia e alto custo de manutenção para o volume local).
- Substituir o verificador de testes, a lógica de worktrees ou o pipeline de aceitação.
- Alterar formatos externos de bancos existentes sem migração retrocompatível.

---

## 3. Modelo de Domínio e Contratos C# (`Capataz.Core`)

Os novos contratos devem viver em `src/Capataz.Core/Routing/` (ou `Capataz.Core.Jobs` mantendo compatibilidade de namespace) sem quebrar interfaces públicas já consumidas por `Capataz.Server` e `Capataz.Tests`.

### 3.1 Ação de Roteamento (`RouteAction`)

```csharp
namespace Capataz.Core.Routing;

public enum RouteAction
{
    Triage,   // Classificação inicial (Router)
    Scout,    // Exploração read-only antes de planejar/editar
    Answer,   // Pergunta / consulta sem edição de arquivos
    Plan,     // Planejamento / decomposição (Lead)
    Direct,   // Execução direta de alteração sem plano prévio
    Subtask,  // Execução de subtarefa de um plano
    Review,   // Revisão / crítica de diff (DiffCritic)
    Repair    // Reparo pós-falha de build/teste/aceitação
}
```

**Mapeamento compatível com o código atual:**
- `CallRole.Route` + triagem → `RouteAction.Triage`
- `RouteDecision.Exit == "answer"` → `RouteAction.Answer`
- `RouteDecision.Exit == "direct"` → `RouteAction.Direct`
- `CallRole.Lead` → `RouteAction.Plan`
- `CallRole.Subtask` → `RouteAction.Subtask`
- `CallRole.Repair` → `RouteAction.Repair`
- `ExplorerTrial` (read-only) → `RouteAction.Scout`
- `DiffCritic` → `RouteAction.Review`

### 3.2 Candidato e Política por Ação

```csharp
using Capataz.Core.Workers;

namespace Capataz.Core.Routing;

public sealed record RouteCandidate(
    string Provider,
    string? Model,
    string? Effort,
    WorkerEntry Entry,
    string? ModelFamily);

public sealed record ActionRoutingPolicy(
    RouteAction Action,
    string DefaultEffort,
    string? MaxEffort,
    double MinQualityFloor,
    bool ProtectedUnderQuotaPressure,
    bool RequireDistinctFamilyFromAuthor,
    bool EscalateEffortBeforeFamily,
    double LatencyWeight,
    double CacheAffinityBonus);
```

### 3.3 Pressão de Cota e Preço-Sombra

```csharp
namespace Capataz.Core.Routing;

public sealed record QuotaPressureSnapshot(
    string Provider,
    WorkerBilling Billing,
    double EffectiveUsedPercent,   // UsedPercent + HeldQuota points (0..100+)
    double PacedPercent,           // QuotaPace.PacedPercent aplicado sobre EffectiveUsed
    double ElapsedFraction,        // QuotaPace.Elapsed (0..1)
    bool UnderPace,                // Cota ociosa perecível
    double ShadowPrice,            // λ_p calculado
    bool SoftBlockedForUnprotected,// true quando >= reserva crítica (ex.: 92%)
    DateTimeOffset? ResetsAt);
```

### 3.4 Resultado, Breakdown e Propensidades

```csharp
namespace Capataz.Core.Routing;

public sealed record RouteScoreBreakdown(
    RouteCandidate Candidate,
    double QualityEstimate,      // Q̂(a, m, e)
    double BaseCost,             // C_base(p, m) + lead induzido + pico
    double EffortMultiplier,     // M_effort(e)
    double EffectiveCost,        // Ĉ(a, u)
    double ShadowPrice,          // λ_p
    double CacheBonus,           // β_cache * I_cache_hit
    double LatencyPenalty,       // γ_lat * L̂(u)
    double TotalScore,
    double Propensity);          // Probabilidade softmax / exploração para off-policy

public sealed record RouteSelectionRequest(
    RouteAction Action,
    string RepoPath,
    IReadOnlyList<string> Candidates,
    bool ForceClaude = false,
    int? PromptTokens = null,
    int Attempt = 1,
    string? PreviousProvider = null,
    string? PreviousModel = null,
    string? PreviousEffort = null,
    string? AuthorModelFamily = null,
    IReadOnlyList<string>? ExcludedProviders = null,
    bool PlanSkipSignals = false,
    bool IsFailover = false);

public sealed record RouteSelectionResult(
    bool Found,
    RouteCandidate? Selected,
    string Reason,
    IReadOnlyList<RouteScoreBreakdown> Ranked,
    IReadOnlyList<WorkerExclusion> Excluded,
    string? BlockReason = null);

public interface IRouteSelector
{
    Task<RouteSelectionResult> SelectAsync(RouteSelectionRequest request, CancellationToken ct);
}
```

---

## 4. Especificação do Algoritmo de Seleção (`UnifiedRouteSelector`)

A execução de `SelectAsync` segue exatamente 5 fases sequenciais.

### Fase A — Hard Eligibility Gates (Eliminatório)
1. Chamar `IWorkerCatalog.EligibleAsync(request.Candidates, request.ForceClaude, ct, request.PromptTokens)`.
2. Remover definitivamente qualquer candidato em `Excluded` cuja razão seja `WorkerExclusions.CannotRun(...)` (`NotRegistered`, `NoExecutable`, `NoBalance`, `Disabled`), `WorkerExclusions.ContextTooSmall` ou `WorkerExclusions.CircuitOpen`, além de `request.ExcludedProviders`.
3. **Regra crítica:** `CircuitOpen` (incluindo circuito aberto por `QuotaExhausted` até `ResetsAt` real) **nunca** é re-elegibilizado em fallback quando `Eligible` fica vazio. Se nada restar, retornar `Found = false` com `BlockReason` (`no_available_worker` ou `quota_exhausted` com menor `ResetsAt` conhecido para backpressure em `JobAdmission`).
4. Para `RouteAction.Review`, se houver pelo menos 1 candidato com `ModelFamily` distinta de `request.AuthorModelFamily`, filtrar a preferência para famílias disjuntas.

### Fase B — Expansão da Matriz `(Provider, Model, Effort)`
Para cada `WorkerEntry` elegível:
1. **Modelos candidatos:**
   - Se `entry.Models` for vazio, emitir `Model = null` (modelo padrão configurado no worker/profile).
   - Em `Attempt == 1` para ações normais (`Direct`, `Subtask`, `Answer`, `Scout`), usar o modelo primário (índice `0`, mais econômico/rápido) e opcionalmente o modelo de capacidade superior (índice `1`) se a política permitir.
   - Em `Plan` ou `Repair` (`Attempt >= 2`), incluir todos os modelos do worker (ex.: `sonnet` e `opus`, ou `gpt-6-luna` e `gpt-5.6-terra`) para que o score pondere ganho de qualidade vs custo de cota.
2. **Esforços candidatos:**
   - Se `entry.Efforts` for vazio, emitir `Effort = null`.
   - Caso contrário, filtrar `entry.Efforts` respeitando `ActionRoutingPolicy.DefaultEffort` e `MaxEffort`:
     - Em `Attempt == 1` de `Direct`/`Subtask`, avaliar apenas `DefaultEffort` (ex.: `low` ou `medium`) e `low` (para degradação graciosa sob pressão de cota, preservando modelo e família).
     - Em `Attempt >= 2` de `Repair` ou `Plan`, priorizar `medium` e `high` quando `EscalateEffortBeforeFamily == true`.

### Fase C — Cálculo Contínuo do Preço-Sombra ($\lambda_p$)
Para cada provider $p$ elegível:

1. **Se `WorkerBilling.Subscription`:**
   - Combinar a leitura mais restritiva de `QuotaSignal` (respeitando `QuotaScope` e `QuotaSource`) com a reserva em voo `QuotaScopes.HeldQuota(reservations, options, source)`.
   - Calcular `effectiveUsed = window.UsedPercent + heldPoints` e `elapsed = QuotaPace.Elapsed(window, now)`.
   - Calcular `paced = QuotaPace.PacedPercent(...)` e `paceRatio = effectiveUsed / Math.Max(100.0 * elapsed, 5.0)`.
   - **Bloqueio de reserva crítica:** se `effectiveUsed >= CriticalReservePercent` (padrão `92%`) e `!policy.ProtectedUnderQuotaPressure` e `!request.ForceClaude`, marcar `SoftBlockedForUnprotected = true` (remove candidato para `Triage`/`Scout`/`Answer`/`Direct`, guardando os últimos pontos para `Plan` e `Repair`).
   - **Curva de $\lambda_p$:**
     - Se `UnderPace` (cota ociosa perecível): $\lambda_p = \lambda_{\text{idle}}$ (ex.: `0.08`), incentivando usar assinatura que expiraria no reset.
     - Se `paced < WarnAtPercent`: $\lambda_p = \lambda_{\text{base}} \cdot (1 + 0.5 \cdot \max(0, \text{paceRatio} - 1.0))$ (base $\approx 0.35$).
     - Se `paced >= WarnAtPercent`: crescimento exponencial suave até `AvoidAtPercent`:
       $$\lambda_p = \lambda_{\text{base}} \cdot \exp\left(k \cdot \frac{\text{paced} - \text{WarnAtPercent}}{\max(1,\ \text{AvoidAtPercent} - \text{WarnAtPercent})}\right)$$
       com $k \approx 2.2$.

2. **Se `WorkerBilling.Money`:**
   - Calcular razão de orçamento mensal: $r_{\text{usd}} = (\text{spentMonth} + \text{reservations.Outstanding(Money)}) / \max(\text{MonthlyMoneyUsd}, 1)$.
   - Partir do $\lambda_{\text{usd}}$ configurado (`BanditOptions.LambdaPerUsd`, opcionalmente ajustado pelo pacing diário existente) escalado por $(1 + r_{\text{usd}}^2)$.

### Fase D — Custo Efetivo $\hat{C}(a, u)$ e Pontuação Final

1. **Multiplicador de esforço $M_{\text{effort}}(e)$:**
   - `none` / `minimal`: `0.80`
   - `low`: `1.00`
   - `null` (padrão implícito do CLI/API): `1.15`
   - `medium`: `1.50`
   - `high`: `2.40`
   - `xhigh` / `max`: `3.50`

2. **Custo base e custo induzido:**
   - Partir de `entry.CostRank / 100.0` (normalizado) multiplicado por `PriceCalculator.PeakMultiplier` (apenas para `dsh`, corrigindo o bug atual de aplicar pico a todos os `Money` em `RuleAdvisor`) e pelo índice do modelo dentro de `entry.Models` (ex.: modelo primário `1.0x`, modelo avançado `1.6x`).
   - Se `entry.NeedsPlan && !request.PlanSkipSignals && request.Action is RouteAction.Direct or RouteAction.Subtask`, somar `InducedLeadCost` equivalente a `ProviderRanking.LeadPlanPenalty / 100.0` (e o custo de cota do Lead configurado).

3. **Qualidade esperada $\hat{Q}(a, m, e)$:**
   - Prior inicial por `(Action, ModelFamily/Tier, Effort)` + atualização por `HistorySignal` (usando `WilsonLow`/`WilsonHigh` com decaimento exponencial `HalfLifeDays` e filtro por `Action`/repositório, nunca banindo indefinidamente sem `ExploreFloor`).
   - Candidatos abaixo de `policy.MinQualityFloor` só permanecem se nenhum candidato atingir o piso.

4. **Score final e Afinidade de Cache:**
   - $\mathbb{I}_{\text{cache\_hit}} = 1$ somente se `(Provider, Model, Effort)` coincidir com `(PreviousProvider, PreviousModel, PreviousEffort)` e `!pressure.SoftBlockedForUnprotected` e `pressure.PacedPercent < WarnAtPercent`.
   - $$\text{Score}(a, u) = \hat{Q}(a, m, e) - \lambda_p \cdot \hat{C}(a, u) + \beta_{\text{cache}}\cdot \mathbb{I}_{\text{cache\_hit}} - \gamma_{\text{lat}}(a)\cdot \hat{L}(u)$$
   - Desempate determinístico: maior `TotalScore` → menor `ShadowPrice` → `Subscription` ociosa → `Entry.Name` ordinal.
   - Calcular `Propensity` via softmax sobre os `TotalScore` dos candidatos ranqueados (para avaliação *off-policy* futura).

### Fase E — Reserva Prévia e Escalonamento Pós-Falha
- Ao iniciar execução, reservar `QuotaReservation` com peso ajustado por `EffortMultiplier` e reconciliar no evento de término (`WorkerFinished`, `PlanCreated`, `RepairFinished`) com os 4 buckets de tokens (`Output + Reasoning`, `CacheWrite`, `CacheRead`, `FreshInput`).
- Em falha de provedor/cota (`QuotaExhausted`, `RateLimited`, `ProviderAuthOrBilling`, `TransientInfra`): atualizar `IWorkerHealth` com `ResetsAt` real e chamar `IRouteSelector.SelectAsync(..., IsFailover = true, ExcludedProviders = tried)`.
- Em falha de tarefa/código (`Repair`): na tentativa 1 com `EscalateEffortBeforeFamily == true`, re-selecionar mantendo família se houver `Effort` superior disponível (`low -> medium` ou `medium -> high`); na tentativa 2+, adicionar `AuthorModelFamily` / família anterior como penalizada para forçar diversidade de modelo (`cross_model_repair`).

---

## 5. Schema de Configuração (`CapatazOptions`)

Extensão retrocompatível em `Capataz:Router` (ou nova seção `Capataz:Routing` vinculada a `RouterOptions`):

```json
{
  "Capataz": {
    "Router": {
      "Advisor": "hybrid",
      "AvoidAtPercent": 90,
      "WarnAtPercent": 75,
      "QuotaPacing": true,
      "PaceCeilingPercent": 95,
      "PreferIdleSubscription": true,
      "HalfLifeDays": 21,
      "Multidimensional": {
        "Mode": "shadow",
        "CriticalReservePercent": 92,
        "IdleShadowPrice": 0.08,
        "BaseShadowPrice": 0.35,
        "ShadowSteepness": 2.2,
        "CacheAffinityBonus": 0.08,
        "EffortMultipliers": {
          "minimal": 0.8,
          "low": 1.0,
          "medium": 1.5,
          "high": 2.4,
          "xhigh": 3.5
        },
        "Actions": {
          "Triage":  { "DefaultEffort": "none",   "Protected": false, "LatencyWeight": 0.35 },
          "Scout":   { "DefaultEffort": "low",    "Protected": false, "LatencyWeight": 0.20 },
          "Answer":  { "DefaultEffort": "low",    "Protected": false, "LatencyWeight": 0.25 },
          "Direct":  { "DefaultEffort": "low",    "Protected": false, "LatencyWeight": 0.15 },
          "Subtask": { "DefaultEffort": "medium", "Protected": false, "LatencyWeight": 0.10 },
          "Plan":    { "DefaultEffort": "medium", "Protected": true,  "LatencyWeight": 0.05 },
          "Review":  { "DefaultEffort": "medium", "Protected": true,  "RequireDistinctFamily": true },
          "Repair":  { "DefaultEffort": "medium", "Protected": true,  "EscalateEffortBeforeFamily": true }
        }
      }
    }
  }
}
```

- `Mode = "legacy"`: comportamento atual intacto.
- `Mode = "shadow"`: executa `UnifiedRouteSelector` em paralelo e grava divergências em log/evento sem alterar o worker/model/effort escolhido.
- `Mode = "active"`: `UnifiedRouteSelector` passa a ser o dono único das decisões (com possibilidade de rollout gradual por `RouteAction`).

---

## 6. Observabilidade, Telemetria e Critérios de Sucesso

1. **Extensão de telemetria em `RouteResolution` / `RouteDecision`:**
   - Registrar `Action` (`RouteAction`), `PlannedTuple` vs `ExecutedTuple` (`provider/model/effort`), `ShadowPrice` do provedor escolhido e top-3 candidatos com `Propensity` e `TotalScore`.
2. **Contabilidade separada dos 4 buckets de tokens:**
   - Garantir que `Output + Reasoning`, `CacheWrite`, `CacheRead` e `FreshInput` sejam persistidos sem dupla contagem entre provedores (ex.: OpenAI inclui cacheados em `InputTokens`, Anthropic exclui — padrão já iniciado em `QuotaSample.From`).
3. **Métricas-chave de avaliação:**
   - Taxa de resolução no golden set ao vivo (`pass@1` e `pass^k`).
   - Custo total por tarefa resolvida (somando Lead + Subtasks + Failovers + Repairs).
   - Taxa de *cache hit* por sessão e taxa de falhas evitadas por cota/circuito aberto (`QuotaExhausted` após despacho).
   - Distribuição de escalonamento (`effort_up` vs `model_up` vs `provider_failover`).

---

## 7. Plano de Implementação em 5 Fases

### Fase 1 — Contratos, Política por Ação e Cálculo de Preço-Sombra
- **Escopo:** Criar os tipos puros de domínio e matemática de pontuação sem alterar nenhum fluxo existente de execução.
- **Arquivos a criar/alterar:**
  - Criar `src/Capataz.Core/Routing/RouteAction.cs`, `src/Capataz.Core/Routing/ActionRoutingPolicy.cs`, `src/Capataz.Core/Routing/ShadowPriceCalculator.cs`, `src/Capataz.Core/Routing/RouteScoreModels.cs`.
  - Alterar `src/Capataz.Core/CapatazOptions.cs` adicionando `MultidimensionalRoutingOptions` com default `Mode = "legacy"`.
- **Critério de aceite:** Cobertura de testes unitários para todos os regimes de `ShadowPriceCalculator` (ocioso, nominal, pressão exponencial, reserva crítica protegida vs não-protegida, `Money` em pico vs fora de pico) e `ActionRoutingPolicy`.
- **Verificação:**
  - `dotnet build Capataz.sln`
  - `dotnet test tests/Capataz.Tests/Capataz.Tests.csproj --filter "FullyQualifiedName~Routing"`

### Fase 2 — `UnifiedRouteSelector` em Modo `shadow`
- **Escopo:** Implementar `IRouteSelector` / `UnifiedRouteSelector` e acoplar em modo observacional (`shadow`) dentro de `RuleAdvisor` e `ModelPolicy`.
- **Arquivos a criar/alterar:**
  - Criar `src/Capataz.Core/Routing/UnifiedRouteSelector.cs` e `src/Capataz.Core/Events/RouteShadowComparison.cs` (ou campo opcional em `RouteResolution`).
  - Alterar `src/Capataz.Core/Jobs/RuleAdvisor.cs`, `src/Capataz.Core/Jobs/ModelPolicy.cs` e registro DI em `src/Capataz.Server/ServiceCollectionExtensions.cs`.
- **Critério de aceite:** Em `Mode = "shadow"`, zero mudança de comportamento observável nas rotas ativas; 100% das decisões registram o candidato selecionado pelo selector novo e a comparação com o legado.
- **Verificação:**
  - `dotnet build Capataz.sln`
  - `dotnet test tests/Capataz.Tests/Capataz.Tests.csproj`

### Fase 3 — Endurecimento de Elegibilidade e Integração de Reservas em Voo
- **Escopo:** Garantir que `WorkerCatalog`, `QuotaReservations` e `IWorkerHealth` alimentem o selector sem pontos cegos.
- **Arquivos a alterar:**
  - `src/Capataz.Core/Workers/WorkerCatalog.cs`: assegurar que `CircuitOpen` e falhas de configuração/saldo jamais retornem no fallback de lista vazia; aplicar `PriceCalculator.PeakMultiplier` apenas para `dsh` também no `RuleAdvisor`.
  - `src/Capataz.Core/Jobs/RouteSignalsProvider.cs`: propagar `QuotaScopes.HeldQuota` para todas as janelas compartilhadas de assinatura (mesmo antes de `QuotaWeightsFitted` estar ativo, usando peso conservador padrão por ação/esforço).
  - `src/Capataz.Core/Workers/WorkerHealth.cs` (onde `QuotaExhaustedMaxSeconds` é aplicado): respeitar `ResetsAt` real de sinais confiáveis (ex.: `AGY_ERROR` / `rate_limit_event`) sem truncar resets multi-dia.
- **Critério de aceite:** Testes simulando 4 workers concorrentes em assinatura a 85% validam que a reserva prévia bloqueia o 5º despacho não-protegido (`Direct`) mantendo `Plan`/`Repair` disponíveis; circuito aberto por 123h permanece fechado após 5h.
- **Verificação:**
  - `dotnet build Capataz.sln`
  - `dotnet test tests/Capataz.Tests/Capataz.Tests.csproj`

### Fase 4 — Ativação Progressiva (`Mode = "active"`) por Ação e Propagação Real de `Effort`
- **Escopo:** Ligar `UnifiedRouteSelector` como caminho ativo progressivamente (`Direct`/`Subtask` → `Failover` → `Plan`/`Lead` → `Review` → `Repair`) e garantir que o `Effort` escolhido chegue efetivamente às chamadas de `Codex`, `Claude`, `Gemini` e perfis `Antigravity`.
- **Arquivos a alterar:**
  - `src/Capataz.Core/Jobs/ModelPolicy.cs` (unificar `RouteAsync`, `LeadAsync`, `SubtaskAsync`, `CheapRepairAsync` e `EscalationAsync` chamando `IRouteSelector`).
  - `src/Capataz.Core/Jobs/JobScheduler.cs` (`TryPickFallbackAsync` passa a delegar para `IRouteSelector` com `IsFailover = true`).
  - `src/Capataz.Core/Jobs/DiffCritic.cs` (passar `RouteAction.Review` com `AuthorModelFamily`).
  - Workers correspondentes (`Claude*`, `Codex*`, `Gemini*`, `CommandWorker`) para assegurar mapeamento correto de `Effort` (`reasoning_effort` / `effort` / `thinking_level`).
- **Critério de aceite:** Testes de integração comprovam: (a) erro de provedor/cota dispara failover sem entrar em `RepairEngine`; (b) `Repair` tenta escalar `Effort` antes de trocar família na tentativa 1 e troca família na tentativa 2; (c) `Review` seleciona família distinta do autor quando disponível.
- **Verificação:**
  - `dotnet build Capataz.sln`
  - `dotnet test tests/Capataz.Tests/Capataz.Tests.csproj`

### Fase 5 — Calibração de $\hat{Q}$ com Decaimento, Avaliação Off-Policy e Limpeza do Legado
- **Escopo:** Introduzir decaimento exponencial nas estatísticas de histórico/reparo (`RepairStats` / `HistorySignal`), usar as propensidades gravadas para avaliar offline o impacto de pesos ($\lambda_p$, $\beta_{\text{cache}}$, $M_{\text{effort}}$) e remover ramificações legadas redundantes após validação em golden set ao vivo.
- **Arquivos a alterar:**
  - `src/Capataz.Core/Stats/RepairStats.cs` e `src/Capataz.Core/Stats/OffPolicy.cs`.
  - `src/Capataz.Core/Workers/ProviderRanking.cs` (reduzir ao wrapper mínimo compatível ou delegar ao `ShadowPriceCalculator`).
- **Critério de aceite:** Nenhuma regressão de taxa de resolução no golden set ao vivo em worktrees limpos; redução mensurável no custo por tarefa resolvida e queda de falhas por cota pós-despacho.
- **Verificação:**
  - `dotnet build Capataz.sln`
  - `dotnet test tests/Capataz.Tests/Capataz.Tests.csproj`
  - Avaliação comparativa em golden set ao vivo (`Mode = "active"` vs baseline `Mode = "legacy"`).

### Status da implementação
- Feito: Fases 1 a 4 em código (contratos, `ShadowPriceCalculator`, `UnifiedRouteSelector`, gravação shadow, endurecimento de elegibilidade/reservas, propagação de effort no Gemini, integração em `ModelPolicy`, failover do `JobScheduler` e `DiffCritic`). DI registrada em `ServiceCollectionExtensions.cs`; `Capataz:Router:Multidimensional:Mode = "shadow"` no `appsettings.json` (comparações gravadas, comportamento inalterado).
- Fora (pendente): golden set ao vivo para validar `Mode = "active"`; Fase 5 (decaimento de `RepairStats`, avaliação off-policy) e limpeza do legado.
