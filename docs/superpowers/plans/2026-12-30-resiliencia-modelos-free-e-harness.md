# Plano de Implementação — Resiliência de Modelos Free, Blindagem SQLite e Harness Engineering

Data: 2026-12-30  
Status: revisado em 2026-12-30 contra o código e os dados; pronto para execução

> Este plano transforma o diagnóstico empírico da instalação local (`capataz.db`, `server.log`, `*.stderr.log`) e a pesquisa de 2025–2026 (*Harness Engineering*, *OpenHands Stuck Detector*, *Ralph Wiggum Stop Hooks*, *Hashline / Anchored Edits*, *CodeTree / Shrink Task*, *OpenRouter SSE Watchdog*) em **5 Ondas executáveis de ponta a ponta**.

> **Revisão de 2026-12-30:** as 18 tarefas continuam todas aqui, com os mesmos objetivos. Mudou só o que o código ou os dados contradiziam: a causa do erro do SQLite (1.1), o que já existe e o que ainda falta (1.3, 2.3, 2.4, 3.3, 4.4) e detalhes que impediriam a implementação de funcionar (2.1, 2.2, 3.2, 4.2). Cada ajuste está marcado com **Revisão** na tarefa.

---

## Estado atual: comece por aqui

Atualizado em 2026-12-30. Ao retomar no Claude Code, leia esta seção, execute o próximo passo `pendente` na ordem, valide os testes da tarefa e atualize esta tabela ao concluir cada item.

| Onda | Tarefa | Escopo resumido | Status |
| :--- | :--- | :--- | :--- |
| **Onda 1** | 1.1 | Trava contra abrir o banco pela pasta virtualizada do app do Claude; depois, interceptor SQLite (`busy_timeout`, `synchronous=FULL`, `foreign_keys=ON`), `WAL` + `quick_check` + auto-rebuild FTS5 no startup, `wal_checkpoint(TRUNCATE)` no shutdown | feito |
| **Onda 1** | 1.2 | `ReadableOutside` no ACP para toolchains read-only (`.NET SDK`, NuGet, `npm`/`pnpm`) | feito |
| **Onda 1** | 1.3 | Circuito persistente para contas mortas/fatais: a base já existe; falta cobrir com teste as mensagens reais e o pré-swap | feito |
| **Onda 2** | 2.1 | SSE inter-token watchdog (18s, ignorando keep-alive `:`) no `OpenRouterGateway` | feito |
| **Onda 2** | 2.2 | Injeção nativa de `provider` (`sort: throughput`, `allow_fallbacks: true`, `ignore`) e `models[]` + quarentena dinâmica de sub-provedores | feito |
| **Onda 2** | 2.3 | Corte de retry infinito no `OpenCodeWorker` + quarentena persistente de `404`/`ProviderModelNotFoundError` + confirmação de que `reservations.db` recebe linhas | feito; `reservations.db` confirmado em 30/12 com um job real (2 chamadas) |
| **Onda 2** | 2.4 | Failover 0 ms em `Gemini HTTP 503`: o `GeminiWorker` já troca de modelo; faltam o `GeminiLead` e o cooldown curto | feito |
| **Onda 3** | 3.1 | Stop-Hook (`PreCompletionChecklist`) contra *lazy stop* (`no changes`) na mesma sessão/worktree | feito |
| **Onda 3** | 3.2 | Loop semântico (5 cenários OpenHands) + `TrajectoryTracker.EarlyEscalate = true` com *nudge* pré-kill via `WorkerSteering` | feito |
| **Onda 3** | 3.3 | Compilação/typecheck in-session: a rodada quente já existe (`CompileCheck`); faltam a ferramenta MCP, a 2ª rodada, o `tsc` e as regras de arquitetura | feito |
| **Onda 3** | 3.4 | `FailureFingerprint` + rungs monotônicos anti-*revert spiral* no `RepairEngine` | feito |
| **Onda 4** | 4.1 | `DeadEndLedger` + *Fresh Context Handoff* no `RepairEngine` / `RepairPrompt` | feito |
| **Onda 4** | 4.2 | Protocolo *Shrink Task* (re-decomposição dinâmica) no `Replanner` / `JobScheduler` | feito |
| **Onda 4** | 4.3 | Corrida divergente no Rung 3 (`RaceAfterRung2`): `BestCommit` vs. base limpa + `DeadEndLedger` | feito |
| **Onda 4** | 4.4 | `LeadPlanParser` saneamento determinístico + fallback do schema + auto-aceite no `PlanValidator` + reforço do auto-explore (já existe) + presets *Free-Tier Stacking* | feito |
| **Onda 5** | 5.1 | Worker HTTP in-process `FreeHttpWorker` (OpenAI-compatible com function calling, SSE watchdog e `FreeCallContext`) | feito |
| **Onda 5** | 5.2 | `AnchoredFileEditor` (*hashline*) + `HarnessProfile` (`frontier` vs. `compact-anchored`) | feito |
| **Onda 5** | 5.3 | Contadores de observabilidade em `/stats` e verificação final ponta a ponta | feito; as taxas finais dependem de uma bateria real de jobs |

**As cinco ondas estão no código.** Falta medir os critérios de aceitação da tarefa 5.3 depois de uma bateria real de jobs, comparando com a linha de base de 24/12: `GET /stats` traz `resilience`, e `GET /stats/free-calls`, os modelos em quarentena e as reconstruções do índice de busca.

Notas do que foi feito:
- O watchdog SSE vale só para modelos free. Os 18s podem cortar um provedor que segura uma chamada de ferramenta grande; o tempo é configurável.
- Monólogo e edição repetida são detectados no `TrajectoryTracker` e só geram aviso; o monólogo só conta antes da primeira edição.
- O `FastCompileCheck` roda pelo `Verifier`, num commit descartável, nunca na worktree do worker.
- O `Shrink` vale para subtarefa de código que estourou tempo ou passos, ou que tem 3 arquivos ou mais. Não entra em plano atômico, equipe, corrida, pergunta nem conversa, e conta em `Swarm:MaxAmendments`.
- `RaceAfterRung2` continua desligado por padrão, porque custa duas execuções a mais.
- O worker `free-http` fica desligado até `FreeHttp:Enabled`; o `opencode` continua como estava. Perfil padrão `compact-anchored`; `frontier` por opção ou por família de modelo.
- Mistral ficou só na documentação (exemplo de configuração), porque o plano gratuito pode usar os pedidos para treino. Groq, Cerebras e NVIDIA já tinham preset.
- Com `FreeCalls:Enabled` (ligado em `config/base.json`), o teto de chamadas por job vale também para o `free-http`. No 429 ele passa ao próximo modelo e só pausa o job quando não sobra nenhum (decidido em 30/12); os outros workers continuam pausando no primeiro 429. Detalhes em `docs/config.md`.
- A revisão independente achou nove defeitos; todos foram corrigidos; no do `FreeCalls`, o teto por job foi mantido. O `GeminiWorker` ainda regrava em UTF-8 um arquivo que não é UTF-8.
- Os cortes de SSE são contados em `worker.finished` (`apiCalls.stalls`), então valem também para jobs já encerrados.

**Pré-requisitos e ordem recomendada:**
1. Execute uma Onda por vez; dentro de cada Onda, conclua as tarefas na ordem numérica.
2. Durante a implementação, rode apenas os testes da classe tocada (`dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~NomeDaClasse"`).
3. Ao finalizar **cada Onda**, rode `dotnet build Capataz.sln --nologo && dotnet test tests/Capataz.Tests` (e `npm test` se tocar `src/Capataz.Web`) antes de avançar para a próxima.
4. Não sobrescreva `docs/superpowers/plans/2026-12-24-agent-swarm.md` nem a seção `## Plano em andamento` de `CLAUDE.md` sem pedido explícito.
5. Antes da Onda 1, anote a linha de base dos jobs a partir de 24/12 (ver a tarefa 5.3). Isso não bloqueia nenhuma onda.
6. Um `--filter` que não casa com nenhuma classe não testa nada: confira na saída que os testes novos rodaram.

---

## Diagnóstico Empírico (Base de Dados Real)

Amostra coletada em 2026-12-30 de `%LOCALAPPDATA%\Capataz\capataz.db` (5.555 eventos, 174 `job_episodes`), `logs/server.log` e `*.stderr.log`:

> **Revisão — quando os dados aconteceram:** o último evento do banco é de 28/12. 28 dos 30 `plan.rejected` são de 21 a 23/12, e 40 dos 41 reparos em `no changes` são de 21 e 22/12. De 24/12 em diante há só 10 jobs (6 falhas, 4 concluídos), pouco para dizer se as correções de 24 a 29/12 já resolveram parte disso. Os números abaixo valem como histórico; a comparação final usa também a linha de base da tarefa 5.3.

| Indicador | Valor real observado | Causa raiz predominante |
| :--- | :--- | :--- |
| Taxa de falha de jobs | **84 `job.failed`** vs. **81 `job.completed`** (>50% falha) | Soma de falhas de provedor free, `needs_human` e `plan.rejected` |
| `task.failed` por cota/timeout/stall | **41/80 (51%)** — 22× `429`/cota, 19× timeout/stall | Retry interno infinito do CLI `opencode`, SSE congelando 180s após keep-alive `:`, `ProviderModelNotFoundError` em loop (`meta/muse-ember-1.1:free`) |
| `job.failed` terminando em `needs_human` | **50/84 (60%)** | `RepairEngine` tenta resolver tarefa monolítica poluída de logs sem encolher escopo nem registrar becos sem saída |
| Taxa de sucesso do `RepairEngine` | **31/110 (28%)**; **41/110 (37%)** terminam em **`no changes`** (`claude`: 27×, `opencode`: 12×) | *Lazy stop* aceito pelo `TaskOrchestrator` com teardown da worktree + `EditOnly` cego |
| Loops de 60 chamadas seguidas sem edição | **14×** registrados em `worker.finished` (12 falharam, 2 concluíram; 13 das 14 editaram algum arquivo em outro momento) | `TrajectoryOptions.EarlyEscalate` está `false` (modo sombra) |
| `plan.rejected` | **30/133 (22,5%)** — 9× `gemini HTTP 503`, 6× cota Gemini, ~12× estrutural (`explore-*`, `Placeholder`, `acceptance repeats description`) | Retries em 503 queimando cota diária do Gemini + ausência de saneamento determinístico/schema restrito |
| `worker_denied` em ACP | Erros ao ler `Program Files/dotnet/sdk/...` | `ReadableOutside` não inclui SDKs/caches read-only do ecossistema |
| Erro de SQLite no startup | `SQLite Error 11: 'database disk image is malformed'` em **15/12, 23/12, 29/12 e 30/12** | Mais provável: processo iniciado pelo shell do app do Claude, que enxerga uma cópia privada do `capataz.db` com o `-wal` real. Em 15/12 isso chegou a corromper o banco em uso, e foi preciso restaurar uma cópia. Em 23, 29 e 30/12 o servidor abriu normalmente na tentativa seguinte (após 5, 74 e 3 min), e o backup de 30/12 passa no `quick_check` |

---

## Invariantes e Armadilhas do Repositório (Obrigatório)

- **Direção de dependências (`tests/Capataz.Tests/ArchitectureTests.cs`):**
  - `Contracts` não depende de `Jobs`, `Events`, `Workers`, `Budget`.
  - `Events` não depende de `Jobs`.
  - `Workers` não depende de `Jobs`, `Budget`. Qualquer contrato compartilhado entre `Workers` e `Budget`/`Jobs` deve ficar em `src/Capataz.Core/Contracts/`.
  - `Completions` não depende de `Jobs`, `Events`, `Budget`.
- **Injeção de dependência (`ConstructorDependencyTests`):** todo serviço registrado no container é parâmetro obrigatório de construtor; testes constroem via `tests/Capataz.Tests/Support/Build.cs`. Atualize `Build.cs` sempre que mudar construtores de serviços existentes.
- **Defaults e `config/base.json` (`BaseConfigPolicyTests`):** nunca repita em `config/base.json` um valor igual ao default em código (`Options/*.cs` ou `CodeDefaults.cs`).
- **Compatibilidade de logs e config:** chaves de configuração, nomes de eventos e tipos gravados no log nunca se renomeiam; adicione apenas campos opcionais ou novos tipos.
- **Internacionalização:** todo texto visível na Web ou CLI vai nos catálogos (`src/Capataz.Web/src/i18n/{pt,en}/` e `src/Capataz.Client/I18n/`), nunca hardcoded.
- **Build Web:** se alterar `src/Capataz.Web`, rode `npm test` e `npm run build` nessa pasta e inclua `src/Capataz.Server/wwwroot` mantendo fim de linha LF (`.gitattributes`).
- **Disciplina de testes:** usar `TimeProvider` / relógio UTC fixo (`UsageEnv.Utc(...)`), nunca `Task.Delay` fixo; cada teste < 1s (ou marcar `[Trait("Category", "Slow")]`); 1 a 3 testes focados por comportamento novo.

---

## Onda 1 — Blindagem SQLite, ACP Sandbox e Quarentena Persistente de Contas

### 1.1 Trava da Pasta Virtualizada, Interceptor SQLite e Ordem de Inicialização (WAL + FTS5 Auto-Heal)

- **Problema:** `SQLite Error 11: 'database disk image is malformed'` derrubando o servidor no startup em 4 datas recentes; conexão sem `busy_timeout` explícito nem checkpoint no desligamento.
- **Revisão:**
  - O indício aponta para a virtualização do `%LOCALAPPDATA%`, não para corrupção real: em 30/12 a falha foi às 09:51, mesma hora do `capataz.db-shm` da cópia privada em `Packages\Claude_*\LocalCache\Local\Capataz`. Por isso a trava vem **antes** de tudo.
  - Sem a trava, o rebuild do FTS5 e o checkpoint gravariam nessa visão misturada e poderiam estragar o banco real.
  - `synchronous=FULL` já é o padrão do SQLite, e o EF Core deve ligar `foreign_keys` sozinho. O interceptor fica como garantia explícita, mas não é ele que resolve o `Error 11`.
- **Arquivos:**
  - Criar: `src/Capataz.Core/Persistence/VirtualizedDataGuard.cs`
  - Editar: `src/Capataz.Core/Processes/RealPath.cs` (hoje só resolve diretórios; precisa resolver arquivos)
  - Editar: `src/Capataz.Server/Program.cs` (junto do `PortGuard` e do `DataDirectoryLock`, antes de abrir o banco)
  - Criar: `src/Capataz.Core/Persistence/SqlitePragmaInterceptor.cs`
  - Editar: `src/Capataz.Server/ServiceCollectionExtensions.cs`
  - Editar: `src/Capataz.Core/Orchestration/TaskService.cs` (`CapatazInitializer.InitializeAsync`)
  - `InitializerHostedService.StopAsync` fica nesse mesmo `ServiceCollectionExtensions.cs`
  - Criar teste: `tests/Capataz.Tests/SqlitePragmaInterceptorTests.cs`
- **Contrato C#:**
  ```csharp
  using System.Data.Common;
  using Microsoft.EntityFrameworkCore.Diagnostics;

  namespace Capataz.Core.Persistence;

  public sealed class SqlitePragmaInterceptor : DbConnectionInterceptor
  {
      public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData);
      public override Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default);
  }
  ```
- **Implementação:**
  0. **Trava (primeiro passo):** `VirtualizedDataGuard` compara o caminho final de `capataz.db`, `-wal` e `-shm` com o da pasta de dados. Se algum cair em `Packages\<família>\LocalCache` e outro não, o servidor não abre o banco: escreve uma mensagem clara (iniciar pelo terminal do usuário) e sai com código 1, como o `PortGuard` já faz. Antes de codar, reproduzir pelo shell do app, com uma pasta de dados de teste, e confirmar que o caminho final revela a mistura; se não revelar, usar a identidade de pacote do processo (`GetCurrentPackageFullName`).
  1. Em `SqlitePragmaInterceptor`, executar ao abrir cada conexão SQLite:
     ```sql
     PRAGMA busy_timeout=10000;
     PRAGMA synchronous=FULL;
     PRAGMA foreign_keys=ON;
     ```
  2. Registrar `.AddInterceptors(new SqlitePragmaInterceptor())` em `AddDbContextFactory<CapatazDbContext>` (`src/Capataz.Server/ServiceCollectionExtensions.cs`, por volta da linha 48).
  3. Em `CapatazInitializer.InitializeAsync` (`src/Capataz.Core/Orchestration/TaskService.cs`, linhas 230–236), executar **antes** de `DatabaseBackup.BackupIfPendingAsync` e `MigrateAsync`:
     - `PRAGMA journal_mode=WAL;`
     - `PRAGMA quick_check(1);`
     - O próprio `quick_check` pode lançar `SqliteException` (Error 11): tratar como resultado diferente de `ok`.
     - Antes de qualquer rebuild, copiar `capataz.db`, `-wal` e `-shm` para `backups/`.
     - Se o resultado não for `ok`, checar se a mensagem menciona apenas `search_text` ou `search_trigram` (tabelas virtuais FTS5 reconstruíveis). Se sim, registrar `LogWarning`, executar:
       ```sql
       INSERT INTO search_text(search_text) VALUES('rebuild');
       INSERT INTO search_trigram(search_trigram) VALUES('rebuild');
       ```
       e revalidar com `PRAGMA quick_check(1);`. Se persistir erro fora de FTS5, falhar com mensagem clara indicando restauração via backup mais recente.
  4. No `StopAsync` de `InitializerHostedService`, executar `PRAGMA wal_checkpoint(TRUNCATE);` em bloco `try/catch` (best-effort) seguido de `SqliteConnection.ClearAllPools()`.
- **Testes:**
  - `Guard_refuses_when_database_and_wal_resolve_to_different_roots` (decisão pura, recebendo os caminhos já resolvidos).
  - `ConnectionOpened_applies_busy_timeout_synchronous_and_foreign_keys` (banco SQLite em pasta temporária).
  - `QuickCheck_rebuilds_corrupted_fts5_only_when_restricted_to_search_tables` (simula check/rebuild direto via helper estático).
- **Verificação:** `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~SqlitePragmaInterceptor|FullyQualifiedName~VirtualizedDataGuard"`

### 1.2 ACP `ReadableOutside` para Toolchains de Ecossistema

- **Problema:** `worker_denied: ACP worker requested permission outside worktree` quando o agente ACP tenta ler `Program Files/dotnet/sdk/...` ou pacotes NuGet/npm.
- **Arquivos:**
  - Editar: `src/Capataz.Server/ServiceCollectionExtensions.cs` (`ReadableOutside(DataPaths)`)
  - Conferir: `src/Capataz.Core/Workers/AcpWorker.cs` (`DecidePermission` / `IsAllowedRead`)
  - Teste: adicionar caso em `tests/Capataz.Tests/AcpWorkerTests.cs` (ou equivalente existente)
- **Implementação:**
  1. Em `ReadableOutside(DataPaths paths)`, acrescentar apenas os diretórios **que existirem** no disco (sempre read-only):
     - `DOTNET_ROOT` (se definido) e diretório pai do executável `dotnet` quando localizado via `ExecutableResolver` / `Program Files/dotnet`.
     - `Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages")`.
     - `NUGET_PACKAGES` (se definido).
     - Cache/prefix global do `npm`/`pnpm` quando resolvido (`APPDATA\npm`, `LOCALAPPDATA\pnpm`).
  2. Garantir que **nunca** sejam adicionados `config.json`, tokens ou diretórios com segredos, e que `IsAllowedRead` permita apenas operações de leitura/busca (nunca escrita).
- **Testes:**
  - `ReadableOutside_includes_existing_toolchain_dirs_and_never_allows_writes`.
- **Verificação:** `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~Acp"`

### 1.3 Circuito Persistente para Contas Mortas e Correção de Pré-Swap no `JobScheduler`

- **Problema:** `dsh: insufficient balance` e limites longos (`5-hour third-party usage limit`, `Individual quota reached`) são despachados repetidamente após reinício ou em subtarefas consecutivas.
- **Revisão — o que já existe:** `WorkerHealthTracker` abre o circuito na primeira falha de saldo ou cota e grava via `FileHealthStore` (em `HealthStore.cs`). `IsCircuitOpenAsync` não existe mais: `JobScheduler.IsCircuitOpen` consulta `IWorkerHealth.TryAcquire` direto, e `WorkerExclusions.CanComeBack` nunca devolve um circuito aberto à lista. **O que falta:** provar com teste que as mensagens reais do diagnóstico seguem esse caminho e corrigir as que não seguirem.
- **Arquivos:**
  - Conferir/editar: `src/Capataz.Core/Workers/WorkerHealth.cs` e `src/Capataz.Core/Workers/FailureClass.cs`
  - Editar: `src/Capataz.Core/Workers/HealthStore.cs` (se necessário para TTL/razão)
  - Conferir: `src/Capataz.Core/Jobs/JobScheduler.cs` (`IsCircuitOpen`)
  - Editar: `src/Capataz.Core/Workers/WorkerCatalog.cs` (apenas se precisar de sobrecarga/flag explícita sem quebrar fallback de lista multi-candidato)
  - Teste: `tests/Capataz.Tests/WorkerHealthTests.cs` / `JobSchedulerCircuitTests.cs`
- **Implementação:**
  1. Em `WorkerHealth.cs`, garantir que falhas de saldo/billing/limite longo (`insufficient balance`, HTTP `402`, `5-hour third-party usage limit`, `Individual quota reached`) abram o circuito imediatamente usando `resetsAt` (quando parseável) ou `FatalCooldownSeconds`, chamando `IHealthStore.Save(...)` imediatamente após abrir.
  2. Confirmar com teste que o pré-swap acontece com um único candidato e circuito aberto. Só se o teste falhar, acrescentar o parâmetro explícito `allowCircuitFallback: false` em `EligibleAsync`.
- **Testes:**
  - `Fatal_balance_failure_persists_open_circuit_across_restart`.
  - `Preswap_happens_when_the_single_worker_circuit_is_open` (se `Subtask_changes_worker_before_running_when_the_circuit_is_open` ainda não cobrir).
- **Verificação:** `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~WorkerHealth|FullyQualifiedName~JobScheduler"`

**Gate da Onda 1:**
```powershell
dotnet build Capataz.sln --nologo && dotnet test tests/Capataz.Tests
```

---

## Onda 2 — Fim do Loop e Travamento de Modelos Free

### 2.1 SSE Inter-Token Watchdog no `OpenRouterGateway`

- **Problema:** Modelos free do OpenRouter (ex.: `openrouter/openrouter/free`) enviam keep-alive (`: OPENROUTER PROCESSING`) ou o 1º evento e congelam no meio do stream. Como o primeiro byte chegou, `FirstOutputTimeoutSeconds (30s)` é desarmado e o worker trava por **180s**.
- **Arquivos:**
  - Editar: `src/Capataz.Core/Options/ProviderOptions.cs` (`OpenRouterOptions`)
  - Editar: `src/Capataz.Core/Workers/OpenRouterGateway.cs`
  - Teste: `tests/Capataz.Tests/OpenRouterGatewayTests.cs`
- **Implementação:**
  1. Adicionar em `OpenRouterOptions`:
     ```csharp
     public int SseInterTokenTimeoutSeconds { get; set; } = 18;
     public int SseFirstTokenTimeoutSeconds { get; set; } = 30;
     ```
  2. Em `OpenRouterGateway.ForwardAsync`, quando `response.Content.Headers.ContentType?.MediaType` for `text/event-stream` e `SseInterTokenTimeoutSeconds > 0`:
     - **Segurar status e cabeçalhos** até o primeiro evento com conteúdo real. Hoje o 200 sai antes de ler o corpo, e depois dele não dá mais para responder `422` (tarefa 2.3).
     - Antes do primeiro conteúdo real vale um limite de 30s (`SseFirstTokenTimeoutSeconds`), porque modelo free pode demorar na fila; depois dele, os 18s entre eventos.
     - Ler o stream upstream com `CancellationTokenSource` deslizante (`CancelAfter(TimeSpan.FromSeconds(timeout))`), **rearmando o timer apenas ao receber linha `data:` com conteúdo real** (ignorar linhas vazias e comentários SSE que começam com `:`). Conta como conteúdo real: texto, `reasoning`, pedaço de tool call, `usage`, `finish_reason` e `[DONE]`; sem isso, um modelo que raciocina antes de responder seria cortado.
     - Quando o timer disparar: abortar a requisição upstream, registrar o timeout no `lane.RecordError()`, registrar o sub-provedor na quarentena dinâmica (tarefa 2.2) e encerrar imediatamente: `422` se nada foi enviado ainda; senão, um evento `data:` com `error` e o fim da conexão sem `[DONE]`, para a resposta cortada não parecer completa.
- **Testes:**
  - `Sse_stream_with_only_keepalive_comments_aborts_after_inter_token_timeout` (com `TimeProvider` / handler HTTP simulado, sem `Sleep` longo).
  - `Sse_stream_sending_real_data_chunks_resets_watchdog` (inclui pedaços só de `reasoning`).
- **Verificação:** `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~OpenRouterGateway"`

### 2.2 Roteamento Nativo OpenRouter (`models[]` + `provider.ignore`) e Quarentena Dinâmica de Sub-Provedores

- **Problema:** Sub-provedores congestionados (ex.: *Chutes*) causam 429/stall recorrente no mesmo slug `:free` enquanto outros hosts do mesmo modelo estão saudáveis.
- **Arquivos:**
  - Editar: `src/Capataz.Core/Workers/OpenRouterGateway.cs`
  - Editar: `src/Capataz.Core/Options/ProviderOptions.cs` (`OpenRouterOptions`)
  - Teste: `tests/Capataz.Tests/OpenRouterGatewayTests.cs`
- **Implementação:**
  1. Adicionar estado em memória no `OpenRouterGateway`: `ConcurrentDictionary<string, SubProviderState>` (`Failures`, `QuarantinedUntil`) com janela de 5 min e quarentena de 15 min após 2× falhas (429 ou SSE stall).
  2. Em `ForwardAsync`, para payloads JSON de modelos `:free`:
     - Se o JSON não definir `provider`, injetar via `JsonNode`:
       ```json
       "provider": { "sort": "throughput", "allow_fallbacks": true, "ignore": ["..."] }
       ```
     - Se o JSON definir `provider` sem `ignore`, apenas acrescentar os sub-provedores quarentenados em `ignore`.
     - Se houver `FallbackModels` configurado em `OpenRouterOptions` e o payload não tiver `models`, injetar `models: [modeloAtual, ...fallbacks]` para failover server-side sem subir novo processo CLI.
     - **Cota:** com `models[]`, quem responde pode ser outro modelo. Ler o campo `model` da resposta e registrar a tentativa nele; a vaga tomada para o modelo pedido é devolvida. Só entram em `models[]` modelos `:free` que a cota aceita no momento e que não estão em quarentena (2.3).
  3. Ao ler respostas de erro (ou metadata SSE), extrair `metadata.provider_name` (quando presente) e alimentar a quarentena dinâmica de sub-provedores.
- **Testes:**
  - `Gateway_injects_provider_routing_and_ignores_quarantined_subprovider`.
  - `Fallback_answer_counts_for_the_model_that_answered`.
- **Verificação:** `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~OpenRouterGateway"`

### 2.3 Corte de Retry Infinito do `OpenCodeWorker`, Quarentena Persistente de `404` e Auditoria de `FreeCalls`

- **Problema:** O CLI `opencode` entra em retry loop interno em 429/stream-error; slugs removidos (`ProviderModelNotFoundError: meta/muse-ember-1.1:free`) continuam sendo tentados após cada restart; `reservations.db` ficou com **0 linhas** em produção.
- **Revisão:** o `OpenCodeWorker` já desiste após alguns 429 ou falhas e já deixa o modelo de molho, mas só em memória e por pouco tempo: a quarentena persistente continua necessária. Sobre o `reservations.db`: o arquivo foi criado em 29/12 e o último job é de 28/12, então 0 linhas é o esperado, não prova de defeito. O escopo já é aberto no `JobRunner`, no `JobScheduler` e no `TaskOrchestrator`; a auditoria vira uma confirmação com job real.
- **Arquivos:**
  - Criar contrato: `src/Capataz.Core/Contracts/IModelQuarantine.cs` (em `Contracts`, respeitando `ArchitectureTests`)
  - Criar implementação: `src/Capataz.Core/Workers/FileModelQuarantine.cs` (persiste `<data>/model-quarantine.json`, mesmo padrão atômico de `FileHealthStore.cs`)
  - Editar: `src/Capataz.Core/Workers/OpenRouterGateway.cs`
  - Editar: `src/Capataz.Core/Workers/OpenCodeWorker.cs`
  - Editar: `src/Capataz.Server/ServiceCollectionExtensions.Providers.cs`
  - Inspecionar/editar: `src/Capataz.Core/Budget/FreeCallScope.cs` e `src/Capataz.Core/Jobs/JobRunner.cs` (auditar por que `reservations.db` teve 0 linhas)
- **Contrato C# (`src/Capataz.Core/Contracts/IModelQuarantine.cs`):**
  ```csharp
  namespace Capataz.Core.Contracts;

  public interface IModelQuarantine
  {
      bool IsQuarantined(string provider, string model, DateTimeOffset now);
      void Quarantine(string provider, string model, TimeSpan duration, string reason, DateTimeOffset now);
      void Clear(string provider, string model);
  }
  ```
- **Implementação:**
  1. Quando `OpenRouterGateway` decidir abortar uma tentativa (cota esgotada, stall SSE ou 404 sem alternativa), devolver HTTP **`422`** com payload `{ "error": { "message": "...", "code": "capataz_abort" } }` para impedir retry infinito do SDK do OpenCode sem depender só de regex em `--print-logs`. Manter na mensagem os textos que o `OpenCodeWorker` já reconhece (`Rate limit exceeded`, `free-models-per-day`, `no endpoints found`), senão ele deixa de saber que o modelo caiu ou ficou sem cota. Confirmar com o CLI real que ele não repete um `422`.
  2. Em `OpenCodeWorker`:
     - Ao detectar `ProviderModelNotFoundError` ou HTTP 404 de modelo, chamar `quarantine.Quarantine("openrouter" /* ou "opencode" */, current, TimeSpan.FromHours(24), "model_not_found", now)`.
     - Antes de montar `ready`, pular qualquer modelo marcado em `quarantine.IsQuarantined(...)` e, quando o cache de `OpenRouterAdapter` estiver quente e não-vazio, pular slugs `openrouter/*` ausentes do catálogo ativo.
  3. Rodar um job com modelo free na versão atual e conferir que `FreeCallScope` grava linhas em `free-calls/reservations.db` quando `Capataz:FreeCalls:Enabled` ou `CollectTelemetry` estiver ligado (os dois já estão em `config/base.json`). Se não gravar, corrigir a abertura do escopo.
- **Testes:**
  - `FileModelQuarantine_persists_and_expires_entries`.
  - `OpenCodeWorker_skips_quarantined_model_and_quarantines_on_not_found`.
- **Verificação:** `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~ModelQuarantine|FullyQualifiedName~OpenCodeWorker"`

### 2.4 Failover 0 ms em `Gemini HTTP 503` (Anti-"503 queima cota")

- **Problema:** 9 de 30 `plan.rejected` foram `gemini HTTP 503: high demand`. O Google frequentemente contabiliza 503 contra a cota diária (RPD).
- **Revisão:** `GeminiWorker` já troca de modelo no 503 e `GeminiClient` já marca `ModelUnavailable`. A lacuna está no `GeminiLead`: ele só tenta os outros modelos completos quando falta cota (`mainOut` exige `RateLimited` ou `DailyQuotaExhausted`), não no 503.
- **Arquivos:**
  - Editar: `src/Capataz.Core/Jobs/GeminiLead.cs` (`mainOut` e a lista `others`)
  - Editar: `src/Capataz.Core/Workers/GeminiClient.cs`
  - Editar: `src/Capataz.Core/Workers/GeminiWorker.cs`
  - Teste: `tests/Capataz.Tests/GeminiIntegrationTests.cs` e `LeadPlanningTests.cs` (já existem)
- **Implementação:**
  1. No `GeminiLead`, tratar `ModelUnavailable` como `mainOut`: o próximo modelo completo planeja na hora, antes de entregar ao lead reserva. No `GeminiClient` e no `GeminiWorker`, garantir com teste que o 503 **não repete** no mesmo modelo.
  2. Registrar cooldown curto (5–10 min) específico para aquele modelo via `freeQuota.RecordAttempt(..., cooldownSeconds: 300)` (sem marcar `dailyExhausted = true`!). Hoje o cooldown só é passado em 429: conferir em `FreeQuotaTracker.ApplyLocked` se ele vale com `rateLimited: false`.
  3. Saltar imediatamente (`0 ms`) para o próximo modelo candidato ou retornar `ModelUnavailable = true` para que o `LeadSelector` troque de provider (`openrouter` / `groq` / `ollama`).
- **Testes:**
  - `GeminiClient_does_not_retry_same_model_on_503_and_fails_over_immediately`.
  - `GeminiLead_asks_the_next_full_model_after_a_503`.
- **Verificação:** `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~Gemini|FullyQualifiedName~LeadPlanning"`

**Gate da Onda 2:**
```powershell
dotnet build Capataz.sln --nologo && dotnet test tests/Capataz.Tests
```

---

## Onda 3 — Harness Engineering contra `no changes`, Loops Semânticos, *Revert Spirals* e `EditOnly` Cego

### 3.1 Stop-Hook (`PreCompletionChecklist`) contra *Lazy Stop* (`no changes`)

- **Problema:** **41/110 (37%)** dos reparos terminam em `no changes` (`claude`: 27×, `opencode`: 12×). Hoje o `TaskOrchestrator` aceita o término, destrói a worktree e gasta reparo frio.
- **Revisão:** a rodada quente que já existe só roda quando há falha de verificação, nunca em `no changes`; o Stop-Hook cobre essa lacuna. Em 25/12 o reparo passou a aceitar a justificativa do worker (`6601a1e1`): a condição `report.NoChange` abaixo precisa respeitar isso.
- **Arquivos:**
  - Editar: `src/Capataz.Core/Options/ResilienceOptions.cs` (adicionar `public int MaxNoChangeNudges { get; set; } = 2;`)
  - Editar: `src/Capataz.Core/Orchestration/TaskOrchestrator.cs` (`NoChangesOutcome` e loop de execução)
  - Editar: `WorkerPrompts` (em `src/Capataz.Core/Workers/IWorker.cs`) / `src/Capataz.Core/Orchestration/WarmRepairPrompt.cs` (texto do nudge)
  - Teste: `tests/Capataz.Tests/TaskOrchestratorNoChangeTests.cs`
- **Implementação:**
  1. Em uma tarefa de edição (`!WorkerPrompts.IsReadOnly(state.Prompt)`), quando o worker sair com `exitCode == 0`, `git diff` vazio, sem `FailureReason`, sem `StepLimitHit`, e sem justificativa técnica estruturada de bloqueio (`report.NoChange`):
     - Se `noChangeNudges < options.MaxNoChangeNudges` e o worker suportar sessão ativa (`IResumableWorker` ou `WorkerSteering` live):
       - **Não destruir a worktree nem encerrar a task.**
       - Respeitar o tempo da tarefa e somar tokens e custo das rodadas, como a rodada quente já faz.
       - Incrementar `noChangeNudges` e enviar na mesma sessão:
         > *"Você encerrou sem modificar nenhum arquivo no repositório. O objetivo/teste ainda não foi satisfeito. Aplique a alteração concreta agora ou responda explicitamente em formato de bloqueio técnico por que nenhuma edição é possível."*
     - Se esgotar `MaxNoChangeNudges` ainda sem diff, encerrar com falha explícita `no_changes_confirmed` para evitar que o `RepairEngine` desperdice outro turno idêntico no mesmo modelo.
- **Testes:**
  - `No_change_exit_triggers_nudge_on_resumable_worker_before_failing`.
  - `Exhausted_no_change_nudges_emit_no_changes_confirmed`.
- **Verificação:** `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~TaskOrchestratorNoChange|FullyQualifiedName~NoChangesTests"`

### 3.2 Loop Semântico (5 Cenários OpenHands) + `TrajectoryTracker.EarlyEscalate = true` com *Nudge* Pré-Kill

- **Problema:** 14 execuções atingiram 60 tool calls sem editar nenhum arquivo porque `EarlyEscalate` está `false`. `StuckDetector` só detecta repetição literal `A→A` e `A↔B`.
- **Revisão — limites medidos nas 219 execuções com trajetória:**

  | Chamadas seguidas sem editar | Execuções | Concluíram | Falharam | Uso no plano |
  | :--- | :--- | :--- | :--- | :--- |
  | 20 | 58 | 36 | 21 (1 sem desfecho) | 1º aviso, não interrompe |
  | 45 | 20 | 5 | 15 | 2º aviso, mais firme |
  | 60 | 14 | 2 | 12 | interrompe |

  O `EarlyEscalate = true` fica. O 45 vira segundo aviso em vez de corte, porque 1 em cada 4 execuções que chegam lá termina bem.
- **Arquivos:**
  - Editar: `src/Capataz.Core/Options/ResilienceOptions.cs`
  - Editar: `src/Capataz.Core/Workers/StuckDetector.cs`
  - Editar: `src/Capataz.Core/Workers/TrajectoryTracker.cs`
  - Editar: `src/Capataz.Core/Orchestration/TaskOrchestrator.cs` (ligar callback de nudge ao `WorkerSteering.PostLive`)
  - Teste: `tests/Capataz.Tests/StuckDetectorTests.cs` / `TrajectoryTests.cs`
- **Implementação:**
  1. Em `TrajectoryOptions` (`ResilienceOptions.cs`):
     - `EarlyEscalate`: mudar default para `true`.
     - `MaxCallsWithoutFileChange`: manter `60` por enquanto e reavaliar `45` quando houver dados com os avisos ligados.
     - Adicionar `public int NudgeCallsWithoutFileChange { get; set; } = 20;`, `public int SecondNudgeCallsWithoutFileChange { get; set; } = 45;` e `public int MaxEditThrashPerFile { get; set; } = 3;`.
     - *Atenção:* conferir `config/base.json` para não violar `BaseConfigPolicyTests`.
  2. Em `StuckDetector.cs` / `TrajectoryTracker.cs`:
     - **Agent Monologue:** detectar `3+` mensagens consecutivas de texto sem tool call em tarefa de edição.
     - **Edit-Thrash por arquivo:** detectar `>= MaxEditThrashPerFile` edições no mesmo arquivo enquanto o último erro de ferramenta não muda/diminui.
     - **Nudge antes do kill:** quando atingir `NudgeCallsWithoutFileChange` (ou edit-thrash), disparar um evento/callback `onNudge`, uma vez por limite, que envia `steering.PostLive(...)` pedindo mudança de abordagem; `PostLive` devolve null quando o worker não aceita mensagem na sessão: nesse caso só registrar, sem reiniciar a run. Só cancelar a run se atingir o limite máximo (`MaxCallsWithoutFileChange` / `MaxRepeatedError`).
- **Testes:**
  - `TrajectoryTracker_nudges_at_20_and_45_calls_and_escalates_at_60_without_file_change`.
  - `StuckDetector_detects_agent_monologue_and_edit_thrash`.
- **Verificação:** `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~StuckDetector|FullyQualifiedName~TrajectoryTests"`

### 3.3 Feedback de Compilação / Typecheck / `ArchitectureTests` *in-session*

- **Problema:** `EditOnly` proíbe compilar durante a edição; erros de import, tipo ou `ArchitectureTests` só aparecem minutos depois na integração, quando o KV cache quente já foi perdido.
- **Revisão — o que já existe:** `Verification/CompileCheck.cs` deduz o comando de compilação e o `TaskOrchestrator` faz uma rodada quente quando ele falha (`Repair:WarmCompileCheck = true`, `WarmAttempts = 1`). `FastCompileCheck` usa essa base em vez de duplicá-la. **O que falta:** o worker poder compilar durante a edição (MCP), a 2ª rodada quente, o `tsc` sem script `typecheck` e as regras de arquitetura.
- **Arquivos:**
  - Criar: `src/Capataz.Core/Verification/FastCompileCheck.cs`
  - Reusar: `src/Capataz.Core/Verification/CompileCheck.cs` e `Verifier.cs`
  - Editar: o servidor `capataz mcp` (ferramenta opcional `capataz_check_compile`) e `src/Capataz.Core/Jobs/JobMcp.cs` (que só escolhe quais servidores cada worker recebe)
  - Editar: `src/Capataz.Core/Orchestration/TaskOrchestrator.cs` (a rodada quente já existe) e `src/Capataz.Core/Options/QualityOptions.cs` (`WarmAttempts` de 1 para 2)
  - Teste: `tests/Capataz.Tests/FastCompileCheckTests.cs`
- **Contrato C#:**
  ```csharp
  namespace Capataz.Core.Verification;

  public sealed record CompileCheckResult(bool Passed, IReadOnlyList<string> Diagnostics, string Tool);

  public static class FastCompileCheck
  {
      public static Task<CompileCheckResult> RunAsync(
          string worktreePath, IReadOnlyList<string> changedFiles, CancellationToken ct);
      public static IReadOnlyList<string> CheckCoreLayerRules(
          string worktreePath, IReadOnlyList<string> changedFiles);
  }
  ```
- **Implementação:**
  1. `CheckCoreLayerRules` verifica em memória (usando a mesma regex de `ArchitectureTests.cs`) os arquivos `.cs` alterados em `src/Capataz.Core/<Area>` — custo ~1 ms. O Capataz roda em qualquer repositório: a checagem só entra quando a worktree tem `src/Capataz.Core` e `tests/Capataz.Tests/ArchitectureTests.cs`; nos outros, devolve lista vazia.
  2. `RunAsync` executa:
     - Se houver `.cs` alterados: `dotnet build --nologo` no projeto/solução mais próximo, pelo `Verifier`. Sem `--no-restore` fixo: o `Verifier` já o acrescenta junto do próprio restore, e uma worktree nova pode não ter restore.
     - Se houver `.ts/.tsx` alterados (e `tsconfig.json` no diretório web): `npx tsc --noEmit`.
     - Compactar erros via `FailureDigest.Compose(...)`.
     - **Nunca** executar testes nem alterar arquivos (preservando `TestGuard`).
  3. Integrar como ferramenta MCP `capataz_check_compile` (e ajustar o texto de `EditOnly` para permiti-la) e como checagem automática pós-edit no `TaskOrchestrator.cs` antes do teardown da worktree (devolvendo diagnósticos na mesma sessão via `WarmRepairPrompt`, máx. 2 rodadas quentes).
- **Testes:**
  - `CheckCoreLayerRules_flags_forbidden_workers_to_budget_reference`.
- **Verificação:** `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~CompileCheck"`

### 3.4 `FailureFingerprint` + Proteção contra *Revert Spiral* (Rungs Monotônicos)

- **Problema:** Modelos veem "ainda falhando" e desfazem uma correção válida quando o erro mudou de compilação para teste unitário ou caiu de 6 para 2 falhas.
- **Revisão:** o `RepairEngine` já guarda o melhor commit e volta a ele quando piora (`RunState.Best`, `CheckScore`), mas só quando o reparo parte de um check com `FailedCheck`. O `FailureFingerprint` estende essa proteção a build e testes; usar o mesmo `Best`, sem criar um segundo mecanismo.
- **Arquivos:**
  - Criar: `src/Capataz.Core/Verification/FailureFingerprint.cs`
  - Editar: `src/Capataz.Core/Jobs/RepairEngine.cs`
  - Teste: `tests/Capataz.Tests/FailureFingerprintTests.cs`
- **Contrato C#:**
  ```csharp
  namespace Capataz.Core.Verification;

  public sealed record FailureSignatureSet(int FailureCount, IReadOnlyList<string> Signatures, string DigestHash)
  {
      public bool IsStrictlyBetterThan(FailureSignatureSet other);
  }

  public static class FailureFingerprint
  {
      public static FailureSignatureSet Extract(IReadOnlyList<string> outputLines);
  }
  ```
- **Implementação:**
  1. Filtrar linhas com `FailureDigest.IsFailure`.
  2. Normalizar removendo timestamps ISO, caminhos temporários de worktree, números de linha/coluna e endereços hex (`0x...`).
  3. Calcular `FailureCount` e hash determinístico (`SHA256` truncado em 12 hex).
  4. No `RepairEngine`, comparar `current.IsStrictlyBetterThan(best)` (redução estrita de falhas OU transição de erro de build `CS\d+` para falha de teste). Quando melhorar, promover a `BestCommit` e acrescentar no próximo prompt: *"Progresso verificado: falhas reduzidas de A para B. Continue a partir deste estado e NÃO reverta o que já corrigiu."*
- **Testes:**
  - `Extract_normalizes_volatile_paths_and_line_numbers`.
  - `IsStrictlyBetterThan_returns_true_when_failure_count_drops`.
- **Verificação:** `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~FailureFingerprint"`

**Gate da Onda 3:**
```powershell
dotnet build Capataz.sln --nologo && dotnet test tests/Capataz.Tests
```

---

## Onda 4 — Quebrando `needs_human` e Zerando `plan.rejected`

### 4.1 `DeadEndLedger` e *Fresh Context Handoff* no `RepairEngine`

- **Problema:** Tentativas seguintes repetem exatamente as mesmas hipóteses já refutadas ou recebem logs gigantes que induzem *context rot*.
- **Revisão:** `RunState.Said` já leva ao próximo reparador o que disseram os que não mudaram nada, e a troca de família já mostra o diff descartado. O ledger soma a isso as tentativas que mudaram algo e falharam; o `FailureHash` vem da tarefa 3.4.
- **Arquivos:**
  - Editar: `src/Capataz.Core/Jobs/RepairTypes.cs`
  - Editar: `src/Capataz.Core/Jobs/RepairEngine.cs`
  - Editar: `src/Capataz.Core/Jobs/RepairPrompt.cs`
  - Teste: `tests/Capataz.Tests/RepairPromptTests.cs` (ou `RepairEngineTests.cs`)
- **Contrato C# (`RepairTypes.cs`):**
  ```csharp
  public sealed record DeadEndEntry(
      string Worker, string ModelFamily, string ApproachSummary, string FailureHash, string RootCause);
  ```
- **Implementação:**
  1. Manter `List<DeadEndEntry> DeadEnds` dentro de `RunState` no `RepairEngine`.
  2. A cada tentativa falha, anexar uma entrada concisa (truncada para manter orçamento total do ledger <= 3.000 chars).
  3. Ao trocar de rung/família com `CleanCrossFamilyReset`, montar o prompt no formato **Fresh Context Handoff**:
     - (1) Objetivo exato
     - (2) Estado verificado no Git (`BestCommit` ou base limpa)
     - (3) **Dead-End Ledger** (lista de abordagens já testadas que falharam + regra explícita: *"NÃO repita abordagens já refutadas"*)
     - (4) Único próximo passo / critério de verificação

### 4.2 Protocolo *Shrink Task* (Re-decomposição Dinâmica) no `Replanner`

- **Problema:** Subtasks grandes (`max_steps` 900s, 9–10 arquivos) falham e vão direto para `needs_human` em vez de serem divididas em micro-subtasks.
- **Revisão — três pontos que impediriam o `Shrink` de funcionar:**
  - `Replanner.Finish` só descarta a subtask original quando o gatilho é `Failure`. Com `Shrink`, as micro-subtasks dependeriam da que falhou e nunca rodariam.
  - `AmendmentWriter.ForAsync` devolve null com `Swarm:Mode = off` (o padrão) ou com menos de 2 subtasks. Isso deixa de fora os jobs de uma subtask só, que são 15 dos `job.failed` (`subtask main failed: needs_human`).
  - `ReplanDecision` conta no limite de emendas do job: o `Shrink` usa o mesmo `HasRoom`.
- **Arquivos:**
  - Editar: `src/Capataz.Core/Contracts/PlanAmendment.cs` (adicionar constante `Shrink = "shrink"` em `AmendmentTriggers` e incluí-la em `ByModel`)
  - Editar: `src/Capataz.Core/Jobs/JobRunner/AmendmentWriter.cs` (`ForAsync`)
  - Editar: `src/Capataz.Core/Jobs/Swarm/Replanner.cs`
  - Editar: `src/Capataz.Core/Jobs/Swarm/AmendmentPrompt.cs`
  - Editar: `src/Capataz.Core/Jobs/JobScheduler.cs` (passar `DeadEndLedger` quando disponível)
  - Teste: `tests/Capataz.Tests/ReplannerTests.cs`
- **Implementação:**
  1. Em `Replanner.Decide`, permitir `ReplanAction.Ask` com trigger `AmendmentTriggers.Shrink` **mesmo quando `DependentsOf(subtaskId).Count == 0`**, se:
     - `!outcome.Succeeded` e `!IsOfProvider(outcome.Reason)` e `!_writtenByModel.Contains(subtaskId)`
     - E (`outcome.Reason` contém `max_steps`/timeout **ou** `subtask.Files.Count >= 3` **ou** `outcome.ChangedFiles?.Count >= 3`).
  2. Em `AmendmentPrompt.cs`, para o trigger `Shrink`, instruir o Lead a quebrar a subtask em **2 ou 3 micro-subtasks sequenciais** (1–2 arquivos cada, contratos explícitos) evitando repetir os itens do `DeadEndLedger`.
  3. Em `Replanner.Finish`, tratar `Shrink` como `Failure`: a subtask original sai do plano, as novas herdam as dependências dela e quem esperava por ela passa a esperar pelas novas.
  4. Permitir o `Shrink` também com `Swarm:Mode = off` e em plano de uma subtask, sem ligar o resto do swarm (exploradores, paralelismo, demais gatilhos). Opção própria `Capataz:Repair:ShrinkOnFailure`, padrão `true`.
- **Testes:**
  - `Replanner_triggers_shrink_for_leaf_subtask_with_timeout_or_many_files`.
  - `Shrink_replaces_the_failed_subtask_and_keeps_its_dependents`.
  - `Shrink_is_available_for_a_single_subtask_job_with_swarm_off`.
- **Verificação:** `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~Replanner|FullyQualifiedName~SwarmAmendment"`

### 4.3 Corrida Divergente no Rung 3 (`RaceAfterRung2`)

- **Problema:** Dois competidores com o mesmo prompt costumam cometer o mesmo erro conceitual.
- **Revisão:** `RaceRoster` já escolhe duas famílias de modelo diferentes, mas as duas partem do mesmo commit com o mesmo prompt; a divergência abaixo é o que falta. `RaceAfterRung2` vem desligado: decidir o padrão depois de medir, porque a corrida gasta duas execuções.
- **Arquivos:**
  - Editar: `src/Capataz.Core/Jobs/RepairEngine.cs` (`RaceAsync`)
- **Implementação:**
  - Competidor A: parte do `BestCommit` com instrução de **correção cirúrgica mínima**.
  - Sem `BestCommit`, A parte da ponta da branch, como hoje.
  - Competidor B: parte do commit base limpo com o `DeadEndLedger` e instrução de **abordagem alternativa limpa**.
  - Seleção continua 100% pelo verificador determinístico.

### 4.4 Zerando `plan.rejected` e *Free-Tier Stacking*

- **Problema:** 30/133 planos rejeitados (22,5%) por erros JSON/estruturais triviais, subtarefas só-leitura e falta de presets de fallback free.
- **Revisão:** nenhuma das 30 rejeições registradas foi por JSON inválido (foram 503, cota, HTTP 400, timeout, exploração, placeholder e aceite repetido). O saneamento fica como prevenção, mas o ganho medido deve vir da 2.4 e dos itens 2 a 4.
- **Arquivos:**
  - Editar: `src/Capataz.Core/Jobs/LeadPlanParser.cs`
  - Editar: `src/Capataz.Core/Jobs/PlanValidator.cs`
  - Editar: `src/Capataz.Core/Jobs/JobRunner/JobPlanner.cs`
  - Editar: `src/Capataz.Core/Jobs/GeminiLead.cs` e `src/Capataz.Core/Jobs/OpenRouterLead.cs`
  - Editar: `src/Capataz.Core/Config/ConfigSchema.cs` e `docs/config.md` (presets de documentação para `groq`, `cerebras`, `nvidia-nim`, `mistral` em `OpenAiCompatible`)
  - Teste: `tests/Capataz.Tests/LeadPlanParserTests.cs` / `PlanValidatorTests.cs`
- **Implementação:**
  1. **Saneamento determinístico estilo BAML no `LeadPlanParser.cs`** antes do `JsonSerializer.Deserialize`: `JsonText.Extract` já remove fences e texto em volta; acrescentar a remoção de comentários `//` e de vírgulas sobrando antes de `}`/`]` (sem tocar no que está dentro de strings, como `https://`), e coerção segura de string única para array em `files`, `dependsOn` e `contextFiles`.
  2. **Constrained Schema:** os dois leads já enviam schema (`responseJsonSchema` no Gemini, `json_schema` no OpenRouter). Falta o fallback automático no `OpenRouterClient` para `json_object`/prompt se o endpoint retornar 400 rejeitando `json_schema`.
  3. **Auto-aceite no `PlanValidator.cs`:** quando `acceptance` repetir `description` **e** o job possuir `buildCommand`/`testCommand`, substituir por aceite padrão verificável (`"Compiles and passes the repository verification command without regressions."`) em vez de rejeitar o plano inteiro. `PlanValidator.Validate` ainda não recebe esses comandos: acrescentar parâmetro opcional e passá-lo no `JobPlanner`.
  4. **Auto-explore confiável no `JobPlanner.cs`:** já existe desde 24/12 (`f0430519`): o plano só de exploração é explorado e o lead é chamado de novo com `ExploredForLead`. Falta o caso em que `ExploreAsync` não devolve nada (explorador sem cota ou com timeout): usar o `LexicalPrefetch` expandido no lugar, para o lead receber contexto mesmo assim.
  5. Documentar *Free-Tier Stacking* em `docs/config.md`: **Groq** (triagem/router), **Cerebras** (micro-edits rápidos), **NVIDIA NIM** / **Mistral** (fallback de código) e nota sobre o crédito único de \$10 no OpenRouter (50 → 1.000 RPD em `:free`).
- **Testes:**
  - `LeadPlanParser_repairs_fences_trailing_commas_and_scalar_arrays`.
  - `PlanValidator_synthesizes_acceptance_when_verification_command_exists`.
  - `Exploration_only_plan_falls_back_to_lexical_prefetch_when_the_explorer_fails`.
- **Verificação:** `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~LeadPlanParser|FullyQualifiedName~PlanValidator"`

**Gate da Onda 4:**
```powershell
dotnet build Capataz.sln --nologo && dotnet test tests/Capataz.Tests
```

---

## Onda 5 — Worker HTTP In-Process (`FreeHttpWorker`), *Anchored/Hashline Edits* e Observabilidade

### 5.1 Novo `FreeHttpWorker` (OpenAI-Compatible In-Process)

- **Problema:** Envelopar o CLI `opencode run` para modelos free traz locks de `OPENCODE_DB`, crashes de Bun, chamadas ocultas de título/compaction e parsing frágil de stderr.
- **Arquivos:**
  - Criar: `src/Capataz.Core/Workers/FreeHttpWorker.cs`
  - Editar: `src/Capataz.Core/Options/ProviderOptions.cs` (opção explícita para habilitar/configurar lista de provedores/modelos OpenAI-compatible)
  - Editar: `src/Capataz.Server/ServiceCollectionExtensions.Providers.cs`
  - Editar: `src/Capataz.Core/Config/ConfigSchema.cs` e `src/Capataz.Core/Config/MachineCapabilities.cs`
  - Teste: `tests/Capataz.Tests/FreeHttpWorkerTests.cs`
- **Invariante:** `FreeHttpWorker` fica em `Capataz.Core.Workers`, portanto **não** pode referenciar `Capataz.Core.Jobs` nem `Capataz.Core.Budget` (use `FreeCallContext` em `Contracts` e `IFreeQuotaTracker`).
- **Revisão:** o watchdog e a quarentena são os das tarefas 2.1 a 2.3: extrair a leitura SSE vigiada para uma classe compartilhada em `Workers`, em vez de copiar.
- **Implementação:**
  1. Implementar `IWorker`, `IWorkerDefaults`, `IResumableWorker` seguindo o modelo de `GeminiWorker.cs`.
  2. Loop agêntico HTTP direto com function calling (`read_file`, `edit_file`, `write_file`, `list_files`, `grep`, `check_compile`).
  3. SSE inter-token watchdog de 15s (mesma lógica da tarefa 2.1), failover imediato entre modelos/provedores no próprio loop, e 100% contabilizado em `FreeCallContext` / `reservations.db`.
  4. Manter `opencode` registrado e funcional por retrocompatibilidade (o `FreeHttpWorker` entra como alternativa explícita configurável).
- **Testes:**
  - `FreeHttpWorker_executes_tool_call_and_fails_over_on_429`.
- **Verificação:** `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~FreeHttpWorker|FullyQualifiedName~ArchitectureTests"`

### 5.2 `AnchoredFileEditor` (*Hashline*) + `HarnessProfile` por Família de Modelo

- **Problema:** Modelos free/menores erram frequentemente `str_replace` (whitespace/indentação exata) e `apply_patch` (unified diff), entrando em loops de erro de ferramenta.
- **Arquivos:**
  - Criar: `src/Capataz.Core/Workers/AnchoredFileEditor.cs`
  - Editar: `src/Capataz.Core/Workers/FreeHttpWorker.cs` (e opcionalmente `GeminiWorker.cs`)
  - Editar: `src/Capataz.Core/Options/ProviderOptions.cs` (`HarnessProfile`: `"frontier"` vs. `"compact-anchored"`)
  - Teste: `tests/Capataz.Tests/AnchoredFileEditorTests.cs`
- **Contrato C#:**
  ```csharp
  namespace Capataz.Core.Workers;

  public static class AnchoredFileEditor
  {
      public static string FormatWithAnchors(string content); // "42:a3| código"
      public static (bool Ok, string UpdatedOrError) ApplyAnchoredEdit(
          string content, int startLine, string startHash, int endLine, string endHash, string replacement);
  }
  ```
- **Implementação:**
  1. Hash curto determinístico de 2 chars hex (`XX`) sobre a linha trimada/normalizada.
  2. Validação de `startHash` e `endHash` antes de aplicar a substituição; se divergir, devolver erro conciso com o trecho atual ancorado para autocorreção imediata.
  3. Perfil `"frontier"` mantém edição leve (*unhobbled*); perfil `"compact-anchored"` habilita `AnchoredFileEditor` + `PreCompletionChecklist` + diagnósticos inline de compilação após cada edição.
- **Testes:**
  - `ApplyAnchoredEdit_replaces_range_when_hashes_match`.
  - `ApplyAnchoredEdit_rejects_stale_hash_with_current_context`.
- **Verificação:** `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~AnchoredFileEditor"`

### 5.3 Observabilidade, `/stats` e Critérios Finais de Aceitação

- **Arquivos:**
  - Editar: `src/Capataz.Core/Stats/` (adicionar agregados opcionais sem renomear eventos antigos)
  - Editar: `src/Capataz.Server/` (expor nos endpoints de `/stats` existentes)
- **Novas métricas agregadas:**
  - `no_changes` evitados pelo Stop-Hook
  - `nudges` de loop semântico disparados
  - `shrinks` executados e taxa de sucesso pós-shrink
  - stalls SSE cortados pelo `OpenRouterGateway`
  - modelos em quarentena 404 ativa
  - rebuilds automáticos de FTS5 no startup
- **Linha de base (Revisão):** antes da Onda 1, registrar os mesmos indicadores só dos jobs a partir de 24/12, e ao final comparar com ela e com o histórico abaixo. Sem isso, a queda de números que são quase todos de 21 a 23/12 seria creditada a este plano mesmo que já tivesse acontecido.
  - Medida no backup de 30/12, jobs desde 24/12: 10 criados, 4 concluídos, 6 com falha (2 planos rejeitados, 4 `needs_human`); 9 planos pedidos, 2 rejeitados; 9 `task.completed`, 6 `task.failed` (2 timeouts de 900s, 4 modelos do opencode sem resposta); 8 reparos, 2 com sucesso; 18 `worker.finished`, 3 com regra de trajetória.
- **Critérios objetivos de aceitação final (medidos em `capataz.db` após bateria real de jobs):**
  - `SQLite Error 11` no startup: **0 ocorrências** (pelo shell do app do Claude, a recusa clara da trava é o resultado esperado)
  - Travamentos de 180s em modelos free: **0 ocorrências** (stalls cortados em <= 20s depois do primeiro token e em <= 30s antes dele)
  - `plan.rejected`: cair de **22,5%** para **< 5%**
  - `repair` terminando em `no changes`: cair de **37%** para **< 10%**
  - `job.failed` geral: cair de **> 50%** para **< 20%**

**Gate Final da Onda 5:**
```powershell
dotnet build Capataz.sln --nologo && dotnet test tests/Capataz.Tests
```
(Se houver mudança em `src/Capataz.Web`: rodar `npm --prefix src/Capataz.Web test && npm --prefix src/Capataz.Web run build` e incluir `src/Capataz.Server/wwwroot`.)
