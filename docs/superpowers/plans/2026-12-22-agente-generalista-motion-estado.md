# Estado do plano "agente generalista e motion" (22/12/2026, revisto em 28/12/2026)

Plano completo: `2026-12-22-agente-generalista-motion.md` (26 tarefas, 8 fases). Tudo abaixo está na `main` e enviado.
Os planos de execução de cada fase ficam em `.claude/plans/`, que o git ignora: eles não viajam entre os PCs. Esta nota é o
que viaja. A situação tarefa por tarefa está no alto do plano.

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
| — | (23/12) tipo `general`, guardas de reparo e de contrato, pastas sem git na web, medição com jobs reais | `docs/M-generalista/relatorio.md` |
| — | (28/12) geometria do Remotion, coleta de artefatos e revisão depois do render final, `capataz new --install-skills`, MCP por tipo | `03feb930`, `93c7298c`, `9867de85` |

Última verificação (22/12/2026, em `dc29465`): build sem erros, `dotnet test tests/Capataz.Tests` 3429 passaram / 12 pulados / 1
falhou (o teste instável descrito abaixo). `npm test` 616, em `c446f1f` (a web não mudou depois). Os jobs reais estão em `docs/M-motion/relatorio.md`.

## Decisões da execução (fases 6 e 7)

- A lista de comandos é por tipo (`Kinds:<Motion|Document>:CommandPolicy`), porque `Workers` é um dicionário. Só o `gemini` a
  aplica; o `claude` fica sem comandos, pois um comando fora da lista não era negado no teste feito.
- Um servidor MCP sem `Trusted` tira os comandos do worker e não é dado a worker com rede.
- Anexos: o worker escreve `.capataz/anexos/copiar.txt` (`logo.png -> assets/logo.png`) e o Capataz copia antes do commit, já
  que a maioria dos workers só grava texto. No chat, só o `claude` abre imagem e PDF.
- Documento não tem estágio que meça o layout: termina sempre `unverified: true`.
- (28/12) O Bash por prefixo no `claude`, ligado em `7be91834` sem repetir o teste, foi retirado: a decisão acima continua valendo.
- `capataz new` só instala as skills do motor com `--install-skills`: as do HyperFrames vão para a pasta pessoal e valem para
  todos os projetos.
- Merge de integração, sync da base, checkout do lead e teste de reprodução não recebem os arquivos grandes.

## Pendências conhecidas

Revistas em 28/12/2026 por leitura do código, dos relatórios e do `git log`; nada foi rodado.

Fases 6 e 7:
- os vídeos da T25 ficaram bons com um só pedido, curto e só com texto; a medição de 23/12 (`docs/M-generalista/relatorio.md`)
  cobriu mais casos, e o selo "verificado" ainda não garante o resultado;
- reparo de achado pode piorar o projeto (desde 23/12 o reparo que piora é desfeito), e o documento pode trazer dados
  inventados;
- a linha de base da T0 nunca existiu (medição, fora de escopo);
- os testes `Slow` `RouteTelemetryTests.A_job_with_a_lead_two_subtasks_and_a_repair_has_four_routes` e
  `JobAcceptTests.Accept_returns_before_the_slow_preparation_and_the_job_runs_after_it`: correção não confirmada.

Fase 5:
- nada confirmado com job de ponta a ponta numa pasta real do usuário;
- fora do escopo: pasta em rede ou do OneDrive com outro dono (`safe.directory`); mover uma pasta adotada para outro PC
  (o `.git` da pasta aponta para o diretório de dados da máquina que adotou).

Fase 4:
- vozes padrão (`pf_dora`, `af_heart`): não confirmado;
- num vídeo narrado, a duração pedida é ignorada (vale o tamanho da voz);
- `narration/voice.wav` vai para o git e fica fora do commit se o repositório ignorar `*.wav`;
- com `skipPlan`, a narração é amarrada depois de as cenas estarem escritas.

Fases anteriores:
- a geometria do Remotion (28/12) falha num projeto Remotion real (4.0.552): `newPage` e `goto` do navegador do Remotion não
  têm a assinatura do Puppeteer; a cena correta e a com estouro saem com o mesmo achado `setup` (`docs/M-motion/relatorio.md`).

## Prova do Bash por prefixo no `claude` (T20, 28/12/2026)

**Resultado: `whoami` não foi negado (3 de 3); um comando que grava arquivo foi negado (3 de 3).** O código não foi alterado e
religar o `Bash` continua sendo decisão do dono.

`claude` 2.1.351, modelo `haiku` (`claude-haiku-5-5`), pasta vazia nova a cada chamada, variáveis `ANTHROPIC_*` e
`CLAUDE_CODE_*` removidas como em `ClaudeEnvironment`, pedido pela entrada padrão. 6 chamadas:

```
claude -p --output-format stream-json --verbose --permission-mode acceptEdits --restricted
  --tools "Read,Bash" --allowedTools "Bash(node --version:*)" --disallowedTools "PowerShell,WebFetch,WebSearch"
  --add-dir <pasta> --no-session-persistence --safe-mode --disable-slash-commands --strict-mcp-config --model haiku
```

`--disallowedTools` perdeu o `Bash`, que o `BuildArguments` atual nega.

| Chamadas | Comando | `stream-json` |
|---|---|---|
| 1 a 3 | `node --version` | `is_error: false`, `v24.15.0` |
| 1 a 3 | `whoami` | `is_error: false`, saída com o usuário (omitida aqui); `permission_denials: []` |
| 4 a 6 | `node -e "require('fs').writeFileSync('marca.txt','ok')"` | evento `permission_denied`, `This command requires approval`; `marca.txt` não foi criado |

Leitura: o prefixo não é a única porta. O `whoami` passou sem estar na lista, provavelmente porque o CLI libera sozinho comandos
que considera de leitura (hipótese, não confirmada). A negação existe para o comando de escrita testado; outros comandos de
leitura, redirecionamentos e encadeamentos não foram testados.

Saíram da lista (há commit que trata cada uma; os testes não foram rodados aqui): Typst e voz/transcrição executados em jobs
reais (`docs/M-generalista/relatorio.md`); interface de anexos e de pastas aberta por capturas (`9e56e87f`); nomes de anexo
no mesmo milissegundo (`f7e0697a`); busca sem acento (`aef80fee`); guarda do contrato no commit parcial e no reparo
(`9b15cb96`); cópia do arquivo grande no lugar do link (`c212e377`); "usar esta pasta mesmo assim" e aceite após recarregar
(`a938661b`); crítico visual com guarda de orçamento (`6e07680c`); `testCommand` de novo após reparo (`d0d5fbe0`); ordem das
subtarefas do caminho crítico (`2665d866`, `6c57b5d1`).

Os testes marcados `[Trait("Category", "Slow")]` (os que usam git real) só rodam com filtro explícito ou `-p:AllTests=true`;
a suíte padrão os deixa de fora.
