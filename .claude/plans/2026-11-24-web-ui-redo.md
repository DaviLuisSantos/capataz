# Plano: refazer a Web UI do Capataz (fiel a docs/ui-reference.html)
Execução: carregue a skill plano-paralelo e siga as Fases 2 e 3.
Slug: web-ui-redo | Criado: 2026-11-24 | Limite de turnos: 25
Verificação final: `dotnet build D:\Desenvolvimento\capataz\Capataz.sln && dotnet test D:\Desenvolvimento\capataz\Capataz.sln`
Sujos antes: `?? docs/ui-reference.html` (o usuário copiou; deve ser commitado junto)

## Contratos
Convenção JSON: camelCase, enums como string camelCase, nulos omitidos (CapatazJson). Código em inglês, textos da tela em pt-BR. Sem chamadas pagas nos testes (FakeLead/FakeWorker).

**Core, jobs sem plano** (T1)
- `JobCreated` (src/Capataz.Core/Events/JobEvents.cs): novo último parâmetro `bool SkipPlan = false` (depois de ForceClaude).
- `CreateJobRequest` (Jobs/JobModels.cs): novo último parâmetro `bool? SkipPlan = null`. `JobService.CreateAsync` repassa; com SkipPlan, `testCommand` continua obrigatório.
- `JobState` (Jobs/JobState.cs): `bool SkipPlan { get; init; }` preenchido de JobCreated. `SubtaskState` ganha `IReadOnlyList<string> Files { get; init; } = []`, preenchido no `ChangesCommitted.Files`.
- `JobRunner.PlanAsync`: se `job.SkipPlan`, NÃO chama lead nem orçamento do Claude; monta `Plan` com UMA subtarefa `Subtask(Id:"main", Title: prompt em uma linha ≤80 chars, Description: job.Prompt, Files: [], DependsOn: [], Acceptance: "The request is done and the build and tests pass.", Worker: job.AllowedWorkers[0])`, grava `plan.created` com `Attempts: []` e `AddedDependencies: []` (sem plan.requested) e segue o fluxo normal (scheduler, reparo, integração, verificação).
- `JobService.CreateAsync`: com SkipPlan e `AllowedWorkers` vazio, `allowed` = `["dsh"]` (dsh é o worker padrão configurado); erro de validação existente se dsh não estiver registrado. Sem SkipPlan nada muda.
- `JobSummary` (Api/ApiModels.cs): três parâmetros opcionais NO FIM: `string? Reason = null, string? FailureKind = null, bool SkipPlan = false`.
- `WorktreeManager.DeleteBranchAsync(string repo, string branch, CancellationToken ct = default)`: `git branch -D`, não falha se a branch não existe.
- `JobService.DiscardAsync(string jobId, CancellationToken ct = default)` retorna `JobDiscardResult(JobDiscardStatus Status, IReadOnlyList<string> Deleted)`; `enum JobDiscardStatus { Ok, NotFound, NotFinished }`. Apaga `IntegrationBranch` e as branches `JobScheduler.BranchName(jobId, s.Id)` de cada subtarefa que existam. Nunca toca a branch do usuário.

**Core, projetos** (T2) — namespace `Capataz.Core.Projects`, pasta src/Capataz.Core/Projects/
- `ProjectInfo(string Path, string Name, bool IsRepo, string? TestCommand, string? BuildCommand, bool Configured)`; Path = raiz do repo se IsRepo, senão o caminho dado; Name = nome da pasta; Configured = há testCommand.
- `ProjectStore(DataPaths paths, WorktreeManager worktrees)` (singleton). Arquivo `<DataPaths.Root>/ui-state.json` (escrita atômica, tolerante a arquivo ausente/corrompido). Métodos:
  - `Task<FolderMemory> GetFoldersAsync()` → `FolderMemory(string? Last, IReadOnlyList<string> Recent)` (Recent máx 10, mais recente primeiro, sem duplicatas, Last = Recent[0]).
  - `Task RememberFolderAsync(string path)`.
  - `Task<ProjectInfo> GetProjectAsync(string path, CancellationToken ct)`: comandos vêm de `.capataz.json` (RepoConfig.Load) se tiver testCommand; senão do ui-state.json (por raiz do repo, chave case-insensitive); senão null.
  - `Task SaveCommandsAsync(string repoRoot, string? testCommand, string? buildCommand)`: grava SÓ no ui-state.json (não suja o repositório do usuário).
- `IFolderPicker { Task<FolderPickResult> PickAsync(string? initialPath, CancellationToken ct); }`; `enum FolderPickStatus { Picked, Cancelled, Unsupported }`; `record FolderPickResult(FolderPickStatus Status, string? Path, string? Message)`. `WindowsFolderPicker` (só Windows; abre FolderBrowserDialog via `powershell.exe -NoProfile -STA -Command`, lê o caminho do stdout, janela em primeiro plano) e `UnsupportedFolderPicker` (Message em pt-BR: "Este servidor não tem janela para escolher pasta. Digite o caminho."). `FolderPickers.Create()` escolhe por `OperatingSystem.IsWindows()`.

**Server** (T3) — HTTP
- `POST /jobs` aceita `skipPlan` (bool). `GET /jobs?repo=<caminho>&limit=` filtra por `RepoPath` igual (case-insensitive, normalizando `\`/`/` e barra final); `JobSummary` agora traz `reason`, `failureKind`, `skipPlan`.
- `POST /jobs/{id}/discard` → 200 `{ "deleted": ["branch", ...] }`; 404 job inexistente; 409 se não terminou.
- `GET /ui/folders` → `{ "last": string|null, "recent": string[] }`.
- `POST /ui/folders` body `{ "path": "..." }` → valida e devolve `ProjectInfo`; se `isRepo` registra como última/recente; se não é repo devolve 200 com `isRepo:false` (a tela mostra a mensagem).
- `GET /ui/project?path=` → `ProjectInfo` (não registra pasta).
- `PUT /ui/project` body `{ "path", "testCommand", "buildCommand" }` → `ProjectInfo`; 400 se path não é repo ou testCommand vazio.
- `POST /ui/pick-folder` body opcional `{ "initialPath" }` → 200 `{ "path": "..." }` | 204 se cancelou | 501 ProblemDetails com `detail` em pt-BR se `Unsupported` | 403 se a requisição não é local (`RemoteIpAddress` nulo ou não loopback). Ao escolher, registra a pasta como `POST /ui/folders`. `IFolderPicker` injetado por DI para os testes trocarem por um fake.
- Já existentes e usados pela tela: `GET /health` (`status, version, pid, workingSetBytes`), `GET /budget` (`month, moneySpentUsd, moneyLimitUsd, subscriptionEquivalentUsd, claudeCallsToday, claudeCallsPerDay, ...`), `GET /jobs/{id}` (JobState), `GET /jobs/{id}/events` (SSE; repete o histórico e fecha no evento terminal; cada frame: `event: <type>`, data `{jobId, taskId, subtaskId, id, seq, type, occurredAt, payload}`; frames sem `id` são saída ao vivo do worker), `GET /jobs/{id}/diff` (texto unified diff; 409 enquanto roda), `POST /jobs/{id}/cancel`.
- Tipos de evento de job: job.created, plan.requested, plan.created, plan.rejected, subtask.scheduled, subtask.skipped, integration.started, integration.merged, integration.conflict, job.verify.started, job.verify.finished, repair.started, repair.finished, escalation.started, budget.warning, budget.blocked, job.completed, job.failed, job.cancelled; de subtarefa: worker.started, worker.finished, changes.committed, verify.started, verify.finished, task.completed, task.failed, task.cancelled (confira os nomes exatos em Events/TaskEvent.cs e JobEvents.cs).

**CLI** (T4) — `Reports.WriteJobList` alinhado: coluna ID com largura 32 (id inteiro), STATUS 10, COST 9, TIME 8, CREATED 16, e pedido sem corte (sem Clip, uma linha).

**Tela** (T5) — arquivos src/Capataz.Server/wwwroot/{index.html,app.css,app.js}, JS puro, sem fontes/CDN. Reproduzir docs/ui-reference.html: mesmas cores, tipografia (Segoe UI / Cascadia Mono), espaçamentos, raios, textos em pt-BR, estrutura (cabeçalho, lista lateral "Pedidos · <projeto>", campo de pedido com botão de enviar, caixa "Planejar antes (usa o Claude)", botão de pasta, linha de comandos, job aberto com título, custo por papel, 4 etapas, cartões de subtarefas, caixa de entrega, abas Alterações/Atividade) e o responsivo (flex-wrap, mínimos de 44 px de toque, legível em 390 px).

## Ondas
- [x] Onda 1: T1 ✓, T2 ✓, T4 ✓, T5 ✓, T6 ✓ | verificação: `dotnet build D:\Desenvolvimento\capataz\Capataz.sln` e `dotnet test D:\Desenvolvimento\capataz\Capataz.sln --filter "FullyQualifiedName~SkipPlan|FullyQualifiedName~ProjectStore|FullyQualifiedName~JobList"` | correções: 2 (triviais: ProjectStore `??`, Reports OneLine)
- [x] Onda 2: T3 ✓ | verificação: `dotnet build D:\Desenvolvimento\capataz\Capataz.sln && dotnet test D:\Desenvolvimento\capataz\Capataz.sln` | correções: 0
- [x] Onda 3 (principal, manual): conferência visual no navegador, correções, docs/M3-ui-acceptance.md, README, nota do vault, commit e push | verificação: verificação final | correções: 0 (conferência visual manual pelo usuário; nota do vault bloqueada por permissão)

## T1
- O que: implementar o contrato "Core, jobs sem plano" (SkipPlan, plano sintético de 1 subtarefa, Files nas subtarefas, JobSummary estendido, DeleteBranchAsync, DiscardAsync). Testes novos em tests/Capataz.Tests/SkipPlanTests.cs usando o CoreHarness/CapatazFactory existentes: job sem plano tem 1 subtarefa, `FakeLead` NUNCA é chamado (zero eventos plan.requested), usa a verificação e o reparo (worker fake-fix/fake-stubborn já existentes em TestSupport.cs), termina com branch de integração; DiscardAsync apaga as branches e recusa job em andamento.
- Arquivos: src/Capataz.Core/Events/JobEvents.cs, src/Capataz.Core/Jobs/JobModels.cs, src/Capataz.Core/Jobs/JobState.cs, src/Capataz.Core/Jobs/JobRunner.cs, src/Capataz.Core/Jobs/JobService.cs, src/Capataz.Core/Api/ApiModels.cs, src/Capataz.Core/Git/WorktreeManager.cs, tests/Capataz.Tests/SkipPlanTests.cs (novo)
- Depende de: nada
- Pronto quando: build da solução passa e `dotnet test --filter FullyQualifiedName~SkipPlan` passa; testes antigos de job continuam passando.
- modelo: sonnet | esforço: high | skills: nenhuma

## T2
- O que: implementar o contrato "Core, projetos": ProjectStore, ProjectInfo, FolderMemory, IFolderPicker, WindowsFolderPicker, UnsupportedFolderPicker, FolderPickers. Testes em tests/Capataz.Tests/ProjectStoreTests.cs: última pasta e recentes (ordem, sem duplicata, limite 10), arquivo corrompido, comandos lidos de .capataz.json com prioridade, comandos salvos por projeto e lembrados, pasta que não é repo (IsRepo=false), UnsupportedFolderPicker devolve Unsupported com mensagem. Use repositórios git temporários como os testes existentes (TempDir em TestSupport.cs).
- Arquivos: src/Capataz.Core/Projects/ProjectStore.cs (novo), src/Capataz.Core/Projects/FolderPicker.cs (novo), tests/Capataz.Tests/ProjectStoreTests.cs (novo)
- Depende de: nada (usa DataPaths, WorktreeManager.GetRepositoryRootAsync e RepoConfig existentes)
- Pronto quando: build passa e `--filter FullyQualifiedName~ProjectStore` passa. O WindowsFolderPicker não é testado automaticamente.
- modelo: sonnet | esforço: high | skills: nenhuma

## T4
- O que: corrigir `capataz list` (ver contrato CLI). Teste em tests/Capataz.Tests/JobListReportTests.cs: com 2 jobs de ids de 32 caracteres e prompts longos, toda linha tem o prompt inteiro e a coluna STATUS começa na mesma posição em todas as linhas.
- Arquivos: src/Capataz.Cli/Reports.cs, tests/Capataz.Tests/JobListReportTests.cs (novo)
- Depende de: nada
- Pronto quando: `--filter FullyQualifiedName~JobList` passa e a solução compila.
- modelo: sonnet | esforço: low | skills: nenhuma

## T5
- O que: reescrever a Web UI (index.html, app.css, app.js) fiel a docs/ui-reference.html, consumindo os endpoints do contrato Server (a T3 os implementa na onda 2; escreva contra o contrato). Leia a referência inteira antes. Comportamento exigido:
  - Envio: textarea com foco ao abrir; Enter envia, Shift+Enter quebra linha; checkbox "Planejar antes (usa o Claude)" desmarcada → `POST /jobs {repoPath, prompt, testCommand, buildCommand, skipPlan: !checked}`; depois do envio limpa o campo, seleciona o novo job e abre o SSE. Desabilitar envio vazio; erro de validação do servidor aparece abaixo do campo em vermelho (#FF8A80).
  - Pasta: botão da pasta (ícone, nome, caminho, "· trocar") chama `POST /ui/pick-folder`; 501 → o botão vira campo de texto com o caminho e botão OK (usa `POST /ui/folders`); 204 → nada muda; ao abrir a página usa `GET /ui/folders` (`last`) e mostra a última; se `recent` tem mais de um, lista curta clicável abaixo do botão ("Recentes"). `isRepo:false` → mensagem "Esta pasta não é um repositório git." e envio bloqueado.
  - Comandos: linha "dotnet build · dotnet test" mostra os comandos do projeto. Se `configured` é false, no lugar da linha aparecem dois campos (teste obrigatório, build opcional) e botão "Salvar" → `PUT /ui/project`; depois some e não pergunta mais. O envio fica bloqueado até configurar.
  - Cabeçalho: `GET /health` (ponto verde "servidor no ar · N MB", vermelho "servidor fora do ar" se falhar), `GET /budget` ("Dinheiro real no mês · US$ x de y" + barra; sem limite → "sem limite"), "Claude hoje · N planos · US$ x em cota" (claudeCallsToday e subscriptionEquivalentUsd). Atualiza a cada 15 s e após cada job terminar. Valores em formato pt-BR (vírgula), US$ com 2 casas no cabeçalho e 4 no custo do job.
  - Lista lateral: `GET /jobs?repo=<pasta>&limit=50`, título "Pedidos · <nome da pasta>"; cada item: estado (aprovado/falhou · motivo curto/rodando/cancelado, nas cores da referência), hora local HH:mm, duração, custo; texto do pedido (cortado com CSS em 2 linhas); o aberto com borda #F0B352 e fundo #1B2029. Job que falhou mostra o motivo na linha (`reason`/`failureKind` do summary, traduzidos: needs_human → "precisa de você", budget_exceeded → "orçamento", resto o texto). Atualiza a lista a cada 5 s enquanto houver job rodando. Estado vazio da lista: "Nenhum pedido nesta pasta ainda."
  - Tela vazia (nenhum job selecionado): só o campo de pedido e uma dica curta "Escreva o pedido e aperte Enter.".
  - Job aberto: abre `EventSource('/jobs/{id}/events')`; mantém o JobState atualizado refazendo `GET /jobs/{id}` (com debounce de 300 ms) a cada evento durável, e acumula os eventos para a aba Atividade. Mostra: linha de estado (aprovado · testes passaram · duração / rodando · duração ao vivo / falhou / cancelado), título (o pedido), custo total com barra por papel (plano=lead, execução=workers, reparo=repair+escalation, cores #F0B352/#7AB0FF/#5DD39E, larguras proporcionais), as 4 etapas (Plano, Execução, Integração, Testes) com estados "aguardando/rodando/feito/falhou" derivados do estado e dos eventos; em job com `skipPlan` a etapa 1 mostra "sem plano" e "execução direta"; texto "Claude · N subtarefas" quando há plano; "N reparo(s)" a partir de repair.finished; integração "N branches unidas · sem conflito/conflito"; testes mostram o comando e "passaram/falharam/rodando".
  - Cartões de subtarefas (grade 2 colunas, 1 no celular): id em mono, estado (aprovada/rodando/falhou/ignorada), título, linha "worker · duração · N mil tokens · N arquivos".
  - Caixa de entrega (verde #14201A/#2B5A44) quando Completed com integrationBranch: texto, comando `suggestedMergeCommand` em mono, botão "Copiar comando" (navigator.clipboard com fallback; muda para "Copiado" por 2 s) e "Descartar" → `confirm()` em pt-BR ("Apagar as branches deste pedido? Isso não mexe na sua branch.") → `POST /jobs/{id}/discard`, depois recarrega e mostra "Branches descartadas.". Obs.: usar um diálogo próprio (div modal) em vez de `confirm()` para não travar automação de navegador.
  - Rodando: botão "Cancelar" (`POST /jobs/{id}/cancel`).
  - Falhou/cancelado: caixa vermelha (fundo #2A1618, borda #6B2A2F) com o motivo e o final de `lastTestOutput` (mono, rolável, máx ~12 linhas visíveis), visível sem clicar.
  - Abas: "Alterações · N arquivos" (lista de arquivos com +N/-N calculado do diff, clique seleciona; diff colorido do selecionado com as cores da referência: + fundo #12301F/#B9F0D2, - fundo #301416/#FFB4AB, @@ azul #7AB0FF; busca `GET /jobs/{id}/diff` só quando o job terminou; enquanto roda mostra "As alterações aparecem quando o pedido terminar.") e "Atividade" (linha do tempo legível em pt-BR a partir dos eventos acumulados, formato "HH:MM:SS  texto", como na referência; saída ao vivo do worker sem id é ignorada; sem JSON bruto).
  - Acessibilidade: roles de tab, aria-label como na referência, foco visível, alvos ≥ 44 px no celular. Segurança: nunca usar innerHTML com dados do servidor (textContent/createElement).
  - Responsivo: o layout da referência (flex-wrap) deve funcionar de 390 a 1360 px sem rolagem horizontal da página.
- Arquivos: src/Capataz.Server/wwwroot/index.html, src/Capataz.Server/wwwroot/app.css, src/Capataz.Server/wwwroot/app.js
- Depende de: nada em tempo de edição (contrato acima)
- Pronto quando: os três arquivos existem, `node --check app.js` passa (se node existir) e a solução compila (embutidos via EmbeddedResource). A conferência visual é da Onda 3.
- modelo: sonnet | esforço: high | skills: nenhuma (o desenho já está aprovado na referência)

## T6
- O que: semeador de dados de demonstração para a conferência visual, sem custo. Teste xunit em tests/Capataz.Tests/UiDemoSeeder.cs que só roda quando a variável de ambiente `CAPATAZ_UI_SEED` aponta para um diretório de dados (`DataPaths`) e `CAPATAZ_UI_REPO` aponta para um repositório git existente; caso contrário retorna sem fazer nada (passa). Usa `SqliteEventStore`/`IEventStore` real via o mesmo DI do servidor (veja CapatazFactory/CoreHarness em tests/Capataz.Tests/Support) apontando para esse diretório e acrescenta, no repositório `CAPATAZ_UI_REPO`: (a) job APROVADO com plano de 2 subtarefas (eventos plan.created, subtask.scheduled, worker.started/finished, changes.committed, task.completed, integration.merged, job.verify.*, job.completed) e uma branch de integração REAL `capataz/job-<últimos 8 do id>/integration` criada com `git` contendo 3 arquivos alterados (para o diff); (b) job que FALHOU (reason `needs_human`, `lastTestOutput` com ~10 linhas de saída de teste); (c) job APROVADO sem plano (`skipPlan: true`, 1 subtarefa "main"); (d) job RODANDO (job.created, plan.created, subtask.scheduled, worker.started, sem evento terminal) com ids UUIDv7 distintos. Os ids e as horas devem ser distintos e recentes. Imprime os ids em `CAPATAZ_UI_SEED/seeded.txt`. Nada de chamadas reais a worker ou Claude.
- Arquivos: tests/Capataz.Tests/UiDemoSeeder.cs (novo)
- Depende de: contrato de T1 (campo SkipPlan em JobCreated e Files em ChangesCommitted já existente; se T1 ainda não compilar, use argumentos nomeados e confira ao fim)
- Pronto quando: o teste compila e, sem as variáveis, passa; com elas, grava os 4 jobs (rodar uma vez para checar, com um diretório temporário e um repositório git temporário).
- modelo: sonnet | esforço: high | skills: nenhuma

## T3
- O que: integrar o servidor. (1) ServiceCollectionExtensions: registrar ProjectStore (singleton) e `IFolderPicker` (`FolderPickers.Create()`). (2) JobEndpoints: filtro `repo` no GET /jobs, campos novos do JobSummary, `POST /jobs/{id}/discard`. (3) Novo ProjectEndpoints.cs com GET/POST /ui/folders, GET/PUT /ui/project, POST /ui/pick-folder (local-only: `RemoteIpAddress` loopback), mapeado em Program.cs. Testes em tests/Capataz.Tests/UiEndpointsTests.cs usando CapatazFactory (troque IFolderPicker por fake via WithWebHostBuilder/ConfigureTestServices): pick-folder recusa requisição não local (403; no TestServer RemoteIpAddress é nulo → deve ser 403; para o caso local, injete um middleware de teste que define `Connection.RemoteIpAddress = IPAddress.Loopback`), devolve 501 com mensagem clara quando Unsupported, 204 ao cancelar, 200 com path ao escolher e registra a pasta; /ui/folders lembra última e recentes; PUT /ui/project grava e GET devolve `configured:true`; pasta que não é repo → `isRepo:false`; GET /jobs?repo filtra; POST /jobs com `skipPlan:true` responde 202 e o job tem 1 subtarefa e `skipPlan:true` e nenhum `plan.requested` (usar FakeLead que falha se chamado); POST discard 404/409/200; `GET /jobs` traz `reason` em job que falhou. Atualize o README (seção da Web UI, endpoints novos, jobs sem plano) em docs mínimos.
- Arquivos: src/Capataz.Server/ServiceCollectionExtensions.cs, src/Capataz.Server/JobEndpoints.cs, src/Capataz.Server/ProjectEndpoints.cs (novo), src/Capataz.Server/Program.cs, tests/Capataz.Tests/UiEndpointsTests.cs (novo), README.md
- Depende de: T1, T2
- Pronto quando: `dotnet build` e `dotnet test` da solução inteira passam.
- modelo: sonnet | esforço: high | skills: nenhuma

## Bloqueios
(vazio)

## Resultado
Status: concluído (com ressalvas: conferência visual feita pelo usuário, nota do vault não gravada)
Turnos: 10 de 25
Correções por onda: Onda 1: 2 (triviais), Onda 2: 0, Onda 3: 0
Tarefas que precisaram de correção: T2 (sonnet/high): `??` com dicionário e coleção; T4 (sonnet/low): caracteres de controle literais em char literal
Tarefas bloqueadas: nenhuma
