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
