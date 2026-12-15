# Linha do tempo de atividade no chat

## Context

O log do chat mostra JSON cru para Claude, Codex e Antigravity, descarta o alvo e o histórico das ações e fica vazio em pedidos já concluídos. Vamos trocá-lo por uma linha do tempo por subtarefa, com cards de teste, resultado de cada ação e um Console separado.

- Base: `reports/UI e UX de logs no chat - pesquisa própria e plano revisado.md` (etapas 1 a 4).
- Branch: `feat/timeline-atividade`, criada de `origin/main` (`5d98605`).
- Substitui `docs/log-atividade-implementation-plan.md`, que nunca foi executado. Dele vêm a releitura do log bruto, os filtros e o botão "↓ Ao vivo".

**Decisões**
- Evento novo `tool.call`. `worker.activity`, `WorkerActivityParser`, `StuckDetector` e `TrajectoryTracker` **não mudam**: um evento de fim ali contaria cada chamada duas vezes.
- Um arquivo por pedido, `logs/<jobId>.activity.jsonl`. O id das tasks de reparo não é durável, então um arquivo por task perderia os reparos.
- Cada registro é a foto completa da ação, com `seq` crescente. Quem lê mantém a de maior `seq` por `id`; isso resolve repetição e reconexão.
- Pedido concluído carrega o histórico **sob demanda**, para não abrir um SSE por pedido da sessão.

**Fora do escopo:** `+N −M` por edição, raciocínio do modelo, limpeza de logs antigos, mudanças na CLI além de ignorar o evento novo.

## Contratos

### Ação (C# `ToolCall`, TS `ToolCall`; JSON camelCase, nulos omitidos)

| Campo | Tipo | Nota |
|---|---|---|
| `id` | string | `<taskId>:<n>:<callId>`; `n` = número da execução, crescente também entre reinícios do servidor |
| `seq` | long | crescente por pedido, atribuído pelo recorder |
| `taskId` | string | |
| `subtaskId` | string? | `lead`, `answer`, id da subtarefa ou nulo (pedido) |
| `source` | `worker` \| `repair` \| `lead` \| `answer` | |
| `worker` | string? | |
| `kind` | `read` \| `search` \| `edit` \| `command` \| `web` \| `other` | |
| `tool` | string | nome original |
| `target`, `scope`, `description` | string? | `target` até 200 caracteres, uma linha |
| `state` | `running` \| `ok` \| `error` \| `unknown` | `unknown` = terminou sem resultado informado |
| `at`, `endedAt` | ISO | |
| `durationMs` | long? | |
| `exitCode` | int? | |
| `error` | string? | uma linha, até 160 caracteres |

### C#
```csharp
// Capataz.Core/Workers/ToolCallParser.cs — uma instância por execução, não thread-safe
public sealed record ToolCallSignal(string CallId, bool Ended, ToolCallKind Kind, string Tool, string? Target,
    string? Scope, string? Description, bool? Succeeded = null, int? ExitCode = null, string? Error = null);
public sealed class ToolCallParser { public IReadOnlyList<ToolCallSignal> Feed(string line); }
public static class ToolKinds { public static ToolCallKind Of(string tool, string? acpKind = null); }
public static class SecretMask { public static string? Apply(string? text); }

// Capataz.Core/Streaming/ToolCallRecorder.cs — singleton, thread-safe
public sealed class ToolCallRecorder(DataPaths paths, TimeProvider time, ILogger<ToolCallRecorder> logger, TaskEventHub? hub = null)
{
    public ToolCallRun Begin(string? jobId, string taskId, string? subtaskId, ToolCallSource source, string? worker);
    public ToolCallPage Read(string jobId, int max = 1000);
}
public sealed class ToolCallRun : IDisposable { public void Feed(string line); } // Dispose: running -> unknown
public sealed record ToolCallPage(bool Exists, bool Truncated, long LastSeq, IReadOnlyList<ToolCall> Items);
```
- `DataPaths.ActivityLog(string jobId)`; `EventTypes.ToolCall = "tool.call"` (transitório, `data` = `ToolCall`).
- Publicadores recebem `ToolCallRecorder? recorder = null` como último parâmetro do construtor.
- Falha de gravação ou de parse nunca interrompe o worker.

### Linhas sintéticas (ACP e Gemini)
- Início: `{"type":"tool_call","callId":"…", …campos atuais}`.
- Fim: `{"type":"tool_call_update","callId":"…","status":"completed"|"failed","exitCode":n?,"error":"…"?}`. Não usar `tool_result`: ele entraria no `TrajectoryTracker` e mudaria o escalonamento.

### HTTP
`GET /jobs/{id}/activity` → `{ truncated, approximate, lastSeq, items: ToolCall[] }`, em ordem de início, no máximo as 1000 mais recentes. 404 se o pedido não existe. `approximate: true` quando reconstruído do log bruto.

### TypeScript (`src/Capataz.Web/src/activity.ts`, puro, sem importar `store.ts`)
```ts
export function callText(c: ToolCall): string;                          // "Lendo src/A.cs" / "Leu src/A.cs"
export function upsertCalls(list: ToolCall[], incoming: ToolCall[]): ToolCall[]; // maior seq por id
export type TimelineRow =
  | { type: 'reads'; key: string; calls: ToolCall[]; text: string }
  | { type: 'call'; key: string; call: ToolCall }
  | { type: 'check'; key: string; check: CheckRun }
  | { type: 'mark'; key: string; line: LogLine };
export interface CheckRun { key: string; kind: 'verify' | 'jobVerify' | 'dependencies'; subtaskId: string | null; command: string;
  state: 'running' | 'ok' | 'error'; at: string; durationMs?: number; exitCode?: number; timedOut?: boolean; lines: string[] }
export interface TimelineGroup { key: string; subtaskId: string | null; startedAt: string; rows: TimelineRow[];
  calls: number; failures: number; active: ToolCall | null }
export function checkRuns(events: JobEvent[], live: Record<string, string[]>): CheckRun[];
export function buildGroup(key: string, calls: ToolCall[], checks: CheckRun[], marks: LogLine[]): TimelineGroup;
```
`JobData` ganha `calls: Record<string, ToolCall[]>` (chave `subtaskId ?? 'job'`), `live: Record<string, string[]>`, `raw: LogLine[]` (Console), `marks: LogLine[]` e `history: 'none' | 'loading' | 'ready' | 'error'`. `log` e `activity` ficam até T10.

### Regras de apresentação
1. Leituras e buscas **seguidas** da mesma subtarefa viram uma linha com até 3 nomes e "e mais N". Clicar mostra todas.
2. Edição, comando e teste têm linha própria. Comando de shell é sempre `command`, nunca leitura.
3. Falha aparece em todos os níveis, inclusive no grupo recolhido ("· 1 falha"). Ação com erro não entra no grupo de leituras.
4. Só abre sozinha a falha que decidiu o resultado: card de teste, integração ou subtarefa que falhou.
5. `unknown` é neutro, sem ✓. Ação `running` de subtarefa que já terminou aparece como `unknown`.
6. O que o usuário abriu ou fechou não muda sozinho.
7. Ferramenta desconhecida mostra nome e alvo. Nunca JSON fora do Console.

## Ondas

Nenhum executor faz commit. Testes .NET em paralelo usam pasta própria: `dotnet test tests/Capataz.Tests/Capataz.Tests.csproj --artifacts-path "$TEMP/capataz-T<n>" --filter <classe>`. Erro de compilação em arquivo de outra tarefa da onda: esperar e tentar de novo.

### Onda 1 (T1, T2, T3, T4) — [x] concluída
Verificação: `dotnet test … --filter "ToolCallParser|AcpWorker|GeminiWorker|WorkerActivityParser|Trajectory"`; em `src/Capataz.Web`: `npm test && npm run typecheck`

### Onda 2 (T5, T6) — [x] concluída
Verificação: `dotnet test … --filter "ToolCall|EventRenderer|LiveRenderer"`; `npm test && npm run typecheck`

### Onda 3 (T7, T8, T9) — [x] concluída
Verificação: `dotnet test … --filter "ToolCall|JobActivity|JobRunner|RepairEngine|DirectAnswer|JobFlow"`; `npm test && npm run typecheck`

### Onda 4 (T10, T11) — [x] concluída
Verificação: `npm test && npm run build`; `dotnet build Capataz.sln`; `dotnet test tests/Capataz.Tests/Capataz.Tests.csproj` completo; conferência visual (fim do plano)

## T1 — Parser de ações
- Arquivos: `src/Capataz.Core/Workers/ToolCall.cs` (modelo e enums), `ToolCallParser.cs`, `ToolKinds.cs`, `SecretMask.cs` (novos); `tests/Capataz.Tests/ToolCallParserTests.cs` (novo).
- Início e fim por formato: dsh `tool_call`/`tool_result` (`callId`); Claude **todos** os `tool_use` da mensagem (`id`) e `tool_result` (`tool_use_id`, `is_error`); Codex exec `item.started`/`item.completed` e app-server `item/started`/`item/completed` (`item.id`, exit code, `file_change`); Antigravity `step_update` ACTIVE, depois DONE ou ERROR (`step_index`; ACTIVE repetido não gera sinal); OpenCode `tool_use`, só fim (`part.callID` ou id gerado); linhas sintéticas dos Contratos.
- Chamada sem id recebe um id gerado. Fim sem início conhecido gera sinal completo quando a linha traz a ferramenta; senão é ignorado.
- Erro curto: mesma semântica de `TrajectoryTracker.ToolError`, que pode ser chamado. Ignorar a ferramenta `StructuredOutput`.
- `SecretMask` cobre `Bearer …`, `sk-…`, `ghp_…` e `chave=valor` para key, token, password e secret; aplicar em `target`, `description` e `error`.
- Pronto: cada amostra de `Fixtures/cli`, `dsh-sample.jsonl` e `codex-sample.jsonl` produz os pares esperados; teste com dois `tool_use` na mesma mensagem.
- modelo: sonnet · esforço: high

## T2 — Id e fim das ações em ACP e Gemini
- Arquivos: `src/Capataz.Core/Workers/AcpWorker.cs`, `GeminiWorker.cs`; `tests/Capataz.Tests/AcpWorkerTests.cs`, `GeminiIntegrationTests.cs`.
- ACP: levar `toolCallId` para `callId`; `tool_call_update` com `completed` ou `failed` gera a linha de fim, uma vez por chamada. Gemini: `callId` por chamada e linha de fim após executar a ferramenta.
- Pronto: testes novos dos dois formatos; `StuckDetector` e `TrajectoryTracker` com o mesmo comportamento de antes.
- modelo: sonnet · esforço: high

## T3 — Lógica pura da linha do tempo e Vitest
- Arquivos: `src/Capataz.Web/package.json`, `package-lock.json`, `pnpm-lock.yaml` (só se `pnpm` estiver instalado), `vite.config.ts`, `tsconfig.json`, `src/types.ts`, `src/activity.ts`, `src/activity.test.ts` (novos os dois últimos).
- Vitest 3 em ambiente `node`, script `test` = `vitest run`. O build de produção não pode incluir testes.
- Implementar o contrato TypeScript e as regras 1 a 5 e 7. `checkRuns` casa `verify.started`/`verify.finished`, `job.verify.*` e `dependencies.synced`; as linhas vêm do ao vivo e, sem elas, de `outputTail`.
- Caminhos encurtados ao nome do arquivo no grupo de leituras e relativos à worktree nas demais linhas (lógica de `shortWorktreePath` em `store.ts`; copiar, não importar).
- Pronto: testes para cada regra, nomes `Read`, `read`, `view_file`, `command_execution` e `file_change`, duas verificações seguidas na mesma subtarefa e ferramenta desconhecida.
- modelo: sonnet · esforço: high

## T4 — Abrir o diff em um arquivo
- Arquivos: `src/Capataz.Web/src/DiffView.tsx`, `src/store.ts` (só `activeDiff` e `openDiff`).
- `openDiff(key, id, file?)`. Ao carregar, seleciona o arquivo por caminho normalizado (barras e prefixo da worktree); se não existir, abre no primeiro. Chamadas atuais não mudam.
- Pronto: typecheck passa; trocar de arquivo com o mesmo pedido aberto funciona.
- modelo: sonnet · esforço: low

## T5 — Recorder
- Depende de: T1
- Arquivos: `src/Capataz.Core/Streaming/ToolCallRecorder.cs` (novo), `src/Capataz.Core/CapatazOptions.cs` (`DataPaths.ActivityLog`), `src/Capataz.Core/Events/TaskEvent.cs` (`EventTypes.ToolCall`), `src/Capataz.Server/ServiceCollectionExtensions.cs`, `src/Capataz.Cli/EventRenderer.cs` (silenciar `tool.call`), `tests/Capataz.Tests/ToolCallRecorderTests.cs` (novo).
- Trava por pedido: atribui `seq`, acrescenta a linha ao arquivo e publica, nessa ordem. `seq` continua do arquivo após reiniciar o servidor. Sem `jobId`, a chave é o `taskId`.
- `Read` tolera linha final incompleta e escrita simultânea; ação `running` de execução que não está ativa volta como `unknown`.
- Pronto: testes de concorrência (4 execuções no mesmo pedido, `seq` sem repetição), reinício, linha corrompida e `Dispose`.
- modelo: sonnet · esforço: high

## T6 — Store
- Depende de: T3, T4
- Arquivos: `src/Capataz.Web/src/store.ts`, `src/store.test.ts` (novo, se der para testar sem DOM; senão extrair a parte pura para `activity.ts`, que também fica liberado).
- Ouvir `tool.call`; `worker.output` vai só para `raw` (2000 linhas), `verify.output` para `live` (últimas 200 por execução), marcos para `marks` sem limite comum com os demais.
- Acumular frames ao vivo e aplicar uma vez por quadro (`requestAnimationFrame`; `setTimeout` de 250 ms com a aba oculta).
- A cada abertura ou reconexão do SSE, buscar `GET /jobs/{id}/activity` e aplicar com `upsertCalls`.
- `loadHistory(id)`: para pedido concluído, busca ações e eventos duráveis pelo SSE, uma vez. O evento terminal no meio do histórico de um pedido retomado não pode encerrar a leitura.
- Preferências `capataz.activityDetail` (`auto` | `summary` | `detailed`; padrão `auto`) e `capataz.activityView` (`activity` | `console`).
- Manter `log` e `activity` funcionando até T10.
- Pronto: typecheck e testes passam; ação recebida por SSE e por HTTP aparece uma vez.
- modelo: sonnet · esforço: high

## T7 — Ligar os publicadores
- Depende de: T5
- Arquivos: `src/Capataz.Core/Orchestration/TaskOrchestrator.cs`, `src/Capataz.Core/Jobs/RepairEngine.cs`, `DirectAnswerer.cs`, `JobRunner.cs`; `tests/Capataz.Tests/ToolCallFlowTests.cs` (novo).
- Um `Begin` por execução do worker, inclusive a cada reinício por correção, com `Dispose` garantido em cancelamento e erro. Alimentar com as linhas de stdout, ao lado do parser atual.
- Lead: `taskId = jobId`, `subtaskId = "lead"`.
- Pronto: um pedido de teste com worker falso gera ações com início e fim no arquivo e no hub; cancelamento não deixa ação `running`; testes existentes desses componentes passam.
- modelo: sonnet · esforço: high

## T8 — Endpoint
- Depende de: T5
- Arquivos: `src/Capataz.Server/JobEndpoints.cs`, `src/Capataz.Server/JobActivityReader.cs` (novo), `tests/Capataz.Tests/JobActivityEndpointTests.cs` (novo).
- Confirmar que o pedido existe **antes** de montar qualquer caminho de arquivo. Padrão de `GetAsync` e `JobNotFound`.
- Sem arquivo de ações: reconstruir dos logs brutos com `ToolCallParser`, usando os `TaskId` de `ReadJobAsync`, `at` = `worker.started`, sem duração e com `approximate: true`. Ler em fluxo, sem carregar o arquivo inteiro.
- Pronto: testes de 404, id com `..`, pedido novo, pedido antigo, pedido sem log e corte em 1000.
- modelo: sonnet · esforço: medium

## T9 — Componentes da linha do tempo
- Depende de: T6
- Arquivos: `src/Capataz.Web/src/Timeline.tsx` (novo), `src/Capataz.Web/src/styles.css`, `src/Capataz.Web/src/ui.tsx` (ícones).
- `Timeline({ job, sum, subtaskFilter, onClearFilter, onOpenFile })`: cabeçalho com `Atividade | Console`, `Resumido | Detalhado`, filtros (Tudo, Edições, Testes, Falhas) e Copiar; grupos por subtarefa, marcos do pedido em ordem de horário.
- Cabeçalho do grupo: estado, id e título, worker e modelo, ações, arquivos, falhas, tempo. Em `auto`, detalhado enquanto roda e resumido ao concluir; falha decisiva fica aberta.
- Card de teste: comando, estado, código de saída, duração, últimas 8 linhas, "Ver saída" e "Copiar".
- Rolagem segue o fim só se o usuário estiver lá; senão mostra "↓ Ao vivo". Mostrar as últimas 200 linhas por grupo, com "Mostrar anteriores".
- `memo` por grupo: uma ação nova não redesenha os outros. Tempo decorrido só no `Elapsed`.
- `<button aria-expanded>`, foco visível, `role="status"` oculto que anuncia só início, falha e fim, `prefers-reduced-motion`, os três temas e painel de 420 px.
- Estados: carregando, erro com "Tentar de novo", vazio, `approximate` ("horários aproximados") e truncado.
- Pronto: typecheck passa; nenhum texto JSON fora do Console.
- modelo: opus · esforço: high

## T10 — Integração no chat
- Depende de: T7, T8, T9
- Arquivos: `src/Capataz.Web/src/Job.tsx`, `Pane.tsx`, `Board.tsx`, `CommandPalette.tsx`, `fmt.ts`, `store.ts`, `types.ts`, `Timeline.tsx`; bundle em `src/Capataz.Server/wwwroot`.
- Trocar as duas instâncias de `LiveLog` por `Timeline` e remover `LiveLog`, `activityText`, `formatWorkerOutput`, `JobData.log`, `JobData.activity` e o CSS `.log*` sem uso (`styles.css` liberado para isso).
- `SubtaskCard` mostra a ação atual por `callText`. Clicar nele filtra e abre o grupo.
- Pedido concluído mostra "Ver atividade" e chama `loadHistory` ao abrir. O último pedido da sessão, se falhou, carrega sozinho.
- Edição abre o diff no arquivo, quando o pedido tem diff.
- Pronto: `npm run build` passa, bundle atualizado, sem código morto do log antigo.
- modelo: sonnet · esforço: high

## T11 — Dados de demonstração e documentação
- Depende de: T5
- Arquivos: `tests/Capataz.Tests/UiDemoSeeder.cs`, `tests/Capataz.Tests/UiCapture.cs`, `README.md`, `docs/log-atividade-implementation-plan.md`.
- Semear: pedido em andamento com duas subtarefas, concluído, com teste que falhou, antigo (só log bruto) e um com 2.000 ações. Capturar a linha do tempo nesses casos.
- README: evento `tool.call`, endpoint, arquivo de ações e `npm test`. Marcar o plano antigo como substituído.
- Pronto: seeder roda e gera os cinco casos.
- modelo: sonnet · esforço: medium

## Verificação final
1. Subir o servidor com a base semeada, em porta e pasta de dados próprias, sem tocar no Capataz em uso.
2. Conferir no navegador: andamento, concluído, falha, antigo e 2.000 ações; F5 e abertura no meio da execução; três temas; painel de 420 px; teclado.
3. Confirmar que Atividade não mostra JSON e que todo worker mostra o alvo quando ele existe.
4. Rodar a suíte .NET completa e comparar eventuais falhas com `origin/main`.

## Riscos
- Dependência nova de desenvolvimento: `vitest`, baixada do npm.
- O arquivo de ações guarda comandos. A máscara cobre formatos comuns, não todos os segredos; o log bruto atual já os guarda sem máscara.
- O `toolCallId` de ACP e o `callID` do OpenCode não têm amostra no repositório. Sem eles, o id é gerado e a ação aparece sem resultado confirmado.
