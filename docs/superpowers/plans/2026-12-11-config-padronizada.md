# Config padronizada (base + exceções + tela) Implementation Plan

## Situação em 28/12/2026

- Feito: camadas e base (`config/base.json`, `Config/{ConfigLayers,BaseConfig,LayeredConfig}.cs`), detecção (`MachineCapabilities.cs`),
- listas de provedores (`CapatazOptions.cs`), API e tela (`ConfigEndpoints.cs`, `settings/`), reinício (`ServerRestart.cs`), linha do `doctor`.
- Falta: nada de código identificado. Task 10 (instalar e migrar nas duas máquinas) e a conferência da tela: não confirmado (uso real do dono).
- `[x]` só nos passos de implementação confirmados no HEAD `8e36930d`; FAIL/PASS e commits de cada passo não foram reexecutados.

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Uma config base versionada no repo, igual nos dois PCs, com exceções mínimas por máquina, detecção do que a
máquina tem, e uma tela de Configurações no app para ver e mudar tudo sem editar JSON.

**Architecture:** O servidor pré-mescla base (`<repo>/config/base.json`), camada detectada e camada máquina
(`%LOCALAPPDATA%\Capataz\config.json`) num único documento JSON (objetos por chave, arrays e escalares substituem) e
o entrega ao `ConfigurationBuilder`; env e linha de comando continuam por cima. Uma API `/config` expõe valor por
camada e aceita patches; a tela em Preact consome essa API. Aplicar = reiniciar o servidor.

**Tech Stack:** .NET 10 (minimal API, `System.Text.Json.Nodes`), xUnit, Preact + signals (Vite).

**Spec:** `docs/superpowers/specs/2026-12-11-config-padronizada-design.md`

## Global Constraints

- Ordem das camadas: padrões do código → base → detectado → máquina → ambiente/linha de comando.
- Merge: objeto mescla por chave; array e escalar substituem; `null` explícito na camada de cima apaga o valor.
- Detecção só desliga/remove; nunca liga algo que a base não ligou. Camada máquina sempre vence a detecção.
- Escrita de config (`PUT`/`POST` em `/config/*`) só de loopback; remoto recebe 403.
- Toda reescrita de `config.json` ou `base.json` faz antes um backup `<arquivo>.bak-yyyyMMdd-HHmmss`.
- A tela nunca mostra nem grava valores de chaves de API; só o nome da variável e se ela existe.
- Nada de commit/push automático do `base.json`; a API devolve o diff e o status git.
- `Router.Provider`/`Router.Fallback` antigos continuam aceitos e viram `[Provider, Fallback]` quando
  `Router.Providers` está vazio. Mesmo para `Memory.UseOllama`/`UseOpenRouter` → `Memory.Providers`.
- Commits sem qualquer menção a Claude/IA (regra do usuário).
- Verificação de cada tarefa: `dotnet build Capataz.sln && dotnet test tests/Capataz.Tests` (e
  `npm run build --prefix src/Capataz.Web` quando tocar o web).

## Review Focus

1. `base.json` inválido no repo (ex.: marcadores de conflito depois de um pull) → o servidor sobe com a cópia
   embutida, registra um aviso e `GET /config` traz `baseError`. Teste na Task 2.
2. Repo movido/apagado depois do build → base embutida; `PUT /config/base` responde 409 dizendo que o repo não foi
   achado. Testes nas Tasks 2 e 6.
3. Ollama lento ou fora do ar na subida → tratado como ausente em no máximo 1,5 s; a subida não trava. Teste na Task 3.
4. Patch com tipo errado ou provider desconhecido → 400 com erro por campo e o arquivo intacto (mesmo bytes). Teste
   na Task 6.
5. `PUT /config/machine` vindo de endereço remoto → 403 e nada gravado. Teste na Task 6.

---

### Task 1: Merge de camadas JSON

**Files:**
- Create: `src/Capataz.Core/Config/ConfigLayers.cs`
- Test: `tests/Capataz.Tests/ConfigLayersTests.cs`

**Interfaces:**
- Produces: `public static class ConfigLayers { public static JsonObject Merge(JsonObject lower, JsonObject? upper); }`
  — devolve um novo objeto (não muta as entradas). Chaves comparadas sem diferenciar maiúsculas, mantendo a grafia
  da camada de cima.

- [ ] **Step 1: Testes que falham**

```csharp
[Fact] public void Objects_merge_by_key()
{   // {"A":{"X":1,"Y":2}} + {"a":{"y":3}} => A.X=1, A.y=3 (sem chave duplicada)
}
[Fact] public void Arrays_replace_instead_of_merging_by_index()
{   // {"L":["a","b","c"]} + {"L":["x"]} => L == ["x"]
}
[Fact] public void Explicit_null_removes_the_lower_value()
{   // {"E":"v","K":1} + {"E":null} => não contém "E"; K==1
}
[Fact] public void Scalars_replace_and_inputs_are_not_mutated() { }
[Fact] public void Null_upper_returns_a_copy_of_lower() { }
```

- [ ] **Step 2:** `dotnet test tests/Capataz.Tests --filter ConfigLayersTests` → FAIL (tipo não existe).
- [x] **Step 3:** Implementar `Merge` recursivo com `JsonNode.DeepClone()`.
- [ ] **Step 4:** Mesmo comando → PASS.
- [ ] **Step 5:** Commit `feat(config): merge de camadas JSON com arrays substituindo`.

---

### Task 2: Base versionada e carga em camadas no servidor

**Files:**
- Create: `config/base.json` (conteúdo da seção "Conteúdo inicial" do spec; `Router.Providers` só entra na Task 4 —
  até lá use `"Provider": "gemini", "Fallback": "openrouter"`)
- Create: `src/Capataz.Core/Config/BaseConfig.cs`
- Modify: `src/Capataz.Server/Capataz.Server.csproj` (metadado do repo + recurso embutido)
- Modify: `src/Capataz.Server/Program.cs:21-28`
- Modify: `src/Capataz.Server/ServiceCollectionExtensions.cs:28-35` (generalizar o PostConfigure de listas)
- Test: `tests/Capataz.Tests/BaseConfigTests.cs`

**Interfaces:**
- Consumes: `ConfigLayers.Merge`.
- Produces:
  - `public sealed record BaseConfigSource(string? RepoRoot, string? FilePath, string Origin /* "repo"|"embedded"|"override" */, string? Error);`
  - `public static class BaseConfig {`
    `public const string RepoMetadataKey = "CapatazRepoRoot";`
    `public static BaseConfigSource Locate(string? overridePath, string? buildRepoRoot, Func<string,bool> fileExists);`
    `public static (JsonObject Json, BaseConfigSource Source) Load(BaseConfigSource located, Func<Stream?> embedded);`
    `public static string? BuildRepoRoot();` // lê AssemblyMetadata(RepoMetadataKey) do entry assembly
    `}`
  - `public static class ConfiguredLists { public static void Apply(object options, IConfiguration section); }` —
    para cada propriedade `List<string>` (recursivo nas sub-opções e dicionários) presente na config, substitui a lista
    em vez de manter os padrões que o binder anexou. Substitui o `PostConfigure` de `OpenRouter:Models`/`OpenCode:Models`.
  - Em `Program.cs`, uma função `LayeredConfig.Build(string dataDirectory, JsonObject detected) -> (Stream merged, LayerSnapshot layers)`
    em `src/Capataz.Core/Config/LayeredConfig.cs`, com
    `public sealed record LayerSnapshot(JsonObject Base, JsonObject Detected, JsonObject Machine, BaseConfigSource BaseSource);`
    registrado como singleton para a API. Nesta task, `detected` é `new JsonObject()`.

- [ ] **Step 1: Testes que falham**

```csharp
[Fact] public void Override_path_wins_over_build_repo() // Origin=="override"
[Fact] public void Build_repo_base_is_used_when_file_exists() // FilePath == <repo>/config/base.json, Origin=="repo"
[Fact] public void Missing_repo_falls_back_to_embedded() // Origin=="embedded"
[Fact] public void Invalid_repo_json_falls_back_to_embedded_with_error()
{   // arquivo com "<<<<<<< HEAD" => Source.Origin=="embedded", Source.Error contém "base.json"
}
[Fact] public void Machine_list_replaces_code_default_list()
{   // padrão de Router.Multidimensional.ActiveActions + máquina ["Triage"] => exatamente ["Triage"] após Bind+ConfiguredLists.Apply
}
[Fact] public void Machine_value_overrides_base_value()
{   // base Gemini.RouterModel="gemini-3.8-flash", máquina "x" => options.Gemini.RouterModel=="x"
}
```

- [ ] **Step 2:** `dotnet test tests/Capataz.Tests --filter BaseConfigTests` → FAIL.
- [x] **Step 3:** Implementar `BaseConfig`, `LayeredConfig`, `ConfiguredLists`. No csproj:
  `<AssemblyAttribute Include="System.Reflection.AssemblyMetadataAttribute"><_Parameter1>CapatazRepoRoot</_Parameter1><_Parameter2>$(MSBuildThisFileDirectory)..\..\</_Parameter2></AssemblyAttribute>`
  (normalizar com `Path.GetFullPath` em runtime) e `<EmbeddedResource Include="..\..\config\base.json" LogicalName="Capataz.base.json" />`.
  Override do caminho: `Capataz:BaseConfigPath` (lido da camada máquina ou env). Em `Program.cs`, trocar
  `AddJsonFile(globalConfig)` por `AddJsonStream(merged)` sempre (mesmo sem `config.json`), seguido de env e linha de
  comando; logar aviso quando `BaseSource.Error` não for nulo.
- [ ] **Step 4:** Testes → PASS; `dotnet build Capataz.sln` ok.
- [ ] **Step 5:** Commit `feat(config): base versionada em config/base.json carregada antes da config da máquina`.

---

### Task 3: Camada detectada (capacidades da máquina)

**Files:**
- Create: `src/Capataz.Core/Config/MachineCapabilities.cs`
- Modify: `src/Capataz.Core/Config/LayeredConfig.cs`, `src/Capataz.Server/Program.cs`
- Test: `tests/Capataz.Tests/MachineCapabilitiesTests.cs`

**Interfaces:**
- Consumes: `LayeredConfig.Build`, `ConfigLayers.Merge`.
- Produces:
  - `public sealed record MachineCapabilities(bool OllamaUp, bool OpenCodeFound, bool OpenRouterKey, string? AgyPath, string? DshPath, IReadOnlyDictionary<string,string> Notes);`
  - `public static class CapabilityProbe { public static MachineCapabilities Probe(JsonObject baseAndMachine, Func<string,string?> env, Func<string,string?> resolveExe, Func<string,TimeSpan,bool> httpOk); }`
    — `httpOk(url, timeout)` com timeout 1,5 s para `{Ollama.BaseUrl}/api/tags`. Locais extras para `agy`:
    `%LOCALAPPDATA%\agy\bin\agy.exe`.
  - `public static class DetectedLayer { public static JsonObject Build(JsonObject @base, JsonObject machine, MachineCapabilities caps); }`
    Regras (cada uma só se a chave não existir na camada máquina):
    - `!OllamaUp` → `Ollama.Enabled=false`; remove `"ollama"` de `Router.Providers` e `Memory.Providers`.
    - `!OpenCodeFound` → `OpenCode.Enabled=false`, `Workers.opencode.Enabled=false`.
    - `!OpenRouterKey` → `OpenRouter.Enabled=false`; remove `"openrouter"` das duas listas.
    - `AgyPath` achado e base sem `Antigravity.Executable` → define; não achado → `Antigravity.Enabled=false`
      (se a propriedade existir; senão desligar cada perfil).
    - `DshPath` idem para `Dsh.Executable`.
  - `LayeredConfig.Build` passa a calcular `detected` e a mesclar `Merge(Merge(base, detected), machine)`.
  - `MachineCapabilities` registrado como singleton.

- [ ] **Step 1: Testes que falham**

```csharp
[Fact] public void Ollama_down_disables_it_and_drops_it_from_provider_lists()
{   // base Router.Providers ["gemini","openrouter","ollama"] => detected Router.Providers ["gemini","openrouter"], Ollama.Enabled false
}
[Fact] public void Machine_layer_wins_over_detection() // máquina Ollama.Enabled=true => detected não contém Ollama
[Fact] public void Detection_never_enables() // base OpenCode.Enabled=false + caps.OpenCodeFound => detected sem OpenCode
[Fact] public void Missing_openrouter_key_drops_it() 
[Fact] public void Slow_ollama_counts_as_down_within_timeout()
{   // httpOk fake que respeita o timeout recebido; assert timeout passado <= 1,5 s e OllamaUp == false
}
```

- [ ] **Step 2:** `--filter MachineCapabilitiesTests` → FAIL.
- [x] **Step 3:** Implementar; `Program.cs` chama `CapabilityProbe.Probe` com `ExecutableResolver.Resolve` e um
  `HttpClient` síncrono de curta duração.
- [ ] **Step 4:** PASS + build.
- [ ] **Step 5:** Commit `feat(config): camada detectada desliga o que a máquina não tem`.

---

### Task 4: Roteador com lista de provedores e registro de tentativas

**Files:**
- Modify: `src/Capataz.Core/CapatazOptions.cs` (`RouterOptions`), `src/Capataz.Core/Jobs/Routing.cs:113`,
  `src/Capataz.Core/Jobs/ClaudeRouter.cs:31-219`, `config/base.json`
- Test: `tests/Capataz.Tests/RouterProviderChainTests.cs`

**Interfaces:**
- Produces:
  - `RouterOptions.Providers: List<string> = []` e `public IReadOnlyList<string> EffectiveProviders` →
    `Providers` não vazio ? `Providers` : `[Provider, Fallback]` sem nulos/vazios, sem duplicatas.
  - `public sealed record RouteAttempt(string Provider, string? Model, long DurationMs, decimal? CostUsd, string? Error);`
  - `RouteDecision` ganha `IReadOnlyList<RouteAttempt>? Attempts = null` (último parâmetro).
- `DecideAsync` percorre `EffectiveProviders` em ordem; cada provider usa o `Run*Async` existente (os de executável,
  `codex`/`dsh`, continuam com `FallbackExecutable` só quando aparecem fora da primeira posição, como hoje). A
  primeira decisão válida ganha `Source = provider` e `Attempts` com todas as tentativas; todas falhando → `Rules`
  com `Attempts` preenchido e o motivo juntando os erros, como hoje.
- `config/base.json`: `"Router": { "Providers": ["gemini", "openrouter", "ollama"], ... }` e remove `Provider`/`Fallback`.

- [ ] **Step 1: Testes que falham** (usar fakes no estilo de `GeminiIntegrationTests.FakeGeminiClient` e
  `OpenRouterIntegrationTests.FakeOpenRouterClient`)

```csharp
[Fact] public async Task First_provider_that_answers_wins_and_earlier_failures_are_recorded()
{   // Providers ["gemini","openrouter"], gemini devolve Error="429" => d.Source=="openrouter";
    // d.Attempts.Count==2; d.Attempts[0].Provider=="gemini" && d.Attempts[0].Error contém "429"; d.Attempts[1].Error==null
}
[Fact] public async Task Legacy_provider_and_fallback_become_the_list()
{   // Provider="gemini", Fallback="openrouter", Providers vazio => EffectiveProviders == ["gemini","openrouter"]
}
[Fact] public async Task All_failing_falls_to_rules_with_every_attempt() // Source==RuleRouter.Source, Attempts.Count==3
```

- [ ] **Step 2:** `--filter RouterProviderChainTests` → FAIL.
- [ ] **Step 3:** Implementar; manter `ClaudeRouterFallbackTests` e `RouterTests` passando.
- [ ] **Step 4:** `dotnet test tests/Capataz.Tests` → PASS.
- [ ] **Step 5:** Commit `feat(router): lista ordenada de provedores e registro de cada tentativa`.

---

### Task 5: Memória com lista de provedores

**Files:**
- Modify: `src/Capataz.Core/CapatazOptions.cs` (`RepoMemoryOptions`), `src/Capataz.Core/Memory/RepoMemoryConsolidator.cs:110-130`,
  `config/base.json`
- Test: `tests/Capataz.Tests/RepoMemoryProvidersTests.cs`

**Interfaces:**
- Produces: `RepoMemoryOptions.Providers: List<string> = []`; `EffectiveProviders` → `Providers` não vazio ?
  `Providers` : (`UseOpenRouter` ? ["openrouter"] : []) + (`UseOllama` ? ["ollama"] : []) (mantém a prioridade atual
  do código). O consolidador usa o primeiro da lista cujo cliente está habilitado; em erro, tenta o próximo e por fim
  o template determinístico.
- `config/base.json`: `"Memory": { "Providers": ["ollama", "openrouter"] }`.

- [ ] **Step 1:** Testes: `Uses_first_enabled_provider_in_order` (ollama habilitado → usa ollama mesmo com
  openrouter habilitado); `Falls_through_on_error`; `Legacy_flags_keep_openrouter_first`.
- [ ] **Step 2:** FAIL. **Step 3:** Implementar. **Step 4:** PASS.
- [ ] **Step 5:** Commit `feat(memory): lista ordenada de provedores`.

---

### Task 6: API `/config`

**Files:**
- Create: `src/Capataz.Core/Config/ConfigSchema.cs`, `src/Capataz.Core/Config/ConfigFileWriter.cs`,
  `src/Capataz.Server/ConfigEndpoints.cs`
- Modify: `src/Capataz.Server/Program.cs` (mapear), `src/Capataz.Core/Capataz.Core.csproj`
  (`<GenerateDocumentationFile>true</GenerateDocumentationFile>` e XML como recurso embutido `Capataz.Core.xml`)
- Test: `tests/Capataz.Tests/ConfigEndpointsTests.cs` (host no padrão de `UiEndpointsTests`, header `X-Test-Local`)

**Interfaces:**
- Consumes: `LayerSnapshot`, `MachineCapabilities`, `ConfigLayers.Merge`, `ConfiguredLists.Apply`, `BaseConfig`.
- Produces:
  - `public sealed record ConfigField(string Path, string Type /* bool|int|number|string|list|map|object */, string? Description, string[]? Choices, JsonNode? Default, JsonNode? Base, JsonNode? Detected, JsonNode? Machine, JsonNode? Effective, string Origin /* default|base|detected|machine|env */);`
  - `public sealed record ConfigView(IReadOnlyList<ConfigField> Fields, string? BasePath, string BaseOrigin, string? BaseError, bool BaseDirty, bool PendingRestart);`
  - `public sealed record ConfigPatch(Dictionary<string, JsonNode?> Set, List<string> Remove);` (caminhos com `.`)
  - `public static class ConfigSchema { public static IReadOnlyList<ConfigField> Describe(LayerSnapshot layers, IConfiguration effective); }`
    — reflection sobre `CapatazOptions`; `Choices` para nomes de provider: `["claude","codex","dsh","ollama","gemini","openrouter"]`.
    Campos cujo nome termina em `ApiKeyVariable` vêm com `Effective` = nome da variável e uma propriedade extra no
    `Description`: "definida"/"ausente" (nunca o valor).
  - `public static class ConfigFileWriter { public static JsonObject ApplyPatch(JsonObject layer, ConfigPatch patch); public static void Write(string path, JsonObject layer, TimeProvider time); }`
    — `Write` faz o backup `.bak-yyyyMMdd-HHmmss` e grava via arquivo temporário + `File.Move(overwrite: true)`.
  - Endpoints:
    - `GET /config` → `ConfigView`
    - `GET /config/capabilities` → `MachineCapabilities`
    - `PUT /config/machine` (body `ConfigPatch`) → 200 `ConfigView` | 400 `ValidationProblem` | 403
    - `PUT /config/base` → idem; 409 quando `BaseOrigin != "repo"`; resposta inclui `diff` (`git -C <repo> diff -- config/base.json`)
    - `POST /config/machine/prune` → remove da camada máquina caminhos cujo `Effective` sem eles é igual; devolve os removidos
  - Validação: monta a config resultante, faz `Bind` + `ConfiguredLists.Apply` em um `CapatazOptions` novo; falha de
    conversão vira erro por campo; valores de `Router.Providers`/`Memory.Providers` fora de `Choices` são erro.
  - Escrita só de loopback (reusar o teste de `ProjectEndpoints.cs:146`). Depois de gravar, `PendingRestart=true`.

- [ ] **Step 1: Testes que falham**

```csharp
[Fact] public async Task Get_config_reports_origin_per_layer() // Gemini.RouterModel Origin=="base"; com máquina "x" => "machine"
[Fact] public async Task Put_machine_writes_patch_and_backup() // arquivo contém o valor; existe *.bak-*
[Fact] public async Task Invalid_patch_is_rejected_and_file_unchanged()
{   // Set {"Lead.ExplorerTrialRate": "abc"} => 400; bytes do config.json iguais aos de antes
}
[Fact] public async Task Unknown_provider_is_rejected() // Router.Providers ["gemini","foo"] => 400 com "foo"
[Fact] public async Task Remote_write_is_forbidden() // sem X-Test-Local => 403 e arquivo intacto
[Fact] public async Task Put_base_without_repo_is_conflict() // base embutida => 409
[Fact] public async Task Prune_removes_values_equal_to_base()
[Fact] public async Task Api_key_values_are_never_returned() // env GEMINI_API_KEY="segredo" => corpo não contém "segredo"
```

- [ ] **Step 2:** `--filter ConfigEndpointsTests` → FAIL.
- [x] **Step 3:** Implementar.
- [ ] **Step 4:** PASS + `dotnet test tests/Capataz.Tests`.
- [ ] **Step 5:** Commit `feat(config): API /config com camadas, patch validado e limpeza de redundâncias`.

---

### Task 7: Aplicar = reiniciar o servidor

**Files:**
- Create: `src/Capataz.Server/ServerRestart.cs`
- Modify: `src/Capataz.Server/ConfigEndpoints.cs`, `src/Capataz.Server/Program.cs` (início)
- Test: `tests/Capataz.Tests/ServerRestartTests.cs`

**Interfaces:**
- Consumes: `JobRunnerHost.Running`, `ServerBootstrap.ServeCommand`/`StartDetached` (`src/Capataz.Cli`).
- Produces:
  - `public sealed record ApplyResult(string Status /* "restarting"|"waiting" */, int RunningJobs);`
  - `public sealed class ServerRestart(JobRunnerHost jobs, IHostApplicationLifetime lifetime, Func<int, bool> launchReplacement)`
    com `ApplyResult Request(bool whenIdle)`: sem jobs (ou `whenIdle=false`) → `launchReplacement(Environment.ProcessId)`
    e `StopApplication()` após 200 ms; com jobs e `whenIdle` → agenda verificação a cada 5 s até `Running==0`.
  - `POST /config/apply?whenIdle=true|false` → `ApplyResult` (loopback only).
  - Substituto: `<exe> serve` iniciado com env `CAPATAZ_WAIT_PID=<pid>`; no topo de `Program.cs`, se a variável
    existir, espera aquele processo sair (máx. 30 s) antes de abrir a porta.

- [ ] **Step 1:** Testes: `Restarts_now_when_idle` (launch chamado com o pid, status "restarting");
  `Waits_while_jobs_run` (status "waiting", launch não chamado até `Running` virar 0 num fake).
- [ ] **Step 2:** FAIL. **Step 3:** Implementar. **Step 4:** PASS.
- [ ] **Step 5:** Commit `feat(config): aplicar reinicia o servidor, esperando jobs quando pedido`.

---

### Task 8: Tela de Configurações

**Files:**
- Create: `src/Capataz.Web/src/Settings.tsx`
- Modify: `src/Capataz.Web/src/store.ts` (`SETTINGS_HASH = '#/config'`, `settingsOpen`, `openSettings()`),
  `src/Capataz.Web/src/App.tsx` (hash e render, no padrão de `Stats`), `src/Capataz.Web/src/CommandPalette.tsx`
  (entrada "Configurações"), `src/Capataz.Web/src/Sidebar.tsx` (link perto do `QuotaRings`), `src/Capataz.Web/src/types.ts`
  (tipos espelhando `ConfigField`, `ConfigView`, `ConfigPatch`, `MachineCapabilities`, `ApplyResult`), `src/Capataz.Web/src/styles.css`

**Interfaces:**
- Consumes: endpoints da Task 6 e 7 via `getJson`/`sendJson` de `api.ts`.
- Comportamento (o layout fica a critério, seguindo o estilo existente):
  - Seções pelo primeiro segmento do `Path`; busca por texto; filtro "só o que difere da base" (`Origin` em
    `machine|detected|env`).
  - Controle por `Type`: switch, número, texto, select quando há `Choices`, lista ordenável (botões subir/descer +
    remover/adicionar) para `Router.Providers`/`Memory.Providers` e demais listas.
  - Selo de origem por campo; ações "voltar pra base" (patch `Remove`) e "promover pra base" (`PUT /config/base` com
    o valor e `Remove` na máquina).
  - Edições ficam pendentes; "Revisar" mostra lista de/para antes de enviar.
  - Painel "Esta máquina": `GET /config/capabilities`, chaves de API presentes (sim/não) e a cota atual dos workers
    por assinatura (reusar os dados do `QuotaRings`).
  - Faixa quando `PendingRestart`: botões "Aplicar agora" e "Aplicar quando ocioso"; quando `BaseDirty`: aviso
    "base com alteração não commitada" com o diff e o comando `git -C <repo> commit config/base.json`.
  - Botão "Limpar redundâncias" → `POST /config/machine/prune`, mostra o que saiu.
  - Modo remoto (escrita 403): controles desabilitados com aviso.

- [ ] **Step 1:** Implementar.
- [ ] **Step 2:** `npm run build --prefix src/Capataz.Web` → sem erros de tipo.
- [ ] **Step 3:** Subir o servidor local (`dotnet run --project src/Capataz.Server -- --Capataz:Port=5399 --Capataz:DataDirectory=<scratch>`),
  abrir `http://127.0.0.1:5399/#/config` e conferir: mudar `Budget.MonthlyMoneyUsd`, revisar, salvar, ver selo
  "máquina", voltar pra base, aplicar.
- [ ] **Step 4:** Commit `feat(web): tela de Configurações`.

---

### Task 9: `capataz doctor` mostra as camadas

**Files:**
- Modify: `src/Capataz.Cli/Doctor.cs:57-80`
- Test: `tests/Capataz.Tests/DoctorTests.cs` (criar se não existir)

**Interfaces:**
- Consumes: `BaseConfig.Locate`, `BaseConfig.BuildRepoRoot`.
- Saída nova logo após a linha `config:`:
  `base:   <caminho> (repo|embedded|override)[; erro: <msg>]` e `exceções: <n> chaves em config.json`.

- [ ] **Step 1:** Teste com `StringWriter`: contém `base:` e `exceções:`.
- [ ] **Step 2:** FAIL. **Step 3:** Implementar. **Step 4:** PASS.
- [ ] **Step 5:** Commit `feat(doctor): mostra base e número de exceções`.

---

### Task 10: Instalar e migrar (casa) + roteiro do trabalho

**Files:**
- Modify: `README.md` (seção curta "Configuração": camadas, tela, exceções por máquina)

- [ ] **Step 1:** Verificação final: `dotnet build Capataz.sln -c Release && dotnet test tests/Capataz.Tests && npm run build --prefix src/Capataz.Web`.
- [ ] **Step 2:** Conferir que não há jobs rodando (`GET /health` + lista de jobs), publicar
  (`dotnet publish src/Capataz.Server -c Release -r win-x64`), `capataz.exe stop`, trocar os binários em
  `%LOCALAPPDATA%\Capataz\bin`, `schtasks /run /tn Capataz`.
- [ ] **Step 3:** Abrir a tela, "Limpar redundâncias"; deixar na máquina só `Budget.MonthlyMoneyUsd: 25` (casa).
  Conferir `capataz doctor` (base = repo) e que o roteador usa `gemini-3.8-flash`.
- [ ] **Step 4:** Commit do README; entregar ao Davi o roteiro do trabalho: `git pull`, publicar/instalar, abrir a
  tela, limpar redundâncias, manter `Budget.MonthlyMoneyUsd: 10` e `Dsh.Executable`.
