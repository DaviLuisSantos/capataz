# Plano: Web UI em conversa e CLI interativa
Execução: carregue a skill plano-paralelo e siga as Fases 2 e 3.
Slug: ui-conversa | Criado: 2026-11-24 | Limite de turnos: 25
Verificação final: `dotnet build Capataz.sln && dotnet test Capataz.sln && node --check src/Capataz.Server/wwwroot/app.js`
Sujos antes: ?? reports/, ?? research_notes/

Contexto: o dono escolheu (24/11) Web UI estilo conversa (claude.ai/ChatGPT/dsh: pedidos como fios, cartões ao vivo,
composer embaixo com comandos `/`, mensagem nova no fio = continuação) e CLI com modo interativo (como Claude Code / `dsh tui`).
Referências do dsh (pacotes da UI): chat, conversation, action-cards, deliverables, approval, commands, shortcuts, jobs, goal.

## Contratos
Campos novos opcionais no fim de records posicionais.
- `src/Capataz.Core/Events/JobEvents.cs`: `JobCreated(..., string? PriorFailure = null, string? ContinuesFrom = null)`.
- `src/Capataz.Core/Jobs/JobModels.cs`: `CreateJobRequest(..., bool? EscalateOnFailure = null, string? ContinuesFrom = null)`.
  Com `ContinuesFrom`, `RepoPath` é opcional (vem do job anterior).
- `src/Capataz.Core/Jobs/JobState.cs`: `string? ContinuesFrom` (do `JobCreated`).
- `src/Capataz.Core/Api/ApiModels.cs`: `JobSummary(..., string? EscalatedTo = null, string? ContinuesFrom = null, string? IntegrationBranch = null)`;
  novo `public sealed record MergeResponse(string Status, string? Branch, string? Commit, string? Message);`
  e `public static class MergeStatuses { Merged="merged", NotFound="not_found", NotFinished="not_finished", NoIntegration="no_integration",
  Dirty="dirty", Detached="detached", Conflict="conflict" }` (constantes `public const string`).
- API (T2 implementa, T3/T4 consomem):
  - `POST /jobs` aceita `continuesFrom` (id de job `completed` com branch de integração; senão `400` com `errors.continuesFrom`).
    O job novo parte do commit de integração do anterior (`baseRef` = branch de integração, `baseCommit` = `IntegrationCommit`),
    herda repo, comandos e workers quando não vierem no pedido. `job.Prompt` guarda só o texto do usuário.
  - `POST /jobs/{id}/merge` → `200 MergeResponse` (`merged`) | `404` (`not_found`) | `409 MergeResponse` nos demais status.
    Regras: repo numa branch (não detached), árvore limpa (ignora não rastreados), `git merge --no-ff <integração>` no repo do
    usuário; conflito → `git merge --abort` e `conflict`. É o único ponto que toca a branch do usuário, e só por pedido explícito.
- `src/Capataz.Core/Jobs/JobMerger.cs` (T2): `public sealed class JobMerger(JobService jobs, GitClient git)`
  com `public Task<MergeResponse> MergeAsync(string jobId, CancellationToken ct)`.

## Ondas
- [x] Onda 0: T1 ✓ | verificação: `dotnet build Capataz.sln` | correções: 0
- [x] Onda 1: T2 ✓, T3 ✓, T4 ✓ | verificação: `dotnet build Capataz.sln && dotnet test Capataz.sln && node --check src/Capataz.Server/wwwroot/app.js` | correções: 2
- [x] Onda 2: T5 ✓ | verificação: `dotnet build Capataz.sln && dotnet test Capataz.sln && node --check src/Capataz.Server/wwwroot/app.js` | correções: 0

## T1
- O que: criar os Contratos em código (campos, `ContinuesFrom` no fold do `JobState`, `MergeResponse`, `MergeStatuses`);
  `JobEndpoints` preenche `ContinuesFrom` e `IntegrationBranch` no `JobSummary`. Sem lógica nova.
- Arquivos: src/Capataz.Core/Events/JobEvents.cs, src/Capataz.Core/Jobs/JobModels.cs, src/Capataz.Core/Jobs/JobState.cs,
  src/Capataz.Core/Api/ApiModels.cs, src/Capataz.Server/JobEndpoints.cs
- Depende de: —
- Pronto quando: `dotnet build Capataz.sln` passa.
- modelo: sonnet | esforço: low

## T2
- O que: backend da continuação e do merge.
  - `JobService.CreateAsync`: com `ContinuesFrom`, carrega o job anterior (deve estar `Completed` e ter `IntegrationBranch`/
    `IntegrationCommit`, senão erro de validação `continuesFrom`), usa o repo dele, base = integração, herda test/build/workers
    quando ausentes, grava `ContinuesFrom` no `JobCreated`.
  - `JobRunner`: quando `job.ContinuesFrom` existe, o texto entregue ao lead (`LeadRequest.Prompt`) e à subtarefa sintética do
    skip-plan ganha um parágrafo "This continues an earlier request that is already applied on this base: <prompt anterior>".
  - `JobMerger` (Contratos) + endpoint `POST /jobs/{id}/merge` em `JobEndpoints` + registro em DI.
  - Testes: continuação parte do commit de integração e herda comandos; continuação de job não concluído dá 400; merge em repo
    limpo cria commit de merge na branch atual; árvore suja → `dirty` sem tocar nada; conflito → `conflict` e repo limpo depois.
- Arquivos: src/Capataz.Core/Jobs/JobService.cs, src/Capataz.Core/Jobs/JobRunner.cs, src/Capataz.Core/Jobs/JobMerger.cs (novo),
  src/Capataz.Server/JobEndpoints.cs, src/Capataz.Server/ServiceCollectionExtensions.cs, tests/Capataz.Tests/ContinuationAndMergeTests.cs (novo)
- Depende de: T1
- Pronto quando: testes novos passam e a suíte existente continua verde.
- modelo: sonnet | esforço: high

## T3
- O que: reescrever a Web UI no estilo conversa (JS puro, sem CDN, mesmo tema escuro/âmbar e tokens de `app.css`).
  - Lateral: "+ Novo pedido" (Ctrl+K), projeto atual (pasta, recentes, linha de comandos detectados editável como hoje),
    fios agrupados em Hoje / Ontem / Anteriores. Um fio = job raiz + continuações (`continuesFrom`), título = 1º pedido,
    status do último job (aprovado, sem verificação, falhou, rodando, replanejado).
  - Fio (área central): para cada job da cadeia, bolha do usuário com o pedido e, abaixo, cartões ao vivo via SSE
    (`/jobs/{id}/events`): Plano (n subtarefas, atomic, modelo do lead, custo; expande para a lista) ou "sem plano";
    um cartão por subtarefa (worker, estado, reparo/escalonamento); Integração e Testes; cartão final:
    entregue (arquivos, tempo, custo; botões Ver diff, Merge, Descartar), concluído sem verificação (aviso âmbar),
    falhou (motivo, últimas linhas da saída), replanejado (link para o job novo). Diff abre num painel com lista de arquivos e
    hunks coloridos (`GET /jobs/{id}/diff`). Merge chama `POST /jobs/{id}/merge` e mostra o status (merged/dirty/conflict/...).
  - Composer fixo embaixo: textarea que cresce, Enter envia, Shift+Enter quebra linha; chip da pasta; alternância "Planejar"
    (desligado = `skipPlan: true, escalateOnFailure: true`; ligado = `skipPlan: false`); menu de comandos ao digitar `/`
    (/planejar, /sem-plano, /diff, /merge, /descartar, /cancelar, /novo). Num fio cujo último job está `completed` com
    integração, enviar cria continuação (`continuesFrom` = último job); com job rodando, só /cancelar.
  - Cabeçalho: estado do servidor e orçamento (como hoje). Responsivo de 390 a 1400 px. Acessível (rótulos, foco, aria-live
    nos cartões).
- Arquivos: src/Capataz.Server/wwwroot/index.html, src/Capataz.Server/wwwroot/app.css, src/Capataz.Server/wwwroot/app.js
- Depende de: T1 (consome a API dos Contratos)
- Pronto quando: `node --check app.js` passa; todas as rotas usadas existem no README ou nos Contratos; nenhuma dependência externa.
- modelo: sonnet | esforço: high

## T4
- O que: modo interativo da CLI.
  - `capataz` sem argumentos (ou `capataz chat`) abre a sessão no diretório atual: cabeçalho (repo, comandos de `.capataz.json`
    ou detectados), prompt `> `. Texto vira job (`SkipPlan` null; `/planejar` força plano no próximo); se o último job da sessão
    terminou `completed` com integração, o próximo é continuação (`continuesFrom`) até `/novo`.
  - Renderização ao vivo: com console interativo, uma linha de status com spinner e custo que se reescreve, e linhas
    permanentes por marco (plano pronto, subtarefa ok/falhou, integração, testes, entregue/falhou/replanejado → segue o job novo).
    Sem console (stdin/stdout redirecionados), só as linhas permanentes. Reaproveitar `EventRenderer`.
  - Comandos: /ajuda /status [id] /diff [id] /merge [id] /descartar [id] /cancelar /novo /planejar /jobs /stats /budget /sair.
    Ctrl+C durante um job para de acompanhar (o job segue) e volta ao prompt; Ctrl+C duas vezes no prompt sai.
  - `CapatazClient`: `MergeAsync`, `DiscardAsync`, criação com `continuesFrom`. Subcomandos atuais inalterados.
  - Testes: sessão com stdin redirecionado e handler HTTP falso (padrão de `CliRunExitCodeTests`): pedido cria job, segundo
    pedido vira continuação, /novo reinicia, /merge chama a rota, comando desconhecido mostra ajuda.
- Arquivos: src/Capataz.Cli/CliArgs.cs, src/Capataz.Cli/CliRunner.cs, src/Capataz.Cli/CapatazClient.cs,
  src/Capataz.Cli/InteractiveSession.cs (novo), src/Capataz.Cli/LiveRenderer.cs (novo), src/Capataz.Server/Program.cs (incluído na Onda 1: sem argumentos num terminal abre a sessão), tests/Capataz.Tests/InteractiveSessionTests.cs (novo)
- Depende de: T1
- Pronto quando: testes novos passam; `capataz help` lista o modo interativo.
- modelo: sonnet | esforço: high

## T5
- O que: documentação e capturas. README (Web UI em conversa, continuação, merge pela UI e suas regras, modo interativo da CLI
  e comandos `/`; `capataz` sem argumentos num terminal abre a sessão, então rodar o servidor pelo código passa a ser `dotnet run --project src/Capataz.Server -c Release -- serve`), docs/PLANO.md (seção C), docs/M3-ui-acceptance.md (seção nova) e capturas com Edge headless
  (`msedge --headless=new --screenshot`) em docs/ui/ (tela vazia e um fio, usando o servidor publicado se estiver no ar).
- Arquivos: README.md, docs/PLANO.md, docs/M3-ui-acceptance.md, docs/ui/conversa-*.png (novos)
- Depende de: T2, T3, T4
- Pronto quando: textos batem com rotas e comandos reais; capturas salvas ou ausência explicada no M3-ui-acceptance.
- modelo: sonnet | esforço: low

## Bloqueios
(vazio)

## Resultado
Status: concluído
Turnos: 9 de 25
Correções por onda: Onda 0: 0, Onda 1: 2, Onda 2: 0
Tarefas que precisaram de correção: T2 (sonnet/high): string interpolada com quebra de linha literal no JobRunner; teste de conflito sensível a CRLF | T4 (sonnet/high): Program.cs fora da lista impedia "capataz" sem argumentos de abrir a sessão (incluído no escopo)
Tarefas bloqueadas: nenhuma
Verificação final: build ok; 364 testes passaram, 3 pulados (reais); node --check app.js ok.
