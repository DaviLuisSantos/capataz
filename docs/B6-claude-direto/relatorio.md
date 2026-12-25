# Medição B6: o Capataz contra o Claude Code sozinho (issue #89)

## Situação

O braço do Claude terminou em 25/12/2026. O do Capataz sai dos jobs da [medição B5](../B5-swarm/relatorio.md), que ainda rodam.
**Sem decisão até lá.**

## Critério, fixado na issue

O Capataz passa se entregar pelo menos 80% das tarefas, com menos da metade do Claude gasto pelo braço direto e sem defeito
bloqueante a mais.

## Claude sozinho

`claude -p` com Sonnet 5.6, num clone novo e sem remoto, sem as configurações, a memória e os MCPs do usuário (`rodar.py`). Oito tarefas da
B5, duas execuções de cada. Custo a preço de lista; dados em `resultados.jsonl`.

| Tarefa | Aceite | Tempo (s) | Custo (US$) |
|---|---|---|---|
| a1 | sim, sim | 265, 220 | 0,99 e 1,19 |
| a2 | sim, sim | 309, 371 | 1,09 e 1,41 |
| a4 | sim, sim | 708, 633 | 1,76 e 1,26 |
| e1 | sim, sim | 666, 686 | 1,41 e 1,41 |
| e2 | sim, sim | 918, 721 | 1,75 e 1,85 |
| s1 | sim, sim | 475, 455 | 1,89 e 1,88 |
| s2 | sim, **não** | 513, 517 | 1,82 e 1,76 |
| s3 | sim, **não** | 465, 326 | 1,49 e 1,11 |

14 de 16 no aceite original, US$ 24,08 no total, 494 s de mediana.

As duas falhas são do teste de aceitação, que cobra um detalhe ausente do pedido: na `s2`, o tipo do metadado do endpoint; na `s3`, que
`CheckFindings.Format` devolva uma lista. Na segunda conferência (`../B5-swarm/reconferir.py`), que aceita as duas formas, as quatro
execuções de `s2` e `s3` passam: **16 de 16**.

## O que pesa na comparação

- O Claude não recebeu o comando de aceitação. O Capataz recebe, e tem um reparo depois de falhar.
- As tarefas `a3`, `e3`, `e4` e `s4` ficaram de fora: a aceitação delas não cobre tudo.
- Aceite não é revisão: falta a leitura às cegas dos diffs, para os defeitos.
- A semana do Claude foi de 94% a 98% durante a medição, mas outras sessões gastaram junto. Vale o custo a preço de lista.

## Falta

1. Fechar os jobs da B5 e passar `s2` e `s3` pela segunda conferência em todos os braços.
2. Somar o Claude que o Capataz gastou nas mesmas tarefas.
3. Ler os diffs às cegas e aplicar o critério.
