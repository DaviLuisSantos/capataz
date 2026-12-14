# Orquestração Genérica de 1 a N Providers no Capataz

**Data:** 2026-12-14  
**Escopo:** Análise arquitetural da orquestração atual (`Capataz.Core`) + pesquisa de estado da arte (RouteLLM, FrugalGPT, Prompt Caching, Pacing de Assinaturas) + proposta de unificação para 1..N providers.

---

## 1. Resumo Executivo

O Capataz já possui uma base sólida para roteamento multidimensional em `UnifiedRouteSelector` (`Q̂ - λ·Ĉ - PlanPenalty + CacheBonus - Latency`), com cálculo contínuo de preço-sombra (`ShadowPriceCalculator`) para assinaturas perecíveis (5h/7d) e APIs pagas por uso (`Money`), além de políticas por ação (`ActionRoutingPolicy`).

Entretanto, a lógica atual opera sob uma **dicotomia implícita**:
- **Modo Multi-Provider:** trata o `claude` como worker proibido no fluxo comum (`Direct = true`, `CheapRepair = false`, `CostRank = 90`, `WeighAllModels = false`), com múltiplos desvios específicos em `ModelPolicy.cs`.
- **Modo Single-Provider ("só Claude"):** contorna essas travas via `Profiles.IsClaudeOnly`, ativando `Direct = false`, `CheapRepair = true`, `Mode = active` e `WeighAllModels/WeighAllEfforts = true` exclusivamente quando apenas o Claude está habilitado.

O objetivo da arquitetura genérica **1..N providers** é eliminar essa dicotomia: tratar **qualquer configuração** (1 assinatura Claude, 1 assinatura Codex, 1 API, ou N assinaturas + APIs + modelos `:free`) sob o **mesmo modelo matemático e operacional**, garantindo:
1. **Para quem tem 1 assinatura (ex.: só Claude):** máxima economia de cota perecível 5h/7d direcionando tarefas triviais/mecânicas para tiers baratos (`haiku`/`low`) e preservando o orçamento nobre para `Plan`, `Review` e tarefas `complex` (`opus`/`high`) sem perder qualidade.
2. **Para quem tem N providers (assinaturas + APIs + free):** arbitragem contínua entre cota ociosa de assinatura (que expira se não for usada), modelos `:free` para tarefas simples e APIs `Money` ou modelos `frontier` apenas quando a qualidade exigida justifica o custo.

---

## 2. Diagnóstico do Código Atual

A inspeção direta do código em `src/Capataz.Core` revela cinco acoplamentos que impedem a generalização de 1 a N providers:

### 2.1. Modo "1 provider" acoplado exclusivamente ao Claude (`Profiles.cs`)
- `src/Capataz.Core/Profiles.cs` define `IsClaudeOnly(CapatazOptions o)` e `Apply(CapatazOptions o)`.
- Se o usuário habilitar apenas `codex`, apenas `gemini` ou apenas `openrouter`, `IsClaudeOnly` retorna `false` e o sistema não liga `Mode = active`, `WeighAllModels`, `WeighAllEfforts` nem ajusta `Direct`/`CheapRepair`.
- Em `src/Capataz.Core/Jobs/JobService.cs` (`FallbackWorkers`, linha 84), o fallback padrão também checa `Profiles.IsClaudeOnly(o) ? ["claude"] : DefaultAllowedWorkers`.

### 2.2. Viés hardcoded contra o Claude (`WorkerCatalog.cs` e `ModelPolicy.cs`)
- Em `src/Capataz.Core/Workers/WorkerCatalog.cs` (linhas 98–100), `WorkerDefaults.Defaults` define `claude` com `Direct: true, CheapRepair: false, CostRank: 90`.
- Em `src/Capataz.Core/Jobs/ModelPolicy.cs`, há diversos desvios explícitos por nome (`ClaudeName = "claude"`, `ForceClaude`, `Is(worker, ClaudeName)`, `Profiles.IsClaudeOnly(Current)`, `CheckClaudeCallAsync`).
- Isso força a manutenção de dois pipelines mentais distintos: um para multi-provider (com Claude bloqueado por padrão) e outro para `claude-only` (liberando Claude via override de perfil).

### 2.3. Precificação binária de modelos e filtro literal de `"haiku"` (`UnifiedRouteSelector.cs`)
- Em `src/Capataz.Core/Routing/UnifiedRouteSelector.cs` (linhas 144–146), o custo do modelo é binário:
  `var baseCost = free ? 0.0 : entry.CostRank / 100.0 * peak * (tier == 0 ? 1.0 : AdvancedModelCost);` (onde `AdvancedModelCost = 1.6`).
- Na prática, a diferença de custo/consumo entre `haiku`, `sonnet` e `opus` (ou entre `deepseek-flash` e `deepseek-v4-pro`) é de **3× a 15×**, não apenas `1.0` vs `1.6`.
- Além disso, `Models()` (linhas 311–323) contém um filtro literal `Where(m => !string.Equals(m, "haiku", ...))` quando `!policy.WeighAllModels`, acoplando uma regra de catálogo diretamente ao seletor genérico.

### 2.4. Ausência da complexidade da tarefa no seletor (`RouteScoreModels.cs` / `UnifiedRouteSelector.cs`)
- `ClaudeRouter` e `JobRunner` já utilizam `Decision.Complexity` (`trivial | simple | moderate | complex`) para escolher o tier do `Lead` (`LeadOptions.ByComplexity`).
- Porém, `RouteSelectionRequest` (`src/Capataz.Core/Routing/RouteScoreModels.cs`) e `PolicyRequest` (`src/Capataz.Core/Jobs/ModelPolicy.cs`) **não carregam `Complexity`**.
- Sem `Complexity`, o `UnifiedRouteSelector` aplica o mesmo `MinQualityFloor` da `ActionRoutingPolicy` para uma edição trivial de 3 linhas e para uma refatoração crítica multi-arquivo. Com isso, ou ele deixa modelos fracos passarem em tarefas complexas, ou bloqueia modelos baratos em tarefas triviais.

### 2.5. `Money` sem gasto mensal real e `CacheAffinityBonus` constante
- Em `src/Capataz.Core/Routing/UnifiedRouteSelector.cs` (linhas 271–276), `Pressure()` chama `ShadowPriceCalculator.ForMoney(entry.Name, 0m, outstanding, o.Budget.MonthlyMoneyUsd, ...)`, passando `spentMonthUsd: 0m` hardcoded, apesar de `IBudgetGuard` (`src/Capataz.Core/Budget/IBudgetGuard.cs`) já expor `MoneySpentAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)`.
- Em `UnifiedRouteSelector.cs` (linhas 157–162), `cacheBonus` é um valor fixo (`policy.CacheAffinityBonus`, default `0.08`) independente de `request.PromptTokens`, subestimando o custo de *cold cache* em sessões grandes.

---

## 3. Fundamentos de Pesquisa e Mercado (Deep Search)

A síntese das referências modernas de otimização de custos e qualidade em agentes de código (RouteLLM, FrugalGPT, arquitetura de prompt caching e pacing de cota) aponta quatro princípios essenciais:

### 3.1. Roteamento (Single-Shot) vs Cascata (Multi-Step) — Consenso Híbrido
- **LLM Routing (RouteLLM / LMSYS):** classifica o prompt antes da execução e envia diretamente ao menor tier capaz de atingir a qualidade esperada. Tem latência mínima (1 chamada), mas depende da acurácia da estimativa inicial de complexidade.
- **LLM Cascading (FrugalGPT / Stanford):** tenta o tier mais barato e, se falhar na verificação/confiança, escala para o tier superior. Alcança economias de até 70–90% em tráfego heterogêneo, mas paga latência extra quando erra para baixo.
- **Consenso Híbrido:** usar **Roteamento guiado por complexidade** na Tentativa 1 (protegido por `MinQualityFloor(Action, Complexity)`) e **Cascata de Escalada** no Reparo (`Attempt 1 → escalar effort/tier`, `Attempt 2 → frontier / outra família`).

### 3.2. A Armadilha do Roteamento (*Routing Trap*) e Economia de Prompt Caching
- Agentes de código operam em loops multi-turno com system prompts extensos, árvores de arquivos e histórico acumulado.
- Provedores como a Anthropic oferecem descontos de ~90% em tokens em cache.
- **Implicação crítica:** trocar para um modelo nominalmente mais barato no meio de uma sessão quente (>30k tokens em cache) causa um *cache miss* completo (re-leitura a 100% do preço de input), frequentemente saindo **mais caro** do que manter o mesmo `(Provider, Model)` aquecido. Logo, o bônus de afinidade de cache deve escalar proporcionalmente a `PromptTokens`.

### 3.3. Assinaturas Perecíveis vs Pay-Per-Token (`Money`) vs Modelos `:free`
- **Assinatura perecível (5h / 7d):** cota não consumida até o reset é desperdiçada. Quando `UnderPace == true`, o custo marginal real é próximo de zero (`IdleShadowPrice`), logo a assinatura ociosa deve ser aproveitada antes de gastar dólares em APIs `Money`. Quando `PacedPercent` ultrapassa a curva de aviso (`EffectiveWarnAtPercent`), `λ` cresce exponencialmente e empurra ações não protegidas (`Direct`, `Subtask`, `Triage`) para tiers leves (`haiku`) ou outros pools.
- **API `Money`:** cada dólar é não-perecível. O preço-sombra precisa refletir o orçamento mensal real (`MoneySpentAsync` + `Outstanding`), não apenas reservas em voo.
- **Modelos `:free`:** custo marginal zero; excelentes para `Triage`, `Scout` e `trivial`, desde que barateados pelo piso de qualidade para não degradar tarefas `moderate` ou `complex`.

---

## 4. Arquitetura Alvo Genérica (1..N Providers)

A unidade de decisão do orquestrador passa a ser a tupla **`(QuotaPool, Model, Effort)`**, avaliada uniformemente para 1 ou N providers:

1. **Pesos de custo explícitos por modelo (`ModelCostWeights`):**
   - Cada modelo tem um multiplicador de custo configurável via dicionário `Provider → ModelPattern → Weight` (longest match, análogo a `QualityPriors`), substituindo o binário `1.0 vs 1.6`.
   - Exemplo padrão: `claude`: `haiku = 0.25`, `sonnet = 1.0`, `opus = 2.5`; `dsh`: `flash = 0.4`, `pro = 1.0`; `gemini`: `hydrogen = 0.4`, `carbon = 1.0`; `codex`: `luna = 0.7`, `terra = 1.0`.
   - Modelos `:free` mantêm custo base `0.0`.

2. **Piso de qualidade dinâmico por `(Action, Complexity)` (`ComplexityQualityFloors`):**
   - `RouteSelectionRequest` e `PolicyRequest` recebem `string? Complexity = null`.
   - O piso efetivo passa a ser `Math.Max(policy.MinQualityFloor, ComplexityFloor(request.Complexity))`.
   - Defaults recomendados:
     - `trivial`: `0.65` (permite `haiku/low`, `openrouter:free`, `deepseek-flash`)
     - `simple`: `0.72` (permite `sonnet/low`, `gemini-4-hydrogen`, `gpt-6-luna`)
     - `moderate`: `0.78` (favorece `sonnet/medium`, `deepseek-v4-pro`, `codex`)
     - `complex`: `0.86` (exige tiers `frontier` como `opus`, `gpt-5.6-terra`, `gemini-4-carbon`)

3. **Detecção genérica de topologia (`SingleProvider` vs `MultiProvider`):**
   - `Profiles.IsSingleProvider(CapatazOptions o, out string? workerName)` detecta se exatamente 1 worker conhecido está habilitado (mantendo `IsClaudeOnly` como compatibilidade quando esse único worker for `"claude"`).
   - Quando há apenas 1 provider ativo (seja Claude, Codex, Gemini ou outro), `Profiles.Apply` garante automaticamente `Direct ??= false`, `CheapRepair ??= true`, `Mode = Active`, `WeighAllModels ??= true` e `WeighAllEfforts ??= true` para esse worker.

4. **Cache-awareness proporcional a `PromptTokens`:**
   - Quando `PromptTokens` é conhecido (> 0), o `CacheAffinityBonus` é multiplicado por `Math.Clamp(PromptTokens / CacheBonusFullTokens, 0.25, 2.0)` (com `CacheBonusFullTokens = 30_000` por padrão).
   - Sessões pequenas (< 10k tokens) trocam livremente para modelos mais baratos; sessões grandes (> 30k–60k tokens) preservam a localidade de cache do modelo anterior, exceto sob pressão crítica de cota.

5. **Pressão de `Money` alimentada por histórico real:**
   - `UnifiedRouteSelector` recebe `IBudgetGuard? budget = null` (opcional) e consulta `budget.MoneySpentAsync(startOfMonth, now, ct)` quando houver candidatos `WorkerBilling.Money`, tornando a competição entre assinatura e API pagante financeiramente fiel.

---

## 5. Matriz Comparativa de Comportamento (1 Provider vs N Providers)

| Cenário / Ação | 1 Provider (ex.: só assinatura Claude) | N Providers (Claude + Codex + APIs + Free) |
| :--- | :--- | :--- |
| **Triage / Scout / Trivial** (`floor: 0.65`) | `claude/haiku/low` (poupa ~75–80% da cota 5h/7d) | `openrouter:free` ou `dsh/deepseek-flash` / `gemini-4-hydrogen` |
| **Subtask Simple** (`floor: 0.72`) | `claude/sonnet/low` | Assinatura ociosa (`codex/luna` ou `claude/sonnet`) ou API barata |
| **Subtask Moderate** (`floor: 0.78`) | `claude/sonnet/medium` | Assinatura com menor `λ` ou `dsh/deepseek-v4-pro` |
| **Plan / Complex** (`floor: 0.86`) | `claude/opus/high` (qualidade protegida pelo piso) | Melhor `frontier` disponível (`opus`, `terra`, `carbon`) com menor `λ` |
| **Repair Rung 1 → Rung 2** | Rung 1: sobe `effort`/tier (`sonnet → opus`) no mesmo pool | Rung 1: sobe `effort` no mesmo pool; Rung 2: troca para outra família `frontier` |
| **Assinatura principal a 85%** | `λ` alto empurra tarefas leves p/ `haiku` e reserva cota p/ `Plan`/`Complex` | `λ` alto transborda não-protegidos para outro pool/API e protege `Plan`/`Review` |
| **Assinatura ociosa (`UnderPace`)** | `λ = 0.08` libera uso de `sonnet/opus` antes do reset | `λ = 0.08` prioriza assinatura perecível sobre API `Money` |
| **Sessão quente (`PromptTokens = 60k`)** | Bônus de cache dobrado evita troca desnecessária de modelo | Mantém `(provider, model)` anterior salvo pressão crítica de cota |
