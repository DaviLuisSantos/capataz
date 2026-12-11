# Plano: modelos free do OpenRouter no lugar do Qwen (issue 48)
Execução: carregue a skill plano-paralelo e siga as Fases 2 e 3.
Slug: openrouter-free | Criado: 2026-12-11 | Limite de turnos: 25
Verificação final: `dotnet build Capataz.sln && dotnet test tests/Capataz.Tests && npm run build --prefix src/Capataz.Web`
Sujos antes: nenhum


## Contratos
- `src/Capataz.Core/CapatazOptions.cs`:
  - `public sealed class OpenRouterOptions { bool Enabled=false; string BaseUrl="https://openrouter.ai/api/v1"; string ApiKeyVariable="OPENROUTER_API_KEY"; List<string> Models=["nvidia/nemotron-3-ultra-550b-a55b:free","google/gemma-4-31b-it:free","nvidia/nemotron-3.5-lightning:free","openrouter/free"]; string? RouterModel; string? CriticModel; int MaxRequestsPerMinute=20; int TimeoutSeconds=60; }`, com a propriedade `CapatazOptions.OpenRouter`.
  - `public sealed class OpenCodeOptions { bool Enabled=false; string Executable="opencode"; List<string> Models=["openrouter/nvidia/nemotron-3-ultra-550b-a55b:free","openrouter/google/gemma-4-31b-it:free","openrouter/openrouter/free"]; int TimeoutSeconds=900; int MaxContextTokens=128000; List<string> Arguments=[]; }`, com a propriedade `CapatazOptions.OpenCode`.
  - `RepoMemoryOptions.UseOpenRouter` (bool, padrão false).
- `src/Capataz.Core/Workers/OpenRouterClient.cs`:
  - `public sealed record OpenRouterResponse(string? Content, TokenUsage? Tokens, long DurationMs, string? Model, string? Error, bool Exhausted);` (Exhausted = todos os modelos deram 429 ou ficaram indisponíveis)
  - `public interface IOpenRouterClient { bool IsEnabled {get;} /* Enabled && chave presente */ string Model {get;} /* Models[0] */ Task<OpenRouterResponse> ChatAsync(string prompt, string? jsonSchema, TimeSpan timeout, CancellationToken ct, string? model = null); }` (model != null: tenta esse primeiro e depois o resto da lista)
  - Ctor da classe: `OpenRouterClient(IOptions<CapatazOptions> options, HttpClient? http = null, TimeProvider? time = null, Func<string,string?>? environment = null)`, no mesmo padrão do `GeminiClient`.
- Nomes de provedor: `"openrouter"` (um turno só) e `"opencode"` (worker). Família de modelo: `nvidia`→"nvidia", `gemma`→"google", `openrouter/free`→"openrouter".
- Custo: free = 0m explícito, `WorkerBilling.Subscription`, `QuotaSource: "opencode"`.

## Ondas
- [x] Onda 0: T1 ✓ | verificação: `dotnet build Capataz.sln` | correções: 0
- [x] Onda 1: T2 ✓, T3 ✓, T4 ✓, T5 ✓ | verificação: `dotnet build Capataz.sln && dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~OpenRouter|FullyQualifiedName~OpenCode"` | correções: 0
- [x] Onda 2: T6 ✓ | verificação: `dotnet build Capataz.sln && dotnet test tests/Capataz.Tests` | correções: 0

## T1
- O que: cria os contratos: as opções acima em CapatazOptions; um `OpenRouterClient.cs` só com o record, a interface e uma classe stub que compila (corpo `throw new NotImplementedException()`); os prefixos em ModelFamilies (nvidia, gemma→google, openrouter).
- Arquivos: src/Capataz.Core/CapatazOptions.cs, src/Capataz.Core/Workers/OpenRouterClient.cs (novo), src/Capataz.Core/Workers/ModelFamilies.cs
- Depende de: —
- Pronto quando: a solução compila e as assinaturas batem com os Contratos.
- modelo: sonnet | esforço: low

## T2
- O que: implementa o OpenRouterClient: POST `{BaseUrl}/chat/completions` (Bearer com a chave do env, headers `HTTP-Referer`/`X-Title`=Capataz). Com jsonSchema, manda `response_format: {type:"json_schema", json_schema:{name:"out", strict:true, schema}}`. Lê `choices[0].message.content` e `usage` (prompt/completion tokens) e remove `<think>`. Failover pela lista: com 429, 404, 5xx, `"No endpoints"` ou conteúdo vazio, passa ao próximo modelo; outro 4xx (401/402) para na hora com Error. Limitador de janela deslizante MaxRequestsPerMinute via TimeProvider: sem vaga, pula a requisição e devolve Exhausted, sem esperar. Timeout por tentativa = min(restante, TimeoutSeconds). Testes com um StubHttpMessageHandler (padrão de tests/Capataz.Tests/GeminiIntegrationTests.cs:20): sucesso, failover 429→segundo modelo, todos 429 → Exhausted, 401 para logo, sem chave → IsEnabled false, limitador.
- Arquivos: src/Capataz.Core/Workers/OpenRouterClient.cs, tests/Capataz.Tests/OpenRouterClientTests.cs (novo)
- Depende de: T1
- Pronto quando: os testes de OpenRouterClientTests passam.
- modelo: sonnet | esforço: high

## T3
- O que: `OpenCodeWorker(OpenCodeOptions options, TimeProvider? time = null, Func<string,string?>? environment = null) : IWorker, IExecutableWorker, IWorkerDefaults`, com Name "opencode". Roda `opencode run --format json -m <modelo> --dir <dir> --dangerously-skip-permissions` com o prompt pelo stdin (shim .cmd no Windows: nunca prompt em args; seguir CommandWorker.cs:55-136 com ExecutableResolver e ProcessRunner). Lê os eventos JSON linha a linha de forma tolerante: texto das partes → FinalMessage; tokens de eventos com `tokens`/`usage` → TokenUsage; erro → ErrorTail. Linha não-JSON vira progresso. Failover de modelo dentro do worker: se a saída/erro indicar 429/rate limit/`free-models-per-day`, tenta o próximo de Models. Esgotou tudo: FailureReason com texto que FailureClass classifica como QuotaExhausted (adicionar `free-models-per-day` e `rate limit exceeded: free` às frases de quota em FailureClass.cs:28-36). `WorkerSettings.Model` != null tem prioridade. Sem `OPENROUTER_API_KEY` → falha rápida com motivo claro. EstimatedCostUsd = 0. Testes com um fake node script (padrão de CopilotWorkerTests.cs:57-71: .mjs + .cmd), que emite eventos JSON, um 429 no primeiro modelo e sucesso no segundo; verificar o formato dos args e a classificação de quota.
- Formato real (capturado do opencode 1.14.22, stdin funciona): uma linha JSON por evento, `{"type":"step_start"|"text"|"step_finish", "part":{...}}`. `text` → `part.text`. `step_finish` → `part.tokens {total,input,output,reasoning,cache{write,read}}`, `part.cost` (0) e `part.reason` ("stop"). Erro de modelo/provedor NÃO vem em JSON: texto no stderr, ex. `ProviderModelNotFoundError: ...` + stack, e o exit code vem vazio/≠0. Trate `ProviderModelNotFoundError` como indisponível (próximo modelo). Sucesso = há `step_finish` com reason "stop" e nenhum erro no stderr.
- Arquivos: src/Capataz.Core/Workers/OpenCodeWorker.cs (novo), src/Capataz.Core/Workers/FailureClass.cs, tests/Capataz.Tests/OpenCodeWorkerTests.cs (novo)
- Depende de: T1
- Pronto quando: os testes de OpenCodeWorkerTests passam.
- modelo: sonnet | esforço: high

## T4
- O que: liga o provedor "openrouter" nos consumidores de um turno, com o parâmetro opcional `IOpenRouterClient? openRouter = null` no FIM de cada ctor:
  - ClaudeRouter: primary/fallback "openrouter", com const OpenRouterSource e whitelist :153 + mensagem :154; RunOpenRouterAsync no padrão de RunOllamaAsync :204, modelo `RouterModel ?? null`, custo 0.
  - DiffCritic: isOpenRouter sem exigir executável (:90-94); cases nos switches :122 e :311; lista de health :157; FamilyOf → `ModelFamilies.FromModel(OpenRouter.Models[0]) ?? "openrouter"`; CanRunAsync → IsEnabled; modelo `CriticModel`.
  - RaceTieJudge: em :93, adicionar "openrouter" se `OpenRouter.Enabled`.
  - RepoMemoryConsolidator: usar OpenRouter quando `Memory.UseOpenRouter && openRouter.IsEnabled`, antes do Ollama.
  - Testes com FakeOpenRouterClient (padrão FakeOllamaClient, OllamaIntegrationTests.cs:29): roteador primário e fallback, crítico e memória.
- Arquivos: src/Capataz.Core/Jobs/ClaudeRouter.cs, src/Capataz.Core/Jobs/DiffCritic.cs, src/Capataz.Core/Jobs/RaceTieJudge.cs, src/Capataz.Core/Memory/RepoMemoryConsolidator.cs, tests/Capataz.Tests/OpenRouterIntegrationTests.cs (novo)
- Depende de: T1
- Pronto quando: compila (os testes existentes seguem verdes porque o parâmetro é opcional) e os testes de OpenRouterIntegrationTests passam.
- modelo: sonnet | esforço: medium

## T5
- O que: UI, CLI e docs. Rótulos e listas "opencode"/"openrouter" em fmt.ts:51, store.ts:86, Quotas.tsx (:9, :69, :89-99, onde houver lista por worker); Doctor.cs: checagem do executável opencode e da env OPENROUTER_API_KEY (padrão :52-73); README: seção "OpenRouter free / OpenCode" (config `Capataz:OpenRouter:*`, `Capataz:OpenCode:*`, Router:Provider=openrouter, Critic:Provider=openrouter, Memory:UseOpenRouter, limites 20 RPM/50 ou 1000 por dia, failover).
- Arquivos: src/Capataz.Web/src/fmt.ts, src/Capataz.Web/src/store.ts, src/Capataz.Web/src/Quotas.tsx (caminho real via glob), src/Capataz.Cli/Doctor.cs, README.md
- Depende de: T1
- Pronto quando: `npm run build --prefix src/Capataz.Web` passa e a solução compila.
- modelo: sonnet | esforço: low

## T6
- O que: integração.
  - DI (ServiceCollectionExtensions.cs): `AddSingleton<IOpenRouterClient>` como no Ollama :152; passar `sp.GetService<IOpenRouterClient>()` aos ctors de ClaudeRouter, DiffCritic e RepoMemoryConsolidator; registrar OpenCodeWorker quando `OpenCode.Enabled` e o exe resolve (padrão CopilotWorkers :399-403) na lista :201-223.
  - WorkerCatalog: entrada built-in "opencode" (Subscription, Shell true, Network true, Models = OpenCode.Models, CostRank 12, QuotaSource "opencode", NeedsPlan true, Direct false, CheapRepair true, AnswersInPlace true, ModelFamily via ModelFamilies do primeiro modelo, MaxContextTokens das opções, Enabled = OpenCode.Enabled); exclusão sem a chave, no padrão gemini :188-193; KnownNames.
  - JobRunner :611-613/:722-723 (modelo por provedor); ModelPolicy :45-48 (const); StatsService :48/:117-121.
  - Achados da Onda 1: (a) o binder do .NET ANEXA a listas já preenchidas: em ServiceCollectionExtensions (PostConfigure, :28), se `Capataz:OpenRouter:Models` ou `Capataz:OpenCode:Models` vierem da config, eles SUBSTITUEM o padrão; cobrir com teste em DiConfigTests. (b) ctor do ClaudeRouter termina em `string? openRouterModel = null, IOpenRouterClient? openRouter = null`: passar `OpenRouter.RouterModel` e o client.
  - TestSupport.cs:198-199: desligar OpenCode e OpenRouter em todo teste; ajustar contagens em DiConfigTests.cs:111 e RuleAdvisorTests.cs:154 se mudarem; teste de registro do worker e do catálogo.
- Arquivos: src/Capataz.Server/ServiceCollectionExtensions.cs, src/Capataz.Core/Workers/WorkerCatalog.cs, src/Capataz.Core/Jobs/JobRunner.cs, src/Capataz.Core/Jobs/ModelPolicy.cs, src/Capataz.Core/Stats/StatsService.cs, tests/Capataz.Tests/Support/TestSupport.cs, tests/Capataz.Tests/DiConfigTests.cs, tests/Capataz.Tests/RuleAdvisorTests.cs, tests/Capataz.Tests/WorkerCatalogTests.cs
- Depende de: T2, T3, T4
- Pronto quando: a suíte inteira passa.
- modelo: sonnet | esforço: medium

## Bloqueios
(vazio)

## Após a verificação final (fora das ondas)
- Recompilar e reinstalar o binário conforme a receita do projeto (publish win-x64, `capataz.exe stop`, trocar os binários em `%LOCALAPPDATA%\Capataz\bin`, `schtasks /run /tn Capataz`), conferindo antes se há jobs rodando.
- Ativar no config do usuário só depois de `OPENROUTER_API_KEY` definida: o valor da chave fica com o usuário.
- Commit e push direto na main.

## Resultado
Status: concluído
Turnos: 7 de 25
Correções por onda: Onda 0: 0, Onda 1: 0, Onda 2: 0
Tarefas que precisaram de correção: nenhuma
Tarefas bloqueadas: nenhuma
Verificação final: build 0 erros; 2468 testes passaram, 0 falharam, 11 pulados; build da web ok.
