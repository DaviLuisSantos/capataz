# Plano: P1 do relatório "Orquestrador e roteador de IAs"
Execução: carregue a skill plano-paralelo e siga as Fases 2 e 3.
Slug: p1-orquestrador | Criado: 2026-12-09 | Limite de turnos: 30
Verificação final: `dotnet build Capataz.sln && dotnet test Capataz.sln`
Sujos antes: nenhum

Fonte: `reports/Orquestrador e roteador de IAs.md`, tabela final, linhas P1.
Decisões do usuário:
- Corrida: desempate em camadas. O juiz de outra família só entra no empate, com a ordem dos candidatos sorteada.
- Scout: opcional, desligado por padrão (`Capataz:Scout:Enabled`, `--scout`/`--no-scout`), com evento para medir com e sem.
- Arquivos sobrepostos entre subtarefas: continua a serialização por `dependsOn` que o PlanValidator já faz (sem a dependência, a segunda branch nasce da base e conflita na integração). Ela passa a valer também para pasta contra arquivo.
- Revisor de onda: opcional, desligado (`Capataz:WaveReview:Enabled`). O agendador não tem ondas com barreira, então "onda" é cada subtarefa concluída: ela é revisada antes de liberar as dependentes, e os achados bloqueantes vão para o reparo dela.

## Contratos
- `CapatazOptions.cs`:
  - `RaceOptions` ganha `double TieTolerance { get; set; } = 0.2;` (diffs cujo tamanho difere até 20% contam como empate) e `bool ReproPerCandidate { get; set; } = true;`.
  - `public sealed class ScoutOptions { bool Enabled = false; string? Worker = null; int TimeoutSeconds = 180; int MaxHandoffChars = 4000; }` em `CapatazOptions.Scout`. Com `Worker` nulo, usa o worker read-only mais barato da política.
  - `public sealed class WaveReviewOptions { bool Enabled = false; int MinSubtasks = 2; }` em `CapatazOptions.WaveReview`.
- `Jobs/RaceJudge.cs`:
  - `RaceCandidate` ganha os últimos parâmetros `bool ReproPassed = false, int AddedTests = 0, int ChangedFiles = 0`.
  - `RaceJudge.Rank` segue a ordem: TouchedTests perde; ReproPassed desc; AddedTests>0 desc; ChangedLines asc; ChangedFiles asc; Tier do Review; CostUsd; Order.
  - `public static IReadOnlyList<RaceCandidate> TopTie(IReadOnlyList<RaceCandidate> ranked, double tolerance)` devolve o grupo do topo empatado nas camadas 1-3: mesmo TouchedTests, ReproPassed e AddedTests>0, e ChangedLines dentro de `tolerance` do primeiro.
- `Jobs/RaceTieJudge.cs` (novo):
  - `public sealed record RaceTieEntry(string Id, string Worker, string Diff);`
  - `public sealed record RaceTieRequest(string RepoPath, string Prompt, IReadOnlyList<RaceTieEntry> Candidates, IReadOnlyList<string> ExcludedWorkers);` A ordem de `Candidates` já vem sorteada.
  - `public sealed record RaceTieVerdict(string WinnerId, string Judge, string Reason);`
  - `public interface IRaceTieJudge { Task<RaceTieVerdict?> PickAsync(RaceTieRequest request, CancellationToken ct); }` (null = não decidiu).
  - (T3) `public delegate ReadOnlyJsonRunner`; `RaceTieJudge` tem construtores `(IOptions<CapatazOptions>, ReadOnlyJsonRunner, ILogger?)` e `(IOptions<CapatazOptions>, DiffCritic, ILogger?)` — DI usa o segundo, com `DiffCritic` concreto. `DiffCritic.RunReadOnlyAsync(provider, repoPath, prompt, schema, ct)` (internal).
- (T6) MCP fica em `src/Capataz.Cli/McpServer.cs`. `JobService.ResolveScout(requested, enabledByDefault, race, question)` público estático. `CostByRole` ganha último `Scout = 0m`.
- `RaceArbiter`: o construtor ganha os últimos parâmetros opcionais `IRaceTieJudge? tieJudge = null, ReproChecker? repro = null, Random? random = null`. Novas constantes: `ReasonRankedByRepro = "ranked_by_repro"`, `ReasonRankedByTests = "ranked_by_tests"`, `ReasonRankedByJudge = "ranked_by_judge"`. `ReasonRankedByCritic` fica (planos antigos).
- `Jobs/Scout.cs` (novo):
  - `public sealed record ScoutHandoff(IReadOnlyList<string> Files, string? Repro, string Notes);`
  - `public interface IScout { Task<ScoutHandoff?> ScoutAsync(string jobId, JobCreated job, Subtask subtask, string? repoMap, CancellationToken ct); }`
  - `public static class ScoutHandoffFormat { public static string Render(ScoutHandoff h, int maxChars); public static ScoutHandoff? Parse(string output); }`
- `ISubtaskRunner.cs`: `SubtaskRunRequest` ganha o último parâmetro `string? Handoff = null` (texto já renderizado).
- `JobModels.cs`: `Subtask` ganha o último parâmetro `IReadOnlyList<string>? Decisions = null`. `CreateJobRequest` ganha o último `bool? Scout = null`.
- Eventos, em `Events/JobEvents.cs`:
  - `JobEventTypes.ScoutFinished = "scout.finished"` com `public sealed record ScoutFinished(string SubtaskId, string Worker, bool Ok, int Files, decimal CostUsd, long DurationMs, string? Reason);`
  - `JobEventTypes.WaveReviewed = "wave.reviewed"` com `public sealed record WaveReviewed(string SubtaskId, string? Critic, int Blocking, bool Repaired, string? Reason);`
  - `JobCreated` ganha o último `bool Scout = false`.
  - `RaceFinished` ganha o último `string? Layer = null` (camada que decidiu: `only`, `repro`, `tests`, `size`, `judge`).
- `WorktreeManager.DiffAsync(string repo, string from, string to, CancellationToken ct = default, IReadOnlyList<string>? paths = null)`: com `paths`, acrescenta `-- <paths>`.
- `JobScheduler`: o construtor ganha os últimos parâmetros opcionais `IScout? scout = null, IDiffCritic? waveCritic = null`.
- `PlanValidator`: `public static bool Overlaps(string a, string b)`. Depois de normalizar, os caminhos são iguais ou um é pasta (termina em `/`) prefixo do outro. Passa a ser usado no laço de sobreposição.

## Ondas
- [x] Onda 0: T1 ✓ | verificação: `dotnet build Capataz.sln` | correções: 0
- [x] Onda 1: T2 ✓, T3 ✓, T4 ✓, T5 ✓, T6 ✓ | verificação: `dotnet build Capataz.sln && dotnet test Capataz.sln --filter "FullyQualifiedName~Race|FullyQualifiedName~Scout|FullyQualifiedName~Plan|FullyQualifiedName~Prompt|FullyQualifiedName~Cli|FullyQualifiedName~DiffCritic|FullyQualifiedName~JobState"` | correções: 0
- [x] Onda 2: T7 ✓, T8 ✓ | verificação: `dotnet build Capataz.sln && dotnet test Capataz.sln --filter "FullyQualifiedName~Race|FullyQualifiedName~JobScheduler|FullyQualifiedName~WaveReview|FullyQualifiedName~Scout"` | correções: 1
- [x] Onda 3: T9 ✓ | verificação: `dotnet build Capataz.sln && dotnet test Capataz.sln` | correções: 0

## T1
- O que: cria todos os tipos, parâmetros e assinaturas da seção Contratos, com corpo mínimo que compila.
  - `RaceJudge.TopTie` devolve `[ranked[0]]`.
  - `ScoutHandoffFormat` lança `NotImplementedException`.
  - Implementa de verdade o `paths` de `DiffAsync` e `PlanValidator.Overlaps`, sem trocar o uso no laço; isso fica para a T5.
  - Os construtores novos só guardam os parâmetros.
- Arquivos: src/Capataz.Core/CapatazOptions.cs, src/Capataz.Core/Jobs/RaceJudge.cs, src/Capataz.Core/Jobs/RaceTieJudge.cs (novo), src/Capataz.Core/Jobs/RaceArbiter.cs, src/Capataz.Core/Jobs/Scout.cs (novo), src/Capataz.Core/Jobs/ISubtaskRunner.cs, src/Capataz.Core/Jobs/JobModels.cs, src/Capataz.Core/Events/JobEvents.cs, src/Capataz.Core/Git/WorktreeManager.cs, src/Capataz.Core/Jobs/JobScheduler.cs, src/Capataz.Core/Jobs/PlanValidator.cs
- Depende de: nada
- Pronto quando: a solução compila e a suíte atual continua compilando sem mudança de comportamento.
- modelo: sonnet | esforço: medium

## T2
- O que: `RaceJudge.Rank` na nova ordem e `TopTie` de verdade. Atualiza os testes antigos que dependiam do critic antes do tamanho.
- Arquivos: src/Capataz.Core/Jobs/RaceJudge.cs, tests/Capataz.Tests/RaceJudgeTests.cs
- Depende de: T1
- Pronto quando: há testes para cada camada (tocou teste perde; repro vence tamanho; testes adicionados vencem tamanho; menor diff; menos arquivos; review e custo só desempatam no fim) e para o `TopTie` com tolerância (dentro e fora de 20%, repro diferente quebra o empate).
- modelo: sonnet | esforço: medium

## T3
- O que: implementa `IRaceTieJudge` numa classe `RaceTieJudge` em `RaceTieJudge.cs`, reusando o runner read-only de `DiffCritic`.
  - Se precisar, extrai para um método `internal` em DiffCritic.cs só o necessário para escolher o worker e rodar o provedor read-only.
  - Escolhe um worker cuja família (`ModelFamilies`) difere da de todos os `ExcludedWorkers`. Sem esse worker, devolve null.
  - Prompt: o pedido mais os diffs rotulados A, B, C na ordem recebida. A resposta é JSON `{"winner":"A","reason":"..."}`, mapeada de volta ao Id.
  - Falha ou resposta inválida devolve null.
- Arquivos: src/Capataz.Core/Jobs/RaceTieJudge.cs, src/Capataz.Core/Jobs/DiffCritic.cs, tests/Capataz.Tests/RaceTieJudgeTests.cs (novo)
- Depende de: T1
- Pronto quando: os testes, com runner falso, cobrem: rótulo mapeado ao Id certo; família excluída nunca escolhida (null quando só sobram excluídas); JSON inválido dá null; o prompt mostra os candidatos na ordem recebida.
- modelo: sonnet | esforço: high

## T4
- O que: implementa `Scout : IScout` e `ScoutHandoffFormat`.
  - Roda um worker read-only, seguindo o padrão de `DirectAnswerer`: o marcador `WorkerPrompts.ReadOnly`, `AnswersInPlace` e a checagem de snapshot antes e depois. Se o repositório mudou, descarta o handoff.
  - Worker: `ScoutOptions.Worker`, ou o mais barato permitido que aceita read-only. O tempo limite é `TimeoutSeconds`.
  - O prompt pede só JSON `{"files":[...],"repro":"comando ou passos, ou null","notes":"..."}` com os arquivos relevantes para a subtarefa.
  - `Render` gera uma seção "Scout handoff" truncada em `MaxHandoffChars`. `Parse` tolera texto em volta do JSON.
  - Grava `ScoutFinished` (custo e duração) no stream do job, em sucesso e em falha. Uma falha nunca lança exceção: devolve null.
- Arquivos: src/Capataz.Core/Jobs/Scout.cs, tests/Capataz.Tests/ScoutTests.cs (novo)
- Depende de: T1
- Pronto quando: os testes, com worker falso, cobrem o handoff parseado e renderizado, o truncamento, o JSON com texto em volta, a falha que grava `ScoutFinished(Ok=false)` e devolve null, e o repositório alterado que descarta o handoff.
- modelo: sonnet | esforço: high

## T5
- O que: brief completo e regras de esforço.
  - `PlanSchema`: campo `decisions` (array de string) em `properties` e em `required`, nos dois modos.
  - `LeadPrompt`, no bloco fixo antes do cabeçalho dinâmico:
    - preencher `decisions` com as decisões já tomadas;
    - `files` é a lista fechada;
    - trabalho encadeado vai para uma subtarefa só;
    - paralelizar só em conjuntos de arquivos disjuntos;
    - regras de esforço: pedido pequeno, 1 subtarefa; médio, 2 a 3; grande, até 6; nunca dividir para paralelizar o que é sequencial.
  - `SubtaskPrompt.Build`, no prompt de escrita e não no de pergunta:
    - seção "Decisions already made", quando há;
    - "Edit ONLY these files; if another file is needed, stop and say which";
    - o comando de verificação (`BuildCommand`), quando há;
    - critério de término (= Acceptance);
    - o limite de tempo (`TimeoutSeconds`) em minutos;
    - pedido de relatório final de até 5 linhas: arquivos alterados e o que ficou pendente;
    - a seção `Handoff`, quando não nula.
  - Plano antigo, sem `decisions`, continua válido.
  - `PlanValidator`: o laço de sobreposição usa `Overlaps`.
- Arquivos: src/Capataz.Core/Jobs/PlanSchema.cs, src/Capataz.Core/Jobs/LeadPrompt.cs, src/Capataz.Core/Jobs/SubtaskPrompt.cs, src/Capataz.Core/Jobs/PlanValidator.cs, tests/Capataz.Tests/PromptOrderTests.cs, tests/Capataz.Tests/PlanValidatorTests.cs, tests/Capataz.Tests/BriefPromptTests.cs (novo)
- Depende de: T1
- Pronto quando:
  - os testes cobrem o schema (decisions em required nos dois modos), as regras novas no prefixo fixo (PromptOrderTests continua verde) e cada seção do brief presente ou ausente conforme o request;
  - o plano JSON sem `decisions` faz o parse;
  - a sobreposição pasta/arquivo adiciona dependência.
- modelo: sonnet | esforço: medium

## T6
- O que: leva a flag Scout da entrada até o estado.
  - CLI `--scout`/`--no-scout`, com help, e `CreateJobRequest.Scout`.
  - Campo `scout` no schema e na criação do MCP.
  - `JobService`: decide `Scout = request.Scout ?? options.Scout.Enabled`, falso quando `Race > 1` ou `Question`, e grava em `JobCreated.Scout`.
  - `JobState`: `Scout`; projeção de `ScoutFinished` (o custo entra no total do job e em `CostByRole["scout"]`, ou no equivalente existente) e de `WaveReviewed`.
  - `EventRenderer`/`LiveRenderer` mostram uma linha curta para `scout.finished`, `wave.reviewed` e a camada do `race.finished`.
- Arquivos: src/Capataz.Cli/CliArgs.cs, src/Capataz.Cli/CliRunner.cs, src/Capataz.Cli/EventRenderer.cs, src/Capataz.Cli/LiveRenderer.cs, src/Capataz.Cli/McpServer.cs, src/Capataz.Core/Jobs/JobService.cs, src/Capataz.Core/Jobs/JobState.cs, tests/Capataz.Tests/CliScoutArgsTests.cs (novo), tests/Capataz.Tests/ScoutProjectionTests.cs (novo)
- Depende de: T1
- Pronto quando: os testes cobrem o parse das flags, a decisão (padrão da opção, sobreposto pelo request, desligado em race e em pergunta) e a projeção do custo do scout.
- modelo: sonnet | esforço: medium

## T7
- O que: o seletor em camadas no `RaceArbiter`.
  - Em `CheckAsync`: conta os arquivos alterados a partir do `DiffNameStatusAsync` que já é chamado e conta os testes adicionados (status A em `isTest`).
  - Com `job.ReproTest`, `Race.ReproPerCandidate`, `repro` não nulo e 2 ou mais aprovados, roda `ReproChecker.CheckAsync` em cada candidato aprovado, em sequência (o worktree do repro tem nome fixo por job). `ReproPassed` = o desfecho que prova a correção.
  - Monta os `RaceCandidate`, chama `Rank` e depois `TopTie`. Com 2 ou mais empatados, `Race.UseCritic` e `tieJudge` não nulo:
    - embaralha o grupo com `random`;
    - chama `PickAsync` com `ExcludedWorkers` = os workers dos candidatos;
    - se veio veredito, esse candidato vence.
  - O critic por candidato (`ReviewAsync`) deixa de rodar antes do ranking.
  - Grava `Layer` e o motivo certo em `RaceFinished`.
- Arquivos: src/Capataz.Core/Jobs/RaceArbiter.cs, tests/Capataz.Tests/RaceArbiterTests.cs, tests/Capataz.Tests/RaceFlowTests.cs
- Depende de: T2, T3
- Pronto quando: os testes, com `Random` de semente fixa e juiz falso, cobrem: o repro decide; os testes decidem; o tamanho decide; o empate vai ao juiz com a ordem embaralhada e os workers excluídos; o juiz devolve null e vence o primeiro do ranking; o repro só roda com 2 ou mais aprovados.
- modelo: sonnet | esforço: high

## T8
- O que: scout e revisor de onda no `JobScheduler.StartAsync`.
  - Scout: depois da rota escolhida e antes de `RunReservedAsync`. Roda se `job.Scout`, sem race, sem `Question`, com `scout` não nulo e sem handoff ainda. Chama `ScoutAsync` uma vez por subtarefa e põe `Handoff = ScoutHandoffFormat.Render(h, options.Scout.MaxHandoffChars)` no request (o failover e o reparo reaproveitam).
  - Revisor de onda: quando o desfecho final é sucesso, com `WaveReview.Enabled`, `waveCritic` não nulo, `plan.Subtasks.Count >= MinSubtasks`, sem race e sem `Question`.
    - Faz `DiffAsync(repo, job.BaseCommit, branch, paths: subtask.Files)` (sem paths quando `Files` está vazio).
    - Monta `CriticRequest` com `Prompt` = título, descrição e acceptance da subtarefa (contexto limpo, sem o pedido inteiro) e `ExecutedWorker` = o worker da subtarefa.
    - Bloqueantes viram `RepairRequest(..., SubtaskId, RepairKind.CriticFeedback, ..., Branch = request.Branch, FailureOutputTail = achados "[severity] file: message", BaseCommit = job.BaseCommit)`. Reparo que falha deixa a subtarefa falhar com `NeedsHuman`.
    - Grava `WaveReviewed` sempre que revisa. Uma revisão que devolve null não bloqueia.
  - `RunAsync` precisa passar o `plan` (ou a contagem) para o `StartAsync`.
- Arquivos: src/Capataz.Core/Jobs/JobScheduler.cs, tests/Capataz.Tests/JobSchedulerScoutTests.cs (novo), tests/Capataz.Tests/WaveReviewTests.cs (novo)
- Depende de: T4, T5, T6
- Pronto quando: os testes, com runner, scout e critic falsos, cobrem: o handoff chega ao request; o scout desligado e o scout com race não rodam; o scout que falha não impede a subtarefa; o revisor sem bloqueante segue; o bloqueante chama o reparo com o SubtaskId e a branch da subtarefa; o reparo que falha reprova; o revisor desligado não roda; plano de 1 subtarefa não revisa.
- modelo: sonnet | esforço: high

## T9
- O que: integração.
  - Na DI (`ServiceCollectionExtensions.cs`): registrar `IRaceTieJudge` → `RaceTieJudge` e `IScout` → `Scout`; passar `tieJudge`, `ReproChecker` e `Random.Shared` ao `RaceArbiter`, e `IScout` e `IDiffCritic` ao `JobScheduler`. Onde o JobRunner instancia esses objetos, passar igual.
  - README: documentar as camadas do seletor, `Race:TieTolerance`/`ReproPerCandidate`, Scout (opções, flag, evento), WaveReview, o brief (`decisions`) e a sobreposição de pastas.
  - `docs/PLANO.md`: registrar o P1 entregue no backlog e atualizar a contagem de testes.
- Arquivos: src/Capataz.Server/ServiceCollectionExtensions.cs, src/Capataz.Core/Jobs/JobRunner.cs, README.md, docs/PLANO.md
- Depende de: T7, T8
- Pronto quando: a suíte inteira passa e o servidor sobe com as opções padrão.
- modelo: sonnet | esforço: medium

## Bloqueios
(vazio)

## Resultado
Status: concluído
Turnos: 11 de 30
Correções por onda: Onda 0: 0, Onda 1: 0, Onda 2: 1, Onda 3: 0
Tarefas que precisaram de correção: T7 (sonnet/high): teste de repro com candidato escrevendo a.test.txt enquanto o build exigia a.txt
Tarefas bloqueadas: nenhuma
Notas: verificações rodadas pelo PowerShell (no Git Bash, Ctrl+C ignorado é herdado e derruba ProcessInterruptTests, falha que já existia no HEAD). RaceArbiterTests.Without_a_winner_every_existing_branch_is_deleted (não alterado) falhou 1 vez sob carga na suíte completa e passou nas 4 seguintes: teste instável.
