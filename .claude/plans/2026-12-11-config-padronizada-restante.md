# Plano: config padronizada, Tasks 3 a 10 (restante)
Execução: carregue a skill plano-paralelo e siga as Fases 2 e 3.
Slug: config-padronizada-restante | Criado: 2026-12-11 | Limite de turnos: 30
Verificação final: `dotnet build Capataz.sln -c Release && dotnet test tests/Capataz.Tests && npm run build --prefix src/Capataz.Web`
Sujos antes: nenhum (worktree .claude/worktrees/config-padronizada, branch config-padronizada, HEAD fc763e4; Tasks 1 e 2 já commitadas)

Autoridade: spec `docs/superpowers/specs/2026-12-11-config-padronizada-design.md`; plano original `docs/superpowers/plans/2026-12-11-config-padronizada.md`.
Cada tarefa T<n> abaixo = Task <n> do plano original. O texto completo (interfaces, testes, mensagem de commit) está em
`.superpowers/sdd/2026-12-11-config-padronizada/task-<n>-brief.md` (caminho a partir da raiz da worktree). Valores exatos (nomes, assinaturas, casos de teste) só lá: usar literalmente.

## Contratos
Já existem (Tasks 1-2), em `src/Capataz.Core/Config/`:
- `ConfigLayers.Merge(JsonObject lower, JsonObject? upper) -> JsonObject` (objeto mescla por chave sem maiúsculas, array/escalar substituem, null apaga)
- `BaseConfigSource(string? RepoRoot, string? FilePath, string Origin /*repo|embedded|override*/, string? Error)`; `BaseConfig.Locate/Load/BuildRepoRoot`; `BaseConfig.OverrideKey = "BaseConfigPath"`
- `LayerSnapshot(JsonObject Base, JsonObject Detected, JsonObject Machine, BaseConfigSource BaseSource)`; `LayeredConfig.Build(string dataDirectory, JsonObject detected) -> (Stream Merged, LayerSnapshot Layers)` (+ overload com injeção de env/arquivo, ver LayeredConfig.cs); `LayeredConfig.MachineFileName = "config.json"`
- `ConfiguredLists.Apply(object options, IConfiguration section)` (lista `[]` explícita na camada de cima substitui a de baixo)
- `config/base.json` (embutido como `Capataz.base.json`), embrulhado em `{"Capataz":{...}}`; hoje usa Router `Provider`/`Fallback` e Memory `UseOllama`/`UseOpenRouter`. Sob o host de teste a base é vazia.
- `src/Capataz.Server` referencia `Capataz.Cli` (T7 pode usar `ServerBootstrap`/`Proc` de lá sem nova referência).
Novos contratos: os da seção "Interfaces" de cada brief (T3: MachineCapabilities/CapabilityProbe/DetectedLayer; T4: RouterOptions.Providers/EffectiveProviders, RouteAttempt, RouteDecision.Attempts; T5: RepoMemoryOptions.Providers/EffectiveProviders; T6: ConfigField/ConfigView/ConfigPatch/ConfigSchema/ConfigFileWriter + endpoints; T7: ApplyResult/ServerRestart + `POST /config/apply`).
Contratos para T8 (roda em paralelo a T6, sem ler o código de T6): usar exatamente os JSON dos records de T6/T7 do brief 6/7, nomes em camelCase (padrão do System.Text.Json web).

Regras globais (valem para todo executor):
- Commits NÃO são feitos pelo executor; o controlador commita ao fim da onda. Executor não roda build nem suíte completa (só edita; pode escrever os testes do brief com assertivas reais).
- Sem menção a Claude/IA em nada que for escrito (código, comentários, README).
- Base nunca contém caminho de máquina, `Budget.MonthlyMoneyUsd`, `Dsh.Executable` nem valores de chaves de API; a tela e a API nunca devolvem valores de chaves.
- Escrita em `/config/*` só de loopback; remoto = 403. Nada de push/merge/publicar/trocar binário; não mexer em `%LOCALAPPDATA%\Capataz`.
- Decisões fechadas: Router.Providers = [gemini, openrouter, ollama]; Gemini.RouterModel = gemini-3.8-flash; Memory.Providers = [ollama, openrouter]; worker gemini ligado; AGY NÃO é desligado por config (só se o executável não existir, via detecção).

## Ondas
- [x] Onda 1: T3✓, T4✓, T9✓ | verificação: `dotnet build Capataz.sln && dotnet test tests/Capataz.Tests` | correções: 0
- [x] Onda 2: T5✓, T6✓, T8✓ | verificação: `dotnet build Capataz.sln && dotnet test tests/Capataz.Tests && npm run build --prefix src/Capataz.Web` | correções: 0
- [x] Onda 3: T7✓ | verificação: `dotnet build Capataz.sln && dotnet test tests/Capataz.Tests` | correções: 0
- [ ] Onda 4: T10 | verificação: `dotnet build Capataz.sln -c Release && dotnet test tests/Capataz.Tests && npm run build --prefix src/Capataz.Web` | correções: 0

## T3
- O que: camada detectada (Task 3). Brief: task-3-brief.md. Verificar nomes reais em `CapatazOptions.cs` (executável do Antigravity, Dsh.Executable, Ollama.BaseUrl, variável da chave do OpenRouter). Timeout do probe do Ollama ≤ 1,5 s. `LayeredConfig.Build` passa a calcular o detected; atualizar chamadores e testes existentes de T2.
- Arquivos: `src/Capataz.Core/Config/MachineCapabilities.cs` (cria), `src/Capataz.Core/Config/LayeredConfig.cs`, `src/Capataz.Server/Program.cs`, `tests/Capataz.Tests/MachineCapabilitiesTests.cs` (cria), `tests/Capataz.Tests/BaseConfigTests.cs` (só se o chamador de `Build` quebrar)
- Depende de: Tasks 1-2 (feitas)
- Pronto quando: regras do brief implementadas; só desliga, máquina vence; sem rede real nos testes do host.
- modelo: sonnet | esforço: medium

## T4
- O que: roteador com lista de provedores e registro de tentativas (Task 4). Brief: task-4-brief.md. Manter `ClaudeRouterFallbackTests` e `RouterTests` verdes. Em `config/base.json` trocar Router `Provider`/`Fallback` por `Providers: ["gemini","openrouter","ollama"]`.
- Arquivos: `src/Capataz.Core/CapatazOptions.cs` (só `RouterOptions`), `src/Capataz.Core/Jobs/Routing.cs`, `src/Capataz.Core/Jobs/ClaudeRouter.cs`, `config/base.json` (só o bloco Router), `tests/Capataz.Tests/RouterProviderChainTests.cs` (cria), testes de router existentes só se a assinatura de `RouteDecision` exigir
- Depende de: nada
- Pronto quando: testes do brief escritos com assertivas reais; `RouteDecision.Attempts` preenchido; legado Provider/Fallback vira lista.
- modelo: sonnet | esforço: high

## T9
- O que: `capataz doctor` mostra base e nº de exceções (Task 9). Brief: task-9-brief.md.
- Arquivos: `src/Capataz.Cli/Doctor.cs`, `tests/Capataz.Tests/DoctorTests.cs` (cria ou estende se existir)
- Depende de: nada
- Pronto quando: saída contém `base:` e `exceções:` conforme brief; teste com StringWriter.
- modelo: sonnet | esforço: low

## T5
- O que: memória com lista de provedores (Task 5). Brief: task-5-brief.md. Em `config/base.json` acrescentar `Memory.Providers: ["ollama","openrouter"]` e remover `UseOllama`/`UseOpenRouter` da base.
- Arquivos: `src/Capataz.Core/CapatazOptions.cs` (só `RepoMemoryOptions`), `src/Capataz.Core/Memory/RepoMemoryConsolidator.cs`, `config/base.json` (só o bloco Memory), `tests/Capataz.Tests/RepoMemoryProvidersTests.cs` (cria)
- Depende de: T4 (mesmos arquivos CapatazOptions.cs e base.json)
- Pronto quando: 3 testes do brief; legado mantém openrouter primeiro.
- modelo: sonnet | esforço: medium

## T6
- O que: API `/config` (Task 6). Brief: task-6-brief.md. Inclui validação (Bind + ConfiguredLists.Apply em CapatazOptions novo), backup `.bak-yyyyMMdd-HHmmss`, 403 fora de loopback (reusar o teste de `ProjectEndpoints.cs:146`), 409 sem repo, nunca devolver valor de chave de API. `GenerateDocumentationFile` + XML embutido em Core. Mapear em Program.cs.
- Arquivos: `src/Capataz.Core/Config/ConfigSchema.cs` (cria), `src/Capataz.Core/Config/ConfigFileWriter.cs` (cria), `src/Capataz.Server/ConfigEndpoints.cs` (cria), `src/Capataz.Server/Program.cs`, `src/Capataz.Core/Capataz.Core.csproj`, `tests/Capataz.Tests/ConfigEndpointsTests.cs` (cria)
- Depende de: T3 (MachineCapabilities, LayeredConfig), T4/T5 não (listas de provider em `Choices` fixas)
- Pronto quando: os 8 testes do brief escritos com assertivas reais.
- modelo: sonnet | esforço: high

## T8
- O que: tela de Configurações (Task 8, passos 1-2 apenas; o passo 3 manual de UI o controlador faz depois). Brief: task-8-brief.md. Seguir o estilo existente do web (olhar Stats/QuotaRings). Tipos em types.ts espelham os JSON de T6/T7 (camelCase). Nunca renderizar valores de chaves de API.
- Arquivos: `src/Capataz.Web/src/Settings.tsx` (cria), `src/Capataz.Web/src/store.ts`, `src/Capataz.Web/src/App.tsx`, `src/Capataz.Web/src/CommandPalette.tsx`, `src/Capataz.Web/src/Sidebar.tsx`, `src/Capataz.Web/src/types.ts`, `src/Capataz.Web/src/styles.css`
- Depende de: contratos de T6/T7 (apenas no papel)
- Pronto quando: `npm run build --prefix src/Capataz.Web` sem erro de tipo (o executor PODE rodar este build).
- modelo: sonnet | esforço: medium | skills: frontend-design:frontend-design

## T7
- O que: aplicar = reiniciar o servidor (Task 7). Brief: task-7-brief.md. `Server` já referencia `Cli`. `POST /config/apply` em loopback only. `CAPATAZ_WAIT_PID` no topo do Program.cs.
- Arquivos: `src/Capataz.Server/ServerRestart.cs` (cria), `src/Capataz.Server/ConfigEndpoints.cs`, `src/Capataz.Server/Program.cs`, `tests/Capataz.Tests/ServerRestartTests.cs` (cria)
- Depende de: T6
- Pronto quando: testes do brief (`Restarts_now_when_idle`, `Waits_while_jobs_run`) com assertivas reais.
- modelo: sonnet | esforço: medium

## T10
- O que: README seção "Configuração" (camadas, tela, exceções por máquina) e roteiro de instalação/migração casa+trabalho em `docs/superpowers/plans/2026-12-11-config-padronizada-roteiro.md`. NÃO publicar, NÃO parar servidor, NÃO trocar binário, NÃO tocar `%LOCALAPPDATA%\Capataz` (instrução do usuário vence os passos 2-3 do plano). O roteiro: git pull, publish, `capataz.exe stop`, trocar binários, `schtasks /run /tn Capataz`, tela → "Limpar redundâncias"; casa deixa `Budget.MonthlyMoneyUsd: 25`; trabalho `Budget.MonthlyMoneyUsd: 10` e `Dsh.Executable`; conferir `capataz doctor`. Brief: task-10-brief.md.
- Arquivos: `README.md`, `docs/superpowers/plans/2026-12-11-config-padronizada-roteiro.md` (cria)
- Depende de: Ondas 1-3
- Pronto quando: README e roteiro escritos (comandos em PowerShell, um por bloco).
- modelo: sonnet | esforço: low

## Bloqueios
(vazio)

## Resultado
Status: concluído
Turnos: 12 de 30
Correções por onda: Onda 1: 0 (1 ajuste de teste), Onda 2: 2 (using faltando, texto de teste), Onda 3: 0, Onda 4: 0, Onda extra pós-revisão final: 3 frentes
Tarefas que precisaram de correção: T4/T5 (sonnet/high, medium): testes de outra tarefa dependiam de chaves da base | T7 (sonnet/medium): reinício sem args e sem tratar falha de launch | T8 (sonnet/medium): valor após reiniciar e aviso de jobs
Tarefas bloqueadas: nenhuma
