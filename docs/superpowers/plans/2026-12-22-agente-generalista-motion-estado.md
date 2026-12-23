# Estado do plano "agente generalista e motion" (22/12/2026)

Plano completo: `2026-12-22-agente-generalista-motion.md` (26 tarefas, 8 fases). Tudo abaixo está na `main` e enviado.
Os planos de execução de cada fase ficam em `.claude/plans/`, que o git ignora: eles não viajam entre os PCs. Esta nota é o
que viaja.

## Feito

| Fase | Assunto | Commits |
|---|---|---|
| 0–1 | tipo de entrega (`kind`) e artefatos | (anteriores a `78cdd7f`) |
| 2 | checagens (`CheckPipeline`, `MediaProbe`, render final) | (anteriores a `78cdd7f`) |
| 3 | crítico visual | `78cdd7f`, `d90eb34`, `c16ba9b`, `055a2da` |
| — | auto-merge segurado quando o visual não foi verificado | `689194a` |
| 4 | planejamento por tipo (regras nos prompts, contrato primeiro, guarda do contrato, narração) | `b25b130`, `7005fd4`, `82343bc`, `9843e03`, `6b7cad6` |
| 5 | pasta sem git (adoção, arquivos grandes, entrega dos finais) | `b03e018`, `a7a2638`, `96a6861`, `fa0e868` |
| 5 | arquivos grandes nas worktrees de verificação, reparo e narração | `16d5d15` |
| 6 | comandos e MCP por tipo de entrega; anexos binários nos jobs, no chat e no crítico | `5760853`, `17baa16` |
| 7 | tipo `document` (Typst e Marp), `capataz new`, `docs/kinds.md`, skill | `5760853`, `d0e3dfa` |
| 7 | correções da revisão final e do primeiro job real | `1c5014e` |
| 7 | correções das rodadas de jobs reais | `3436eed`, `6d5d187`, `3f8cd49`, `f0ca794`, `39845dd`, `77b6b81`, `405ec4d`, `c446f1f` |
| 7 | vídeos bons nos dois motores (rodadas 10 a 17) | `0bf3b4a`, `2c779eb`, `7a07c52`, `31e799e`, `452470a`, `dc29465` |
| 7 | medição final (T25), parcial: sem linha de base e com um caso só | `docs/M-motion/relatorio.md` |

Última verificação (22/12/2026, em `dc29465`): build sem erros, `dotnet test tests/Capataz.Tests` 3429 passaram / 12 pulados / 1
falhou (o teste instável descrito abaixo). `npm test` 616, em `c446f1f` (a web não mudou depois). Os jobs reais estão em `docs/M-motion/relatorio.md`.

## Decisões da execução (fases 6 e 7)

- A lista de comandos é por tipo (`Kinds:<Motion|Document>:CommandPolicy`), porque `Workers` é um dicionário. Só o `gemini` a
  aplica; o `claude` fica sem comandos, pois um comando fora da lista não era negado no teste feito.
- Um servidor MCP sem `Trusted` tira os comandos do worker e não é dado a worker com rede.
- Anexos: o worker escreve `.capataz/anexos/copiar.txt` (`logo.png -> assets/logo.png`) e o Capataz copia antes do commit, já
  que a maioria dos workers só grava texto. No chat, só o `claude` abre imagem e PDF.
- Documento não tem estágio que meça o layout: termina sempre `unverified: true`.
- `capataz new` não instala as skills do HyperFrames, que vão para a pasta pessoal e valem para todos os projetos.
- Merge de integração, sync da base, checkout do lead e teste de reprodução não recebem os arquivos grandes.

## Pendências conhecidas

Fases 6 e 7:
- os vídeos ficaram bons com um só pedido, curto e só com texto (4 de 4 na última rodada); outros vídeos não foram testados;
- `CriticalPathTests.Ready_subtasks_start_along_the_critical_path` é instável: a ordem em que as subtarefas paralelas começam
  varia, e ele falha às vezes até sozinho. Não corrigido;
- reparo de achado pode piorar o projeto, e o documento pode trazer dados inventados (relatório, itens 3 e 4);
- casos narrado e de dados não rodaram, e a linha de base da T0 nunca existiu;
- os comandos do Typst nunca rodaram: ele não está instalado nesta máquina (`winget install Typst.Typst`);
- a interface web dos anexos (miniaturas, envio) não foi aberta para conferir;
- dois envios com o mesmo nome no mesmo milissegundo colidem no nome guardado;
- `RouteTelemetryTests.A_job_with_a_lead_two_subtasks_and_a_repair_has_four_routes` (lento, fora da suíte padrão) falha, e já
  falhava em `16d5d15`. Não investigado.

Fase 5:
- link físico: um worker que edita um arquivo grande altera o original da pasta;
- web: a ação "usar esta pasta mesmo assim" não aparece na navegação de pastas do seletor, e o aceite vale só até recarregar
  a página; a interface não foi aberta para conferir;
- nada rodou com uma pasta real nem com um job de ponta a ponta;
- fora do escopo: pasta em rede ou do OneDrive com outro dono (`safe.directory`); mover uma pasta adotada para outro PC
  (o `.git` da pasta aponta para o diretório de dados da máquina que adotou);
- `JobAcceptTests.Accept_returns_before_the_slow_preparation_and_the_job_runs_after_it` (lento, fora da suíte padrão) já
  falhava antes da fase: o último evento é `memory.consolidated`, não `job.completed`. Não investigado.

Fase 4:
- guarda do contrato não cobre o commit parcial de worker que estoura o tempo nem o reparo de integração; a remoção de um
  arquivo de contrato fica no commit da branch que falhou;
- `hyperframes tts` e `transcribe` conferidos só no fonte, nunca executados; vozes padrão (`pf_dora`, `af_heart`) não
  conferidas;
- `narration/voice.wav` vai para o git e fica fora do commit se o repositório ignorar `*.wav`;
- com `skipPlan`, a narração é amarrada depois de as cenas estarem escritas;
- `SqliteMemorySearch.Fold` e `DocumentSections.Fold` removem acentos por `Normalize(FormD)`, que não decompõe com
  `InvariantGlobalization`: provavelmente "olá" não casa com "ola" no servidor. Não conferido.

Fases anteriores:
- crítico visual sem guarda de orçamento; casamento still→frame e escala das caixas a confirmar com motor real;
- commit reparado por achado não roda de novo o `testCommand`;
- (resolvido em 22/12) HyperFrames, Remotion e lead reais já rodaram: ver o relatório.

Os testes marcados `[Trait("Category", "Slow")]` (os que usam git real) só rodam com filtro explícito ou `-p:AllTests=true`;
a suíte padrão os deixa de fora.
