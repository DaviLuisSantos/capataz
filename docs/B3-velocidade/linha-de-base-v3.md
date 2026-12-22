# Linha de base da velocidade v3 (22/12/2026)

Os jobs gravados neste PC (de 11/12 a 22/12/2026), todos executados **antes** do binário da v3. É com estes números
que a próxima rodada do B3 se compara. Fonte: `GET /jobs/{id}/timing` (o mesmo de `capataz stats --timing <id>`) e, para
a fase `worktree`, os eventos de cada job.

Entram os jobs de mudança que chegaram a ter plano: 85, dos quais 40 `completed`. Chats e perguntas ficam fora. São
tarefas e repositórios diferentes, com jobs rodando ao mesmo tempo: serve de ordem de grandeza, não de benchmark.

## Fases (segundos)

| Fase | Todos: n | p50 | p95 | Concluídos: n | p50 | p95 |
|---|---|---|---|---|---|---|
| total | 85 | 326,1 | 1428,6 | 40 | 138,8 | 1488,8 |
| prepare | 85 | 2,8 | 55,9 | 40 | 5,0 | 60,9 |
| plan | 29 | 16,1 | 189,9 | 18 | 15,8 | 167,3 |
| workers | 48 | 259,1 | 1087,1 | 32 | 154,3 | 1864,6 |
| merge | 48 | 0,2 | 3,8 | 32 | 0,2 | 9,0 |
| verify | 38 | 34,9 | 566,5 | 23 | 38,4 | 288,7 |
| repair | 40 | 122,3 | 746,8 | 9 | 291,6 | 895,8 |
| critic | 33 | 6,3 | 70,2 | 32 | 5,5 | 55,4 |

## Fase `worktree` e a decisão da T15

De `subtask.scheduled` a `worktree.created`, por tarefa. O intervalo inclui a espera na fila e o merge das dependências.

| Recorte | n | p50 | p75 | p95 |
|---|---|---|---|---|
| todas as tarefas | 138 | 0,88 | 5,74 | 166,92 |
| sem outra tarefa rodando na hora | 67 | 0,62 | 1,16 | 12,24 |
| só repositórios reais | 67 | 6,95 | 35,96 | 268,64 |
| repositórios reais, sem outra tarefa rodando | 16 | 2,13 | 5,41 | 82,37 |
| repositórios reais, com outra tarefa rodando | 51 | 9,12 | 50,93 | 278,98 |

**Decisão: a T15 (`TaskWorktreePool`) não é feita.** O critério do plano era mediana abaixo de 3 s, e ela é 0,88 s. O
número geral é puxado para baixo pelos repositórios de teste, mas o recorte que isola a criação da worktree em
repositório real também fica abaixo (2,13 s, com só 16 tarefas). O que passa disso aparece quando há outra tarefa
rodando, ou seja, com fila ou disputa de disco, e um pool de worktrees não tira a fila.

## O que a medição mostrou de caro

O preparo depois da worktree criada (`worktree.setup`) não entra na fase acima. Só o repositório `capataz` o usa, para
copiar `src/Capataz.Web/node_modules` (`copyDirectories`): 26 tarefas, p50 de **74,9 s** e máximo de 118,0 s, para cerca
de 5 mil arquivos e 79 MB. O disco não tem clonagem por bloco (`clonedFiles: 0`), então é cópia arquivo a arquivo. O
mesmo volume levou de 11 a 28 s em outras ocasiões e de 55 a 118 s em 22/12, com várias tarefas começando juntas.

## Pendente

A rodada B3 com o binário da v3. Só ela responde se `Repair:WarmCompileCheck` (ligado) ajuda ou disputa as 2 vagas de
verificação, e se vale ligar `Lead:LexicalSingleShot` e `Lead:StreamPlan` (desligados). Nenhum job rodou na v3 até aqui.
