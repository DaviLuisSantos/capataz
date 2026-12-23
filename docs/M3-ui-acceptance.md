# M3 — Aceitação da nova Web UI

Data: 2026-11-24. Referência de desenho: `docs/ui-reference.html`.

## O que mudou
- Web UI reescrita (`src/Capataz.Server/wwwroot/{index.html,app.css,app.js}`), JS puro, sem CDN.
- Pedidos sem plano (`skipPlan`): uma subtarefa `main`, sem chamar o Claude; segue verificação, reparo e integração.
- Descarte de branches de um pedido: `POST /jobs/{id}/discard`.
- Projetos: `GET/POST /ui/folders`, `GET/PUT /ui/project`, `POST /ui/pick-folder` (só local), estado em `ui-state.json`.
- `GET /jobs?repo=` filtra por projeto; `JobSummary` traz `reason`, `failureKind`, `skipPlan`.
- `capataz list` alinhado, com id inteiro e pedido sem corte.

## Verificação automática
`dotnet build Capataz.sln && dotnet test Capataz.sln`: 0 erros; 270 aprovados, 3 ignorados (testes reais pagos), 0 falhas.
Testes novos: `SkipPlanTests`, `ProjectStoreTests`, `JobListReportTests`, `UiEndpointsTests`.

## Conferência visual
Não feita por automação: a extensão do Chrome não estava conectada. A conferência é manual, feita pelo usuário.

Dados de demonstração (sem custo): `tests/Capataz.Tests/UiDemoSeeder.cs`, ativado por `CAPATAZ_UI_SEED` (diretório de dados) e `CAPATAZ_UI_REPO` (repositório git). Cria 4 pedidos: aprovado com plano, falhou (`needs_human`), aprovado sem plano e rodando.
Suba o servidor primeiro (`Capataz__DataDirectory=<dir>`) e rode o semeador depois: reiniciar o servidor marca o pedido "rodando" como interrompido.

Checklist: cabeçalho e orçamento; lista lateral e estado vazio; pasta e recentes; comandos; etapas e custo por papel; cartões de subtarefas; caixa de entrega (copiar, descartar); caixa de falha; abas Alterações e Atividade; largura de 390 a 1360 px sem rolagem horizontal.

## Área de envio sem campos de comando (24/11/2026)

Prompt: `docs/prompts/web-ui-envio.md`.

- **Detecção** (`Capataz.Core/Projects/ProjectDetector.cs`): .NET (`.sln`, `.slnx` ou `.csproj`: `dotnet build` e
  `dotnet test`; com mais de uma solução, nomeia a primeira), Node (`npm run build` e `npm test` só se os scripts
  existirem; ignora o teste padrão do `npm init`), Python (`pytest`), Rust (`cargo build`, `cargo test`) e Go
  (`go build ./...`, `go test ./...`). Precedência: `.capataz.json`, depois o salvo para o projeto, depois a
  detecção, que é salva ao ser feita. `ProjectInfo.commandSource`: `config`, `saved`, `detected` ou `none`.
- **Tela:** só o texto, "Planejar antes" e a pasta. Os comandos aparecem como uma linha discreta; clicar nela abre a
  edição (Enter salva, Esc cancela). Sem nada detectado, a linha mostra "sem testes detectados" em amarelo e o envio
  continua liberado. `PUT /ui/project` aceita teste vazio ("este projeto não tem testes").
- **Job sem teste:** `testCommand` é opcional em `POST /jobs`. Sem ele, o job pula a verificação final e o reparo
  e termina `completed` com `unverified: true` (também em `JobSummary`). Tela: "concluído sem verificação" em
  amarelo na lista, no cabeçalho, na etapa de testes e na linha do tempo. CLI: `completed (unverified)` e aviso.
  Optei por um campo derivado em vez de um novo valor de `JobStatus`, para não mudar o que conta como terminal.
- **CLI:** sem `--test`/`--build` e sem `.capataz.json`, `capataz run` usa a detecção e diz o que detectou; nova
  opção `--skip-plan` (sem lead, uma subtarefa).

Verificação automática: 288 aprovados, 3 ignorados, 0 falhas. Testes novos: `ProjectDetectorTests`; ajustados os
três que exigiam `testCommand` (`UiEndpointsTests`, `SkipPlanTests`, `JobFlowTests`).

Conferência visual (Edge headless, servidor real, sem chamadas pagas):
- `docs/ui/envio-comandos-detectados.png`: Capataz, detectado `dotnet build · dotnet test`.
- `docs/ui/envio-sem-testes.png`: repositório sem nada reconhecível, "sem testes detectados".
Não capturados (exigem clique ou um job real): a edição dos comandos e um job "concluído sem verificação".

## Web UI em conversa, continuação, merge e CLI interativa (25/11)

- **Fio:** cada pedido é um fio (raiz, continuações por `continuesFrom` e jobs replanejados por `escalatedTo`) com
  cartões ao vivo: plano, subtarefas, integração, testes e entrega. `#/job/<id>` abre um fio.
- **Continuação:** mensagem nova num fio entregue envia `POST /jobs` com `continuesFrom`; `repoPath` é opcional e o
  job parte da branch de integração do anterior. `/novo` começa outro fio.
- **Merge:** botão "Merge" (com confirmação) ou `/merge` chamam `POST /jobs/{id}/merge`: `git merge --no-ff` na
  branch atual, só a pedido. Respostas: `200 merged`; `404 not_found`; `409` com `not_finished`, `no_integration`,
  `dirty`, `detached` ou `conflict` (merge abortado, repositório intacto).
- **Comandos `/` da Web UI:** `/planejar`, `/sem-plano`, `/diff`, `/merge`, `/descartar`, `/cancelar`, `/novo`.
- **CLI interativa:** `capataz` sem argumentos num terminal abre a sessão; comandos `/status`, `/diff`, `/merge`,
  `/descartar`, `/cancelar`, `/planejar`, `/novo`, `/jobs`, `/stats`, `/budget`, `/ajuda`, `/sair`.

Conferência visual (Edge headless contra o servidor publicado em 127.0.0.1:5317, sem criar jobs):
- `docs/ui/conversa-vazia.png`: tela inicial. Vista: barra lateral com projeto `capataz`, comandos
  `dotnet build · dotnet test`, "Nenhum pedido nesta pasta ainda", título "O que você quer que seja feito?", dica
  com os comandos `/` e o composer embaixo com o seletor da pasta e a chave "Planejar (usa o Claude)".
- `docs/ui/conversa-fio.png`: fio do job `01a21074...` (teste M4, job concluído). Vista: balão com o pedido, cartões
  Plano (1 subtarefa), subtarefa `web-unit-tests` aprovada, Integração "sem conflito", Testes "passaram" e Entregue
  em verde com a branch `capataz/job-d71f6353/integration` e os botões Ver diff, Merge e Descartar; composer com
  "Continue este fio". Observação: o job é de outra pasta que a do projeto atual, por isso a lista lateral mostra
  só esse fio selecionado via URL e o seletor continua em `capataz`.
Não capturados (exigem clique ou ação real): a lista de comandos `/` aberta, o diálogo de merge e o resultado do
merge (não foi feito merge em nenhum job existente para não alterar repositórios), e a sessão interativa da CLI
(terminal, coberta por `InteractiveSessionTests`).

## Capturas automatizadas das telas (04/12/2026, regeradas em 08/12 com a UI atual)

As telas que exigiam clique ou um job real agora saem de um procedimento repetível, sem custo (sem worker, sem Claude):

- `tests/Capataz.Tests/UiDemoSeeder.cs` semeia 6 pedidos, dois a mais que antes: concluído sem verificação (sem `testCommand`, vira `unverified`) e escalado (um pedido sem plano que falha e o Capataz reabre com o lead, `EscalatedFrom`/`job.escalated`). Os ids vão para `seeded.txt`.
- `tests/Capataz.Tests/UiCapture.cs` usa Microsoft.Playwright com o Edge do sistema (`Channel = "msedge"`, sem `playwright install`), abre `#/job/<id>` e grava em `docs/ui/`: `detalhe-pedido.png`, `sem-verificacao.png`, `pedido-escalado.png` e `edicao-comandos.png` (clica na engrenagem "Comandos de <projeto>" da barra lateral, que abre a edição dos comandos de build e teste).
- Os dois testes só agem com as variáveis de ambiente; sem elas passam sem fazer nada.

Procedimento (um repositório git qualquer em `<repo>`, um diretório de dados temporário em `<dados>`):

1. Subir o servidor com os dados temporários, numa porta que não seja a do servidor em uso: `Capataz__DataDirectory=<dados> Capataz__Port=5318 dotnet run --project src/Capataz.Server` (`--urls` não troca a porta).
2. Semear: `CAPATAZ_UI_SEED=<dados>` e `CAPATAZ_UI_REPO=<repo>`, depois `dotnet test tests/Capataz.Tests --filter UiDemoSeeder`. Semear depois de subir o servidor: reiniciá-lo marca o pedido "rodando" como interrompido.
3. Capturar: `CAPATAZ_UI_CAPTURE=http://127.0.0.1:5318` e `CAPATAZ_UI_SEED=<dados>`, depois `dotnet test tests/Capataz.Tests --filter UiCapture`. Opcional: `CAPATAZ_UI_OUT=<pasta>` troca o destino das imagens.

As telas de anexos, da aba Prévia e da pasta sem git não precisam de servidor nem de semeadura: com `CAPATAZ_UI_CAPTURE=self`,
`dotnet test tests/Capataz.Tests --filter UiCapture` sobe um servidor próprio (porta livre, dados temporários) por teste e grava
`anexos-*`, `previa-*` e `pasta-sem-git-*` nos temas claro e escuro. Pede `ffmpeg` no PATH e o `wwwroot` atual (`npm run build`).
As imagens mostram caminhos locais: sem `CAPATAZ_UI_OUT`, vão para `capataz-ui` na pasta temporária do sistema (`%TEMP%\capataz-ui`),
não para `docs/ui`. Na prévia do PDF, o Edge bloqueia o leitor por causa do `sandbox=""` do iframe e a captura mostra o ícone de
bloqueio: o teste só prova que o quadro existe, não que o documento abre.
