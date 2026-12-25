# Medição B5: dividir o job compensa?

Decide se `Capataz:Swarm:Mode` passa de `off` a `auto` por padrão (tarefa 6.3 do
[plano](../superpowers/plans/2026-12-24-agent-swarm.md)).

## Situação

Os resultados ainda não existem. Os 108 jobs entraram na fila em 24/12/2026 e só começaram a rodar em 25/12/2026, às 17:23 UTC, um de
cada vez: até ali um defeito dava o `agy-gemini` como esgotado porque a cota de Claude e GPT da mesma conta tinha acabado (`dcb09f92`).
Nas 12 tarefas, o teste de aceitação falhou no commit de partida (não compila) e passou na solução real, dentro das cópias isoladas.

**Pausada em 25/12/2026**, com 30 jobs terminados (22 aceitos, 8 não) e 78 pausados: 29 jobs tinham levado a semana do Gemini no
Antigravity de 6% para 31%. Só retomar com o aval do dono; `capataz paired run` repete os pausados.

**Rodada gratuita:** `rodada-free-1.json` (`b5-swarm-free-r1`) repete as 12 tarefas nos três braços com o worker `opencode`, só com modelos
gratuitos. É um conjunto à parte: não se soma aos 30 jobs do agy. Enquanto ela roda, a configuração desta máquina tem
`Antigravity.Profiles.agy-gemini.Enabled=false`, `Lead.EscalationProvider=openrouter` e `Admission.MaxWaitHours=0.01`. No fim, voltar a `true`,
`agy-gemini` e ao padrão (sem a chave).

## Método

- **Tarefas:** 12, em `tarefas/`, cada uma tirada de um commit real: 4 separáveis (`s`), 4 acopladas (`a`) e 4 com trabalho
  que o pedido não menciona (`e`).
- **Aceitação:** `verificar.py <id>` troca as pastas de teste pelas do commit real, roda o comando da tarefa e desfaz. O pedido dá
  todo nome que os testes usam e não diz que eles existem.
- **Isolamento:** cada tarefa roda num repositório próprio, em `D:/Projetos/_b5-swarm/<id>`, com a história só até o commit de
  partida. Na `s3`, dois planos antigos que já traziam a divisão pronta foram tirados.
- **Braços:** `um-worker` (sem plano), `hoje` (com plano, swarm `off`) e `swarm` (com plano, swarm `auto`). O worker é sempre
  `agy-gemini`, o único com cota de assinatura que a fila sabe esperar.
- **Rodadas:** três, uma por conjunto (`rodada-1.json` a `rodada-3.json`), porque execuções iguais variam. São 108 jobs.
- **Fila:** `deferrable`. `Admission:MaxWaitHours` começou em 0 e passou a 1 em 25/12/2026, a pedido do dono: a fila roda mesmo sem cota
  ociosa e só para perto do limite do agy.
- **Carga:** parte dos jobs rodou ao lado da medição B6 (`docs/B6-claude-direto`), que também compila e testa. Conferir os tempos com isso
  em vista.
- **Sem mistura entre jobs:** um job pareado não reaproveita plano, não recebe nem deixa memória e não é reparado por worker de
  fora do braço.

## Critério, fixado antes dos resultados

`auto` vira o padrão se as duas condições valerem:

1. **Nas separáveis**, contra `um-worker`: a taxa de aceite não cai, o tempo mediano fica em até 75% e o custo por entrega aceita em
   até 2x. O agy não informa preço, então o custo é contado em tokens.
2. **Nas acopladas:** o portão não divide, ou não piora.

Se não passar, `Mode` fica `off`.

## Defeito achado na aceitação, com a fila rodando

Visto em 25/12/2026, com 22 dos 108 jobs terminados e antes de comparar os braços. Dois testes cobram um detalhe que o pedido não diz: na
`s2`, o tipo do metadado do endpoint; na `s3`, que `CheckFindings.Format` devolva uma lista. Das quatro primeiras falhas da `s3`, três
pararam nesse erro. `verificar.py` e os pedidos não mudam até o fim, para todos os jobs correrem iguais.

No fim, `reconferir.py` roda nas entregas de `s2` e `s3` de todos os braços, inclusive nas aceitas. O relatório traz os dois números, e o
critério usa o da segunda conferência. O tempo e os tokens do reparo que esse erro causou ficam na conta, com aviso.

## Limites conhecidos

- O worker do reparo não vê o teste que falhou: `verificar.py` desfaz a troca das pastas antes. Ele só tem a mensagem de erro.

- O lead é o da configuração (Gemini gratuito, agy, OpenRouter). Se os três falharem, o Claude pode planejar, fora da cota ociosa.
- Não são cobertos pela aceitação: consultas EF de `a3`, `s4`, `e3` e `e4` (pedem banco), telas de `s4`, o endpoint de `e1` e a troca
  do job por corrida em `e2`. Conferir nos diffs.
- Em `e1` e `e2` o trabalho escondido é pequeno (o evento novo nas listas da CLI). Em `e3` e `e4` é maior (migração nos dois bancos).
- `s1` parte do commit que resolve a `s2`, e `a1` de um posterior ao da `a2`. Como os repositórios são separados, isso não vaza.

## Como retomar

```powershell
python docs/B5-swarm/montar.py
```

```powershell
capataz paired run docs/B5-swarm/rodada-1.json
```

```powershell
capataz paired report docs/B5-swarm/rodada-1.json
```

`montar.py` refaz as cópias e os três conjuntos. `paired run` pula o que já existe e repete o que terminou sem crédito, cancelado ou
interrompido.
