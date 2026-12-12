# M4 Parte 1: Capataz x Claude Code sozinho (PARCIAL)

Data: 2026-11-24. **Parado em US$ 9,16 de US$ 10** antes da tarefa 3 (braço Claude Code): a execução mais barata do
Claude Code até aqui custou US$ 1,22; com US$ 0,84 restantes ela seria cortada no meio e o dado não serviria.
Feitas: T1 (os dois braços), T2 (os dois braços), T3 (só Capataz). Faltam: T3 Claude Code, T4 (os dois braços).
T5 pulada por decisão sua (README já cobria Web UI, skipPlan, ui-state.json e limitações desde `0d452c2`).

## Ambiente

- Pasta: `%TEMP%\capataz-m4`. Clones locais sem `origin` (`git remote` vazio, conferido em cada um).
- Projetos (D:\Desenvolvimento não existe; caminhos confirmados por você): Ocelo = `D:\Projetos\servidor-cameras`
  (`01c5959`), Arco = `D:\Projetos\Arco\arco` (`83e3636`), Capataz = `D:\Projetos\capataz` (`f47ba63`).
- Capataz do teste: clone de `f47ba63` publicado em `capataz-bin\`, porta 5417, dados em `capataz-m4\data`.
  `capataz doctor`: git, codex 0.166.0, dsh 0.2.2-rc.5 e claude 2.1.331 ok. Código do Capataz não foi alterado.
- Claude Code: `claude -p "<texto>" --output-format json --permission-mode acceptEdits --allowedTools <lista>
  --no-session-persistence [--max-budget-usd <saldo>]`, no clone, timeout 30 min. Modelo padrão da conta:
  `claude-opus-5-5`. Lista permitida (a partir da T2, 2ª tentativa): Bash e PowerShell para dotnet, npm, npx, node,
  git e utilitários de texto/arquivo; edição de arquivo limitada ao clone (acceptEdits).
- Lead do Capataz: `claude-opus-5-5`, lean. Workers: dsh e codex (padrão); escalonamento: ClaudeWorker (sonnet).

## Linha de base (commit de partida, antes de qualquer mudança)

| Projeto | Comando | Resultado |
|---|---|---|
| Ocelo | `dotnet build -c Release && dotnet test -c Release --no-build` | ok; 132 + 471 = 603 passam |
| Capataz | `dotnet build Capataz.sln && dotnet test Capataz.sln --no-build` | ok; 270 passam, 3 pulados (CAPATAZ_REAL) |
| Arco | `dotnet test`; `web`: `npm ci`, `npm run lint`, `npm run build` | ok; 469 passam; lint 1 aviso; build ok |

Nenhum teste falhava antes. (O primeiro `npm ci` do Arco falhou sem erro visível; repetido, passou.)

## T1. Feature, Ocelo, com plano (Capataz primeiro)

| Braço | Estado | Passou build+testes | Tempo | Custo (US$) | Tokens | Diff |
|---|---|---|---|---|---|---|
| Capataz | completed | sim; 132 + 495 = 627 (+24) | 4m36s | 0,5118 (lead 0,4946; workers 0,0172; reparo 0; escalonamento 0) | 891.335 (out 28.936) | 9 arquivos, +540 −0 |
| Claude Code | sucesso | sim; 144 + 485 = 629 (+26); UI: npm ci, lint (teto 12) e build ok | 12m32s | 5,2561 | 11.279.619 (in 139, cache read 11.074.117, cache write 205.432, out 69.863) | 19 arquivos, +1339 −3 |

Capataz: plano com 2 subtarefas, `impl` em codex (sem custo em dólar: assinatura) e `tests` em dsh. Sem reparo nem
escalonamento. Branch de integração `capataz/job-3312dfab/integration`, merge feito no clone. Rodou antes do
reinício do servidor com ambiente limpo (ver "O que deu errado", item 1).

Fatos verificáveis:
- Os dois assinam os eventos `camera.offline`/`camera.online` que o `HealthMonitor` já publica, têm canal Telegram e
  e-mail (SMTP), configuração e testes sem envio real. Nenhum teste removido, pulado ou enfraquecido (os dois).
- Capataz: configuração em `appsettings.json` (tudo desligado por padrão). Não mexeu em docs nem CHANGELOG. As
  mensagens de commit das subtarefas são o início do prompt do worker ("capataz: You are implementing one subtask...").
- Claude Code, feito sem ser pedido: prazo antes de avisar (`offlineDelaySeconds`, padrão 60 s), quedas agrupadas
  numa mensagem, endpoint `/api/v1/notifications`, bloco na aba Sistema da UI (`ui/src/views/System.tsx`, `api.ts`),
  ações de auditoria, CHANGELOG e 5 docs; alterou `docs/desenho-eventos-e-nvr.md` e registrou em `docs/decisoes.md`
  que o desenho de 07/11 previa Telegram/e-mail só na central. Fez commit no clone (o CLAUDE.md do Ocelo manda).
- Claude Code teve 9 comandos negados pela lista de permissões e contornou.

## T2. Refactor (renomear para Ocelo), Ocelo, com plano (Claude Code primeiro)

| Braço | Estado | Passou build+testes | Tempo | Custo (US$) | Tokens | Diff |
|---|---|---|---|---|---|---|
| Claude Code, 1ª tentativa | parou pela metade (sem build) | não verificado | 2m35s | 1,3294 | 2.041.834 (out 15.628) | 238 arquivos staged (`t2-claude-tentativa1-permissao.patch`) |
| Claude Code, 2ª tentativa | sucesso | sim; 132 + 471 = 603 (`Ocelo.*.Tests`) | 2m56s | 1,2188 | 1.943.969 (out 16.835) | 252 arquivos, +620 −614 (236 renomeações) |
| Capataz | failed (`needs_human`) | sem entrega (sem branch de integração) | 4m53s | 0,6229 (lead 0,3312; workers 0,0478; reparo 0; escalonamento 0,2439) | 5.097.584 (out 44.066) | 0 (branches das subtarefas: `t2-capataz-subtarefas.patch`) |

- 1ª tentativa do Claude Code: falha de configuração minha, não do modelo. Eu só tinha liberado prefixos de `Bash`;
  no Windows ele usa também a ferramenta PowerShell e encadeia `cd ... &&`. 13 negações, incluindo `dotnet --version`.
  Ampliei a lista, zerei o clone e rodei de novo. As duas tentativas entram no custo.
- Capataz: plano com 3 subtarefas paralelas (`src` codex, `tests` codex, `ops` dsh). `src` (138 arquivos) e `tests`
  (103 arquivos) não compilam sozinhas (uma renomeia os projetos que a outra referencia); as duas falharam no reparo
  degrau 1 (codex) e degrau 2 (Claude, US$ 0,12 cada). `ops` (dsh) parou no limite de passos (ver item 3).
- Claude Code, fatos: 2 linhas de `Assert` mudaram só o nome do assembly (`ServidorCameras.Core` → `Ocelo.Core`), sem
  enfraquecer. Manteve de propósito `AssemblyName` `ServidorCameras.Server` (o serviço instalado aponta para o .exe),
  o nome de aplicação do Data Protection e outros; restam 110 linhas com `ServidorCameras` (deploy, bench, CI, docs,
  CHANGELOG). O pedido dizia "references"; a escolha de manter esses nomes é dele, explicada no resultado. Commit
  `2d33f99` no clone.

## T3. Bug, Capataz, sem plano (Capataz primeiro)

| Braço | Estado | Passou build+testes | Tempo | Custo (US$) | Tokens | Diff |
|---|---|---|---|---|---|---|
| Capataz (skipPlan, dsh) | failed | sem entrega | 3m32s | 0,0253 (lead 0; workers 0,0253) | 2.015.459 (out 16.557) | 0 (a branch `main` ficou vazia) |
| Claude Code | **não rodado** (teto) | | | | | |

- O DSH parou no passo 42 (`Dsh:MaxSteps` = 40) sem ter editado nada; o Capataz informou
  "Worker timed out after 900s" e não houve reparo.

## T4. Testes, Arco, com plano: **não rodada** (teto)

Texto ajustado combinado: "The frontend has Playwright e2e tests but no unit or component tests. Set up a
unit/component test runner and add the first meaningful tests for the most important screens or components."
Clones ainda não criados.

## Totais (parcial)

| Braço | Execuções | Concluídas com entrega | Custo (US$) | Tempo somado |
|---|---|---|---|---|
| Capataz | 3 (T1, T2, T3) | 1 (T1) | 1,16 | 13m01s |
| Claude Code | 3 (T1, T2 ×2) | 2 (T1, T2 2ª) | 7,80 | 18m03s |
| Checagem de login do `claude` | 1 | | 0,20 | |
| **Total** | | | **9,16** | |

Tokens do Codex aparecem no total do Capataz, mas com custo zero (assinatura); o custo do DSH vem da tabela de preço
do Capataz; o do lead e do escalonamento é o que o `claude` informa.

## O que deu errado

1. Ambiente herdado: esta sessão repassa `ANTHROPIC_API_KEY` e variáveis `CLAUDE_CODE_*` aos filhos. A primeira T1
   do Claude Code falhou em 4 s ("Invalid API key", custo 0). Passei a limpar essas variáveis no braço Claude Code e
   reiniciei o servidor de teste com o mesmo ambiente limpo. A T1 do Capataz rodou antes disso, com o ambiente herdado
   (o lead funcionou e informou `claude-opus-5-5`).
2. Permissões do braço Claude Code (T2, 1ª tentativa): lista de comandos estreita demais, descrito acima.
3. Defeito do Capataz: quando o DSH atinge `MaxSteps`, o motivo registrado é "Worker timed out after 900s; process
   tree killed." (aconteceu em 183 s e 212 s; os logs `data\logs\*.jsonl` param no passo 42) e o reparo não é tentado.
4. Defeito/limitação do Capataz: o lead dividiu uma renomeação em subtarefas paralelas que não compilam
   isoladamente; o reparo por subtarefa não tem como consertar isso.
5. Teto de US$ 10 atingido antes de T3 (Claude Code) e T4.
6. Pendente (issue #13): conferir no Console da Anthropic (Usage/Cost) se a T1 do Capataz, que rodou com
   `ANTHROPIC_API_KEY` herdada, foi cobrada na chave de API. Conferência manual; resultado: _a registrar_.

## Repetição de T2 e T3 no Capataz depois de B1–B4 (24/11/2026, `dbbb3e1`)

Mesmo texto, mesmos comandos e workers, mesmos commits de partida (Ocelo `01c5959`, Capataz `f47ba63`), clones novos
sem `origin` (`ocelo-t2-capataz-r2`, `capataz-t3-capataz-r2`). Servidor: binário publicado de `dbbb3e1`, porta 5317.
As duas rodaram ao mesmo tempo (MaxConcurrency 2). Conferência independente feita numa worktree da branch de
integração, com o comando da linha de base.

| Tarefa | Estado | Conferência independente | Tempo | Custo (US$) | Tokens | Diff |
|---|---|---|---|---|---|---|
| T2 rename | ✅ completed | build Release ok, 0 avisos; 132 + 471 = 603 passam (`Ocelo.*`) | 2m52s | 0,4975 (lead 0,4975; codex 0: assinatura) | 718.328 (out 9.405) | 252 arquivos, +631 −631 (236 renomeações) |
| T3 bug | ✅ completed | 270 passam, 3 pulados | 5m02s | 0,0459 (worker 0,0278; reparo 0,0181) | 2.831.038 (out 34.074) | 2 arquivos, +19 −6 |

- **T2 (prova do B2):** o lead respondeu `atomic: true` com uma subtarefa (`rename-ocelo`, codex, 40 arquivos
  listados) e justificou: nada compila feito pela metade. Sem reparo. Manteve de propósito os nomes de runtime
  (serviço do Windows, nome de aplicação e propósitos do Data Protection, `C:\ProgramData\ServidorCameras`,
  User-Agent RTSP); 41 arquivos ainda citam `ServidorCameras` (código: só esses nomes; resto em docs e deploy).
  Os 2 `Assert` alterados só trocam o nome do assembly, como no braço Claude Code. Antes: `needs_human`, US$ 0,62.
- **T3 (prova do B1):** o DSH bateu no limite de passos de novo; agora o motivo foi `max_steps: step limit 40
  reached`, o parcial foi commitado e o reparo (degrau 1, dsh, gatilho `max_steps`) entregou. Antes: sem entrega,
  "Worker timed out after 900s", sem reparo. A correção só centraliza os prazos dos testes de fluxo e sobe de 60 s
  para 5 min (`TestTimeouts.Flow`); nenhum `Assert` mudou. Resolve o sintoma com folga, não acelera os testes.
- **B4 visto em uso:** commit da subtarefa da T2 é `capataz: Rename solution, projects, namespaces and references…`.

## T3 no Claude Code e T4 nos dois braços (24/11/2026)

Mesmo harness da 1ª rodada (`logs/run-claude.sh` com `--max-budget-usd 5`, `logs/measure.sh`); Capataz `dbbb3e1`.
As três execuções rodaram ao mesmo tempo. T4: clones novos de `83e3636` (`arco-t4-capataz`, `arco-t4-claude`).
Comando de verificação da T4, igual nos dois braços: `cd web && npm ci && npm run lint && npm run build && npm test`
(o `npm test` não existia: criar o runner é parte da tarefa).

| Tarefa | Braço | Estado | Verificação | Tempo | Custo (US$) | Tokens | Diff |
|---|---|---|---|---|---|---|---|
| T3 | Claude Code | ✅ sucesso | 270 passam, 3 pulados | 5m33s | 1,9429 | in 6, cache read 350.944, cache write 1.895, out 1.390 | 2 arquivos, +47 −20 |
| T4 | Claude Code | ✅ sucesso, 5 negações de permissão | 6 arquivos, 59 testes passam; lint (1 aviso, já existia) e build ok | 6m09s | 2,2688 | in 84, cache read 4.092.732, cache write 110.516, out 28.287 | 17 arquivos, +1603 −5 |
| T4 | Capataz | ❌ `needs_human` | sem entrega | 4m45s | 0,3642 (lead 0,3195; escalonamento 0,0447) | 616.311 (out 14.139) | 0 (subtarefa: `t4-capataz-subtarefa-setup.patch`, 11 arquivos) |

- **T3 Claude Code:** mesma solução do Capataz (prazo de 60 s para 300 s num helper comum, `FlowTimeout`), com
  ajuste por variável de ambiente e com os dois testes identificados (carregou a máquina com 3 suítes em paralelo).
  O único `Assert` acusado pelo `measure.sh` foi só reindentado.
- **T4 Claude Code:** Vitest + Testing Library + jsdom, `renderWithProviders`, `mockApi`, testes de `lib/quantity`,
  `lib/dates`, `lib/errors`, `api/client` e do componente `HabitCheckInCard`. Rodou `npm install` (ele executa
  comandos).
- **T4 Capataz:** plano com 2 subtarefas em sequência (`setup` → `components`, codex). O `setup` escreveu Vitest e
  4 arquivos de teste, mas **não conseguiu regenerar o `package-lock.json`** (o worker só edita; o `npm install`
  travou no sandbox do codex). O `npm ci` do build recusou o lockfile. Reparo degrau 1 (codex) falhou na
  verificação; degrau 2 (Claude) terminou sem alterar nada. Não é defeito pontual: nenhum papel do Capataz instala
  dependência (backlog B5).

### T4 repetida no Capataz após B5 (`f4d1f28`)

Clone novo `arco-t4-capataz-r2` de `83e3636`, mesmo texto e mesmos comandos.

| Estado | Conferência independente | Tempo | Custo (US$) | Tokens | Diff |
|---|---|---|---|---|---|
| ✅ completed | lint (o aviso antigo), build ok; 6 arquivos, 16 testes passam; nenhum skip | 8m58s | 0,3880 (lead 0,3202; escalonamento 0,0678) | 903.562 (out 14.084) | 15 arquivos, +1483 −44 |

- Plano com uma subtarefa (`unit-tests`, codex). **B5 em uso:** depois do worker, `dependencies.synced` em `web`
  (`npm install --package-lock-only ...`, ok, 8 s) e o `package-lock.json` entrou no commit `capataz: sync lockfiles`.
  O build da subtarefa (`npm ci && npm run build`) passou.
- Na integração, 1 de 16 testes falhou (erro de renderização). Reparo degrau 1 (codex) terminou sem mudar nada;
  degrau 2 (Claude, US$ 0,068) corrigiu o helper `renderWithProviders` (providers via `wrapper`, para valerem no
  `rerender`). Correção legítima: nenhum teste removido nem enfraquecido.
- Cobertura menor que a do Claude Code (16 testes contra 59): helpers de quantidade, formato, datas e erros,
  `LoginPage` (validação e 2FA, visibilidade do Google) e variantes do `HabitCheckInCard`. Fora do pedido: adicionou
  `npm test` ao job de build do CI (`.github/workflows/deploy.yml`).

## Totais com as repetições

| Braço | Execuções | Com entrega | Custo (US$) |
|---|---|---|---|
| Capataz | 7 (T1, T2, T3, T2 rep., T3 rep., T4, T4 rep.) | 4 (T1, T2 rep., T3 rep., T4 rep.) | 2,46 |
| Claude Code | 5 (T1, T2 ×2, T3, T4) | 4 (T1, T2 2ª, T3, T4) | 12,02 |

Por tarefa, na execução que entregou: T1 0,51 × 5,26; T2 0,50 × 1,22; T3 0,05 × 1,94; T4 0,39 × 2,27.
Gasto da segunda rodada (repetições, T3 Claude Code, T4 e T4 repetida): US$ 5,51.

## O que este teste NÃO mede

- **O percentual da sua cota semanal** do plano Claude. O "custo equivalente" em dólar é o que o `claude` informa como
  preço de API; é só uma aproximação de quanto da cota foi consumido.
- O consumo da cota do Codex (aparece como US$ 0).
- Qualidade do código além de build e testes: nenhuma nota foi dada; a escolha do diff é sua.
- Variância: uma execução por braço e por tarefa.

## Arquivos

- `t<N>-capataz.patch`, `t<N>-claude.patch`: diff do commit de partida até o resultado (Capataz: após o merge da
  branch de integração; vazio quando não houve entrega).
- `t2-capataz-subtarefas.patch`, `t2-claude-tentativa1-permissao.patch`: entregas parciais, para referência.
- `t<N>-claude.json`, `t<N>-capataz.job.json`: saídas brutas. Logs em `..\logs\`.

## A/B do lead: Sonnet 5.5 × Opus 5.5 (24/11/2026, Capataz `5319dbe`)

Mesmas tarefas e comandos, clones novos (`ocelo-t2-sonnet`, `arco-t4-sonnet`), `skipPlan: false`, lead padrão novo
(`sonnet`, effort `medium`, `MaxTurns` 30, mapa do repo). Braço Opus = repetições anteriores (T2 rep. e T4 rep.).
As duas rodaram ao mesmo tempo.

| Tarefa | Braço | Estado | Conferência independente | Tempo | Custo (US$) | Lead |
|---|---|---|---|---|---|---|
| T2 | Sonnet | ✅ completed | 132 + 471 = 603 passam | 8m33s | 0,5967 | 18 turnos; in 359.948 (cache read 273.868), out 22.507 |
| T2 | Opus | ✅ completed | 603 passam | 2m52s | 0,4975 | 718.328 tokens, out 9.405 |
| T4 | Sonnet | ✅ completed | 4 arquivos, 12 testes; lint (aviso antigo) e build ok; sem skip | 9m16s | 0,2535 | 15 turnos; in 114.881 (cache read 66.539), out 5.349 |
| T4 | Opus | ✅ completed | 6 arquivos, 16 testes | 8m58s | 0,3880 | lead 0,3202 + escalonamento 0,0678 |

- Os dois planos Sonnet saíram com uma subtarefa (`atomic`). Na T2 a subtarefa do codex falhou no build e o
  reparo pelo codex (assinatura, US$ 0) resolveu; na T4 não houve reparo.
- Soma: Sonnet 0,85 × Opus 0,89. O ganho do preço de lista se perdeu em turnos e saída na T2.
- Cota (Max, claude.ai › Usage, informada pelo dono): antes 26% (5 h) / 17% (semana); depois 28% / 17%.
  Inclui a conversa de controle. Patches: `t2-capataz-sonnet.patch`, `t4-capataz-sonnet.patch`.

## A/B das configurações do lead (issue #2, 10/12/2026, Capataz `e7c6d10`)

Braços: **A** = padrão atual (`sonnet`, effort `low`, `MaxTurns` 15); **B** = padrão antigo (`sonnet`, effort `medium`,
`MaxTurns` 30); **C** = `Lead:Provider=codex`. Mesmos textos e comandos de T2 e T4 da 1ª rodada, mesmos commits de
partida (Ocelo `01c5959`, Arco `83e3636`), clones locais sem `origin` em pasta temporária. Servidor publicado desta
branch, uma instância por braço (portas 5391–5396, pasta de dados própria, `Lead:ReusePlans=false`), `--plan --change
--workers codex` (o `dsh` não estava no PATH do servidor de teste; na 1ª rodada os planos também escolheram codex).
Os números de B de 24/11 não foram reaproveitados: o Capataz mudou desde `5319dbe` (mapa com símbolos, guarda de CI,
sync de dependências), então B foi rodado de novo.

| Tarefa | Braço | Estado | Entrega (testes) | Tempo job | Lead: custo (US$) / turnos / duração | Lead: tokens in (cache lido / escrito) / out | Total job (US$)¹ |
|---|---|---|---|---|---|---|---|
| T2 | A (1ª) | ❌ failed | barrada pela guarda de CI² | 8m48s | 0,1559 / 6 / 31 s | 109.729 (83.296 / 26.427) / 4.183 | 0,6286 |
| T2 | A | ✅ completed | 132 + 471 = 603 passam; nomes de runtime mantidos | 7m59s | 0,1684 / 5 / 27 s | 78.272 (47.046 / 31.222) / 3.877 | 0,5790 (sem reparo) |
| T2 | B | ✅ completed | 603 passam; trocou o `ServiceName` do serviço Windows para `Ocelo` | 15m49s | 0,2633 / 12 / 48 s | 223.800 (176.991 / 46.799) / 5.836 | 0,7610 (reparo codex 0,0744 + escalonamento Claude 0,1982) |
| T2 | C (1ª) | ❌ `needs_human` | worker parou: plano com lista fechada de arquivos e "pare se não couber" | 14m52s | 0,0900³ / — / 87 s | 135.577 (102.784 / 0) / 1.416 | 0,1704 |
| T2 | C | ✅ completed | 603 passam, mas **mudou comportamento**: `SetApplicationName`, propósitos do Data Protection e `ServiceName` viraram `Ocelo` | 11m15s | 0,1246³ / — / 108 s | 118.299 (82.560 / 0) / 4.482 | 0,3808 (reparo codex 0,1167) |
| T4 | A (1ª) | ❌ failed | barrada pela guarda de CI² | 5m33s | 0,1211 / 9 / 21 s | 68.982 (47.397 / 21.581) / 3.002 | 0,3518 |
| T4 | A (2ª) | ❌ `needs_human` | ambiente⁴ (`NODE_ENV=production`) | 12m31s | 0,1580 / 13 / 30 s | 113.849 (86.383 / 27.460) / 3.954 | 0,5267 |
| T4 | A (3ª) | ❌ `needs_human` | ambiente⁵ (npm quebra no lockfile) | 17m27s | 0,2191 / 9 / 49 s | 107.238 (66.710 / 40.522) / 5.029 | 0,8600 |
| T4 | B | ❌ `needs_human` | worker não pôs as devDependencies que o plano pedia; reparos falharam | 17m59s | 0,1935 / 17 / 32 s | 119.249 (85.223 / 34.020) / 4.890 | 0,6941 |
| T4 | C (1ª) | ❌ `needs_human` | ambiente⁴ | 14m47s | 0,0724³ / — / 48 s | 80.671 (50.688 / 0) / 734 | 0,3960 |
| T4 | C (2ª) | ❌ `needs_human` | ambiente⁵ | 12m53s | 0,0646³ / — / 28 s | 50.568 (22.912 / 0) / 701 | 0,4862 |

1. Total do job pelo Capataz: inclui o codex (worker, reparo degrau 1 e lead C) a preço de tabela
   (`CodexPrice`), que é assinatura e não sai em dólar. Dinheiro de verdade só no lead Claude e no escalonamento
   (degrau 2, Claude).
2. Os dois planos de A mandaram mexer em `.github/workflows/*.yml` (T2: referências ao `.slnx`; T4: passo `npm test`
   no CI) e a guarda nova (`ProtectedFiles:Ci`, `9d7a1f4`) recusou, porque o pedido não fala de CI. **O prompt do lead
   não diz que CI é protegido**: qualquer braço cairia nisso. As rodadas seguintes usaram `ProtectedFiles:Ci=false`
   nos três braços, para comparar só o lead.
3. Lead Codex: custo equivalente de assinatura (US$ 0 real); o Codex não informa turnos.
4. O ambiente desta sessão exporta `NODE_ENV=production`, que chegou ao servidor: `npm ci` pulou as devDependencies e
   o `tsc -b` não achou `vite/client`. Corrigido nas rodadas seguintes (`NODE_ENV` removido ao subir o servidor).
5. `npm install --package-lock-only` e `npm ci` (npm 10.9.3) quebram com `Cannot read properties of null (reading
   'edgesOut')` (`#loadPeerSet` do arborist) assim que o `package.json` ganha vitest 4 + Testing Library + jsdom;
   reproduzido à mão fora do Capataz. Não depende do lead: A e C caíram no mesmo erro com planos equivalentes.

- **T4 não mede entrega hoje.** Nenhum braço entregou, e as causas são de ambiente (4, 5) ou do worker (B); os quatro
  planos Claude/Codex da T4 eram equivalentes (Vitest + Testing Library + jsdom, `renderWithProviders`, testes de
  `dates`/`quantity`/`HabitCheckInCard`/`LoginPage`), exceto A (2ª), que escolheu um runner sem dependências
  (`node:test`). Da T4 só valem custo, turnos e tokens do lead.
- **T2 é o dado de qualidade.** A: plano de 1 subtarefa que lista os nomes de runtime a manter (serviço Windows,
  `SetApplicationName`, propósitos do Data Protection), entregou sem reparo. B: o plano também listava esses nomes, mas
  gastou 12 turnos, quase 3× os tokens de entrada de A, e a entrega precisou de reparo e escalonamento (os testes renomeados
  foram restaurados pela guarda de testes e a integração falhou antes); trocou o nome do serviço. C: plano curto (790
  caracteres contra ~2.300 de A e B), sem nenhuma proteção de runtime; na 1ª vez travou o worker, na 2ª entregou com
  testes verdes mas trocou o nome de aplicação e os propósitos do Data Protection, o que deixa ilegíveis os segredos
  já cifrados numa instalação existente. Pelo critério do pedido ("Behavior must not change"), C não passa.
- **Custo do lead (Claude), média por tarefa:** A 0,1645 (5 execuções, 5–13 turnos, média 8,4) contra B 0,2284
  (2 execuções, 12–17 turnos, média 14,5): B custa ~40% mais e usa ~1,7× os turnos, sem planos melhores. A 24/11, B (então padrão) fez 18 e 15
  turnos, US$ 0,60 e 0,25 por job.
- **Cota Claude:** não mensurável. A conta estava em uso por outras sessões: a janela de 5 h foi de 59% a 104% entre
  15:00 e 15:26 UTC com só ~US$ 0,60 deste teste; dois degraus 2 (Claude) de C rodaram com a cota estourada e voltaram
  sem tokens. `planAttempts[].quota` só traz o "depois" na primeira chamada de cada servidor. Depois do reset (19:40
  UTC), A (3ª) e B saíram em 18–19% (5 h) e 14% (semana).
- **Tempos:** só indicativos. Até 5 jobs rodaram ao mesmo tempo, e nas rodadas da tarde o `AutoConcurrency` limitou
  cada servidor a 1 worker por falta de RAM (o T2 de C esperou 11 min pela vaga).
- Gasto real (Claude): leads US$ 1,28 + escalonamentos US$ 0,50 = **US$ 1,78** (mais o roteador haiku, não somado).

**Decisão:** manter o padrão `LeadOptions` (`sonnet`, effort `low`, `MaxTurns` 15). Effort `medium` com 30 turnos
custou mais, explorou o dobro e não planejou melhor; o lead Codex é o mais barato (assinatura), mas omitiu os
cuidados que a tarefa exigia e entregou uma mudança de comportamento — fica como `Lead:Fallback`, não como padrão.
Achados para corrigir à parte: o prompt do lead não avisa que CI é protegido (A falhou nas duas tarefas por isso) e o
servidor repassa `NODE_ENV` do ambiente aos comandos de verificação.
