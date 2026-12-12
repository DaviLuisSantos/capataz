# Config padrão única (código = único default)

## Contexto
Hoje o default do Capataz mora em quatro lugares que se contradizem: código (`CapatazOptions`, `WorkerCatalog.Defaults`), `src/Capataz.Server/appsettings.json`, `config/base.json` e as camadas de máquina/detectada/env/cli. Dos 59 valores do base.json, 23 repetem o código e 29 o contradizem; o appsettings tem 4 chaves que só existem lá. A ordem dos workers sai de CostRank + penalidade +40 + 6 desempates, difícil de prever.
Objetivo (opção A, decidida): código é o único default; base.json fica só com a política do projeto (quais provedores/contas usar); appsettings sem seção Capataz; ordem de workers explícita por tipo de tarefa; `capataz config show --origin`; teste que trava divergência. **Comportamento efetivo do servidor real não muda.**

Execução numa worktree própria (`.claude/worktrees/config-default-unico`, branch `worktree-config-default-unico`, base `main` 5f25b39), porque outra sessão está rodando outro PLAN.md na pasta principal e mexe em `CapatazOptions.cs` e `Jobs/Routing.cs` (conflito esperado só no merge).

Verificação de cada onda: `dotnet build Capataz.sln && dotnet test tests/Capataz.Tests/Capataz.Tests.csproj`
Verificação final (onda 3): `dotnet build Capataz.sln -c Release && dotnet test tests/Capataz.Tests/Capataz.Tests.csproj && npm run build --prefix src/Capataz.Web`

Regras globais: executor não commita e NÃO roda build nem testes (o controlador roda uma vez por onda: build + testes filtrados das áreas tocadas; suíte completa só na final). Falhas `git init -b` (git 2.17 da máquina) não contam. Nada de mexer em `%LOCALAPPDATA%\Capataz`. Sem menção a IA em código/comentários/docs. Editar arquivo fora da lista = parar e reportar.

## Divisão das chaves (decidida)
**Ficam no base.json (política: quais contas/provedores e recursos que gastam chamadas):** Lead.Provider, Lead.Fallback, Lead.EscalationProvider, Lead.Explorer, Lead.WebResearch, Lead.Primer, Lead.PlanSkipSignals, Critic.Provider, Router.Providers, Router.PlanForWorkers, Memory.Providers, Gemini.Enabled, Ollama.Enabled, OpenCode.Enabled, OpenRouter.Enabled, Workers.codex.Enabled, Workers.claude.Direct, Antigravity.Profiles (agy-gemini e agy-claude, sem as chaves iguais ao default), Budget.ClaudeCallsPerDay/PerWeek.
**Vão para o código (ajustes finos):** Lead.ExplorerMaxContextChars=40000, Router.PlanTrialRate=0.5, Router.PreferIdleSubscription=true, Router.Multidimensional.Mode="shadow" e QualityPriors (os 19 valores), Gemini.Model="gemini-4-carbon", Gemini.CriticModel="gemini-4-hydrogen", Gemini.ResearchModel="gemini-4-hydrogen", Ollama.NumCtx=24576, WorkerCatalog gemini CostRank=10, opencode CostRank=5; do appsettings: DotnetSharedRestore=true, DotnetSlotArtifacts=true, MaxConcurrentVerifications=2, VerifyEachWave=true.
**Somem (iguais ao código):** todas as "same" (EscalatePriorFailure, GeminiGoogleSearch, ReusePlans, ExplorerTrialRate, ExplorerSingleShot, Critic.FallbackProvider, WorkerByRules, AvoidAt/MinRemaining/WarnAt, Gemini.RouterModel/RouterEffort/CriticEffort, Ollama.Model/Think/KeepAlive, Antigravity.Pooled/IdleSeconds, agy-claude.Enabled e CostRank 50, Workers.gemini.Enabled, Workers.claude.CostRank, Workers.agy-* (duplicam o CostRank do perfil)), e Router.Enabled/Executable/Model/TimeoutSeconds do appsettings.

## Contratos
- `src/Capataz.Core/Config/CodeDefaults.cs` (novo): `public static class CodeDefaults { public static JsonObject Build(); }` → `{"Capataz":{...}}` serializado de `new CapatazOptions()`, nomes em PascalCase como na config, enums como string, nulls omitidos, propriedades `[JsonIgnore]`/só-leitura omitidas.
- `src/Capataz.Core/Config/EffectiveConfig.cs` (novo):
  ```csharp
  public sealed record EffectiveEntry(string Path, string? Value, string Origin); // Path "Capataz:Lead:Provider"; Origin: code|base|detected|machine|env|cli
  public static class EffectiveConfig {
      public static IReadOnlyList<EffectiveEntry> Build(JsonObject code, LayerSnapshot layers,
          IConfiguration env, IConfiguration cli, Func<string, bool> isSecret);
  }
  ```
  Toda folha da união das camadas; origem = camada mais alta que define a chave (cli > env > machine > detected > base > code); comparação de chave sem maiúsculas; arrays viram uma folha (`Value` = JSON compacto); segredo definido → `"***"`; ordenado por Path.
- `src/Capataz.Server/StartupSources.cs` (novo): `public sealed record StartupSources(IConfiguration Env, IConfiguration Cli);` registrado como singleton no Program.cs (env = `AddEnvironmentVariables()`, cli = `AddCommandLine(serverArgs)`, cada um isolado).
- `GET /config/effective` → `{ "entries": [{ "path", "value", "origin" }], "baseSource": { "origin", "filePath", "error" } }` (camelCase; leitura, sem segredos, mesma regra de acesso do `GET /config`).
- `RouterOptions.Order: Dictionary<string, List<string>>` (case-insensitive), default:
  - `simple`: [opencode, gemini, codex, dsh, copilot, agy-gemini, agy-claude, claude]
  - `default`: [gemini, codex, dsh, copilot, agy-gemini, agy-claude, opencode, claude]
  `IReadOnlyList<string>? OrderFor(bool? simple)` → `simple` se true, senão `default`; lista vazia/ausente → null. Uma lista configurada **substitui** a default (nunca concatena; usar o padrão de `ConfiguredLists`). `{"default": []}` desliga = ranking automático legado.
- `RankContext`: novo parâmetro opcional `IReadOnlyList<string>? Order = null` no fim. `ProviderRanking.Rank`: ordem = PreferNonDirect → Health → **índice em Order** (listados primeiro, na ordem; não listados depois) → critérios atuais (Simple, PreferIdle, EffectiveCost, Money, nome). Order null = comportamento atual idêntico. Exclusões (cota, circuito, saúde em `EligibleAsync`/`JobScheduler`/`ModelPolicy`) não mudam.

## T1 — CodeDefaults e EffectiveConfig
- Arquivos: `src/Capataz.Core/Config/CodeDefaults.cs` (cria), `src/Capataz.Core/Config/EffectiveConfig.cs` (cria), `tests/Capataz.Tests/EffectiveConfigTests.cs` (cria).
- Depende de: nada.
- Pronto quando: testes cobrindo origem por camada (cada uma vence a de baixo), chave só no código → `code`, segredo mascarado, array como folha única, CodeDefaults contém `Capataz:Lead:Provider` e `Capataz:Router:Order`-agnóstico (não depender de T2).
- modelo: sonnet | esforço: medium

## T2 — Ordem explícita de workers
- Arquivos: `src/Capataz.Core/CapatazOptions.cs` (só `RouterOptions`), `src/Capataz.Core/Config/ConfiguredLists.cs` (só se preciso para substituir listas dentro do dicionário), `src/Capataz.Core/Workers/ProviderRanking.cs`, `src/Capataz.Core/Workers/WorkerCatalog.cs` (só `All`), `src/Capataz.Core/Jobs/JobScheduler.cs` (OrderedAsync, LegacyPickFallbackAsync), `src/Capataz.Core/Jobs/ModelPolicy.cs` (PickQuotaSwapAsync), `src/Capataz.Core/Jobs/RuleAdvisor.cs`, `src/Capataz.Core/Jobs/RuleRouter.cs`, `tests/Capataz.Tests/ExplicitOrderTests.cs` (cria), testes de ranking/roteamento existentes só se a expectativa mudar (justificar no relatório).
- Depende de: nada.
- Pronto quando: todos os call sites de `Rank` passam `options.Router.OrderFor(simple)`; testes: ordem configurada vence CostRank; não listado vai depois; worker indisponível continua rebaixado mesmo listado primeiro; `Order` vazio = legado; lista configurada substitui a default; `ProviderRankingTests`, `RuleRouterTests`, `SimpleWorkerRoutingTests`, `RoutingSelectorTests` verdes.
- modelo: sonnet | esforço: high

## T3 — Mover ajustes para o código e enxugar base.json/appsettings
- Arquivos: `src/Capataz.Core/CapatazOptions.cs` (exceto `RouterOptions.Order`), `src/Capataz.Core/Routing/RouteScoreModels.cs` (default do Mode), `src/Capataz.Core/Workers/WorkerCatalog.cs` (só `Defaults`), `config/base.json`, `src/Capataz.Server/appsettings.json` (fica só Logging e AllowedHosts), `tests/Capataz.Tests/BaseConfigTests.cs`, e testes que quebrarem por default novo (proibido: `ConfigEndpointsTests.cs`, `EffectiveConfigTests.cs`, `ExplicitOrderTests.cs`).
- Depende de: T2 (mesmos arquivos).
- Pronto quando: base.json só com as chaves da lista "Ficam"; valores efetivos do servidor real idênticos aos de antes (conferir: `Merge(CodeDefaults, base novo)` == `Merge(code antigo, base antigo + appsettings antigo)` para toda chave da divisão — escrever isso como teste temporário ou checar à mão e relatar); testes ajustados com o novo default sem afrouxar o que verificam.
- modelo: sonnet | esforço: high

## T4 — Origem efetiva no servidor
- Arquivos: `src/Capataz.Server/StartupSources.cs` (cria), `src/Capataz.Server/Program.cs`, `src/Capataz.Server/ConfigEndpoints.cs`, `src/Capataz.Core/Config/ConfigSchema.cs` (origem `cli` separada de `env`; nada de camada appsettings), `src/Capataz.Core/Config/MachineCapabilities.cs` (DetectedLayer passa a olhar `Merge(CodeDefaults.Build(), base)` como camada de baixo), `tests/Capataz.Tests/ConfigEndpointsTests.cs`, `tests/Capataz.Tests/MachineCapabilitiesTests.cs`.
- Depende de: T1.
- Pronto quando: `GET /config/effective` conforme contrato; teste com chave via CLI → `cli`, via env → `env`, só no código → `code`; segredos nunca saem; DetectedLayer com testes verdes.
- modelo: sonnet | esforço: medium

## T5 — `capataz config show`
- Arquivos: `src/Capataz.Cli/ConfigShow.cs` (cria), `src/Capataz.Cli/CliArgs.cs`, `src/Capataz.Cli/CliRunner.cs`, `src/Capataz.Cli/CapatazClient.cs`, `tests/Capataz.Tests/ConfigShowTests.cs` (cria).
- Depende de: T4.
- Pronto quando: `capataz config show` lista `chave = valor`; `--origin` acrescenta a camada em português (código, base, detectada, máquina, env, cli); filtro opcional por prefixo (`capataz config show Router --origin`); `--json` devolve o JSON cru; usa o servidor via HTTP como os outros comandos; teste de formatação com StringWriter.
- modelo: sonnet | esforço: medium

## T6 — Teste-guarda do base.json e documentação
- Arquivos: `tests/Capataz.Tests/BaseConfigPolicyTests.cs` (cria), `docs/config.md` (cria), `README.md` (só a seção de configuração).
- Depende de: T1, T3.
- Pronto quando: teste lê o `config/base.json` real (achar a raiz subindo até `Capataz.sln`) e falha se (a) alguma chave não existe em `CapatazOptions` — bind com `BinderOptions.ErrorOnUnknownConfiguration = true`; (b) alguma folha é igual ao default do código — comparar com `CodeDefaults.Build()`, e para `Workers:<nome>:<campo>` com `WorkerCatalog.Resolve(nome, new CapatazOptions())`; mensagem de falha cita a chave. `docs/config.md`: ordem das camadas, o que vai em cada uma, justificativa de cada chave do base.json, `Router.Order`, `capataz config show --origin`.
- modelo: sonnet | esforço: medium

## Ondas
- [x] Onda 1: T1, T2 | verificação: build + testes afetados (238 ok; 9 falhas só do git 2.17 da máquina, `git init -b`)
- [x] Onda 2: T3, T4 | verificação: suíte completa sem falhas além do git 2.17 após corrigir 3 testes de default; afetados 223 ok
- [x] Onda 3: T5, T6 | verificação final: Release 0 erros; suíte 2062 ok (657 falhas só do git 2.17, 1 de tempo que passa isolada); web build ok
