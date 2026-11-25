# Plano: modo pergunta mais rápido sem perder qualidade
Execução: carregue a skill plano-paralelo e siga as Fases 2 e 3.
Slug: pergunta-rapida | Criado: 2026-11-25 | Limite de turnos: 25
Verificação final: `dotnet build Capataz.sln && dotnet test Capataz.sln --blame-hang-timeout 90s --blame-hang-dump-type none && (cd src/Capataz.Web && npm run build) && dotnet build Capataz.sln`
Sujos antes: nenhum (o modo pergunta é commitado antes da Onda 0, a pedido do dono; sem push)

## Contexto
A pergunta "Verifique as pendencias do sistema" no pf-motion levou 4 min 18 s. Medição do log: ~20 s criando worktree
(1,37 GB, git-lfs), ~55 s em 32 chamadas `pwsh` (~1,7 s cada), ~175 s de modelo em 34 passos para 49 chamadas
(1,4 por passo). Objetivo: 2 a 2,5 min, com a mesma resposta. Não limitar passos, não pedir resposta curta, não
reduzir o raciocínio.

## Contratos
Campos novos opcionais, no FIM dos records/assinaturas.
- `Jobs/ISubtaskRunner.cs`: `SubtaskRunRequest(..., int TimeoutSeconds, bool Question = false, string? RepoMap = null)`.
- `CapatazOptions.cs`: `CapatazOptions.ReuseQuestionWorktree = true`; `DataPaths.QuestionWorktree(string repoPath)` =
  `Root/qworktrees/<12 primeiros hex do SHA-1 do caminho real do repo em minúsculas>`.
- `Events/TaskEvent.cs`: `EventTypes.WorkerActivity = "worker.activity"` (transitório, nunca gravado no store).
- `Workers/WorkerActivity.cs` (novo): `public sealed record WorkerActivity(int? Step, string Tool, string? Target, string? Scope, string? Description);`
  JSON do transitório (camelCase): `{"step":12,"tool":"read","target":"scripts/status.ts","scope":null,"description":null}`.
  Target = `input.file_path` ?? `input.pattern` ?? primeira linha de `input.command` (até 120 caracteres); Scope = `input.path`;
  Description = `input.description`. Step = último `status`/`step_start` visto.
- `Jobs/JobScheduler.cs`: `RunAsync(string jobId, Plan plan, JobCreated job, int timeoutSeconds, CancellationToken ct,
  IReadOnlyCollection<string>? alreadySucceeded = null, string? repoMap = null)`; repassa `repoMap` ao `SubtaskRunRequest`.

## Ondas
- [x] Onda 0: T1 ✓ | verificação: `dotnet build Capataz.sln` | correções: 0
- [x] Onda 1: T2 ✓, T3 ✓, T4 ✓, T5 ✓ | verificação: verificação final | correções: 0
- [x] Onda 2: T6 ✓ | verificação: verificação final | correções: 0

## T1
- O que: criar os Contratos em código (record, constante, opção, `DataPaths.QuestionWorktree`, parâmetro de
  `SubtaskRunRequest`, assinatura nova de `JobScheduler.RunAsync` repassando `repoMap`). Sem outra lógica.
- Arquivos: src/Capataz.Core/Jobs/ISubtaskRunner.cs, src/Capataz.Core/CapatazOptions.cs, src/Capataz.Core/Events/TaskEvent.cs,
  src/Capataz.Core/Workers/WorkerActivity.cs (novo), src/Capataz.Core/Jobs/JobScheduler.cs
- Depende de: nada
- Pronto quando: `dotnet build Capataz.sln` passa.
- modelo: sonnet | esforço: low

## T2
- O que: worktree reaproveitada e publicação de atividade.
  - `Git/SharedWorktreePool.cs` (novo): um semáforo por repo (caminho normalizado). `TryAcquireAsync(repo, commit, ct)`
    devolve lease `IAsyncDisposable` com `Path`, ou null se ocupado (sem esperar). Ao adquirir: se `QuestionWorktree(repo)`
    não é worktree válida, apagar a pasta, `git worktree prune` e `CreateDetachedWorktreeAsync`; senão
    `checkout --detach --force <commit>` + `clean -fdx`. Falha no reset: recriar uma vez. Dispose só libera o semáforo.
  - `TaskOrchestrator`: se `ReuseQuestionWorktree`, `IsReadOnly(state.Prompt)`, sem `MergeBranches` e lease obtido, rodar na
    worktree compartilhada (sem criar branch, sem removê-la no fim); senão, fluxo atual (fallback quando ocupada).
    `WorktreeCreated` grava o caminho realmente usado. Pool entra como parâmetro opcional no FIM do construtor.
  - `WorkerActivityParser` (em WorkerActivity.cs é de T1; criar `Workers/WorkerActivityParser.cs`): `WorkerActivity? Feed(string line)`
    para linhas NDJSON do dsh (ignora o que não é `tool_call`; `status` step_start só atualiza o passo; JSON inválido → null).
    No callback do worker, cada atividade vira `hub.Publish(StreamEvent.Transient(..., EventTypes.WorkerActivity, ...))`
    com jobId/subtaskId, ao lado do `worker.output` atual.
  - DI: registrar o pool. `CoreHarness` passa o pool (ligado por padrão, como em produção).
  - Testes: reuso (2ª pergunta no mesmo repo não cria nova worktree e vê o commit novo), reset apaga arquivo criado e
    restaura arquivo alterado, ocupado → fallback, worktree corrompida → recriada, parser (fixture `Fixtures/dsh-sample.jsonl`).
- Arquivos: src/Capataz.Core/Git/SharedWorktreePool.cs (novo), src/Capataz.Core/Orchestration/TaskOrchestrator.cs,
  src/Capataz.Core/Workers/WorkerActivityParser.cs (novo), src/Capataz.Server/ServiceCollectionExtensions.cs,
  tests/Capataz.Tests/Support/CoreHarness.cs, tests/Capataz.Tests/SharedWorktreeTests.cs (novo),
  tests/Capataz.Tests/WorkerActivityParserTests.cs (novo)
- Depende de: T1
- Pronto quando: testes novos cobrem reuso, reset, fallback, recriação e parser.
- modelo: sonnet | esforço: high

## T3
- O que: prompt e mapa.
  - `SubtaskPrompt.BuildQuestion`: depois do formato de resposta e ANTES de `WorkerPrompts.ReadOnly` (continua sufixo),
    seção "## How to work": ler e buscar com as ferramentas de arquivo do agente (read, grep, glob), shell só para o que elas
    não fazem (histórico do git, contas sobre muitos arquivos); chamar ferramentas independentes juntas no mesmo passo
    (ex.: ler vários arquivos de uma vez); partir do mapa e não listar pastas que ele já mostra. Com `request.RepoMap`,
    seção "## Repository map" com o mapa. Nada que limite profundidade ou tamanho da resposta.
  - `JobRunner`: job Question com `Lead.RepoMap` ligado gera `RepoMap.BuildAsync(_git, job.RepoPath, job.BaseCommit,
    Lead.RepoMapMaxChars, ct)` e passa como `repoMap` ao `scheduler.RunAsync`. `DeleteSubtaskBranchesAsync` pula branch
    inexistente (`BranchExistsAsync`), sem warning.
  - Testes: prompt com e sem mapa, instruções presentes, `ReadOnly` segue sufixo; job de pergunta recebe o mapa no prompt
    do `task.created`; sem warning de branch quando a worktree compartilhada foi usada.
- Arquivos: src/Capataz.Core/Jobs/SubtaskPrompt.cs, src/Capataz.Core/Jobs/JobRunner.cs, tests/Capataz.Tests/QuestionPromptTests.cs (novo)
- Depende de: T1
- Pronto quando: testes de QuestionPromptTests passam; testes antigos seguem verdes.
- modelo: sonnet | esforço: medium

## T4
- O que: progresso na Web (pt-BR). `store.ts`: incluir `worker.activity` em `TYPES`; guardar a última atividade por
  subtarefa do job (só ao vivo; some quando a subtarefa sai de running). `fmt.ts`: `activityText(a)` → read "lendo X",
  grep "buscando "P" em S", glob "listando P", pwsh/bash/shell → description ?? "executando comando", outros → nome da
  ferramenta; prefixo "passo N · ". `Job.tsx`: linha discreta sob o título da subtarefa running, também na visão de
  pergunta enquanto não há resposta. Estilo em `styles.css` (uma linha, reticências).
- Arquivos: src/Capataz.Web/src/{store.ts,types.ts,fmt.ts,Job.tsx,styles.css}, src/Capataz.Server/wwwroot/{app.js,app.css} (saída do build)
- Depende de: T1
- Pronto quando: `npm run typecheck` passa.
- modelo: sonnet | esforço: medium

## T5
- O que: progresso na CLI. `LiveRenderer`: frame `worker.activity` atualiza a linha de status com o mesmo texto da Web
  (sem acento, como o resto da CLI); `worker.output` continua ignorado. Teste novo do renderer.
- Arquivos: src/Capataz.Cli/LiveRenderer.cs, tests/Capataz.Tests/LiveRendererTests.cs (novo)
- Depende de: T1
- Pronto quando: teste cobre o texto de status a partir de um frame `worker.activity`.
- modelo: sonnet | esforço: low

## T6
- O que: README: worktree compartilhada das perguntas (`qworktrees`, `ReuseQuestionWorktree`, fallback quando ocupada),
  instruções do prompt e mapa, progresso ao vivo (Web/CLI, `worker.activity` transitório).
- Arquivos: README.md
- Depende de: T2, T3, T4, T5
- Pronto quando: textos batem com o código.
- modelo: sonnet | esforço: low

## Depois das ondas (sessão principal)
Recompilar Release e reiniciar o servidor da 5317 (autorizado nesta conversa: só se não houver job ativo). Repetir
"Verifique as pendencias do sistema" no pf-motion duas vezes (~US$ 0,08): comparar tempo, nº de passos, chamadas
pwsh x nativas e cobertura da resposta com a execução de referência (4 min 18 s, 34 passos, 32 pwsh). A 2ª execução
mede o reuso da worktree. Conferir que pf-motion segue sem alteração.

## Bloqueios
(vazio)

## Resultado
Status: concluído
Turnos: 8 de 25
Correções por onda: Onda 0: 0, Onda 1: 0, Onda 2: 0
Tarefas que precisaram de correção: nenhuma
Tarefas bloqueadas: nenhuma
Verificação final: build sem erros; testes 432 passaram, 0 falharam, 3 pulados (aceitação com workers reais); build da Web OK.

Medição no pf-motion (HEAD a028b97, servidor Release reiniciado sem job ativo):

| Execução | Tempo | Passos | Chamadas | pwsh | Custo (US$) |
|---|---|---|---|---|---|
| Referência | 4 min 18 s | 34 | 49 | 32 | 0,038 |
| 1ª (cria a worktree) | 2 min 50 s | 20 | 45 | 7 | 0,023 |
| 2ª (reusa) | 1 min 58 s | 18 | 53 | 6 | 0,021 |

pf-motion: HEAD e `git status` inalterados, nenhuma branch `capataz/*` nova; ficou registrada a worktree compartilhada
`qworktrees/f5696949b7df` (esperado). Cobertura comparada só por tópicos, sem conferir os fatos das respostas.
Não testado: progresso ao vivo no navegador e na CLI real (só testes e typecheck).
Observação: o estado da task ainda informa um nome de `branch` que não é criado quando usa a worktree compartilhada.
