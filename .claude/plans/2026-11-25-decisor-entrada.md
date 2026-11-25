# Plano: Decisor de entrada no Capataz
Execução: carregue a skill plano-paralelo e siga as Fases 2 e 3.
Slug: decisor-entrada | Criado: 2026-11-25 | Limite de turnos: 25
Verificação final: `dotnet build Capataz.sln && dotnet test Capataz.sln --blame-hang-timeout 90s --blame-hang-dump-type none && (cd src/Capataz.Web && npm run build) && dotnet build Capataz.sln`
Sujos antes: nenhum

## Contexto
Um pedido como "Verifique as pendencias do sistema" vira job de alteração, não muda nada, falha, é replanejado e gasta
36 min e US$ 1,11. Resultado esperado: o usuário só escreve o prompt; o sistema decide ler ou alterar, executor,
modelo, esforço e plano; e job sem arquivo alterado entrega a resposta.

Aprovado o plano: executo direto (sem `/goal` nem `/clear`) e, passando a verificação, faço commit e push na `main`.

## Comportamento
- Decisor: `claude -p --model haiku` com JSON schema, sem ferramentas, timeout 30 s. Falha, timeout, resposta ilegível
  ou orçamento recusado: regras locais = pergunta, `dsh`, sem plano. `confident=false` vira pergunta.
- Precedência: campo explícito do pedido (`question`, `skipPlan`, `allowedWorkers`, `model`, `effort`) vence. O decisor
  só preenche o que veio nulo. Não roda com `planOnly`, desligado, ou se `question`, `skipPlan` e `allowedWorkers` vierem.
- Candidatos sem `allowedWorkers`: `dsh`, `codex`, `claude`. Direto: `AllowedWorkers=[escolhido]`, `escalateOnFailure`
  ligado para alteração. Com plano: lead recebe `dsh,codex` (nunca `claude` automático); `claude` escolhido força direto.
- Modelo/esforço: Claude `sonnet|opus` + `low|medium|high`; Codex só esforço (modelo nulo); DSH nulos.
  Valem só para a subtarefa cujo worker é o escolhido.
- `claude` escolhido e orçamento de chamadas recusa: usa `codex`. Chamada do decisor e worker `claude` contam como
  chamada ao Claude. Reparo degrau 1 nunca usa `claude` (vai ao degrau 2).
- Trava: alteração com exit 0, resposta não vazia e sem commit termina com sucesso (`NoChanges`, aviso
  `no files changed`), sem reparo nem escalonamento. Se todas as subtarefas forem assim, o job pula integração e teste,
  termina `completed` com `answer`, não é `unverified` e pode ser continuado como uma pergunta. Sem resposta, exit != 0
  ou limite de passos: como hoje.

## Contratos
`src/Capataz.Core/Jobs/Routing.cs` (novo):
```csharp
public sealed record RouteRequest(string Prompt, string RepoPath, IReadOnlyList<string> Candidates, bool ForceClaude, string? PreviousPrompt = null);
public sealed record RouteDecision(bool Question, string Worker, string? Model, string? Effort, bool Plan,
    string Reason, string Source /* "haiku" | "rules" */, bool AutoWorkers = true, LeadUsage? Usage = null);
public interface IRouter { Task<RouteDecision> DecideAsync(RouteRequest request, CancellationToken ct); }
```
`Workers/IWorker.cs`: `public sealed record WorkerSettings(string? Model = null, string? Effort = null);` e
`RunAsync(string workingDirectory, string prompt, TimeSpan timeLimit, Func<OutputLine,ValueTask> onProgress, CancellationToken cancellationToken, WorkerSettings? settings = null)`.

Campos novos, sempre no fim e com default (eventos antigos continuam legíveis):
- `CreateJobRequest`: `string? Model = null, string? Effort = null`
- `JobCreated`: `RouteDecision? Decision = null`
- `SubtaskRunRequest`, `CreateTaskRequest`, `TaskCreated`, `TaskState`: `string? Model = null, string? Effort = null`
- `TaskCompleted`, `SubtaskOutcome`, estado da subtarefa: `bool NoChanges = false`
- `JobState`, `JobSummary`: `RouteDecision? Decision`, `bool NoChanges`
- `CapatazOptions.Router`: `RouterOptions { bool Enabled = true; string Executable = "claude"; string Model = "haiku"; int TimeoutSeconds = 30; }`
- `WorkerFailures.NoChangesWarning = "no files changed"`

JSON da API: `decision: { question, worker, model, effort, plan, reason, source }`.
Linha exibida (Web e CLI): `leitura|alteração · <worker>[ <model>][ <effort>] · direto|plano` (+ ` · regras` se source=rules).

## Ondas
- [x] Onda 0: T1 ✓ | verificação: `dotnet build Capataz.sln` | correções: 0
- [x] Onda 1: T2 ✓, T3 ✓, T4 ✓, T5 ✓ | verificação: `dotnet test Capataz.sln --blame-hang-timeout 90s --blame-hang-dump-type none` | correções: 1
- [x] Onda 2: T6 ✓, T7 ✓, T8 ✓, T9 ✓ | verificação: verificação final | correções: 0

## T1
- O que: criar todos os contratos acima, só tipos e campos, sem mudar comportamento; implementadores de `IWorker` (inclusive `ScriptedWorker`) aceitam `settings`.
- Arquivos: Core/Jobs/{Routing.cs, JobModels.cs, ISubtaskRunner.cs, JobState.cs}, Core/Events/{JobEvents.cs, TaskEvent.cs}, Core/Orchestration/TaskService.cs (só o record), Core/Tasks/TaskState.cs, Core/Api/ApiModels.cs, Core/CapatazOptions.cs, Core/Workers/{IWorker,ClaudeWorker,CodexWorker,DshWorker,FakeWorker}.cs, tests/Capataz.Tests/Support/TestSupport.cs
- Depende de: nada
- Pronto quando: compila.
- modelo: sonnet | esforço: low

## T2
- O que: trava "sem mudanças" ponta a ponta; levar Model/Effort de `JobCreated.Decision` até `worker.RunAsync`; projeção de `Decision`, `NoChanges`, `Answer` (também para NoChanges), `Unverified` falso, custo e tokens de `Decision.Usage` somados ao lead.
- Arquivos: Core/Orchestration/{TaskOrchestrator,TaskService}.cs, Core/Tasks/TaskState.cs, Core/Jobs/{JobScheduler,QueuedSubtaskRunner,JobRunner,JobState}.cs, tests/{TaskFlowTests.cs, NoChangesTests.cs (novo), JobSchedulerTests.cs}
- Depende de: T1
- Pronto quando: testes cobrem tarefa e job sem mudanças (sem reparo, sem escalonamento, com answer), falha sem resposta preservada, settings chegando ao worker.
- modelo: sonnet | esforço: high

## T3
- O que: `ClaudeWorker`: `--effort`, modelo do pedido vence; prompt read-only usa só `--tools Read,Glob,Grep` sem `acceptEdits` nem Edit/Write. `CodexWorker`: `-m`, `-c model_reasoning_effort=<e>`, `--sandbox read-only` em prompt read-only (conferir flags em `codex exec --help`). `Doctor` confere as flags novas.
- Arquivos: Core/Workers/{ClaudeWorker,CodexWorker}.cs, Cli/Doctor.cs, tests/{ClaudeWorkerTests.cs, CodexWorkerArgsTests.cs (novo)}
- Depende de: T1
- Pronto quando: testes de argumentos para leitura e alteração, com e sem settings.
- modelo: sonnet | esforço: medium

## T4
- O que: `ClaudeRouter : IRouter` (padrão de chamada de `ClaudeLead.cs`: stdin, `ClaudeEnvironment.Overrides()`, `--json-schema`, `--safe-mode`, `--no-session-persistence`, `structured_output` ou `result`; orçamento via `IBudgetGuard.CheckClaudeCallAsync(null, ...)`) com fallback `RuleRouter`; saneamento da resposta conforme "Comportamento". O prompt do roteador explica custo (dsh barato, codex assinatura, claude caro só para difícil/arriscado), plano só para mudança ampla com partes independentes, e dúvida = pergunta.
- Arquivos: Core/Jobs/{ClaudeRouter.cs, RuleRouter.cs} (novos), tests/RouterTests.cs (novo)
- Depende de: T1
- Pronto quando: parse, saneamento e fallbacks testados sem chamar CLI real; teste real (`CAPATAZ_REAL=1`) exige pergunta para "Verifique as pendencias do sistema" e "Quais são os proximos passos do sistema?", e alteração para "corrija o bug em Slug.cs".
- modelo: sonnet | esforço: high

## T5
- O que: contar como chamada Claude `JobCreated.Decision.Usage` (não conta como plano) e `WorkerFinished` do worker `claude`; `RepairEngine` pula o degrau 1 quando o worker seria `claude`.
- Arquivos: Core/Budget/BudgetGuard.cs, Core/Stats/StatsService.cs, Core/Jobs/RepairEngine.cs, tests/{BudgetGuardTests,StatsTests,RepairEngineTests}.cs
- Depende de: T1
- Pronto quando: testes das três regras.
- modelo: sonnet | esforço: medium

## T6
- O que: `JobService` chama o decisor com a precedência de "Comportamento" (parâmetro opcional `IRouter?` no fim do construtor); continuação de job `NoChanges` como de pergunta; `JobEscalator` com `AutoWorkers` replaneja com `DefaultAllowedWorkers`, sem model/effort; DI registra router e `claude` como `IWorker`; `JobSummary` preenchido; `CapatazFactory` desliga o router e registra `claude` falso.
- Arquivos: Core/Jobs/{JobService,JobEscalator}.cs, Server/{ServiceCollectionExtensions,JobEndpoints}.cs, Server/appsettings.json, tests/Support/{TestSupport,CoreHarness}.cs, tests/RoutingFlowTests.cs (novo)
- Depende de: T2, T3, T4, T5
- Pronto quando: testes de precedência, orçamento recusando claude, escalonamento e continuação.
- modelo: sonnet | esforço: high

## T7
- O que: remover `looksLikeQuestion`; por padrão enviar só prompt (e repo/comandos/continuesFrom); controles tri-state "auto" para modo (leitura/alterar) e plano, e seletor de executor (auto/dsh/codex/claude); mostrar a linha da decisão no cartão e a resposta de job `noChanges`; `npm run build`.
- Arquivos: src/Capataz.Web/src/*, src/Capataz.Server/wwwroot/*
- Depende de: contratos
- Pronto quando: `npm run build` passa.
- modelo: sonnet | esforço: medium

## T8
- O que: flags `--change`, `--model`, `--effort` (e `/alterar` no chat); sem flag não enviar `question`/`skipPlan`; `workers` do `.capataz.json` continua enviado como restrição; linha da decisão em run, chat, status; mostrar a resposta de job `noChanges` com exit 0.
- Arquivos: src/Capataz.Cli/{CliArgs,CliRunner,InteractiveSession,EventRenderer,LiveRenderer,Reports,CliConfig}.cs, tests/{CliArgsTests,CliRunExitCodeTests,InteractiveSessionTests,LiveRendererTests,JobListReportTests,CliConfigPrecedenceTests}.cs
- Depende de: contratos
- Pronto quando: testes da CLI cobrem os envios novos e a linha.
- modelo: sonnet | esforço: medium

## T9
- O que: README: seção do decisor, trava sem mudanças, config `Capataz:Router:*`; atualizar o que ficou falso (modo pergunta, jobs sem plano, topo "M1", Layout).
- Arquivos: README.md
- Depende de: contratos
- Pronto quando: README descreve o comportamento deste plano.
- modelo: sonnet | esforço: low

## Depois das ondas
- Teste real do roteador (`CAPATAZ_REAL=1 dotnet test --filter RouterTests`): 3 chamadas Haiku.
- Fora do escopo: lentidão das perguntas no DSH; modelo no DSH.

## Bloqueios
(vazio)

## Resultado
Status: concluído
Turnos: 11 de 25
Correções por onda: Onda 0: 0, Onda 1: 1, Onda 2: 0
Tarefas que precisaram de correção: T2 (sonnet/high): 6 testes antigos dependiam da falha por "sem mudanças", fora da lista de arquivos
Tarefas bloqueadas: nenhuma
Verificação final: 509 passam, 4 pulados; teste real do roteador passou (3 chamadas Haiku, 13 s)
