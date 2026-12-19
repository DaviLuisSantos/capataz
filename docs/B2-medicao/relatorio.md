# Medição de 19/12/2026 (issues #89 a #92)

Configuração atual: lead Gemini com escalada para `agy-gemini`, workers gratuitos primeiro. Uma execução por caso:
indício, não benchmark. Rodada interrompida pelo tempo (cerca de 1 h); o que não terminou está dito abaixo.

## Planos (#91)

Nos planos de base, o Gemini direto parou na cota gratuita e o `agy-gemini` fez o plano. Custo do lead: US$ 0.

| Tarefa | Antes | Depois das regras novas |
|---|---|---|
| #51 (ControlId.Net) | viu que a base já atende; 34,8 s | não repetida |
| #53 (ControlId.Net) | achou a falha de DI, como o Sonnet; 34,6 s | não repetida |
| Grande (job-radar-au) | nome de exibição em 6 de 8 telas; não tratou data nula na ordenação; 1m35s | incluiu a tela de calibração e a data nula; a de captura continua fora; 1m39s |

Os planos não são rasos como no M5; o que falhava era cobertura, e melhorou sem fechar.

## Várias issues (#90)

- Correção: diff acima de `Critic:MaxDiffChars` era cortado sem aviso; agora é revisado em até 8 partes.
- Repetição de #64, #65 e #66: as 3 subtarefas terminaram (8, 14 e 15 min), mas os testes da integração falharam e o
  reparo não tinha terminado quando a rodada foi parada. O revisor não chegou a rodar no diff real, nem a compilação
  estrita. **Sem entrega.**

## Testes (#92)

Vinte quebras de propósito no código do Arco, fixadas antes de ver os testes novos:

| Entrega | Testes | Quebras percebidas |
|---|---|---|
| Claude sozinho (M4) | 59 | 13 de 20 |
| Capataz (M4) | 16 | 7 de 20 |
| Capataz, regras novas | 231, dos quais 61 falham | não medido: a suíte já está vermelha |

As regras novas aumentaram a quantidade, não a entrega: o job terminou em `needs_human` depois de 26m53s e US$ 0,05.
As subtarefas foram aprovadas sem compilar, porque `VerifyOnlyAtEnd` é `true` por padrão, e os erros de tipo só
apareceram na integração. Com `VerifyOnlyAtEnd=false`, o erro de compilação da primeira subtarefa foi pego e reparado
nela, e a segunda passou; a terceira estourou os 15 min do worker. A rodada foi parada ali.

## Teste pareado (#89)

Não foi feito.

## O que isso sugere

- 💭 Com worker gratuito, `VerifyOnlyAtEnd=false` deve compensar. Uma execução parcial; o padrão não foi mudado.
- 💭 Pedido com várias issues ou de testes em volume deve ir direto para o Claude: nenhum dos dois entregou aqui.

## Outras provas tentadas

- Guarda de orçamento com worker pago: não provada. DeepSeek sem saldo; Gemini pago respondeu 503.
- Linux: o CI agora publica e sobe o servidor no Ubuntu; só roda depois do push.
- Nome `Capataz` no NuGet: livre em 19/12/2026.
