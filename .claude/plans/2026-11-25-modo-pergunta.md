# Plano: limite de 80 passos, entrega com aviso e modo pergunta
Execução: carregue a skill plano-paralelo e siga as Fases 2 e 3.
Slug: modo-pergunta | Criado: 2026-11-25 | Limite de turnos: 25
Verificação final: `dotnet build Capataz.sln && dotnet test Capataz.sln && (cd src/Capataz.Web && npm run build)`
Sujos antes: nenhum

## Contexto
"Verifique as pendencias do sistema" (pf-motion, sem plano) levou 9 minutos e falhou: o DSH bateu 40 passos depois de
já gravar o relatório; seguiram reparo DSH, reparo Claude e um job novo com plano do Claude. Resultado esperado: pergunta
responde na tela, sem editar, testar, reparar ou escalar; trabalho parcial no limite é entregue com aviso.

Decisões do dono: ativação por botão e `/pergunta` com detecção automática na Web (visível e desligável); responde só o
DeepSeek em somente leitura; no limite de passos, se a verificação falhar, segue o reparo/escalada atual.
Escolhas do plano: o servidor nunca detecta pergunta sozinho; a CLI só tem `/pergunta` e `--question` (sem detecção).

## Contratos
Campos novos sempre opcionais, no FIM dos records posicionais (eventos antigos continuam lendo).
- `Events/JobEvents.cs`: `JobCreated(..., string? ContinuesFrom = null, bool Question = false)`.
- `Jobs/JobModels.cs`: `CreateJobRequest(..., string? ContinuesFrom = null, bool? Question = null)`.
- `Events/TaskEvent.cs`: `TaskCompleted(bool Approved, bool Verified = true, string? Warning = null)`.
- `Jobs/JobState.cs`: `SubtaskState.Warning`; `JobState.Question` (do JobCreated); `JobState.Answer` (só se Question: último
  `worker.finished.FinalMessage` não nulo, inclusive em job falho); `JobState.Warning` (calculado: se Completed, primeiro
  warning não nulo das subtarefas); `Unverified` é false quando Question. `job.resumed` limpa os warnings das refeitas.
- `Api/ApiModels.cs`: `JobSummary(..., string? IntegrationBranch = null, bool Question = false, string? Warning = null)`;
  `JobEndpoints` preenche os dois. JSON: `question`, `answer`, `warning`.
- `Jobs/ISubtaskRunner.cs`: `SubtaskRunRequest(..., int TimeoutSeconds, bool Question = false)`.
- `Workers/IWorker.cs`: `WorkerPrompts.ReadOnly` = `"<instruction: read-only task; do not create or change any file; do not run
  tests, builds or any command that compiles or executes the project; reply with the answer as your final message>"`;
  `WorkerPrompts.IsReadOnly(prompt)`; `EnsureEditOnly` devolve o prompt intacto quando `IsReadOnly`. `IWorker` não muda.
- Aviso de limite: texto `"step limit reached: partial work delivered"` (constante `WorkerFailures.StepLimitWarning`).
- `CapatazOptions.cs`: `DshOptions.MaxSteps = 80`.

## Ondas
- [x] Onda 0: T1 ✓ | verificação: `dotnet build Capataz.sln` | correções: 0
- [x] Onda 1: T2 ✓, T3 ✓, T4 ✓, T5 ✓ | verificação: `dotnet build Capataz.sln && dotnet test Capataz.sln && (cd src/Capataz.Web && npm run build) && dotnet build Capataz.sln` | correções: 1
- [x] Onda 2: T6 ✓ | verificação: verificação final | correções: 1

## T1
- O que: criar todos os Contratos em código, inclusive o fold do `JobState` (Question, Answer, Warning, Unverified,
  limpeza no resume). Sem outra lógica.
- Arquivos: src/Capataz.Core/Events/JobEvents.cs, src/Capataz.Core/Events/TaskEvent.cs, src/Capataz.Core/Jobs/JobModels.cs,
  src/Capataz.Core/Jobs/JobState.cs, src/Capataz.Core/Jobs/ISubtaskRunner.cs, src/Capataz.Core/Api/ApiModels.cs,
  src/Capataz.Core/Workers/IWorker.cs, src/Capataz.Core/CapatazOptions.cs, src/Capataz.Server/JobEndpoints.cs
- Depende de: nada
- Pronto quando: `dotnet build Capataz.sln` passa.
- modelo: sonnet | esforço: medium

## T2
- O que: worker e orquestrador.
  - `DshWorker`: se `WorkerPrompts.IsReadOnly(prompt)`, usar `--permission-mode read-only` (mantém `--approval-policy never`,
    sem `--add-dir`) e, no limite de passos, manter em `FinalMessage` o último texto do modelo (nos demais casos continua
    "step limit N reached"). O accumulator passa a preferir o `text` do evento `final`, quando houver.
  - `TaskOrchestrator`, tarefa somente leitura (`IsReadOnly(state.Prompt)`): nunca commitar, sincronizar dependências nem
    verificar. Sucesso = exit 0, sem limite de passos e `FinalMessage` não vazio → `TaskCompleted(true, false)`. Senão
    `Failed` (limite: razão `max_steps: ...`; resposta vazia: "Worker finished without an answer.").
  - `TaskOrchestrator`, limite de passos em tarefa normal COM commit: gravar `changes.committed`; se não há `TestCommand`
    → `TaskCompleted(true, false, aviso)`; se há, verificar como no fluxo normal: passou → `TaskCompleted(true, true, aviso)`;
    falhou → `Failed("max_steps: ...")` como hoje (o reparo atual segue). Sem commit: como hoje. Não duplicar o bloco de
    verificação (extrair método).
  - `SubtaskPrompt.Build`: com `request.Question`, prompt de pergunta (a pergunta, pedido de resposta direta em markdown no
    idioma da pergunta, com arquivo:linha quando útil), terminando em `WorkerPrompts.ReadOnly` e sem `EditOnly`.
  - `FakeWorkerOptions`: `string? FinalMessage` opcional, se ainda não houver como definir a resposta.
- Arquivos: src/Capataz.Core/Workers/DshWorker.cs, src/Capataz.Core/Orchestration/TaskOrchestrator.cs,
  src/Capataz.Core/Jobs/SubtaskPrompt.cs, src/Capataz.Core/Workers/FakeWorker.cs, tests/Capataz.Tests/DshWorkerTests.cs,
  tests/Capataz.Tests/StepLimitDeliveryTests.cs (novo)
- Depende de: T1
- Pronto quando: testes cobrem argumentos read-only, limite com verificação ok/falha/sem comando e tarefa read-only sem commit.
- modelo: sonnet | esforço: high

## T3
- O que: fluxo do job.
  - `JobService.CreateAsync`: `Question` ⇒ `SkipPlan=true`, `EscalateOnFailure=false`, test/build nulos (não herdar),
    `AllowedWorkers` = pedido ou `["dsh"]`; `Question` com `PlanOnly` é erro de validação em `question`.
  - Continuação: job anterior `Completed` pode ser continuado se tem integração (como hoje) OU se é `Question`. Anterior
    Question: se ele próprio continuava outro job e `BaseRef != "HEAD"`, a base é o `BaseRef`/`BaseCommit` dele; senão HEAD
    (ou o `baseRef` pedido). Continuar uma pergunta herda repo; comandos de um pedido de alteração vêm do pedido.
  - `JobRunner`: texto de continuação inclui a resposta anterior (até 4000 caracteres) quando o anterior é Question. Job
    Question: após o scheduler, apagar as branches das subtarefas (sucesso ou falha), sem integração, verificação, reparo nem
    escalada; sucesso grava `JobCompleted(false, completed, [], null, null)`.
  - `JobScheduler`: passa `Question` ao `SubtaskRunRequest`; nunca repara job Question. Conferir que sucesso com commit nulo
    é aceito.
  - Testes (FakeWorker/ScriptedWorker, sem chamadas pagas): pergunta responde sem branches e sem verificação; falha de
    pergunta não repara nem escala; continuação de pergunta (pergunta→alteração e alteração→pergunta); PlanOnly rejeitado.
    Os testes ponta a ponta dependem do comportamento de T2 descrito acima.
- Arquivos: src/Capataz.Core/Jobs/JobService.cs, src/Capataz.Core/Jobs/JobRunner.cs, src/Capataz.Core/Jobs/JobScheduler.cs,
  tests/Capataz.Tests/QuestionJobTests.cs (novo)
- Depende de: T1
- Pronto quando: testes de QuestionJobTests passam com T2 pronto; testes antigos seguem verdes.
- modelo: sonnet | esforço: high

## T4
- O que: Web UI (textos em pt-BR).
  - Alternador "pergunta" no composer: automático por `looksLikeQuestion(texto)` (termina em "?" ou começa com como, por que,
    qual, quais, o que, onde, quando, quem, explique, analise, verifique, investigue, liste; e não contém implemente, corrija,
    adicione, crie, remova, altere, ajuste, refatore; sem diferenciar acento/caixa). O clique fixa a escolha até o envio.
    `/pergunta` liga. Ligado: envia `question: true` (sem `skipPlan`/comandos) e o alternador de plano fica desabilitado.
  - `canContinue`: também quando `completed && question`.
  - Estados: "respondido" (ok) para pergunta concluída; "entregue com aviso" (warn) quando `warning`.
  - `Job.tsx`: pergunta mostra a resposta (`answer`, texto com quebras preservadas, rolável, botão Copiar), sem etapas de
    integração/testes e sem merge/descartar; falha mostra motivo e a resposta parcial. Job com `warning` mostra a faixa
    "O worker atingiu o limite de passos; o trabalho feito foi entregue. Revise o diff." mantendo diff/merge.
- Arquivos: src/Capataz.Web/src/{types.ts,derive.ts,store.ts,fmt.ts,Composer.tsx,Pane.tsx,Job.tsx,styles.css}
  (wwwroot é gerado pelo `npm run build` na verificação da onda)
- Depende de: T1
- Pronto quando: `npm run typecheck` passa.
- modelo: sonnet | esforço: medium

## T5
- O que: CLI. `/pergunta [texto]` na sessão interativa (sem texto, vale para o próximo pedido); flag `--question` no `run`
  (incompatível com `--plan-only`). Saída de pergunta imprime a resposta; sessão continua a partir de pergunta concluída;
  `warning` é avisado no resultado e na lista/status. Ajuda atualizada. Testes na sessão interativa.
- Arquivos: src/Capataz.Cli/{CliArgs.cs,CliRunner.cs,InteractiveSession.cs,Reports.cs},
  tests/Capataz.Tests/InteractiveSessionTests.cs, tests/Capataz.Tests/CliArgsTests.cs
- Depende de: T1
- Pronto quando: testes de sessão cobrem `/pergunta` e a continuação.
- modelo: sonnet | esforço: medium

## T6
- O que: README: modo pergunta (Web, CLI, API `question`/`answer`, limites: somente leitura, sem testes/escalada, só enxerga
  o que está commitado), limite padrão 80 e entrega com aviso.
- Arquivos: README.md
- Depende de: T2, T3, T4, T5
- Pronto quando: textos batem com rotas e comandos reais.
- modelo: sonnet | esforço: low

## Depois das ondas (sessão principal)
Teste real: servidor temporário em porta livre, uma pergunta no pf-motion com DSH (custo de centavos), conferindo que
`--permission-mode read-only` responde sem travar. Reiniciar o servidor da 5317 só se o dono pedir.

## Bloqueios
(vazio)

## Resultado
Status: concluído
Turnos: 14 de 25
Correções por onda: Onda 0: 0, Onda 1: 1, Onda 2: 1
Tarefas que precisaram de correção: T2 (sonnet/high): teste antigo de limite de passos fora da lista de arquivos, desatualizado pelo novo comportamento; T5 (sonnet/medium): CLI enviava `workers` do .capataz.json em perguntas (corrigido em CliConfig.cs, CliRunner.cs, InteractiveSession.cs, README.md)
Tarefas bloqueadas: nenhuma
Verificação final: build 0 erros; 400 testes ok, 0 falhas, 3 ignorados (pagos); build da Web ok. Uma execução anterior da suíte travou (>10 min, teste não identificado) e não se repetiu em duas execuções com --blame-hang.
Teste real (servidor temporário, porta 5399, dados isolados): pergunta no pf-motion concluída em 36 s, US$ 0,0031, resposta na tela, repo e branches inalterados. Servidor da 5317 não reiniciado.
