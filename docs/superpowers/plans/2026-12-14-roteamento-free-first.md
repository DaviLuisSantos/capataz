# Roteamento Free-First e Monitoramento de Cotas Gratuitas — Implementation Plan

## Situação em 28/12/2026

- Feito: Ondas 0 a 3: `Budget/FreeQuotaTracker.cs`, `Gemini:FreeTierOnly` no `doctor`, `FreeQuotas` no `/budget` (`StatsEndpoints.cs`),
- testes `FreeFirst*`, `FreeQuotaTracker` e `FreeTierOptions`. `GET /free/usage` não existe no código com esse caminho.
- Feito no plano de pendências (28/12, T2): limite diário dos provedores compatíveis e NVIDIA NIM (#56). Uso com chave real não confirmado.
- Uso real do roteamento grátis e a economia obtida: não confirmado (medição).

> **For agentic workers (inclusive modelos gratuitos):** Execute **uma tarefa por vez** (`FF-T01` → `FF-T08`), seguindo a ordem das ondas. Leia apenas os arquivos listados na tarefa e seus arquivos-modelo de referência. Ao terminar cada tarefa, rode o comando de verificação exato, marque `[x]` no checklist e faça **1 commit dedicado** antes de passar para a próxima.

**Goal:** Priorizar automaticamente APIs gratuitas (**OpenRouter `:free`** com conta de 1.000 RPD e **Google AI Studio Free Tier** com `gemini-4-hydrogen` / `gemini-3.5-flash-lite`) sempre que atenderem ao pedido — especialmente em tarefas simples e quando as subscriptions (**Antigravity** / **Claude** / **Codex**) estiverem sob pressão de cota — mantendo monitoramento persistente de RPM/TPM/RPD das APIs gratuitas e guardrail rígido contra cobrança acidental no AI Studio.

**Architecture:**
- `WorkerBilling.Free` + `ShadowPriceCalculator.ForFreeTier` para separar providers gratuitos de `Money` (pay-per-use) e `Subscription`.
- `IFreeQuotaTracker` / `FreeQuotaTracker` em `src/Capataz.Core/Budget/` com contadores thread-safe (RPM, TPM, RPD), janelas de reset por fuso (`UTC` para OpenRouter, `America/Los_Angeles` com fallback `"Pacific Standard Time"` para Gemini AI Studio) e persistência via `IEventStore` (stream `"free-quota"`, sem exigir migration EF Core).
- Guardrail `FreeTierOnly` no `GeminiClient` + instrumentação em `OpenRouterClient` e `GeminiClient`.
- Emissão de `QuotaSignal` de cotas gratuitas em `RouteSignalsProvider`, ajuste de `ProviderRanking` (`LeadPlanPenalty` e `PreferIdle`) e `UnifiedRouteSelector` (Free-First + migração automática sob pressão de subscription).
- Exposição em `BudgetStatus`, `GET /budget`, `GET /free/usage` e `capataz doctor`.

**Tech Stack:** .NET 10 (Minimal API, `IEventStore`, xUnit), `TimeProvider` (para testes determinísticos de janela e fuso horário).

**Referência relacionada:** [Issue #56](https://github.com/DaviLuisSantos/capataz/issues/56) — catálogo de futuros providers gratuitos adicionais (NVIDIA NIM, Cerebras, Groq, Cloudflare Workers AI, Mistral, SambaNova, Cohere).

---

## Global Constraints & Regras para Workers Free

- **Zero migrations EF Core:** persistir eventos de uso gratuito no `IEventStore` (stream `"free-quota"`, seguindo o padrão de `src/Capataz.Core/Budget/QuotaLog.cs`) para evitar conflitos de snapshot.
- **Retrocompatibilidade:** todos os novos parâmetros de construtores e novos campos em records públicos (`BudgetStatus`, `WorkerEntry`, `RankContext`, `GeminiResponse`) devem ter **valor default ao final da assinatura**, garantindo que nenhum teste existente quebre por assinatura.
- **Testes determinísticos:** usar sempre `TimeProvider` injetado (`_time.GetUtcNow()` / `_time.GetTimestamp()`); nunca usar `DateTimeOffset.UtcNow` direto em lógica de janela ou reset.
- **Escopo estrito por tarefa:** leia e edite **apenas** os arquivos listados na tarefa atual (e os arquivos-modelo indicados para copiar o estilo).
- **Commits:** 1 commit atômico por tarefa (`FF-T01` a `FF-T08`), seguindo Conventional Commits, **sem menção a IA ou Claude**.
- **Verificação final obrigatória:** `dotnet build Capataz.sln && dotnet test tests/Capataz.Tests/Capataz.Tests.csproj`.

## Review Focus

1. **Guardrail `FreeTierOnly`:** nenhuma chamada HTTP sai do `GeminiClient` para `gemini-4-carbon` ou `gemini-4-neon` quando `Gemini.FreeTierOnly == true`.
2. **Contabilização fiel de `429`:** no OpenRouter, tentativas que retornam HTTP `429` **também** incrementam `UsedRequestsToday` (pois a cota de 1.000 RPD do OpenRouter conta erros); o marcador `free-models-per-day` abre o circuito do provider inteiro até `00:00 UTC`.
3. **Fuso de reset correto:** OpenRouter reseta às `00:00 UTC`; Gemini AI Studio reseta às `00:00 America/Los_Angeles` (usar helper com `TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles")` e fallback `"Pacific Standard Time"` para compatibilidade Windows/Linux).
4. **Free-First real:** tarefas simples elegíveis escolhem `opencode` / `gemini` free mesmo se uma subscription estiver ociosa (`PreferIdle` não deixa subscription passar na frente de `WorkerBilling.Free`); acima de `WarnAtPercent` / `CriticalReservePercent`, tarefas médias migram automaticamente para o pool gratuito.

---

## Checklist de Ondas

- [x] **Onda 0 (Config & Guardrail Gemini Free):** `FF-T01` → `FF-T02` | Verificação: `dotnet test tests/Capataz.Tests/Capataz.Tests.csproj --filter "FullyQualifiedName~FreeTierOptions|FullyQualifiedName~GeminiFreeGuardrail"`
- [x] **Onda 1 (Monitoramento de Cotas Gratuitas):** `FF-T03` → `FF-T04` | Verificação: `dotnet test tests/Capataz.Tests/Capataz.Tests.csproj --filter "FullyQualifiedName~FreeQuotaTracker|FullyQualifiedName~FreeQuotaClientIntegration"`
- [x] **Onda 2 (Roteamento Free-First & Pressão de Cota):** `FF-T05` → `FF-T06` | Verificação: `dotnet test tests/Capataz.Tests/Capataz.Tests.csproj --filter "FullyQualifiedName~FreeTierShadowPrice|FullyQualifiedName~FreeFirstRoutingPolicy"`
- [x] **Onda 3 (Observabilidade, Testes Ponta-a-Ponta & Docs):** `FF-T07` → `FF-T08` | Verificação: `dotnet build Capataz.sln && dotnet test tests/Capataz.Tests/Capataz.Tests.csproj`

---

### FF-T01: Opções de Free Tier em `CapatazOptions` e defaults em `config/base.json`

**Depende de:** —
**Arquivos:**
- Modify: `src/Capataz.Core/CapatazOptions.cs`
- Modify: `config/base.json`
- Test: `tests/Capataz.Tests/FreeTierOptionsTests.cs`

**Arquivos-modelo de referência no repo:**
- `src/Capataz.Core/CapatazOptions.cs` (linhas 549–632, classes `GeminiOptions` e `OpenRouterOptions`)
- `config/base.json` (linhas 1–48)

**Contratos / Assinaturas exatas:**
- Em `src/Capataz.Core/CapatazOptions.cs`, adicionar a classe `GeminiFreeLimitOptions` e novas propriedades em `GeminiOptions`:
  ```csharp
  public sealed class GeminiFreeLimitOptions
  {
      public int RequestsPerMinute { get; set; } = 10;
      public int TokensPerMinute { get; set; } = 250_000;
      public int RequestsPerDay { get; set; } = 250;
  }
  ```
  Em `GeminiOptions`:
  ```csharp
  public bool FreeTierOnly { get; set; }
  public List<string> FreeModels { get; set; } =
  [
      "gemini-4-hydrogen",
      "gemini-3.8-flash",
      "gemini-3.6-flash",
      "gemini-3.5-flash-lite",
      "gemma-4"
  ];
  public Dictionary<string, GeminiFreeLimitOptions> FreeLimits { get; set; } = new(StringComparer.OrdinalIgnoreCase);
  ```
  Em `OpenRouterOptions`:
  ```csharp
  public int DailyFreeLimit { get; set; } = 1000;
  public bool SyncKeyEndpoint { get; set; } = false;
  ```
- Em `config/base.json`, atualizar as seções `Gemini` e `OpenRouter` mantendo o restante intacto:
  ```json
  "Gemini": {
    "Enabled": true,
    "FreeTierOnly": true,
    "Model": "gemini-4-hydrogen",
    "RouterModel": "gemini-3.5-flash-lite",
    "CriticModel": "gemini-4-hydrogen",
    "ResearchModel": "gemini-4-hydrogen"
  },
  "OpenRouter": {
    "Enabled": true,
    "DailyFreeLimit": 1000,
    "Models": [
      "nvidia/nemotron-3-ultra-550b-a55b:free",
      "meta/muse-ember-1.1:free",
      "google/gemma-4-31b-it:free",
      "nvidia/nemotron-3.5-lightning:free",
      "openrouter/free"
    ]
  }
  ```

**Passo a passo de implementação:**
1. Ler `GeminiOptions` e `OpenRouterOptions` em `src/Capataz.Core/CapatazOptions.cs`.
2. Adicionar `GeminiFreeLimitOptions` e as propriedades novas em `GeminiOptions` e `OpenRouterOptions` (sem alterar os defaults de código C# das propriedades antigas para não quebrar testes existentes que dependem de `new CapatazOptions()`).
3. Atualizar `config/base.json` com os blocos `Gemini` e `OpenRouter` acima.
4. Criar `tests/Capataz.Tests/FreeTierOptionsTests.cs` testando desserialização de `config/base.json` e defaults das novas opções.

**Critérios de aceite e Testes obrigatórios (`tests/Capataz.Tests/FreeTierOptionsTests.cs`):**
- `[Fact] public void Base_config_binds_gemini_free_tier_and_openrouter_1000_limit()`: carrega `config/base.json` via `ConfigurationBuilder`, faz bind em `CapatazOptions` e verifica `Gemini.FreeTierOnly == true`, `Gemini.Model == "gemini-4-hydrogen"`, `Gemini.RouterModel == "gemini-3.5-flash-lite"`, `OpenRouter.DailyFreeLimit == 1000` e `OpenRouter.Models` contendo `"meta/muse-ember-1.1:free"`.
- `[Fact] public void GeminiOptions_FreeModels_includes_free_tier_families_and_excludes_paid_only()`: verifica que `FreeModels` contém `"gemini-4-hydrogen"` e `"gemini-3.5-flash-lite"` e não contém `"gemini-4-carbon"` nem `"gemini-4-neon"`.

**Comando de verificação:**
```powershell
dotnet test tests/Capataz.Tests/Capataz.Tests.csproj --filter FreeTierOptionsTests
```

**Commit esperado:**
```powershell
git add src/Capataz.Core/CapatazOptions.cs config/base.json tests/Capataz.Tests/FreeTierOptionsTests.cs
git commit -m "feat(config): adiciona opcoes de free tier para Gemini e OpenRouter e ajusta base.json"
```

---

### FF-T02: Guardrail `FreeTierOnly` e classificação de `429` no `GeminiClient`

**Depende de:** `FF-T01`
**Arquivos:**
- Modify: `src/Capataz.Core/Workers/GeminiClient.cs`
- Test: `tests/Capataz.Tests/GeminiFreeGuardrailTests.cs`

**Arquivos-modelo de referência no repo:**
- `src/Capataz.Core/Workers/GeminiClient.cs` (linhas 1–165)
- `tests/Capataz.Tests/OpenRouterClientTests.cs` (padrão de `HttpMessageHandler` fake para testar cliente REST sem rede)

**Contratos / Assinaturas exatas:**
- Em `src/Capataz.Core/Workers/GeminiClient.cs`, estender `GeminiResponse` adicionando os dois campos opcionais **ao final**:
  ```csharp
  public sealed record GeminiResponse(
      string? Content,
      TokenUsage? Tokens,
      decimal? CostUsd,
      long DurationMs,
      IReadOnlyList<GeminiGroundingSource> Sources,
      string? Error,
      bool RateLimited = false,
      bool DailyQuotaExhausted = false);
  ```
- Adicionar método auxiliar público/estático em `GeminiClient`:
  ```csharp
  public static bool IsAllowedFreeModel(string? model, IReadOnlyList<string> freeModels)
  ```
  Retorna `true` se `model` não for vazio e começar (prefix match `OrdinalIgnoreCase`) com qualquer item não vazio de `freeModels`.
- Em `GeminiClient.GenerateAsync(...)`:
  1. Antes de montar o payload HTTP, se `o.FreeTierOnly` for `true` e `!IsAllowedFreeModel(effectiveModel, o.FreeModels)`:
     retornar imediatamente `new GeminiResponse(null, null, null, ElapsedMs(started), [], $"gemini model '{effectiveModel}' is blocked while Gemini:FreeTierOnly is enabled")`.
  2. Quando `!resp.IsSuccessStatusCode` e `(int)resp.StatusCode == 429`:
     classificar `DailyQuotaExhausted` se `body` ou `errMsg` indicar limite diário (`"per day"`, `"RequestsPerDay"`, `"RPD"`, `"daily"`, `"GenerateRequestsPerDay"` — case-insensitive) e retornar `RateLimited: true, DailyQuotaExhausted: daily`.

**Passo a passo de implementação:**
1. Ler `src/Capataz.Core/Workers/GeminiClient.cs` linhas 1–165.
2. Atualizar `GeminiResponse` mantendo compatibilidade posicional para todos os call sites existentes.
3. Implementar `IsAllowedFreeModel` e a checagem logo após `var effectiveModel = Clean(model) ?? DefaultModel;` e validação da API key (ou antes da chamada HTTP).
4. Na resposta `!resp.IsSuccessStatusCode`, extrair `statusCode == 429` e preencher `RateLimited` e `DailyQuotaExhausted`.
5. Criar `tests/Capataz.Tests/GeminiFreeGuardrailTests.cs` usando handler HTTP fake que falha o teste se for invocado para modelo bloqueado.

**Critérios de aceite e Testes obrigatórios (`tests/Capataz.Tests/GeminiFreeGuardrailTests.cs`):**
- `[Fact] public async Task GenerateAsync_blocks_paid_model_without_http_call_when_FreeTierOnly_is_true()`: tenta chamar `"gemini-4-carbon"` e `"gemini-4-neon"` com `FreeTierOnly = true`; verifica `Error` preenchido e contador de chamadas HTTP == `0`.
- `[Fact] public async Task GenerateAsync_allows_hydrogen_and_flash_lite_when_FreeTierOnly_is_true()`: chama `"gemini-4-hydrogen"` com handler fake retornando 200 e verifica sucesso.
- `[Fact] public async Task GenerateAsync_classifies_429_per_minute_vs_daily_quota()`: testa 429 com mensagem de RPM (`RateLimited == true, DailyQuotaExhausted == false`) e 429 com `"GenerateRequestsPerDayPerProjectPerModel"` (`RateLimited == true, DailyQuotaExhausted == true`).

**Comando de verificação:**
```powershell
dotnet test tests/Capataz.Tests/Capataz.Tests.csproj --filter GeminiFreeGuardrailTests
```

**Commit esperado:**
```powershell
git add src/Capataz.Core/Workers/GeminiClient.cs tests/Capataz.Tests/GeminiFreeGuardrailTests.cs
git commit -m "feat(gemini): aplica guardrail FreeTierOnly e classifica erros 429"
```

---

### FF-T03: `IFreeQuotaTracker` e `FreeQuotaTracker` persistente (`RPM`/`TPM`/`RPD`)

**Depende de:** `FF-T01`
**Arquivos:**
- Modify: `src/Capataz.Core/Events/TaskEvent.cs`
- Create: `src/Capataz.Core/Budget/FreeQuotaTracker.cs`
- Test: `tests/Capataz.Tests/FreeQuotaTrackerTests.cs`

**Arquivos-modelo de referência no repo:**
- `src/Capataz.Core/Budget/QuotaLog.cs` (persistência via `IEventStore` em stream dedicada, swallow seguro de falha de disco)
- `src/Capataz.Core/Events/TaskEvent.cs` (constantes de `EventTypes`)
- `src/Capataz.Core/Budget/RateLimitTelemetry.cs` (estruturas thread-safe em memória)

**Contratos / Assinaturas exatas:**
- Em `src/Capataz.Core/Events/TaskEvent.cs` (`EventTypes`):
  ```csharp
  /// <summary>A free-tier API attempt recorded in the stream "free-quota".</summary>
  public const string FreeQuotaUsage = "free_quota.usage";
  ```
- Em `src/Capataz.Core/Budget/FreeQuotaTracker.cs`:
  ```csharp
  namespace Capataz.Core.Budget;

  public sealed record FreeQuotaSnapshot(
      string Provider,
      string? Model,
      int UsedRequestsToday,
      int? DailyRequestLimit,
      int RequestsLastMinute,
      int? RequestsPerMinuteLimit,
      long TokensLastMinute,
      int? TokensPerMinuteLimit,
      double UsedPercent,
      bool DailyExhausted,
      DateTimeOffset? CooldownUntil,
      DateTimeOffset ResetsAt);

  public sealed record FreeQuotaUsageEvent(
      string Provider,
      string? Model,
      long InputTokens,
      bool RateLimited,
      bool DailyExhausted,
      DateTimeOffset OccurredAt,
      DateTimeOffset? CooldownUntil = null);

  public sealed record FreeQuotaGateResult(bool Allowed, string? Reason, DateTimeOffset? RetryAt);

  public interface IFreeQuotaTracker
  {
      FreeQuotaGateResult CanAccept(string provider, string? model = null, long estimatedInputTokens = 0);
      void RecordAttempt(string provider, string? model, long inputTokens, bool rateLimited, bool dailyExhausted, int? cooldownSeconds = null);
      void SyncProviderDailyUsage(string provider, int usedRequestsToday, int? dailyLimit = null);
      FreeQuotaSnapshot GetSnapshot(string provider, string? model = null);
      IReadOnlyList<FreeQuotaSnapshot> GetAllSnapshots();
  }
  ```

**Passo a passo de implementação:**
1. Adicionar `FreeQuotaUsage` em `EventTypes` (`src/Capataz.Core/Events/TaskEvent.cs`).
2. Criar `FreeQuotaTracker` em `src/Capataz.Core/Budget/FreeQuotaTracker.cs` com construtor:
   `public FreeQuotaTracker(IOptions<CapatazOptions> options, IEventStore? store = null, TimeProvider? time = null)`
3. Implementar resolução de janela diária e fuso horário:
   - Para `"openrouter"`: janela diária em **UTC** (`ResetsAt` = próxima `00:00:00Z`).
   - Para `"gemini"`: janela diária em Pacific Time usando helper:
     ```csharp
     private static TimeZoneInfo ResolvePacificTimeZone()
     {
         try { return TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles"); }
         catch (TimeZoneNotFoundException) { return TimeZoneInfo.FindSystemTimeZoneById("Pacific Standard Time"); }
     }
     ```
     (`ResetsAt` = próxima `00:00` no fuso Pacífico convertido para `DateTimeOffset` UTC).
4. Implementar armazenamento em memória protegido por `lock (_gate)`:
   - Janela deslizante de 60 segundos para RPM e TPM.
   - Contadores diários indexados por `(provider, dayKey)` (para `"openrouter"` o limite de 1.000 RPD é compartilhado na conta) e também por modelo para `"gemini"` (usando `CapatazOptions.Gemini.FreeLimits` quando configurado, ou default `GeminiFreeLimitOptions`).
   - Ao construir (ou de forma lazy thread-safe na primeira leitura se `store is not null`), ler eventos da stream `"free-quota"` do `IEventStore` (filtrando apenas os da janela diária corrente) para sobreviver a reinícios do servidor.
   - Em `RecordAttempt(...)`, atualizar contadores em memória e persistir `FreeQuotaUsageEvent` de forma fire-and-forget segura no `store` (ou síncrona com `try/catch` isolado, seguindo `QuotaLog.cs`, sem nunca lançar exceção para o caller).
   - Em `CanAccept(...)`: bloquear se `DailyExhausted`, se `CooldownUntil > now`, se `UsedRequestsToday >= DailyRequestLimit`, se `RequestsLastMinute >= RequestsPerMinuteLimit`, ou se `TokensLastMinute + estimatedInputTokens > TokensPerMinuteLimit` (apenas quando `TokensLastMinute > 0`, para não bloquear um único prompt menor que o limite).

**Critérios de aceite e Testes obrigatórios (`tests/Capataz.Tests/FreeQuotaTrackerTests.cs`):**
- `[Fact] public void OpenRouter_resets_daily_counter_at_midnight_utc()`: usando `FakeTimeProvider`, grava 1000 tentativas em `2026-12-14T23:55:00Z`, verifica bloqueio, avança para `2026-12-15T00:01:00Z` e verifica reset para `0`.
- `[Fact] public void Gemini_resets_daily_counter_at_midnight_pacific_time()`: usando `FakeTimeProvider`, grava tentativas em `2026-12-15T07:55:00Z` (23:55 PST), verifica mesmo dia, avança para `2026-12-15T08:05:00Z` (00:05 PST) e verifica reset.
- `[Fact] public void RateLimited_429_counts_toward_daily_limit_and_sets_cooldown()`: verifica que chamada `rateLimited: true, dailyExhausted: false` incrementa `UsedRequestsToday` e ativa `CooldownUntil`, enquanto `dailyExhausted: true` bloqueia até `ResetsAt`.
- `[Fact] public async Task Tracker_reloads_today_usage_from_event_store()`: grava tentativas via `FreeQuotaTracker` com `SqliteEventStore` (ou `IEventStore` em memória), instancia um novo `FreeQuotaTracker` no mesmo `IEventStore` e valida que `UsedRequestsToday` foi restaurado.

**Comando de verificação:**
```powershell
dotnet test tests/Capataz.Tests/Capataz.Tests.csproj --filter FreeQuotaTrackerTests
```

**Commit esperado:**
```powershell
git add src/Capataz.Core/Events/TaskEvent.cs src/Capataz.Core/Budget/FreeQuotaTracker.cs tests/Capataz.Tests/FreeQuotaTrackerTests.cs
git commit -m "feat(budget): implementa FreeQuotaTracker com janelas RPM/TPM/RPD e persistencia"
```

---

### FF-T04: Integração do `IFreeQuotaTracker` em `OpenRouterClient` e `GeminiClient`

**Depende de:** `FF-T02`, `FF-T03`
**Arquivos:**
- Modify: `src/Capataz.Core/Workers/OpenRouterClient.cs`
- Modify: `src/Capataz.Core/Workers/GeminiClient.cs`
- Test: `tests/Capataz.Tests/FreeQuotaClientIntegrationTests.cs`

**Arquivos-modelo de referência no repo:**
- `src/Capataz.Core/Workers/OpenRouterClient.cs` (linhas 32–250)
- `src/Capataz.Core/Workers/GeminiClient.cs` (linhas 38–160)

**Contratos / Assinaturas exatas:**
- Em `OpenRouterClient`:
  - Construtor atualizado com parâmetro opcional ao final:
    ```csharp
    public sealed partial class OpenRouterClient(
        IOptions<CapatazOptions> options,
        HttpClient? http = null,
        TimeProvider? time = null,
        Func<string, string?>? environment = null,
        IFreeQuotaTracker? freeQuota = null) : IOpenRouterClient
    ```
  - Em `ChatAsync`:
    - Antes do loop de candidatos, se existir `freeQuota` e o candidato for `:free` (`OpenRouterLimits.IsFreeModel`), consultar `freeQuota.CanAccept("openrouter", candidate)`. Se bloqueado por cota diária, retornar `Failure("openrouter daily free limit reached", null, started, exhausted: true)` sem gastar HTTP.
    - Para cada tentativa enviada em modelo gratuito: chamar `freeQuota?.RecordAttempt("openrouter", candidate, tokens?.InputTokens ?? 0, rateLimited: status == 429, dailyExhausted: attempt.DailyFreeLimit, cooldownSeconds: status == 429 && !attempt.DailyFreeLimit ? 60 : null)`.
  - Adicionar método opcional de sincronização (sem alterar `IOpenRouterClient` para manter compatibilidade, ou como método da classe):
    ```csharp
    public async Task<bool> SyncKeyQuotaAsync(CancellationToken ct)
    ```
    Faz `GET {BaseUrl}/key` com `Authorization: Bearer {apiKey}`; se sucesso e retornar `data.limit_remaining` / uso, sincroniza se aplicável sem nunca lançar exceção.
- Em `GeminiClient`:
  - Construtor atualizado com parâmetro opcional ao final:
    ```csharp
    public sealed class GeminiClient(
        IOptions<CapatazOptions> options,
        HttpClient? http = null,
        TimeProvider? time = null,
        Func<string, string?>? environment = null,
        IFreeQuotaTracker? freeQuota = null) : IGeminiClient
    ```
  - Em `GenerateAsync`:
    - Quando `o.FreeTierOnly` for `true` e `freeQuota is not null`, estimar `estimatedInputTokens = Math.Max(1, prompt.Length / 4)` e consultar `freeQuota.CanAccept("gemini", effectiveModel, estimatedInputTokens)`. Se `!gate.Allowed`, retornar erro sem disparar HTTP.
    - Após resposta HTTP, registrar `freeQuota?.RecordAttempt("gemini", effectiveModel, parsed.Tokens?.InputTokens ?? estimatedInputTokens, parsed.RateLimited, parsed.DailyQuotaExhausted, cooldownSeconds: parsed.RateLimited && !parsed.DailyQuotaExhausted ? 60 : null)`.

**Passo a passo de implementação:**
1. Atualizar construtor e `ChatAsync` de `src/Capataz.Core/Workers/OpenRouterClient.cs`.
2. Atualizar construtor e `GenerateAsync` de `src/Capataz.Core/Workers/GeminiClient.cs`.
3. Garantir que, se um candidato `:free` no OpenRouter der 429 de upstream (sem `free-models-per-day`), o `OpenRouterClient` registra a tentativa no `FreeQuotaTracker` e ainda continua tentando o próximo modelo da lista.
4. Criar `tests/Capataz.Tests/FreeQuotaClientIntegrationTests.cs`.

**Critérios de aceite e Testes obrigatórios (`tests/Capataz.Tests/FreeQuotaClientIntegrationTests.cs`):**
- `[Fact] public async Task OpenRouterClient_records_429_attempts_and_stops_immediately_when_daily_limit_reached()`
- `[Fact] public async Task OpenRouterClient_fails_over_on_model_429_and_records_both_attempts()`
- `[Fact] public async Task GeminiClient_respects_FreeQuotaTracker_gate_and_records_tokens_on_success()`

**Comando de verificação:**
```powershell
dotnet test tests/Capataz.Tests/Capataz.Tests.csproj --filter FreeQuotaClientIntegrationTests
```

**Commit esperado:**
```powershell
git add src/Capataz.Core/Workers/OpenRouterClient.cs src/Capataz.Core/Workers/GeminiClient.cs tests/Capataz.Tests/FreeQuotaClientIntegrationTests.cs
git commit -m "feat(workers): integra FreeQuotaTracker em OpenRouterClient e GeminiClient"
```

---

### FF-T05: `WorkerBilling.Free`, `WorkerDefaults.Resolve` e `ShadowPriceCalculator.ForFreeTier`

**Depende de:** `FF-T01`, `FF-T03`
**Arquivos:**
- Modify: `src/Capataz.Core/Workers/WorkerCatalog.cs`
- Modify: `src/Capataz.Core/Routing/ShadowPriceCalculator.cs`
- Test: `tests/Capataz.Tests/FreeTierShadowPriceTests.cs`

**Arquivos-modelo de referência no repo:**
- `src/Capataz.Core/Workers/WorkerCatalog.cs` (linhas 8–165)
- `src/Capataz.Core/Routing/ShadowPriceCalculator.cs` (linhas 1–62)
- `tests/Capataz.Tests/RoutingShadowPriceTests.cs`

**Contratos / Assinaturas exatas:**
- Em `src/Capataz.Core/Workers/WorkerCatalog.cs`:
  ```csharp
  public enum WorkerBilling { Money, Subscription, Free }
  ```
  Em `WorkerDefaults.Resolve(string name, CapatazOptions options)`:
  - Quando `entry.Name` for `"gemini"` e `options.Gemini.FreeTierOnly` for `true`:
    ```csharp
    entry = entry with
    {
        Billing = WorkerBilling.Free,
        CostRank = 5,
        QuotaSource = "gemini",
        Models = options.Gemini.FreeModels.Count > 0
            ? options.Gemini.FreeModels.Where(m => !m.StartsWith("gemma", StringComparison.OrdinalIgnoreCase)).ToList()
            : ["gemini-4-hydrogen", "gemini-3.5-flash-lite"],
    };
    ```
  - Quando `entry.Name` for `"opencode"` e os modelos configurados forem todos gratuitos (ex.: `options.OpenCode.Models.All(Routing.UnifiedRouteSelector.IsFreeModel)`):
    ```csharp
    entry = entry with
    {
        Billing = WorkerBilling.Free,
        CostRank = 5,
        QuotaSource = "openrouter",
    };
    ```
  - Garantir que `UnifiedRouteSelector.cs` (ou qualquer `switch (entry.Billing)`) continue compilando sem exceção com o novo valor `WorkerBilling.Free` (verificar ocorrências de `WorkerBilling` no repo antes de compilar!).
- Em `src/Capataz.Core/Routing/ShadowPriceCalculator.cs`:
  ```csharp
  public static QuotaPressureSnapshot ForFreeTier(
      string provider, double usedPercent, bool exhausted, DateTimeOffset? resetsAt, RouterOptions router)
  {
      var clamped = Math.Clamp(usedPercent, 0, 100);
      var o = router.Multidimensional;
      double lambda;
      if (exhausted || clamped >= 100.0)
          lambda = o.BaseShadowPrice * Math.Exp(o.ShadowSteepness);
      else if (clamped < 75.0)
          lambda = 0.0;
      else
      {
          var t = (clamped - 75.0) / 25.0;
          lambda = o.BaseShadowPrice * t * t;
      }
      var soft = exhausted || clamped >= 100.0;
      return new QuotaPressureSnapshot(provider, WorkerBilling.Free, clamped, clamped, 0, false, lambda, soft, resetsAt);
  }
  ```

**Passo a passo de implementação:**
1. Buscar todas as referências a `WorkerBilling` em `src/` para garantir que nenhum `switch` fique incompleto.
2. Atualizar `WorkerBilling` e `WorkerDefaults.Resolve` em `src/Capataz.Core/Workers/WorkerCatalog.cs`.
3. Adicionar `ForFreeTier` em `src/Capataz.Core/Routing/ShadowPriceCalculator.cs`.
4. Criar `tests/Capataz.Tests/FreeTierShadowPriceTests.cs`.

**Critérios de aceite e Testes obrigatórios (`tests/Capataz.Tests/FreeTierShadowPriceTests.cs`):**
- `[Fact] public void ForFreeTier_is_zero_below_75_percent_and_ramps_smoothly_up_to_100()`
- `[Fact] public void ForFreeTier_soft_blocks_when_exhausted_or_at_100_percent()`
- `[Fact] public void WorkerDefaults_Resolve_marks_gemini_and_opencode_as_Free_when_FreeTierOnly_is_enabled()`

**Comando de verificação:**
```powershell
dotnet test tests/Capataz.Tests/Capataz.Tests.csproj --filter FreeTierShadowPriceTests
```

**Commit esperado:**
```powershell
git add src/Capataz.Core/Workers/WorkerCatalog.cs src/Capataz.Core/Routing/ShadowPriceCalculator.cs tests/Capataz.Tests/FreeTierShadowPriceTests.cs
git commit -m "feat(routing): adiciona WorkerBilling.Free e curva de shadow price para cotas gratuitas"
```

---

### FF-T06: Roteamento **Free-First** e migração automática sob pressão de subscription

**Depende de:** `FF-T03`, `FF-T05`
**Arquivos:**
- Modify: `src/Capataz.Core/Jobs/RouteSignalsProvider.cs`
- Modify: `src/Capataz.Core/Workers/ProviderRanking.cs`
- Modify: `src/Capataz.Core/Routing/UnifiedRouteSelector.cs`
- Test: `tests/Capataz.Tests/FreeFirstRoutingPolicyTests.cs`

**Arquivos-modelo de referência no repo:**
- `src/Capataz.Core/Jobs/RouteSignalsProvider.cs`
- `src/Capataz.Core/Workers/ProviderRanking.cs`
- `src/Capataz.Core/Routing/UnifiedRouteSelector.cs`
- `tests/Capataz.Tests/ProviderRankingTests.cs`
- `tests/Capataz.Tests/RoutingSelectorTests.cs`

**Contratos / Assinaturas exatas:**
- Em `RouteSignalsProvider`:
  - Adicionar parâmetro opcional ao final do construtor primário: `IFreeQuotaTracker? freeQuota = null`.
  - Em `GetAsync(...)`, se `freeQuota is not null`, emitir `QuotaSignal` para `"openrouter"` e `"gemini"` (quando houver snapshots ou estiverem habilitados nas opções):
    `new QuotaSignal(snap.Provider, snap.DailyExhausted ? 100.0 : snap.UsedPercent, "24h", snap.ResetsAt, Paced: snap.DailyExhausted ? 100.0 : snap.UsedPercent, UnderPace: false)`.
- Em `ProviderRanking` (`src/Capataz.Core/Workers/ProviderRanking.cs`):
  - Adicionar `bool LeadIsFree = false` ao final de `RankContext`.
  - Em `EffectiveCost(WorkerEntry worker, RankContext ctx)`:
    somar `LeadPlanPenalty` apenas quando `worker.NeedsPlan && !ctx.PlanSkipSignals && !ctx.LeadIsFree`.
  - Em `Rank(IEnumerable<WorkerEntry> candidates, RankContext ctx)`:
    garantir que `WorkerBilling.Free` (quando saudável) venha antes de `Subscription` ociosa (`PreferIdle`) em tarefas simples (`ctx.Simple == true`):
    ```csharp
    .ThenBy(w => ctx.Simple == true && w.Billing == WorkerBilling.Free ? 0 : 1)
    .ThenBy(w => ctx.PreferIdle && IdleQuota(w, quotas) ? 0 : 1)
    ```
- Em `UnifiedRouteSelector` (`src/Capataz.Core/Routing/UnifiedRouteSelector.cs`):
  - Em `Pressure(...)`:
    quando `entry.Billing == WorkerBilling.Free`, ler o sinal em `routeSignals.Quotas` (por `entry.Name` ou `entry.QuotaSource`) e chamar `ShadowPriceCalculator.ForFreeTier(...)` (se não houver sinal ainda, retornar `ShadowPriceCalculator.ForFreeTier(entry.Name, 0, false, null, router)`).
  - Em `LeadPlanCost(...)`:
    se `lead.Billing == WorkerBilling.Free` e `price == 0`, retornar `0.0` (plano gratuito não penaliza worker gratuito que precisa de plano!).
  - Em `SelectAsync(...)`:
    1. Para candidatos `entry.Billing == WorkerBilling.Free` não esgotados (`!pressure.SoftBlockedForUnprotected`) em ações `Triage`, `Scout`, `Answer`, `Direct` ou `Subtask` quando `Complexity` não for `"complex"`: aplicar um desempate explícito Free-First (`+0.05` no score ou ordenação `.ThenBy(s => s.Score.Candidate.Entry.Billing == WorkerBilling.Free ? 0 : 1)` quando a qualidade já atinge o `floor`), evitando que uma subscription com `IdleShadowPrice` baixo empate e vença uma API gratuita elegível.
    2. Quando `entry.Billing == WorkerBilling.Free` estiver com `SoftBlockedForUnprotected == true` (cota diária esgotada), excluí-lo como `WorkerExclusions.QuotaExhausted` antes do scoring quando houver outro candidato disponível.

**Passo a passo de implementação:**
1. Atualizar `RouteSignalsProvider.cs` mantendo construtores existentes funcionais.
2. Atualizar `ProviderRanking.cs` (`LeadIsFree` + prioridade `Free` antes de `PreferIdle` em tarefas simples).
3. Atualizar `UnifiedRouteSelector.cs` (`Pressure` para `Free`, `LeadPlanCost` gratuito, exclusão de free esgotado, bônus/desempate Free-First).
4. Rodar todos os testes existentes de `ProviderRanking` e `Routing*` para confirmar que não houve regressão, além do novo `FreeFirstRoutingPolicyTests.cs`.

**Critérios de aceite e Testes obrigatórios (`tests/Capataz.Tests/FreeFirstRoutingPolicyTests.cs`):**
- `[Fact] public void ProviderRanking_prefers_free_worker_over_idle_subscription_for_simple_tasks()`
- `[Fact] public void ProviderRanking_does_not_apply_LeadPlanPenalty_when_LeadIsFree()`
- `[Fact] public async Task UnifiedRouteSelector_picks_free_provider_when_quality_meets_floor_even_if_subscription_is_idle()`
- `[Fact] public async Task UnifiedRouteSelector_migrates_medium_tasks_to_free_pool_when_subscription_exceeds_WarnAtPercent()`

**Comando de verificação:**
```powershell
dotnet test tests/Capataz.Tests/Capataz.Tests.csproj --filter "FullyQualifiedName~FreeFirstRoutingPolicy|FullyQualifiedName~ProviderRanking|FullyQualifiedName~RoutingSelector"
```

**Commit esperado:**
```powershell
git add src/Capataz.Core/Jobs/RouteSignalsProvider.cs src/Capataz.Core/Workers/ProviderRanking.cs src/Capataz.Core/Routing/UnifiedRouteSelector.cs tests/Capataz.Tests/FreeFirstRoutingPolicyTests.cs
git commit -m "feat(routing): prioriza providers gratuitos elegiveis e degrada subscriptions sob pressao"
```

---

### FF-T07: Observabilidade (`BudgetStatus`, `/budget`, `/free/usage`, DI e `capataz doctor`)

**Depende de:** `FF-T04`, `FF-T06`
**Arquivos:**
- Modify: `src/Capataz.Core/Budget/BudgetStatus.cs`
- Modify: `src/Capataz.Server/ServiceCollectionExtensions.cs`
- Modify: `src/Capataz.Server/StatsEndpoints.cs`
- Modify: `src/Capataz.Cli/Doctor.cs`
- Test: `tests/Capataz.Tests/FreeQuotaObservabilityTests.cs`

**Arquivos-modelo de referência no repo:**
- `src/Capataz.Core/Budget/BudgetStatus.cs`
- `src/Capataz.Server/ServiceCollectionExtensions.cs` (linhas 130–175)
- `src/Capataz.Server/StatsEndpoints.cs` (linhas 38–100)
- `src/Capataz.Cli/Doctor.cs`

**Contratos / Assinaturas exatas:**
- Em `src/Capataz.Core/Budget/BudgetStatus.cs`:
  adicionar ao **final** do record `BudgetStatus`:
  ```csharp
  IReadOnlyList<FreeQuotaSnapshot>? FreeQuotas = null
  ```
- Em `src/Capataz.Server/ServiceCollectionExtensions.cs`:
  - Registrar `services.AddSingleton<IFreeQuotaTracker, FreeQuotaTracker>();`
  - Passar `sp.GetService<IFreeQuotaTracker>()` ao construir `RouteSignalsProvider`, `GeminiClient` e `OpenRouterClient`.
- Em `src/Capataz.Server/StatsEndpoints.cs`:
  - Mapear `app.MapGet("/free/usage", GetFreeUsageAsync);` retornando `Results.Ok(freeQuota.GetAllSnapshots())`.
  - Em `GetBudgetAsync(...)`, preencher `FreeQuotas = freeQuota?.GetAllSnapshots()`.
- Em `src/Capataz.Cli/Doctor.cs`:
  - Ler `IFreeQuotaTracker` (ou `CapatazOptions`) e imprimir seção `Free API Quotas` com:
    - status de `Gemini:FreeTierOnly` (aviso `[WARN]` se `false` com `Gemini:Enabled == true`).
    - para cada snapshot de `FreeQuotaTracker`: `UsedRequestsToday / DailyRequestLimit`, `RequestsLastMinute / RequestsPerMinuteLimit`, e `ResetsAt`.

**Passo a passo de implementação:**
1. Atualizar `BudgetStatus.cs` com o campo opcional no final.
2. Registrar `IFreeQuotaTracker` no DI em `ServiceCollectionExtensions.cs` e injetar nos clientes e em `RouteSignalsProvider`.
3. Atualizar `StatsEndpoints.cs` (`/budget` e `/free/usage`).
4. Atualizar `Doctor.cs` sem quebrar chamadas existentes de teste do Doctor.
5. Criar `tests/Capataz.Tests/FreeQuotaObservabilityTests.cs`.

**Critérios de aceite e Testes obrigatórios (`tests/Capataz.Tests/FreeQuotaObservabilityTests.cs`):**
- `[Fact] public void ServiceCollection_resolves_singleton_IFreeQuotaTracker_shared_between_clients_and_signals()`
- `[Fact] public async Task Budget_and_free_usage_endpoints_return_free_quota_snapshots()`

**Comando de verificação:**
```powershell
dotnet test tests/Capataz.Tests/Capataz.Tests.csproj --filter FreeQuotaObservabilityTests
```

**Commit esperado:**
```powershell
git add src/Capataz.Core/Budget/BudgetStatus.cs src/Capataz.Server/ServiceCollectionExtensions.cs src/Capataz.Server/StatsEndpoints.cs src/Capataz.Cli/Doctor.cs tests/Capataz.Tests/FreeQuotaObservabilityTests.cs
git commit -m "feat(observability): expoe consumo de cotas gratuitas em /budget, /free/usage e doctor"
```

---

### FF-T08: Testes Ponta-a-Ponta, Documentação e Verificação Completa

**Depende de:** `FF-T01` → `FF-T07`
**Arquivos:**
- Create: `tests/Capataz.Tests/FreeFirstRoutingIntegrationTests.cs`
- Modify: `docs/config.md`
- Modify: `docs/superpowers/plans/2026-12-14-roteamento-free-first.md` (marcar checkboxes concluídos)

**Arquivos-modelo de referência no repo:**
- `tests/Capataz.Tests/RoutingFlowTests.cs`
- `docs/config.md`

**Passo a passo de implementação:**
1. Criar `tests/Capataz.Tests/FreeFirstRoutingIntegrationTests.cs` cobrindo os 4 cenários ponta-a-ponta abaixo.
2. Atualizar `docs/config.md` documentando as chaves:
   - `Capataz:Gemini:FreeTierOnly`
   - `Capataz:Gemini:FreeModels`
   - `Capataz:Gemini:FreeLimits`
   - `Capataz:OpenRouter:DailyFreeLimit`
   - `Capataz:OpenRouter:SyncKeyEndpoint`
3. Rodar o build completo e a suíte inteira de testes.
4. Marcar todas as ondas `[x]` no checklist deste plano.

**Critérios de aceite e Testes obrigatórios (`tests/Capataz.Tests/FreeFirstRoutingIntegrationTests.cs`):**
- `[Fact] public async Task Simple_task_uses_free_pool_even_when_subscriptions_are_idle()`
- `[Fact] public async Task Medium_task_shifts_to_free_pool_when_subscription_hits_critical_reserve()`
- `[Fact] public async Task Daily_limit_on_openrouter_fails_over_cleanly_to_gemini_free()`
- `[Fact] public async Task Exhausting_both_free_providers_falls_back_to_subscription()`

**Comando de verificação:**
```powershell
dotnet build Capataz.sln && dotnet test tests/Capataz.Tests/Capataz.Tests.csproj
```

**Commit esperado:**
```powershell
git add tests/Capataz.Tests/FreeFirstRoutingIntegrationTests.cs docs/config.md docs/superpowers/plans/2026-12-14-roteamento-free-first.md
git commit -m "test(routing): adiciona testes ponta-a-ponta de roteamento free-first e atualiza docs"
```

---

## Prompt Pronto para Delegar Cada Tarefa a uma IA Gratuita

Copie e envie o prompt abaixo substituindo `<TASK_ID>` (ex.: `FF-T01`):

```text
Você está trabalhando no repositório Capataz (d:\Desenvolvimento\capataz).
Leia o arquivo docs/superpowers/plans/2026-12-14-roteamento-free-first.md e execute APENAS a tarefa <TASK_ID>.

Regras obrigatórias:
1. Leia apenas os arquivos listados em "Arquivos" e "Arquivos-modelo de referência no repo" da tarefa <TASK_ID>.
2. Implemente exatamente os contratos e assinaturas descritos na tarefa sem alterar outros arquivos.
3. Escreva todos os testes listados em "Critérios de aceite e Testes obrigatórios".
4. Execute o "Comando de verificação" da tarefa e garanta que todos os testes passem (0 falhas).
5. Faça exatamente o commit indicado em "Commit esperado" (sem mencionar IA ou Claude).
6. Ao final, informe apenas: arquivos alterados, saída do comando de teste e hash do commit.
```
