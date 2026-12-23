# Rodada B4: o caminho do agente que chama o Capataz por MCP (23/12/2026)

Mede as mudanças da espera viva, do plano do chamador, da pergunta do worker, da sessão viva em código e do
`node_modules` por ligação, contra as metas da Fase 6 do plano `2026-12-23-melhorias-mcp-agentes.md` e a linha de base da
B3 (`docs/B3-velocidade/`). Um programa falou por stdio com o `capataz mcp` instalado; os jobs rodaram no servidor real.
Uma execução por caso, salvo onde está dito: indício, não benchmark.

## Metas

| Métrica | B3 | Meta | B4 |
|---|---|---|---|
| `worktree.setup` com `node_modules` | 74,9 s (p50) | < 3 s | **0,18 a 0,59 s** (6 preparos em jobs reais, 126 pacotes) |
| Acordar com pergunta do worker | 300 s | < 2 s | **0,12 s** |
| Timeout de inatividade MCP | recorrente | 0 | **0**: três esperas de 14 a 18 min do Claude Code, cada uma numa só chamada |
| Assinatura nova que quebra teste antigo (CS7036) | 15 min de reparo | 0 | **0 reparos**: `tests.updated`, job concluído |
| Chamadas MCP por job concluído | ~5 | ~3 | 2 a 3 no roteiro (criar, esperar, merge); no agente não dá para medir, nenhum job concluiu |
| Agente + Capataz mais rápido que o agente sozinho | não | sim | **não atingida**: 60 min sem entrega × 10min28s |

- **Ligação e arquivos declarados.** Um job com `skipPlan` e sem `files` também ligou o `node_modules` (0,22 s). A cópia
  só volta quando a tarefa declara `package.json` ou lockfile, ou nos casos de `docs/config.md`.
- **Chamadas por job.** O roteiro não leu o diff; com a leitura são 3 a 4. O agente fez uma criação e uma espera por job.
- **Assinatura nova.** Um caso só, num repositório de exemplo.
- **Aprovação de MCP** não foi medida à parte: usa o mesmo caminho de código da pergunta.

## Três issues do ControlId.Net (#64 a #66): Claude sozinho × Claude com Capataz

Mesmo pedido, mesma base (`a75cd9f`), um braço depois do outro, uma execução cada, limite de 60 min.

| | Claude sozinho | Claude com Capataz |
|---|---|---|
| Tempo | **10min28s** | 60 min, interrompido no limite |
| Entrega | 15 arquivos alterados e 5 novos; testes conferidos à parte, todos passam | nenhuma: 6 jobs, 5 em `needs_human` e 1 em andamento |
| Custo | US$ 2,05 | US$ 2,80 nos jobs, mais o do Claude que chamou, não registrado por causa da interrupção |

O que consumiu o tempo:

1. **A proteção de testes, sem dizer que agiu.** A #66 muda um comportamento de propósito, então um teste antigo tem de
   mudar. O primeiro job não o atualizou. Do segundo ao quinto, a verificação trouxe de volta a versão antiga, que falha
   sempre, e o MCP só mostrava "o teste falhou": o Claude seguiu criando jobs para corrigi-lo. Aos 57 min ele rodou os
   testes na branch do quinto job e viu que passavam. A regra de `tests.updated` não cobre isso: ela aceita o teste novo quando o antigo não compila.
2. **`continuesFrom` depois de uma falha recomeça da base original.** É intencional, mas não estava dito: o Claude escreveu
   "o trabalho anterior está na branch base", e os cinco primeiros jobs partiram todos de `a75cd9f`. O segundo e o terceiro
   gastaram de novo os 10 min do worker.
3. **O `agy-gemini` parou no limite de 10 min nos três primeiros jobs**, com as três issues numa subtarefa só.
4. **O `opencode` estava sem cota.** Cada reparo passou primeiro por ele e perdeu cerca de 55 s.

Os itens 1 e 2 foram corrigidos depois da rodada: `continuesFrom` de um job `needs_human` parte do trabalho já integrado, e o
pedido lista em `testsMayChange` os testes que podem mudar. A falha traz os dois valores prontos em `nextStep`. O ganho
ainda não está medido.

Uma segunda tentativa, no mesmo dia, foi interrompida aos 39 min sem entrega e **não vale como medida**: o limite diário do
Claude no Capataz (40 chamadas) já estava gasto, em parte por esta própria rodada, e as cotas do Gemini de planejamento e de
quase todos os modelos do `opencode` tinham acabado. Só o `agy-gemini` executou, parando no limite de 10 min em cada tentativa.
Nenhum job chegou à verificação, onde as correções atuam.

## O que a rodada achou e foi corrigido

1. **A ligação nunca acontecia com o repositório em outro disco.** As worktrees ficam em `%LOCALAPPDATA%` (C:) e o
   repositório em D:; o código exigia o mesmo volume, então copiava (cerca de 103 s nos jobs de 22/12). Uma junction aceita
   outro volume local: agora basta que os dois sejam discos locais NTFS.
2. **`opencode` em paralelo derrubava jobs.** Processos que abrem juntos disputam o banco dele. A repetição existia só
   para `database is locked`; a versão atual escreve `Failed to run the query 'PRAGMA journal_mode = WAL'`. Dois de quatro
   jobs falharam assim. O texto novo também repete; coberto por teste, ainda não visto num job real.
3. **A correção reiniciava o worker em job de uma subtarefa fora do .NET.** A sessão viva dependia de a subtarefa ter
   comando próprio. Agora vale para toda subtarefa de código do `claude`: a correção entrou como `turn_interrupt` e o job
   terminou 9,2 s depois.
4. **O worker recebia ferramentas demais com `InjectCapatazMcp`.** Eram 11 ferramentas e o texto de quem delega. Agora
   são duas (perguntar e consultar o Advisor) e um texto curto.
5. **A injeção carregava os hooks do repositório.** Sem `--safe-mode`, ia `--setting-sources project`. Só com o servidor
   do Capataz, agora vai vazio; conferido com um hook de teste, que não rodou.

## `InjectCapatazMcp` ligado por padrão

Três jobs comuns no `claude` (Sonnet, esforço baixo) por rodada, em paralelo:

| Rodada | Tempo do worker | Tokens de entrada | Perguntas |
|---|---|---|---|
| Sem o servidor | 4,3 / 4,8 / 5,3 s | 12,6 a 14,0 mil | 0 |
| Com, 11 ferramentas | 5,4 / 5,7 / 6,3 s | 17,2 a 18,7 mil | 0 |
| Com, 2 ferramentas (3 rodadas) | 4,7 a 6,5 s | 13,7 a 14,5 mil | 0 |

O worker não perguntou à toa, nem num pedido vago ("melhore a mensagem"). Quando o pedido mandava perguntar, perguntou, e o
job usou a resposta. O custo fica em cerca de 1 mil tokens e 1 s por job; em dinheiro, a diferença não aparece com o cache
aquecido. Por isso o padrão passou a `true`. Vale só para job de código criado por MCP e worker que aceita servidor stdio:
`claude` e os ACP. `opencode` e `agy` não perguntam.

## Limites

- Três jobs por rodada na comparação da injeção, e só uma rodada sem ela.
- Uma execução por braço nas três issues, num dia de cota gratuita baixa: o resultado do Capataz depende muito disso.
- Cotas gratuitas quase esgotadas: seis dos sete modelos do `opencode` estavam sem cota, e o `agy-gemini` assumiu.
- Nenhuma compilação minha correu durante os dois braços das issues; nos casos curtos houve.
- Só pergunta, correção e espera foram exercitadas pelo driver; aprovação de MCP e plugin do Antigravity em uso real, não.

Dados brutos e roteiros em `D:\cb\b4`, só no PC em que a rodada foi feita.
