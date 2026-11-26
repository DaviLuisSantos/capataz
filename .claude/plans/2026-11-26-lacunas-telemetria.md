# Plano: lacunas de telemetria do Capataz
Execução: carregue a skill plano-paralelo e siga as Fases 2 e 3.
Slug: lacunas-telemetria | Criado: 2026-11-26 | Limite de turnos: 20
Verificação final: `dotnet build Capataz.sln && dotnet test tests/Capataz.Tests/Capataz.Tests.csproj && npm --prefix src/Capataz.Web run build`
Sujos antes: nenhum (HEAD 236334e)

## Contexto
Hoje o `/stats` perde o consumo de reparos cancelados, mostra o Codex como US$ 0, conta execuções sem dados de uso como zero, esconde o cache dos workers, não tem tela na web, o servidor não grava log, e nenhum limite de orçamento está configurado. Decisões do Davi: esperar a outra sessão commitar antes de executar; Codex com estimativa por preço configurável; orçamento US$ 10/mês, 40 chamadas Claude/dia, 150/semana.

## Pré-condição (antes da Onda 1)
`git status --porcelain` limpo: a outra sessão (GitSync.cs, JobRunner, JobService, JobEvents, CapatazOptions, ServiceCollectionExtensions, README) já commitou. Se não, esperar; não editar por cima.

## Contratos
- `src/Capataz.Core/Stats/StatsModels.cs`: `Totals(long InputTokens, long OutputTokens, CostPair Cost, long DurationMs, int Calls, long CachedInputTokens = 0, long CacheWriteInputTokens = 0, int CallsWithoutUsage = 0)`. Campos novos no fim, com padrão. JSON camelCase: `cachedInputTokens`, `cacheWriteInputTokens`, `callsWithoutUsage`.
- `UsageRecord` (`StatsService.cs`): ganha `long CachedInputTokens = 0, long CacheWriteInputTokens = 0, bool HasUsage = true` no fim. `HasUsage = tokens is not null`. O lead do Claude conta como com uso quando há Tokens.
- `src/Capataz.Core/CapatazOptions.cs`: `public ModelPrice CodexPrice { get; set; } = new() { CachedInputPerMillion = 0.10m, InputPerMillion = 2m, OutputPerMillion = 10m, PeakMultiplier = 1m, PeakWindowsUtc = [], PeakDays = [] };`. O preço vem do GPT-6.2 Sol, pela fonte mais recente; não foi confirmado e pode ser configurado.
- `CodexWorkerOptions` ganha `public ModelPrice? Price { get; set; }`. Com Price e Usage presentes, `EstimatedCostUsd = PriceCalculator.Cost(price, cached, input - cached, output, now)`. `PriceCalculator` fica em `src/Capataz.Core/Workers/PriceCalculator.cs:8`.
- `RepairFinished` não muda. Uma tentativa cancelada grava `Succeeded: false`, `Reason: "cancelled"`, com os tokens e o custo parciais, e depois relança `OperationCanceledException`.
- Log do servidor: `<DataDirectory>/logs/server.log`. Rotação em 5 MB, mantendo um `server.log.1`. Formato de linha: `yyyy-MM-ddTHH:mm:ss.fffZ LEVEL Categoria: mensagem` e, se houver, a exceção.

## Ondas
- [x] Onda 1: T1 ✓, T2 ✓, T3 ✓, T4 ✓, T5 ✓ | verificação: `dotnet build Capataz.sln && dotnet test tests/Capataz.Tests/Capataz.Tests.csproj && npm --prefix src/Capataz.Web run build` | correções: 0
- [x] Onda 2: T6 ✓ | verificação: `dotnet build Capataz.sln && dotnet test tests/Capataz.Tests/Capataz.Tests.csproj` | correções: 0
- Depois da Onda 2, o líder faz: grava `Budget` em `%LOCALAPPDATA%\Capataz\config.json` (`MonthlyMoneyUsd: 10, ClaudeCallsPerDay: 40, ClaudeCallsPerWeek: 150`) preservando o resto; confere se não há job rodando (`capataz list`); publica o binário novo do jeito do repositório (ver README/scripts); reinicia o servidor; confere `/budget` (limites), `/stats` (codex com custo, cache, callsWithoutUsage), `logs/server.log` existindo e a tela na web.

## T1
- O que: reparo cancelado grava `RepairFinished`. `ExecuteAsync` deixa de perder tokens e custo no cancelamento: devolve `AttemptResult` com `Cancelled` (ou captura OCE com os tokens já lidos). `RunAttemptAsync` grava `RepairFinished(..., Succeeded:false, ..., Reason:"cancelled")` com `CancellationToken.None`, soma no `run` e relança `OperationCanceledException`. Isso cobre `work.Cancelled` (:176), `ct.ThrowIfCancellationRequested` (:175) e a verificação cancelada (:214). Exceção do próprio `worker.RunAsync` também é tratada.
- Arquivos: src/Capataz.Core/Jobs/RepairEngine.cs, tests/Capataz.Tests/RepairEngineTests.cs
- Depende de: —
- Pronto quando: um teste novo (FakeWorker com `Delay` e cancelamento) confirma que existe `repair.finished` com reason "cancelled" e que a exceção sobe. Os testes de RepairEngine passam.
- modelo: sonnet | esforço: high

## T2
- O que: estimar o custo do Codex. Adicionar `CodexPrice` em CapatazOptions e `Price` em CodexWorkerOptions, conforme os Contratos. `CodexWorker.RunAsync` preenche `EstimatedCostUsd`. O registro em DI passa `Price = options.CodexPrice`. O Codex continua sendo assinatura, então o custo entra como equivalente de assinatura no stats. O lead Codex (CodexLead) fica fora.
- Arquivos: src/Capataz.Core/CapatazOptions.cs, src/Capataz.Core/Workers/CodexWorker.cs, src/Capataz.Server/ServiceCollectionExtensions.cs (só a linha do `new CodexWorker`), tests/Capataz.Tests/CodexParserTests.cs
- Depende de: —
- Pronto quando: há teste com preço conhecido e usage conhecido que retorna o custo exato, e outro sem `Price` que retorna null.
- modelo: sonnet | esforço: medium

## T3
- O que: o stats passa a mostrar o cache dos workers e as chamadas sem uso. Estender `Totals` e `UsageRecord` conforme os Contratos. `UsageCollector.Make` e `Lead` preenchem cache e `HasUsage`. `Sum` soma os campos novos e conta `CallsWithoutUsage` (`!HasUsage`). `Reports.TotalsLine` (CLI) mostra `cache read X, write Y` e `N sem dados de uso` quando N > 0, no estilo existente em inglês.
- Arquivos: src/Capataz.Core/Stats/StatsModels.cs, src/Capataz.Core/Stats/StatsService.cs, src/Capataz.Cli/Reports.cs, tests/Capataz.Tests/StatsTests.cs
- Depende de: —
- Pronto quando: há teste com eventos de cache e um `WorkerFinished` com Tokens null que confirma totais e `CallsWithoutUsage = 1`. Os testes de Stats, Budget e Advisor passam.
- modelo: sonnet | esforço: medium

## T4
- O que: log do servidor em arquivo, sem pacote novo. Um `FileLoggerProvider : ILoggerProvider` thread-safe (lock e um `StreamWriter` com AutoFlush), com rotação conforme os Contratos e respeitando o filtro de níveis do host. Ele é registrado em `Program.cs` depois de resolver o DataDirectory (`builder.Logging.AddProvider(...)`). Em `CliRunner.cs:~370`, a mensagem de falha ao subir aponta para `logs/server.log`.
- Arquivos: src/Capataz.Server/FileLoggerProvider.cs (novo), src/Capataz.Server/Program.cs, src/Capataz.Cli/CliRunner.cs, tests/Capataz.Tests/FileLoggerProviderTests.cs (novo)
- Depende de: —
- Pronto quando: há testes que cobrem escrita de linha com nível e categoria, rotação ao passar do limite (com limite pequeno injetável) e a exceção no log. `CapatazFactory` sobe sem erro.
- modelo: sonnet | esforço: medium

## T5
- O que: tela "Estatísticas" na web (Preact + signals, sem lib de gráfico). Inclui:
  - Sinal de view ativa em `store.ts`.
  - Link na `Sidebar` (cabeçalho ou rodapé).
  - Ramificação em `App.tsx` para a view.
  - `Stats.tsx` novo, que lê `/stats`, `/stats/advisor`, `/budget`, `/claude/usage` e `/codex/usage`. A tela tem seletor de mês (`from`/`to`), cards de jobs e aprovação, dinheiro x equivalente de assinatura e chamadas, tabelas por papel, por worker e por dia com barras CSS (`.bar`), e cache e sem-uso conforme os Contratos. Também mostra lead (planos, turnos, modelos), rotas, assessor (decisões, taxa, `readyToEnable`) e orçamento com limites e cotas.
  - Tipos TS em `types.ts`; estilos em `styles.css` (paleta existente, responsivo).
  - Rodar `npm run build`, que regenera o wwwroot.
- Arquivos: src/Capataz.Web/src/{Stats.tsx (novo), types.ts, store.ts, App.tsx, Sidebar.tsx, ui.tsx (só se precisar de ícone), styles.css}, src/Capataz.Server/wwwroot/** (saída do build)
- Depende de: — (consome o JSON dos Contratos; campos novos opcionais no TS)
- Pronto quando: `npm --prefix src/Capataz.Web run build` passa sem erro de tipo e a tela abre pelo link.
- modelo: sonnet | esforço: medium

## T6
- O que: documentação. Seção de telemetria no README com:
  - os comandos e endpoints;
  - a tela Estatísticas;
  - `logs/server.log`;
  - `CodexPrice`, com aviso de que é uma estimativa a confirmar;
  - campos de cache e de chamadas sem uso;
  - exemplo de `Budget` no config.json.
- Arquivos: README.md
- Depende de: T1–T5
- Pronto quando: o README descreve os itens acima, em português e no estilo do arquivo.
- modelo: sonnet | esforço: low

## Bloqueios
- Passo do líder depois da Onda 2 (implantação). Um único comando (gravar `Budget` no config.json com backup, copiar `bin` para `bin-backup-2026-11-26-telemetria`, `capataz stop`, copiar o binário novo por cima, reiniciar `serve`) foi negado pelo classificador do modo automático: "Destructive or Unwanted Actions". Nada dele foi executado (conferido: PID 35440 no ar, capataz.exe e config.json inalterados). Não houve nova tentativa.
- Feito antes: `capataz list` sem job ativo; publish Release win-x64 no scratchpad da sessão (temporário; refazer com `dotnet publish src/Capataz.Server -c Release -r win-x64`).
- Falta: os 5 itens acima e conferir `/budget` (limites), `/stats` (codex com custo, cache, callsWithoutUsage), `logs/server.log` e a tela na web. Precisa de autorização do usuário ou de regra de permissão.

## Resultado
Status: bloqueado
Turnos: 8 de 20
Correções por onda: Onda 1: 0, Onda 2: 0
Tarefas que precisaram de correção: nenhuma
Tarefas bloqueadas: nenhuma (bloqueio no passo de implantação, fora das ondas)
