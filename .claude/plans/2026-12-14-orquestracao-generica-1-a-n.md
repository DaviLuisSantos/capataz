# Plano: Orquestração Genérica 1..N Providers

**Objetivo:** Tornar o seletor de rotas e os perfis do Capataz genéricos para operar com **1 provider** (ex.: só Claude, só Codex, só Gemini) ou **N providers** (assinaturas + APIs pay-per-token + modelos free), economizando cota/dinheiro sem perda de qualidade.

**Referência técnica:** `research_notes/Orquestrador e roteador de IAs/2026-12-14-orquestracao-generica-1-a-n-providers.md`

---

## Regras Rígidas para o Executor

1. **Execute 1 tarefa por vez**, estritamente na ordem **T1 → T2 → T3 → T4 → T5**.
2. **Não edite nem refatore arquivos fora da lista explícita da tarefa atual.**
3. **Preserve 100% da compatibilidade de assinaturas públicas existentes:** qualquer novo parâmetro em record ou construtor deve ir **no final** com valor default (`= null`).
4. **Não avance de tarefa antes da verificação passar.** Ao terminar cada tarefa, execute exatamente o comando de build + teste especificado nela e confirme 0 erros e 0 falhas.
5. **Não altere testes existentes** a menos que a tarefa peça explicitamente. Crie novos arquivos de teste conforme listado.

---

## T1 — Contratos e Opções

**Arquivos permitidos:**
- `src/Capataz.Core/CapatazOptions.cs`
- `src/Capataz.Core/Routing/RouteScoreModels.cs`
- `src/Capataz.Core/Jobs/ModelPolicy.cs`

**Passos exatos:**
1. Em `src/Capataz.Core/CapatazOptions.cs`, dentro da classe `MultidimensionalRoutingOptions`, adicione as 3 propriedades abaixo (logo após `QualityPriors`):
   ```csharp
   public int CacheBonusFullTokens { get; set; } = 30_000;

   public Dictionary<string, Dictionary<string, double>> ModelCostWeights { get; set; } = new(StringComparer.OrdinalIgnoreCase)
   {
       ["claude"] = new(StringComparer.OrdinalIgnoreCase) { ["haiku"] = 0.25, ["sonnet"] = 1.0, ["opus"] = 2.5 },
       ["dsh"] = new(StringComparer.OrdinalIgnoreCase) { ["flash"] = 0.4, ["pro"] = 1.0 },
       ["gemini"] = new(StringComparer.OrdinalIgnoreCase) { ["hydrogen"] = 0.4, ["carbon"] = 1.0 },
       ["codex"] = new(StringComparer.OrdinalIgnoreCase) { ["luna"] = 0.7, ["terra"] = 1.0 }
   };

   public Dictionary<string, double> ComplexityQualityFloors { get; set; } = new(StringComparer.OrdinalIgnoreCase)
   {
       [Complexities.Trivial] = 0.65,
       [Complexities.Simple] = 0.72,
       [Complexities.Moderate] = 0.78,
       [Complexities.Complex] = 0.86
   };
   ```
2. Em `src/Capataz.Core/Routing/RouteScoreModels.cs`, no record `RouteSelectionRequest`, adicione no **final** o parâmetro opcional:
   `string? Complexity = null`
3. Em `src/Capataz.Core/Jobs/ModelPolicy.cs`, no record `PolicyRequest`, adicione no **final** o parâmetro opcional:
   `string? Complexity = null`

**Verificação T1:**
```powershell
dotnet build Capataz.sln
```
Critério de pronto: build passa com 0 erros e nenhum comportamento alterado.

---

## T2 — Pesos de custo por modelo, piso por complexidade e cache proporcional no `UnifiedRouteSelector`

**Depende de:** T1

**Arquivos permitidos:**
- `src/Capataz.Core/Routing/UnifiedRouteSelector.cs`
- `tests/Capataz.Tests/RoutingGenericSelectorTests.cs` (novo arquivo)

**Passos exatos:**
1. Em `src/Capataz.Core/Routing/UnifiedRouteSelector.cs`:
   - Adicione dois helpers estáticos privados (usando o mesmo padrão de longest substring match de `QualityPrior`):
     - `ModelCostWeight(string provider, string? model, int modelIndex, MultidimensionalRoutingOptions md)`:
       - Procura `provider` em `md.ModelCostWeights`. Se encontrar e `model` não for vazio, busca a chave != `"*"` de maior comprimento contida em `model` (`OrdinalIgnoreCase`); se achar, retorna o peso; senão verifica `"*"`.
       - Fallback quando não encontrar no dicionário: `modelIndex == 0 ? 1.0 : AdvancedModelCost`.
     - `ComplexityFloor(string? complexity, MultidimensionalRoutingOptions md)`:
       - Se `string.IsNullOrWhiteSpace(complexity)` retorna `0.0`.
       - Procura `complexity.Trim()` em `md.ComplexityQualityFloors`; retorna o valor ou `0.0`.
   - No loop de `Phase D` (onde calcula `baseCost`):
     - Troque `(tier == 0 ? 1.0 : AdvancedModelCost)` por `ModelCostWeight(entry.Name, candidate.Model, tier, md)`.
     - Mantenha `var baseCost = free ? 0.0 : entry.CostRank / 100.0 * peak * modelWeight;`.
   - No cálculo de `cacheBonus`:
     - Se `cacheHit` for `true` e `request.PromptTokens is > 0`:
       `var cacheScale = Math.Clamp((double)request.PromptTokens.Value / Math.Max(1, md.CacheBonusFullTokens), 0.25, 2.0);`
       `var cacheBonus = policy.CacheAffinityBonus * cacheScale;`
     - Se `cacheHit` for `true` e `request.PromptTokens` for `null` ou `<= 0`, mantenha `policy.CacheAffinityBonus`.
   - No filtro de `MinQualityFloor` (logo após o loop `foreach (var (candidate, modelIndex) in candidates)`):
     - Calcule `var floor = Math.Max(policy.MinQualityFloor, ComplexityFloor(request.Complexity, md));`
     - Substitua `policy.MinQualityFloor` por `floor` nas duas linhas do `if (floor > 0 && scored.Any(s => s.Score.QualityEstimate >= floor))`.
2. Crie `tests/Capataz.Tests/RoutingGenericSelectorTests.cs` (seguindo o padrão xUnit de `RoutingSelectorTests.cs`) cobrindo 3 testes:
   - `ModelCostWeights_PricesHaikuCheaperThanSonnetAndOpus`: verificar nos `Ranked` que `EffectiveCost` segue `haiku < sonnet < opus` para o mesmo `effort`.
   - `ComplexityFloor_FiltersLowTierOnComplexAndAllowsCheapOnTrivial`: com `claude` e `WeighAllModels=true`, verificar que `Complexity="complex"` seleciona `opus` (pois `haiku`/`sonnet` ficam abaixo de `0.86` em `low`/`medium` ou são filtrados pelo piso), enquanto `Complexity="trivial"` com pressão de cota aceita `haiku`.
   - `CacheBonus_ScalesWithPromptTokens`: comparar `TotalScore` ou `CacheBonus` do candidato `PreviousModel` quando `PromptTokens = 60_000` vs `PromptTokens = 5_000`, garantindo bônus estritamente maior para `60_000`.

**Verificação T2:**
```powershell
dotnet build Capataz.sln && dotnet test tests/Capataz.Tests/Capataz.Tests.csproj --no-build --filter "FullyQualifiedName~Routing"
```
Critério de pronto: todos os testes `Routing*` passam sem regressões.

---

## T3 — Gasto mensal real de `Money` no `UnifiedRouteSelector`

**Depende de:** T2

**Arquivos permitidos:**
- `src/Capataz.Core/Routing/UnifiedRouteSelector.cs`
- `tests/Capataz.Tests/RoutingGenericMoneyTests.cs` (novo arquivo)

**Passos exatos:**
1. Em `src/Capataz.Core/Routing/UnifiedRouteSelector.cs`:
   - Adicione `IBudgetGuard? budget = null` como último parâmetro opcional do construtor primário de `UnifiedRouteSelector`:
     ```csharp
     public sealed class UnifiedRouteSelector(
         IWorkerCatalog catalog,
         IOptions<CapatazOptions> options,
         IRouteSignals? signals = null,
         IQuotaReservations? reservations = null,
         IWorkerHealth? health = null,
         TimeProvider? time = null,
         IBudgetGuard? budget = null) : IRouteSelector
     ```
   - Adicione um método privado `ReadMonthMoneySpentAsync(DateTimeOffset now, CancellationToken ct)` que, se `budget is null`, retorna `0m`; senão chama `await budget.MoneySpentAsync(new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, TimeSpan.Zero), now, ct).ConfigureAwait(false)` dentro de `try/catch (Exception) when (!ct.IsCancellationRequested)` retornando `0m` em caso de erro.
   - Em `SelectAsync`, antes de calcular `pressures`: se `entries.Any(e => e.Billing == WorkerBilling.Money)` for verdadeiro, leia `var monthSpentUsd = await ReadMonthMoneySpentAsync(now, ct).ConfigureAwait(false);`, caso contrário `0m`.
   - Passe `monthSpentUsd` para `Pressure(entry, routeSignals, o, monthSpentUsd)` e de lá para `ShadowPriceCalculator.ForMoney(entry.Name, monthSpentUsd, outstanding, o.Budget.MonthlyMoneyUsd, router.Bandit.LambdaPerUsd, router)`.
   - Em `LeadPlanCost`, mantenha chamada passando `0m` (ou reuse `monthSpentUsd` se disponível como parâmetro opcional `decimal monthSpentUsd = 0m` em `Pressure`).
2. Crie `tests/Capataz.Tests/RoutingGenericMoneyTests.cs` com um fake de `IBudgetGuard` que retorna um gasto mensal próximo de `MonthlyMoneyUsd` (ex.: `MonthlyMoneyUsd = 100m`, `MoneySpentAsync` retorna `95m`):
   - Teste 1: `MoneySpentAsync` eleva `ShadowPrice` comparado a quando retorna `0m`.
   - Teste 2: quando `MoneySpentAsync` >= `CriticalReservePercent` (ex.: `95m` de `100m`), ação não protegida (`Direct`) sofre soft-block do worker `Money` (vai para o próximo worker elegível ou retorna `QuotaExhausted`).

**Verificação T3:**
```powershell
dotnet build Capataz.sln && dotnet test tests/Capataz.Tests/Capataz.Tests.csproj --no-build --filter "FullyQualifiedName~Routing"
```
Critério de pronto: todos os testes `Routing*` passam.

---

## T4 — Propagar `Complexity` até `ModelPolicy` e `UnifiedRouteSelector`

**Depende de:** T1

**Arquivos permitidos:**
- `src/Capataz.Core/Jobs/ModelPolicy.cs`
- `src/Capataz.Core/Jobs/JobRunner.cs`
- `src/Capataz.Core/Jobs/JobScheduler.cs`
- `tests/Capataz.Tests/RoutingGenericComplexityTests.cs` (novo arquivo)

**Passos exatos:**
1. Em `src/Capataz.Core/Jobs/ModelPolicy.cs`, no método `RouteMultidimensionalAsync` onde instancia `new RouteSelectionRequest(...)` (por volta da linha 112), passe `Complexity: request.Complexity ?? created?.Decision?.Complexity` no argumento nomeado `Complexity`.
2. Em `src/Capataz.Core/Jobs/JobRunner.cs` (linha ~352, onde cria `new PolicyRequest(CallRole.Lead, ...)`), adicione `Complexity: job.Decision?.Complexity`.
3. Em `src/Capataz.Core/Jobs/JobScheduler.cs`, nos pontos onde instancia `new PolicyRequest(CallRole.Subtask, ...)` (linhas ~363, ~607, ~704), adicione `Complexity: job.Decision?.Complexity`.
4. Crie `tests/Capataz.Tests/RoutingGenericComplexityTests.cs` com um fake de `IRouteSelector` que captura o `RouteSelectionRequest` recebido e valida que:
   - `ModelPolicy.ChooseAsync` com `PolicyRequest(..., Complexity: "complex")` repassa `Complexity == "complex"` para `IRouteSelector.SelectAsync`.

**Verificação T4:**
```powershell
dotnet build Capataz.sln && dotnet test tests/Capataz.Tests/Capataz.Tests.csproj --no-build --filter "FullyQualifiedName~Routing|FullyQualifiedName~ModelPolicy|FullyQualifiedName~LeadComplexity"
```
Critério de pronto: todos os testes filtrados passam.

---

## T5 — Generalizar `Profiles.cs` para qualquer único provider (`SingleProvider`)

**Depende de:** T1

**Arquivos permitidos:**
- `src/Capataz.Core/Profiles.cs`
- `src/Capataz.Core/Jobs/JobService.cs`
- `tests/Capataz.Tests/SingleProviderProfileTests.cs` (novo arquivo)

**Passos exatos:**
1. Em `src/Capataz.Core/Profiles.cs`:
   - Adicione o método público:
     ```csharp
     public static bool IsSingleProvider(CapatazOptions o, out string? workerName)
     ```
     Regras exatas:
     - Se `string.Equals(o.Profile, ClaudeOnly, StringComparison.OrdinalIgnoreCase)`: `workerName = Claude; return true;`
     - Se `!string.Equals(o.Profile, Auto, StringComparison.OrdinalIgnoreCase)`: `workerName = null; return false;`
     - Conte os workers habilitados em `WorkerDefaults.KnownNames(o)`:
       um worker `n` está habilitado quando `WorkerDefaults.IsEnabled(n, o) && !(string.Equals(n, "gemini", StringComparison.OrdinalIgnoreCase) && !o.Gemini.Enabled)`.
     - Se a lista de habilitados tiver `Count == 1`, `workerName = enabled[0]; return true;`.
     - Caso contrário, `workerName = null; return false;`.
   - Atualize `IsClaudeOnly(CapatazOptions o)` para:
     `return IsSingleProvider(o, out var single) && string.Equals(single, Claude, StringComparison.OrdinalIgnoreCase);`
   - Atualize `Apply(CapatazOptions o)` para usar `if (!IsSingleProvider(o, out var single) || string.IsNullOrWhiteSpace(single)) return;`:
     - Garanta a entrada `o.Workers[single]` (`WorkerEntryOptions`).
     - Defina `entry.Direct ??= false; entry.CheapRepair ??= true;`.
     - Se `string.Equals(single, Claude, StringComparison.OrdinalIgnoreCase)`, defina `entry.Description ??= ClaudeDescription;`.
     - Mantenha a ativação de `routing.Mode = RoutingModes.Active` e `WeighAllEfforts ??= true` / `WeighAllModels ??= true` para `Direct, Subtask, Answer, Plan` exatamente como já está.
2. Em `src/Capataz.Core/Jobs/JobService.cs` (linha ~84, `FallbackWorkers`):
   - Troque `options?.Value is { } o && Profiles.IsClaudeOnly(o) ? ["claude"] : DefaultAllowedWorkers;`
   - Por `options?.Value is { } o && Profiles.IsSingleProvider(o, out var single) && single is not null ? [single] : DefaultAllowedWorkers;`
3. Crie `tests/Capataz.Tests/SingleProviderProfileTests.cs` validando:
   - Apenas `codex` habilitado com `Profile = "auto"` → `IsSingleProvider` retorna `true` (`"codex"`), `IsClaudeOnly` retorna `false`, `Apply` liga `Mode = "active"` e `WeighAllModels = true` em `Direct`/`Subtask`.
   - Apenas `gemini` habilitado (`Gemini.Enabled = true`) → `IsSingleProvider` retorna `true` (`"gemini"`).
   - Apenas `claude` habilitado → `IsSingleProvider` retorna `true` (`"claude"`) e `IsClaudeOnly` retorna `true`.
   - Dois workers habilitados (`claude` + `codex`) → `IsSingleProvider` retorna `false`.

**Verificação T5 (final):**
```powershell
dotnet build Capataz.sln && dotnet test tests/Capataz.Tests/Capataz.Tests.csproj --no-build --filter "FullyQualifiedName~Profile|FullyQualifiedName~Routing|FullyQualifiedName~ModelPolicy|FullyQualifiedName~LeadComplexity"
```
Critério de pronto: build limpo e 100% dos testes filtrados passando.
