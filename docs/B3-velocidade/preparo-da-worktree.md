# Preparo da worktree com `copyDirectories` (22/12/2026)

Os eventos `worktree.setup` deste PC mostravam p50 de 74,9 s e máximo de 118 s para levar
`src/Capataz.Web/node_modules` (5.160 arquivos, 79 MB) para cada worktree. Medição na mesma máquina: Windows 10, NTFS,
24 processadores lógicos, repositório em D: (SSD SATA), worktrees em C: (outro SSD SATA), Defender em tempo real
ligado.

## Onde está o custo

Tempo até a última cópia terminar, em segundos, uma linha por forma de copiar (cada número é uma rodada):

| Forma | 1 cópia | 3 juntas | 7 juntas |
|---|---|---|---|
| arquivo a arquivo (binário até 21/12) | 6,9 e 8,7 | 57,5 e 14,9 | 19,5 |
| 8 arquivos por vez (`e8bc760`, 21/12) | 3,6, 3,3, 2,3 e 2,3 | 7,7, 8,9, 8,2, 8,9 e 11,7 | mais de 60 (interrompida), 29,0, 35,1, 21,2, 21,1 e 23,8 |
| 8 por vez, uma cópia após a outra | | 11,9 e 12,0 | 32,0, 39,8 e 33,9 |

- **Antivírus:** com 7 cópias juntas, o `MsMpEng` gastou de 5 a 11 núcleos na maior parte da rodada. Ele examina cada
  arquivo novo.
- **Disco de destino:** trava de vez em quando (a latência de escrita foi de 1 para 40 ms, com 7 MB/s). As rodadas fora
  da curva (57,5 s e mais de 60 s) combinam com isso, mas não foram medidas com contadores.
- **Disco de origem:** parado, a leitura vem do cache.
- **Cópia sequencial:** pesa com poucas cópias. Com 7 juntas, copiar em paralelo não ajudou.

Os 55 a 118 s dos jobs saíram com o binário antigo e 7 jobs criados juntos às 10:20. O benchmark não chegou a tanto (19,5 s
com a mesma forma de copiar); o resto deve ser o que os jobs faziam ao mesmo tempo, o que não foi medido.

Conclusão: o custo é a quantidade de arquivos novos. Fila de cópias e outro grau de paralelismo (2, 4 e 16) não
resolvem; escrever menos arquivos, sim.

## O que mudou

1. **Reserva (`DependencyShelf`).** Ao remover a worktree, as pastas de `copyDirectories` vão por rename para `.deps`, ao
   lado das worktrees. A próxima worktree recebe uma por rename. Até 8 por pasta de origem; a que passa 7 dias sem uso é
   apagada.
2. **Só o que difere é copiado.** Arquivo com mesmo tamanho e mesma data de escrita da origem fica como está. Vale também
   para a worktree de verificação, que já guardava o `node_modules` e recebia tudo de novo a cada verificação.

Não há link com a pasta original, e cada pasta tem um dono por vez. O que o worker alterou volta a ser igual à origem
antes do uso seguinte, e o que ele acrescentou é apagado. Pasta trocada por link não é guardada.
Arquivo diferente é apagado e copiado de novo, nunca sobrescrito: pode ser um hardlink para o store global do pnpm.

## Antes e depois

| Situação | Antes (s) | Depois (s) |
|---|---|---|
| 1 worktree | 2,3 a 3,6 | 0,15 e 0,16 |
| 3 juntas | 7,7 a 11,7 | 0,16 e 0,18 |
| 7 juntas | 21,1 a 35,1 (uma passou de 60) | 0,21, 0,31 e 0,67 |
| nova verificação na mesma worktree | não medido (cópia inteira) | 0,15 |

"Antes" é a cópia de 8 arquivos por vez, que já estava no código.

## Limites

- A primeira worktree, ou a rajada maior que a reserva, ainda copia: 7 juntas com a reserva vazia levaram 23,8 s.
- A reserva ocupa disco: até 8 vezes a pasta, cerca de 690 MB neste repositório.
- Alteração que preserve tamanho e data de escrita do arquivo não é percebida.
- Medido chamando `WorktreeSetup.CopyDirectories` direto, não em jobs. O campo `unchangedFiles` do evento
  `worktree.setup` mostra o reaproveitamento em cada job.
