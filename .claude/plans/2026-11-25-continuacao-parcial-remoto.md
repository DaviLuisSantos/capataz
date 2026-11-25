# Plano: continuação completa, entrega parcial e aviso de remoto
Execução: carregue a skill plano-paralelo e siga as Fases 2 e 3.
Slug: continuacao-parcial-remoto | Criado: 2026-11-25 | Limite de turnos: 25
Verificação final: `dotnet build Capataz.sln && dotnet test Capataz.sln --blame-hang-timeout 90s --blame-hang-dump-type none && (cd src/Capataz.Web && npm run build) && dotnet build Capataz.sln`
Sujos antes: nenhum

## Contexto
No ControlId.Net, "Pode executar" fez só parte do pedido: a resposta anterior foi cortada em 4.000 caracteres (perdendo
#64, #65, #66, #68), o decisor não a viu, o worker avisou que não terminou e o job apareceu como entregue, sobre um
checkout atrás do remoto. A exploração achou também que pergunta e subtarefas de job planejado nem recebem o histórico.

Aprovado o plano: executo direto (sem `/goal` nem `/clear`), verifico, faço commit e push na `main` e reinicio o
servidor se não houver job rodando. Não mexo no repositório ControlId.Net.

## Comportamento
- Conversa: todos os jobs anteriores do fio (`ContinuesFrom`, com proteção contra ciclo), cada um com o pedido e a
  mensagem final de cada subtarefa (pergunta ou alteração). Limite `ContextMaxChars` = 60000; o mais recente tem
  prioridade, cortes recebem o marcador `[... earlier text cut]` e o job fica com `ContextCut`. Marcadores
  `<instruction: ...>` e linhas `STATUS:` são removidos do texto.
- A conversa chega a: subtarefa sem plano, subtarefa planejada, pergunta, lead e reparo. Mensagem de commit corta o
  corpo em 4000 caracteres (limite de linha de comando do Windows).
- Decisor: vê até 12000 caracteres do fim da conversa; instrução: se o pedido manda executar uma lista com vários itens
  independentes, `plan=true`.
- Parcial: o worker deve terminar com `STATUS: complete` ou `STATUS: partial - <o que falta>` (parser tolera markdown e
  caixa; sem a linha = completo). Sucesso com `partial` grava `Partial`; o job completo agrega os motivos. A linha some
  da resposta exibida; resposta só com a linha não conta como resposta. Histórico por executor ignora parciais.
  Código de saída da CLI continua 0. Reparos não avaliam STATUS.
- Remoto: `git ls-remote` do upstream do branch atual, sem fetch, limite 5 s, sem prompt de credencial, cache 60 s.
  Atrás = o commit remoto não existe localmente ou não é ancestral de HEAD. Sem remoto, sem upstream, HEAD destacado,
  offline ou erro: sem aviso. Nunca bloqueia: avisa na tela/CLI antes de enviar e fica registrado no job.

## Contratos
```csharp
// Core/Jobs/Conversation.cs
public sealed record Conversation(string Text, bool Cut);
public static class ConversationBuilder
{ public static Task<Conversation?> BuildAsync(IEventStore store, string? continuesFrom, int maxChars, CancellationToken ct); }
// Core/Workers/WorkerStatus.cs
public sealed record WorkerReport(string? Message, string? Partial);
public static class WorkerStatus
{ public const string Instruction = "<instruction: end your final message with one line: STATUS: complete, or STATUS: partial - <what is left>>";
  public static WorkerReport Parse(string? finalMessage); }
// Core/Git/RemoteChecker.cs
public sealed record RemoteBehind(string Upstream, string RemoteCommit);
public sealed class RemoteChecker(TimeProvider time, string executable = "git")
{ public Task<RemoteBehind?> CheckAsync(string repo, CancellationToken ct); }
```
Campos novos, no fim e com default: `JobCreated`: `bool ContextCut = false, RemoteBehind? Behind = null` ·
`TaskCompleted` e `SubtaskState`: `string? Partial = null` · `SubtaskRunRequest`: `string? Context = null` ·
`RouteRequest`: `string? Conversation = null` · `JobState` e `JobSummary`: `string? Partial`, `bool ContextCut`,
`RemoteBehind? Behind` · `CapatazOptions.ContextMaxChars = 60000`.
API: `GET /ui/remote?path=` → `200 { "behind": { "upstream": "origin/main", "remoteCommit": "<sha>" } | null }`.

## Ondas
- [x] Onda 0: T1 ✓ | verificação: `dotnet build Capataz.sln` | correções: 0
- [x] Onda 1: T2 ✓, T3 ✓, T4 ✓, T5 ✓ | verificação: `dotnet test Capataz.sln --blame-hang-timeout 90s --blame-hang-dump-type none` | correções: 1
- [x] Onda 2: T6 ✓, T7 ✓, T8 ✓, T9 ✓ | verificação: verificação final | correções: 1

## T1
- O que: criar os contratos sem mudar comportamento (métodos novos lançam `NotImplementedException`).
- Arquivos: Core/Jobs/{Conversation.cs (novo), Routing, ISubtaskRunner, JobState}.cs, Core/Workers/WorkerStatus.cs (novo), Core/Git/RemoteChecker.cs (novo), Core/Events/{JobEvents,TaskEvent}.cs, Core/Api/ApiModels.cs, Core/CapatazOptions.cs
- Depende de: nada
- Pronto quando: compila.
- modelo: sonnet | esforço: low

## T2
- O que: implementar `ConversationBuilder`; `JobRunner` troca `PromptForWorkersAsync` pela conversa (synthetic, lead, scheduler, reparo de integração); `JobScheduler`/`QueuedSubtaskRunner` repassam `Context`; `SubtaskPrompt` inclui o bloco da conversa (subtarefa e pergunta) e `WorkerStatus.Instruction`, sem tornar alteração read-only.
- Arquivos: Core/Jobs/{Conversation,JobRunner,JobScheduler,QueuedSubtaskRunner,SubtaskPrompt,LeadPrompt}.cs, tests/{ConversationTests.cs (novo), QuestionJobTests.cs, QuestionPromptTests.cs, ContinuationAndMergeTests.cs, NoChangesTests.cs, JobRunnerTests.cs, JobSchedulerTests.cs, SkipPlanTests.cs}
- Depende de: T1
- Pronto quando: teste prova que uma lista no fim de uma resposta de 10 mil caracteres chega ao worker nos três caminhos, além de limite, ciclo e sanitização.
- modelo: sonnet | esforço: high

## T3
- O que: implementar `WorkerStatus.Parse`; `TaskOrchestrator` grava `Partial` nos três caminhos de sucesso e corta o corpo do commit; projeção de `Partial`, `ContextCut`, `Behind` e resposta sem a linha; `WorkerHistory` ignora parciais.
- Arquivos: Core/Workers/WorkerStatus.cs, Core/Orchestration/TaskOrchestrator.cs, Core/Jobs/JobState.cs, Core/Stats/WorkerHistory.cs, tests/{WorkerStatusTests.cs (novo), TaskFlowTests.cs, JobProjectionTests.cs, WorkerHistoryTests.cs}
- Depende de: T1
- Pronto quando: testes do parser, dos três caminhos, do commit longo e da projeção.
- modelo: sonnet | esforço: high

## T4
- O que: `ClaudeRouter` inclui o fim de `Conversation` (12000) no prompt e a regra de plano para listas.
- Arquivos: Core/Jobs/ClaudeRouter.cs, tests/RouterTests.cs
- Depende de: T1
- Pronto quando: testes do prompt; teste real (`CAPATAZ_REAL=1`) com conversa listando 3 itens independentes e pedido "Pode executar" espera alteração com plano.
- modelo: sonnet | esforço: medium

## T5
- O que: implementar `RemoteChecker` conforme "Comportamento" usando `ProcessRunner` (env `GIT_TERMINAL_PROMPT=0`, `GCM_INTERACTIVE=never`, `-c credential.interactive=false`; SSH em BatchMode sem sobrescrever `GIT_SSH_COMMAND`/`core.sshCommand` do usuário).
- Arquivos: Core/Git/RemoteChecker.cs, tests/RemoteCheckerTests.cs (novo)
- Depende de: T1
- Pronto quando: testes com repositório bare local: em dia, à frente, atrás, divergente, sem remoto, remoto inacessível, cache.
- modelo: sonnet | esforço: medium

## T6
- O que: `JobService` monta a conversa, passa ao router, grava `ContextCut` e `Behind` (parâmetro opcional `RemoteChecker?`); `GET /ui/remote`; DI; `JobSummary` preenchido.
- Arquivos: Core/Jobs/{JobService,JobEscalator}.cs, Server/{ServiceCollectionExtensions,ProjectEndpoints,JobEndpoints}.cs, tests/{RoutingFlowTests.cs, UiEndpointsTests.cs, Support/TestSupport.cs}
- Depende de: T2, T3, T4, T5
- Pronto quando: testes do router recebendo a conversa, do job com os avisos e do endpoint.
- modelo: sonnet | esforço: medium

## T7
- O que: aviso de remoto atrás junto ao composer (consulta `/ui/remote` ao escolher a pasta e ao focar o texto, sem bloquear o envio) e no cartão do job; "Entregue parcialmente" com o motivo (não confundir com limite de passos); aviso de conversa cortada; `npm run build`.
- Arquivos: src/Capataz.Web/src/*, src/Capataz.Web/vite.config.ts, src/Capataz.Server/wwwroot/*
- Depende de: contratos
- Pronto quando: `npm run build` passa.
- modelo: sonnet | esforço: medium

## T8
- O que: CLI consulta `/ui/remote` antes de criar o job (run e chat; falha silenciosa); mostra parcial, conversa cortada e remoto atrás em run, chat e status.
- Arquivos: src/Capataz.Cli/*, tests/{CliRunExitCodeTests,InteractiveSessionTests,LiveRendererTests,JobListReportTests}.cs
- Depende de: contratos
- Pronto quando: testes das três mensagens.
- modelo: sonnet | esforço: medium

## T9
- O que: README: conversa, entrega parcial, aviso de remoto, `Capataz:ContextMaxChars`, endpoint novo.
- Arquivos: README.md
- Depende de: contratos
- Pronto quando: descreve o comportamento deste plano.
- modelo: sonnet | esforço: low

## Depois das ondas
- Real: `CAPATAZ_REAL=1 dotnet test --filter RouterTests`; reiniciar o servidor e conferir `/ui/remote` no ControlId.Net (só leitura).

## Bloqueios
(vazio)

## Resultado
Status: concluído
Turnos: 10 de 25
Correções por onda: Onda 0: 0, Onda 1: 1, Onda 2: 1
Tarefas que precisaram de correção: T2 (sonnet/high): duas asserções antigas amplas demais; T8 (sonnet/medium): teste esperava o rótulo sem "unverified"
Tarefas bloqueadas: nenhuma
Verificação final: 653 passam, 6 pulados; teste real do roteador passou (41/41)
