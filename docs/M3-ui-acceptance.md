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
