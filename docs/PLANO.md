# Capataz: plano e estado

## Situação em 28/12/2026

- Itens abertos por categoria (conferidos no HEAD `8e36930d`); o resto do arquivo é registro datado.
- Medição: #89, #90, #91 e #92 (B2); guarda de orçamento com worker real (D); `Lead:Effort`/`MaxTurns` e lead Codex (E, lead mais barato).
- Feito no plano de pendências (28/12): parte limitada do #92 (checagem de testes, T5, desligada por padrão). Falta código: envio de tarefa entre máquinas (E, não confirmado que exista).
- Decisão do dono/uso real: ligar o assessor (F3, concordância registrada de 25%); Copilot sem plano que libere modelos (E).
- Falta conferir: `serve` em segundo plano no Windows (D); `--include-uncommitted` já tem teste (`CliConfigPrecedenceTests`, `ContinuationAndMergeTests`).

> Atualizado em 23/12/2026 (agente generalista: seções 3, 4, 5 e 7G). Cópia do plano mantido no vault Obsidian
> (`03 - Carreira & Tech/Projetos/Roteador de IAs.md`). Em caso de divergência, vale o vault.
> Marcadores: ✅ medido ou decidido · 💭 hipótese ou proposta · ❓ não definido ou sem prova.

## 1. O que é e por quê

**Problema.** A cota semanal do Claude Max (US$ 100/mês) esgota toda semana. Os orquestradores prontos
(Orca, Alethe) são pesados e trazem recursos que não são usados.

**Meta.** Descer do Max para o Claude Pro antes da cobrança de **10/12/2026**, sem parar de produzir.
Teto de gasto total com IA: **US$ 50 por mês** (Claude Pro US$ 20 + ChatGPT Go US$ 8 + API).

**Direção (corrigida em 26/11/2026).** Um decisor autônomo: qualquer pedido, em texto livre, vira a escolha
de provedor, modelo e esforço e a decisão entre responder direto, mandar para um worker ou planejar e dividir
em subtarefas. "Um modelo forte orquestra modelos baratos" foi um exemplo dado em 24/11, não a direção.

**O que existe hoje (primeira forma da direção).** Um modelo forte só planeja; modelos muito mais baratos
escrevem o código; quem decide se está certo são os testes.

- **Lead**: lê o pedido, quebra em subtarefas, não edita nada. Hoje é o Claude (`claude -p`).
- **Worker**: um CLI de agente rodando sem interface, que recebe uma subtarefa e edita arquivos.
  Hoje: DSH com DeepSeek (API paga por token) e Codex CLI (assinatura ChatGPT Go).
- **Backend**: integra as branches, roda build e testes, repara e entrega uma branch pronta para merge.

## 2. Decisões (24/11/2026, salvo indicação)

| Decisão | Motivo |
|---|---|
| **26/11:** direção é o decisor autônomo; "forte orquestra o barato" era exemplo | Correção do Davi |
| **26/11:** depois da decisão do downgrade (09/12), entram as camadas da seção 7F; gateway e supervisor genérico ficam fora | O Capataz já cobre Intake, Planner, Scheduler e testes como juiz; construir antes de 09/12 gastaria cota do Claude na semana que mede o uso |
| Backend central; CLI e Web UI como entradas; MCP depois | Não depender do Claude como ponto de entrada |
| C#/.NET (ASP.NET Core, SSE, SQLite, EF Core) | Stack principal; nada no desenho exige outra linguagem |
| Binário local em cada máquina, direto nas pastas locais, sem depender do GitHub | Evita push e fetch a cada ciclo |
| Primeiro alvo: PC com Windows; Linux depois, com o mesmo binário | É onde o trabalho acontece |
| Tem que ser leve: sem Electron, sem build de front-end, worker como processo sob demanda | Crítica aos orquestradores atuais |
| Workers no MVP: DeepSeek (DSH headless) e Codex CLI | Copilot e Antigravity ficam para depois |
| DSH usado como processo externo, não portado para C# | Portar o loop seria reescrever o harness |
| Cada subtarefa numa git worktree isolada; o Capataz nunca toca na branch do usuário | Paralelismo sem colisão; entrega é uma branch de integração |
| O worker só edita; quem roda build e testes é o backend, em worktree limpa, com timeout | No M0 um agente ficou 30 min preso rodando testes dentro do sandbox |
| Os testes são o juiz; o lead não revisa diff | No primeiro job real o lead custou ~97% do total |
| Falha vai para reparo em dois degraus (worker barato, depois worker Claude) e então para o humano | Limita o gasto com o modelo caro |
| Worker Claude só para escalonamento, fora do alcance do lead | Senão o lead manda tudo para o modelo caro |
| Concorrência padrão: 2 workers | Cada worker passa de 1 GB de RAM |
| Orçamento mensal de dinheiro real e limite de chamadas ao Claude | Teto de US$ 50/mês |
| Web UI: envio com texto, caixa "Planejar antes" (desmarcada por padrão) e botão de pasta | A ideia do produto é simplificar o envio |

## 3. Como funciona hoje

1. O pedido entra pela CLI (`capataz run`) ou pela Web UI.
2. Com plano: o lead devolve subtarefas com dependências e worker atribuído. Sem plano (`skipPlan` na API e
   na Web UI, `capataz run --skip-plan` na CLI): uma subtarefa, sem chamar o lead.
3. Cada subtarefa roda num worker, numa worktree e branch próprias (`capataz/job-{id}/{subtarefa}`).
4. O backend commita, verifica o build da subtarefa e, no fim, une tudo em
   `capataz/job-{id}/integration` e roda o comando de teste do job numa worktree limpa.
5. Falhou: reparo no degrau 1 (worker barato) e degrau 2 (worker Claude). Esgotou: `needs_human`, com as
   branches preservadas.
6. Estado derivado de um log de eventos append-only em SQLite; o mesmo log alimenta CLI e Web UI por SSE.
7. Extras opcionais: `--race 2|3` (N workers de famílias diferentes resolvem o mesmo pedido, o crítico e os testes
   escolhem o vencedor, `Capataz:Race`); roteamento por contexto (`Capataz:ContextRouting`, `MaxContextTokens` padrão:
   dsh 1.000.000, codex 272.000, claude 1.000.000); reprodução de bug (`--repro`/`--no-repro`, `Capataz:Repro`,
   `testFilePatterns` no `.capataz.json`), que segura o auto-merge se os testes novos passam sem a correção.

8. Nem todo job entrega código (`kind`): `motion` (vídeo), `document` (PDF) e `general` (texto e dados). Neles quem julga não é o
   comando de teste, e sim as checagens do tipo e um crítico, visual ou de texto. Detalhes: `docs/kinds.md`.

Detalhes de API e eventos: `README.md`.

## 4. Marcos

| Marco | Estado | Onde está o resultado |
|---|---|---|
| M0 Provas no Windows (Codex, DSH, `claude -p`) | ✅ 24/11 | Nota do vault, "Resultado do M0" |
| M1 Esqueleto do backend, worker Codex, verificação pelo backend | ✅ 24/11 | `docs/M1-acceptance.md` |
| M2a Jobs: lead, subtarefas, agendador com dependências, worker DSH | ✅ 24/11 | `docs/M2a-acceptance.md` |
| M2b Integração, testes do job, reparo e escalonamento | ✅ 24/11 | `docs/M2b-acceptance.md` |
| M3 CLI, Web UI, estatísticas, orçamento, binário | ✅ 24/11 (CLI provada em uso real) | `docs/M3-acceptance.md`, `docs/M3-ui-acceptance.md` |
| M4 Comparação com o Claude Code e medição do Pro | ✅ Parte 1 (24/11) · ❓ Parte 2 sem registro de cota até 08/12 | Seção 6 |
| M5 Só DSH como worker, velocidade e custo do lead | ✅ 25–26/11 | `docs/M5-dsh/` |
| Decisão do downgrade Max → Pro | ✅ 19/12/2026: fica no Max (saiu e voltou); a semana de uso não foi medida | Seção 6 |
| M6 Decisor autônomo (camadas da arquitetura de 23/11) | ✅ itens 1, 2, 4 e 5 (26/11) · 🔄 item 3 em sombra | Seção 7F |
| M7 Agente generalista: vídeo, documento, texto e pasta sem git | ✅ medido em 23/12, em duas rodadas · ❓ vídeo narrado sem prova | Seção 7G, `docs/M-generalista/relatorio.md` |

**Entregue depois de 26/11** (pelos commits): lead DeepSeek via DSH, telemetria completada e tela Estatísticas,
pull e push pelo servidor, worker Antigravity, grid de sessões e inbox na Web UI, failover entre workers, revisor
opcional de diff, `AcpWorker`, servidor MCP, webhooks, planejar e executar (`/planejar`, `/executar`) e merge
automático por projeto. Detalhes no README.

## 5. Números medidos

| O quê | Valor | Fonte |
|---|---|---|
| Testes automatizados | 896 passam, 7 pulados (os reais) | `dotnet test`, 08/12 |
| RAM do servidor parado | ~80 a 88 MB | M1, M3 |
| Pico de RAM da árvore durante um job | 710 MB | M3 |
| RAM por worker | Codex 962 MB, DSH 1.266 MB | M0 |
| Job real pela CLI (repo de teste) | 1m39s, US$ 0,1534 (lead 0,1463; workers 0,0046; reparo 0,0026) | Uso real de 24/11 |
| Custo do lead por plano, repo de teste | US$ 0,14 a 0,25 | M2a, M2b, M3 |
| Custo do lead por plano, projeto real | US$ 0,33 a 0,49 | M4 |
| Custo dos workers DSH por job | US$ 0,002 a 0,05 | M2a a M4 |
| Worker Claude de escalonamento | US$ 0,017 (repo de teste); US$ 0,12 por chamada (projeto real) | M2b, M4 |
| Agente generalista, 1ª rodada | 13 de 15 pedidos entregues, 9 verificados (2 com erro no conteúdo), US$ 3,55 | `docs/M-generalista/relatorio.md`, 23/12 |
| Agente generalista, depois das correções | 8 de 8 entregues, 6 verificados, nenhum com erro de conteúdo visto; US$ 2,33 com três jobs extras | idem |
| Binário publicado (win-x64) | ~107 MiB, mais 8 arquivos na pasta | M3 |

Os custos do Claude são o equivalente de API que o `claude` informa; na assinatura eles saem da cota.
O custo do DSH é estimado pela tabela de preços. O Codex aparece como zero (assinatura).

## 6. M4: o teste que decide o downgrade

Pergunta: o uso cabe no Claude Pro com o Capataz? O Pro tem 1/5 do Max, na semana e na janela de 5 h.

### Parte 1: cinco tarefas, Capataz × Claude Code sozinho

Rodada em 24/11/2026 em clones descartáveis. **Parcial**: parou em US$ 9,16 do teto de US$ 10.
Uma execução por braço e por tarefa: indício, não benchmark.

| # | Tarefa | Capataz | Claude Code sozinho |
|---|---|---|---|
| 1 | Feature no Ocelo: avisos por Telegram e e-mail | ✅ entregou, 627 testes, 4m36s, US$ 0,51 | ✅ entregou, 629 testes, 12m32s, US$ 5,26 |
| 2 | Refactor no Ocelo: renomear para Ocelo | ❌ `needs_human`, US$ 0,62 → **repetida após B1–B4: ✅ entregou, 603 testes, 2m52s, US$ 0,50** | ✅ entregou, 603 testes, 2m56s, US$ 1,22 |
| 3 | Bug no Capataz: testes que estouram timeout sob carga | ❌ sem entrega, US$ 0,03 → **repetida: ✅ entregou (reparo `max_steps`), 270 testes, 5m02s, US$ 0,05** | ✅ entregou, 270 testes, 5m33s, US$ 1,94 (mesma solução) |
| 4 | Testes no Arco: unidade e componente no frontend | ❌ `needs_human`, US$ 0,36: lockfile (B5) → **repetida após B5: ✅ entregou, 16 testes, 8m58s, US$ 0,39** | ✅ entregou, 59 testes, 6m09s, US$ 2,27 |
| 5 | Docs no Capataz: README | pulada: já estava atualizado | |

Totais da 1ª rodada: Capataz 3 execuções, 1 entrega, US$ 1,16. Claude Code 3 execuções, 2 entregas, US$ 7,80.
Com repetições, T3 e T4 (24/11): Capataz 7 execuções, 4 entregas, US$ 2,46; Claude Code 5 execuções, 4 entregas,
US$ 12,02. Depois de B1–B5 o Capataz entregou as 4 tarefas, custando entre 1/40 (T3) e 41% (T2) do Claude Code.
Entrega menos (T4: 16 testes contra 59; T1: 9 arquivos contra 19), o que conta a favor quando o pedido é estrito.

Leitura 💭: onde entrega, o Capataz custa um décimo e faz só o que foi pedido (9 arquivos contra 19).
As duas falhas eram defeito do orquestrador (B1 e B2); corrigidos, T2 e T3 entregaram na repetição de 24/11. Com as repetições: Capataz 3 de 3 entregas no próprio braço.

Falta: T3 no Claude Code, a T4, e a escolha de qual diff da T1 seria usado de verdade
(`t1-capataz.patch` × `t1-claude.patch`).

### Parte 2: uma semana de uso normal (25/11 a 01/12)

| Dia | % da semana no fim do dia | Bateu no limite de 5 h? | Jobs no Capataz | O que mais gastou |
|---|---|---|---|---|
| 25/11 | | | 15 | |
| 26/11 | | | 4 | |
| 27/11 | | | 1 | |
| 28/11 | | | 0 | |
| 29/11 | | | 0 | |
| 30/11 | | | 0 | |
| 01/12 | | | 13 | |

08/12/2026: a semana passou sem registro de cota. A coluna de jobs vem de `capataz stats` (dias em UTC); as demais
dependem do histórico em claude.ai › Usage. De 25/11 a 08/12: 39 jobs, 31 aprovados (79%), US$ 1,67 em dinheiro.
Esses números não medem a cota do Max gasta fora do Capataz.

### Regra de decisão 💭

| Semana no Max fechou em | Decisão |
|---|---|
| Até ~16%, sem sessão acima de ~20% da janela de 5 h | Desce para o Pro |
| Entre 16% e 30% | Desce só se o excesso for trabalho que dá para tirar do Claude |
| Acima de 30% | Fica no Max e ataca o custo do lead antes de tentar de novo |

❓ Conferir na página de cobrança, antes de 09/12, quando o downgrade passa a valer.

## 7. Backlog

Cada item está escrito para virar uma issue: título, por quê e critério de pronto.

### A. Antes de gastar mais no M4

- [x] **B1. Limite de passos do DSH tratado como falha com reparo.** ✅ 24/11, com testes.
  O worker reporta `StepLimitHit` (não mais timeout); o trabalho parcial é commitado na branch; a subtarefa
  falha com `max_steps: ...` e vai para reparo (gatilho `max_steps`), que continua de onde parou. Um reparo
  que também bate no limite ainda tem o parcial commitado e verificado.
- [x] **B2. Mudança atômica não pode ser decomposta.** ✅ 24/11, com testes e prova real (T2 repetida entregou).
  O plano tem `atomic` (mudança acoplada: exatamente uma subtarefa, o validador recusa o contrário) e cada
  subtarefa tem `verifyAlone` (com `false`, o build isolado é pulado e a verificação fica para a integração).
- [x] **B3. Limpar o ambiente ao subir o `claude`.** ✅ 24/11, com testes.
  Lead e worker Claude removem `ANTHROPIC_API_KEY`, `CLAUDECODE` e `CLAUDE_CODE_*` (menos
  `CLAUDE_CODE_OAUTH_TOKEN`, que é o login da assinatura). O `doctor` avisa quando estão definidas e não conta
  mais `ANTHROPIC_API_KEY` como login. (O `ANTHROPIC_API_KEY` já era removido antes.)
  ❓ Conferir no Console da Anthropic se a T1 foi cobrada na chave.
- [x] **B4. Mensagem de commit das subtarefas.** ✅ 24/11, com teste. O assunto é `capataz: <título da subtarefa>`.
- [x] **B5. Tarefa que adiciona dependência não tem quem instale.** ✅ 24/11, com testes e prova real (T4 repetida
  entregou). `Capataz:DependencySync`: regras manifesto + lockfile → comando (padrão npm e pnpm), evento
  `dependencies.synced`, vale para subtarefa e reparo. Descrição original:
  Na T4 o worker declarou pacotes no `package.json` mas não pôde rodar `npm install`; o lockfile ficou incompleto,
  o `npm ci` recusou e os dois degraus de reparo falharam (o Claude, só editando, não mudou nada).
  Pronto quando: depois do worker e antes da verificação, se um manifesto mudou (`package.json`, `*.csproj`,
  `requirements*.txt`...), o backend regenera o lockfile na worktree com um comando configurável (ex.:
  `npm install --package-lock-only`), commita junto e só então verifica; há teste cobrindo; a T4 entrega.

### B. Terminar o M4

- [x] Repetir T2 e T3 no Capataz depois de B1 e B2. ✅ 24/11: as duas entregaram (US$ 0,54 no total).
- [x] Rodar T3 no Claude Code e a T4 nos dois braços. ✅ 24/11, US$ 4,58; o Capataz falhou na T4 (B5).
- [x] Preencher a Parte 2 e aplicar a regra de decisão (issue #1).
  ❌ 19/12: encerrado sem a medição. O plano voltou a ser o Max; a tabela não foi preenchida e a regra não foi aplicada.

### B2. Provar que o Capataz se paga (18/12/2026)

As comparações do M4 e do M5 usaram lead do Claude; a configuração atual (leads Gemini e grátis) não foi comparada.

- [ ] Teste pareado da configuração atual contra o Claude Code sozinho, com 6 a 8 tarefas reais (issue #89).
  🔄 25/12: braço do Claude pronto; o do Capataz espera a fila da B5 (`docs/B6-claude-direto/relatorio.md`).
- [ ] Tarefa com várias issues: defeitos de segurança e de integração passam pela verificação (issue #90).
  🔄 19/12: revisor lê o diff grande em partes, sem corte. A repetição das três issues não entregou (`docs/B2-medicao/relatorio.md`).
- [ ] Plano raso quando o lead não é o Claude: medir os leads atuais e corrigir (issue #91).
  🔄 19/12: medidos; planos bons, falhava a cobertura. Regras novas no lead; ainda faltou 1 tela de 8 (`docs/B2-medicao/relatorio.md`).
- [ ] Pedido de testes entrega cobertura pequena: 16 testes contra 59 na T4 do M4 (issue #92).
  🔄 19/12: 16 testes pegam 7 de 20 quebras, os 59 do Claude pegam 13. A repetição trouxe mais testes, mas com 61 falhando (`docs/B2-medicao/relatorio.md`).

### C. Interface

- [x] **Área de envio da Web UI sem campos de comando.** ✅ 24/11. Detecção (.NET, Node, Python, Rust, Go) com
  precedência `.capataz.json` → salvo → detectado; linha discreta editável; job sem teste termina
  "concluído sem verificação" (`unverified`). Detalhes e capturas: `docs/M3-ui-acceptance.md`, `docs/ui/`.
- [x] **Opção de pedido sem plano na CLI.** ✅ 24/11: `capataz run --skip-plan`.
- [x] **Web UI em conversa e CLI interativa.** ✅ 25/11. Pedidos como fios com cartões ao vivo, composer com
  comandos `/`, mensagem no fio = continuação (`continuesFrom`), merge pela UI (`POST /jobs/{id}/merge`, só a
  pedido, `git merge --no-ff`); `capataz` sem argumentos num terminal abre a sessão interativa. Rodar o servidor
  pelo código: `dotnet run --project src/Capataz.Server -c Release -- serve`. Detalhes: README e
  `docs/M3-ui-acceptance.md`; capturas `docs/ui/conversa-*.png`.
- [x] Conferência visual da Web UI com capturas em `docs/ui/`. ✅ 08/12 (#3): `UiCapture` (Playwright com o Edge do
  sistema) gera detalhe do pedido, sem verificação, pedido escalado e edição de comandos (docs/M3-ui-acceptance.md). 🔄 24/11: Edge headless funciona
  (`msedge --headless=new --screenshot`); feitas as duas capturas da área de envio. Faltam as telas que exigem
  clique ou job real (detalhe do pedido, edição de comandos, "concluído sem verificação").

### D. Sem prova real

- [ ] Guarda de orçamento com worker de verdade (só testada com workers falsos).
- [ ] `--include-uncommitted` e o `serve` em segundo plano no Windows.
- [x] Rodar no Linux (compila, nunca foi executado).
  ✅ 19/12: o CI publica e sobe o servidor no Ubuntu; passou. Job real com Codex já tinha passado em 10/12 (README, "Linux").
- [x] Testes de fluxo sensíveis à carga da máquina (é a T3 do M4). ✅ 08/12 (#7): prazo único de 5 min nas esperas
  (`TestTimeouts.Flow`), limite do `RemoteChecker` folgado nos testes e o teste do índice temporário deixa de contar
  arquivos de outras execuções. Três suítes em paralelo passam.

### E. Depois do MVP

- [ ] **Lead selecionável e mais barato.** O plano é mais de 95% do custo de um job.
  Feito: lead Sonnet com esforço medium e `--max-turns` (Opus só nas tentativas seguintes); mapa do repo no prompt;
  lead Codex (`Lead:Provider`) e reserva quando o orçamento recusa o Claude (`Lead:Fallback`); classificador que
  pula o plano em pedidos pequenos e escalonamento para job planejado quando o job sem plano falha; `--plan`/`--skip-plan`;
  linha do lead em `capataz stats`.
  **A/B de 24/11 (uma execução por braço, mesmas tarefas, clones limpos):**

  | Tarefa | Lead Opus 5.5 | Lead Sonnet 5.5 (medium) |
  |---|---|---|
  | T2 rename | entregou, 603 testes; lead US$ 0,50, saída 9,4 mil tokens | entregou, 603 testes; lead **US$ 0,60**, 18 turnos, saída 22,5 mil |
  | T4 testes do Arco | entregou, 16 testes; US$ 0,39 (lead 0,32 + escalonamento 0,07) | entregou, 12 testes; **US$ 0,25**, sem escalonamento |

  Soma: Opus US$ 0,89 × Sonnet US$ 0,85, empate na prática. O preço de lista do Sonnet é metade, mas ele gastou
  mais turnos e mais que o dobro de saída na T2 (o risco que a pesquisa apontou).
  **Cota medida (Max, claude.ai › Usage):** os dois jobs Sonnet levaram a janela de 5 h de 26% para 28% e a semana
  ficou em 17%, já incluindo a conversa de controle no meio. Estimativa para o Pro (1/5 do Max): ~5 pontos da
  janela de 5 h por job, ou seja, ~20 jobs por janela; a semana não foi o gargalo. 💭 Uma medição só, arredondada.
  Próximo: testar `Lead:Effort=low` e `Lead:MaxTurns` menor na T2, e o lead Codex (custo zero em dólar).
- [ ] Workers Copilot CLI e Antigravity CLI. ❌ 30/11: Antigravity pelo `CommandWorker` não alterou arquivos
  (permissão de comando negada sem interação; issue #8).
  ✅ 01/12: com regra `permissions.allow` de leitura via `--settings` (exemplo no README), `agy` 1.5.21 concluiu a
  correção simples (`gemini-4-carbon-low`, 1 de 1) e a de três arquivos (sem `--model`, 3 de 3 depois de liberar
  pipes; os logs das duas últimas mostram o padrão da CLI, Gemini 4 Neon High), sem custo. A primeira tentativa de
  três arquivos, sem pipes na regra, escalou para o Claude (US$ 0,035).
  ❌ 01/12, primeira tarefa real (issue #20, neste repositório): o worker e o reparo tentaram comandos com bloco
  `{ }` e subexpressão `( )`, negados pela regra; o Claude resolveu (US$ 0,33). Em 3 chamadas diretas com a
  instrução de não usar o terminal, nenhum comando foi tentado, mas nenhuma editou em 560 s; a repetição citando
  as ferramentas de busca parou na cota individual do Antigravity, sem resultado.
  🔄 01/12, `claude-sonnet-5-5-low` pelo `agy`, com a lista de comandos aceitos no prompt e a regra ampliada (`;` e
  aspas): a #20 passou nos testes em 2 de 2 (38 a 57 s) e o `medium` em 1 de 1, em chamadas diretas. Configurado com
  `Command:Model` e `Command:Instructions`.
  ✅ 01/12, pelo Capataz (`5888ac6`): a #20, a partir de `6623cd6`, passou na primeira tentativa, sem escalada, US$ 0,
  2m56s.
  ✅ 01/12, outras tarefas: #19 (tradução no README) e #18 (aba com a tela Estatísticas aberta) saíram certas na primeira
  tentativa, US$ 0 no worker. A #18 custou US$ 0,335 em reparo e escalada por um comando de teste errado
  (`NODE_ENV=production` no ambiente: usar `npm ci --include=dev`). Falta retestar os Gemini.
  ✅ 01/12, comparação em 5 tarefas reais (`dsh`, Antigravity Sonnet low, Codex; `--worker`, revisão às cegas): aprovadas 2, 3 e 3 de 5; nota média 6,6, 6,3 e
  3,4; tempo do worker em T1 a T3: ~4 min, 46 s e ~2,8 min. O Antigravity passou na tarefa grande, mas na T4 parou sem
  alterar nada (2 de 2). Gemini 4 (reteste na #20): Carbon low e Hydrogen medium passaram, Carbon medium estourou o
  limite, Hydrogen low não compilou; o Sonnet low segue melhor.
  ✅ 01/12, causa da T4 e correção (`9fb7dc6`): o `agy` tentou comandos de leitura negados pela regra
  (`-CaseSensitive:$false`, `Group-Object`), e a negação encerra a sessão. Regra ampliada e `Command:FailOnOutput`
  (a negação reprova a tarefa com `worker_denied` e segue para o reparo); a T4 passou pelo Capataz (7 arquivos, testes
  verdes). 💭 Uma execução. ✅ 08/12 (#8): worker que termina sem alterar arquivo, mas com mensagem, agora
  reprova e vai para o reparo `no_changes` (fora de tarefa só de leitura); a aprovação com aviso acabou.
  ❓ Copilot continua sem teste: 01/12, o Copilot CLI 1.0.118 não libera nenhum modelo para a conta (plano individual por
  cota educacional); o erro é "Model ... is not available" também no terminal do usuário. Aguarda um plano com modelos
  liberados ou uma conta de organização.
  28/12: `CopilotWorker` existe no código (`src/Capataz.Core/Workers/CopilotWorker.cs`); segue sem prova real registrada aqui.
- [x] Tarefa só de leitura. ✅ (#9): modo pergunta e resposta direta na API, na CLI e na Web UI (README, "Question
  mode" e "Direct answer").
- [x] Fila persistente. ✅ 27/11 (#10): tarefa de `/tasks` ainda na fila volta a ela no restart. Um job em execução
  continua falhando como `interrupted`, e `POST /jobs/{id}/resume` o retoma.
- [x] Servidor MCP. ✅ 08/12: `capataz mcp` (`222ab70`).
- [x] P1 do orquestrador. ✅ 09/12: seletor da corrida em camadas (teste de reprodução, testes adicionados, tamanho do diff
  com `Race:TieTolerance`, juiz de empate de outra família), scout opcional por subtarefa (`Scout`, `--scout`), revisor de
  onda (`WaveReview`), brief completo (`decisions`, arquivos fechados, regras de esforço) e sobreposição de pastas no
  validador de plano. Contagem de testes: 1673 (1666 passam, 7 ignorados).
- [ ] Enviar tarefa de uma máquina para outra; cliente desktop.
  28/12: o cliente desktop existe (`src/Capataz.Desktop`); o envio entre máquinas não foi confirmado.
- [x] Conferir se o nome Capataz está livre no NuGet antes de publicar como `dotnet tool`. ✅ 19/12: livre.

### F. Decisor autônomo (M6, implementado em 26/11/2026)

Base: arquitetura "Decision Engine" da pesquisa de 23/11/2026 (no vault: `99 - Arquivo/Inbox integrado/2026-11-23 -
Pesquisa de roteadores de IA e boas práticas.md`, seção "Arquitetura revisada"). Quadro:
https://claude.ai/artifact/MNxwe5GQHptRefncjX2TZd. Camadas que o Capataz já tem: Intake (CLI, Web UI, backend),
Planner (lead), Scheduler (worktrees, concorrência), Supervisor (testes como juiz, reparo) e telemetria de custo.
Em ordem:

- [x] **1. Registry de política e catálogo** (determinístico, sem IA). Workers com capacidades (código, ferramentas,
  contexto), custo, cota medida e se a cota é de assinatura ou de API; `ClaudeUsage` e `CodexUsage` num catálogo
  que o decisor consulta. Pronto quando: o decisor só escolhe workers disponíveis e dentro do orçamento, e
  Copilot ou Antigravity entram só com uma entrada no catálogo.
  ✅ 26/11 (`bd9074b`): `Capataz:Workers` e `CommandWorker`, cobertos por teste. ❓ Copilot e Antigravity reais não
  foram rodados; pelo `CommandWorker` não há leitura de tokens nem custo.
- [x] **2. Resposta direta como caminho próprio.** Três saídas: responder direto, worker único ou planejar.
  Pronto quando: um pedido sem alteração de arquivo termina com resposta, sem worktree.
  ✅ 26/11 (E5): `DirectAnswer` ligado por padrão, testado com worker falso; o sandbox `read-only` do Codex negou a
  escrita no Windows (codex-cli 0.169.0, uma execução, repositório em `%TEMP%`). Limites no README.
- [ ] **3. Assessor por regras primeiro.** Estender o decisor de entrada (hoje só plano ou sem plano) para escolher
  worker e esforço. Uma semana em dry-run, só registrando o que escolheria; comparar com a escolha do Davi;
  só então decidir sozinho. Classificação por modelo só como sugestão.
  🔄 26/11 (`509af87`): assessor em sombra e `capataz stats --advisor`, com testes. Falta o uso: ligar `on` só com
  20 decisões ou mais, 80% de concordância e nenhum `claude` sugerido onde foi escolhido um worker barato
  (o relatório usa o mês atual; acumular com `--from`).
  08/12: 20 decisões, concordância 5/20 (25%): não liga. 💭 Das 15 divergências, 12 são de 01/12, todas com
  `antigravity` no lugar de `dsh`; se foram escolhas forçadas de teste, não deveriam contar.
  🔄 08/12: modo `Capataz:Router:Advisor = "bandit"` (Thompson sampling; desligado, o padrão segue `shadow`, que só
  grava o rastro) e circuit breaker novo (chaves de execução e de cota, meio-aberto, aberturas de auth/cobrança
  persistidas em `health.json`). Falta uso real.
- [x] **4. Telemetria de rota planejada × efetiva, com o motivo.** Sem isso não dá para avaliar o item 3.
  ✅ 26/11 (`7120b0a`): rota em eventos existentes, no `status` e no `stats`, com testes.
- [x] **5. Um dono só** para a escolha de modelo e os retries de cada chamada.
  ✅ 26/11 (`90c6bfa`): `ModelPolicy`; o limite de chamadas Claude do reparo vale após restart.

Fora por agora:
- ❌ **Gateway** (OmniRoute, CCR, LiteLLM): só faz sentido com dois ou mais provedores por API. 💭 CCR serviria
  para rodar o Claude Code com DeepSeek como worker alternativo ao DSH, só se o DSH voltar a falhar; nunca para
  o lead nem para o login de assinatura.
- ❌ **Supervisor genérico:** os testes cobrem código; entra só junto com tarefas sem teste (item 2).
  ✅ 23/12: as tarefas sem teste vieram com checagens e críticos por tipo de entrega (7G), sem um supervisor genérico.

### G. Agente generalista (M7, dezembro de 2026)

O job entrega também vídeo, PDF, texto e dados, inclusive em pasta sem git. Como funciona: `docs/kinds.md`; chaves:
`docs/config.md`; medição: `docs/M-generalista/relatorio.md`.

- [x] **Tipo `general`.** Os workers escrevem os arquivos em `out/`, e o crítico de texto lê a entrega contra o pedido.
  ✅ 23/12: 3 de 3 entregues e verificados na 1ª rodada, um com dado errado; 3 de 3 depois das correções.
- [x] **`FactualAudit`** (estágio `facts`): contato que nenhuma fonte tem bloqueia; data e número só avisam.
  ✅ 23/12: 39 avisos, todos falsos, na 1ª rodada; 2 depois. ❓ Ainda não apontou nenhum erro real em job.
- [x] **Guarda contra regressão no reparo.** Reparo que piora as checagens sai da branch. ❓ Não agiu na 1ª rodada; duas
  pioras vistas a olho não geram achado de checagem.
- [x] **Arquivo fora do lugar.** Só bloqueia quando a entrega falta e o pedido não fala do arquivo; no resto, avisa e deixa o
  job sem verificação. ❓ Não agiu em job real.
- [x] **Narração.** Quem decide se há voz é o plano, e não as palavras do pedido; sem o pacote de voz o job para antes dos
  workers. O primeiro vídeo narrado saiu verificado na 3ª rodada; a duração pedida ainda é ignorada.
- [x] **Ajustes depois da 2ª rodada:** o crítico visual sabe qual quadro é entrada de cena (reprovou 2 de 3 vídeos bons por
  um deles), e o de texto recebe os arquivos da pasta citada com barra. Conferidos na 3ª rodada, um job de cada.
- [x] **`opencode` fora do ar.** Desiste em até 90 s: 82 s na primeira chamada e 30 s na seguinte, contra cerca de 9 minutos.
- [x] **Contato que ninguém deu** fica "a confirmar", sem canal inventado: 3 de 3 jobs reais.
- [x] **Contrato e partes fora da raiz.** O `BRIEF.md` e as partes de um texto longo ficam em `.capataz-work/`; o `BRIEF.md`
  do usuário é lido e não muda. Conferido num job real de 5 partes.

## 8. Custos e provedores

**DeepSeek, API oficial** (por 1 milhão de tokens, fora do pico / no pico; consulta de 24/11/2026):

| Modelo | Entrada com cache | Entrada sem cache | Saída |
|---|---|---|---|
| `deepseek-flash` | US$ 0,003 / 0,006 | US$ 0,15 / 0,30 | US$ 0,60 / 1,20 |
| `deepseek-v4-pro` | US$ 0,022 / 0,044 | US$ 0,66 / 1,32 | US$ 1,98 / 3,96 |

- Pico: 01:00–04:00 e 06:00–10:00 UTC, de segunda a sexta. Em Brasília: 22h–01h e 03h–07h.
- Pré-pago; o saldo recarregado não expira e funciona como teto.
- Recarga real de 24/11: US$ 5 de saldo foram cobrados como US$ 5,30 e saíram por R$ 31,84, ou seja,
  ~R$ 6,37 por dólar de saldo. ❓ Origem dos US$ 0,30 (provável taxa de conversão).

**Serverspace** (revenda em reais) 💭: Flash a R$ 1,10 de entrada e R$ 2,10 de saída por 1M, com Pix e
nota fiscal. ❓ Não informa preço de cache, tool calling, versão do modelo nem se é proxy. Só compensa
com cache barato; tool calling é requisito para o DSH.

**Assinaturas:** o Max dá 5× o Pro, na janela de 5 h e na semana. O Codex CLI funciona no ChatGPT Go por
uso real, com franquia sem número publicado.

## 9. Prompts e desenho guardados

- `docs/prompts/web-ui-envio.md`: ajuste da área de envio da Web UI, rodado em 24/11/2026, resultado em
  `docs/M3-ui-acceptance.md` (seção "Área de envio sem campos de comando").
- `docs/ui-reference.html`: desenho aprovado da Web UI.
