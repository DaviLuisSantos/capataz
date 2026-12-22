# Rodada B3 da v3: as três opções de velocidade (22/12/2026)

Só o Capataz direto, com o binário de `1f48676` (sem o reaproveitamento do `node_modules`, que entrou depois). Cada
tarefa roda na configuração atual (`base`) e com uma opção invertida por vez:

- `wcc`: `Repair:WarmCompileCheck` desligado (o padrão é ligado).
- `lex`: `Lead:LexicalSingleShot` ligado (o padrão é desligado).
- `stream`: `Lead:StreamPlan` ligado (o padrão é desligado).

**Conclusão: a rodada não autoriza mudar nenhum padrão.** As opções ficam como estão. Só `StreamPlan` mostrou o efeito
esperado, uma vez. O mais útil foram quatro problemas que apareceram no caminho e que pesaram mais que as opções.

## Resultado

| Execução | Tempo | Fim do job | Causa |
|---|---|---|---|
| Três issues `base` | 30m43s | `failed` (`needs_human`) | worker e reparo estouraram 900 s cada |
| Três issues `wcc` | 22 s | plano rejeitado | subtarefas só de leitura |
| Três issues `lex` | 17 s | plano rejeitado | idem |
| Três issues `stream` | 21 s | plano rejeitado | idem |
| Grande `stream` | 39m35s | `failed` (`needs_human`) | proteção de testes; o reparo estourou 900 s |
| Grande `lex` | 23m17s | `failed`, 5 de 6 subtarefas | cota do opencode; login do Claude expirado |
| Grande `wcc` | 5 s | plano rejeitado | cotas do Gemini e do OpenRouter esgotadas |
| Grande `base` | 5 s | plano rejeitado | cota do Gemini esgotada |
| #51 `base` | 2m36s | `completed`, nada mudou | |
| #51 `wcc` | 2m36s | `completed`, nada mudou | |
| #53 `wcc` | 5m37s | `completed`, 7 arq. | |
| #53 `base` | 6m09s | `completed`, 9 arq. | |

A tabela está na ordem em que rodaram. Nenhuma das oito execuções grandes terminou `completed`, e nas duas tarefas
grandes não há par `base` × variante que tenha chegado ao mesmo ponto.

## O que dá para dizer de cada opção

- **`WarmCompileCheck`: sem resposta.** Nenhuma tarefa teve erro de compilação para corrigir na worktree
  (`task.warm_repair` não aparece em nenhuma execução), então o ganho não foi exercitado. No #53, a checagem da
  subtarefa levou 25 s e a verificação do job, 43 s; sem a checagem, a verificação do job levou 100 s. Pode ser só a
  primeira compilação mudando de lugar, e a execução `wcc` ainda dividiu o PC com outra sessão. O worker sozinho variou
  mais de 60 s entre as duas, o dobro da diferença total (32 s).
- **`LexicalSingleShot`: não chegou a ser testada.** Ela só vale na primeira tentativa de plano (`LeadCaller.cs`), e nas
  duas execuções a primeira foi do Gemini, barrada pela cota. O plano veio da tentativa seguinte.
- **`StreamPlan`: funcionou uma vez.** Na tarefa grande, a primeira subtarefa começou aos 15 s e o plano terminou aos
  36 s: cerca de 21 s adiantados. Três das seis subtarefas saíram antes do fim do plano. O ganho no job inteiro não dá
  para medir sem a `base`.

## O que a rodada mostrou de caro

1. **A proteção de testes reprovou uma entrega que passa.** Em Grande `stream`, uma subtarefa acrescentou um parâmetro
   obrigatório a `MatchingProfile` e atualizou os testes. A verificação trouxe os testes antigos de volta, eles não
   compilaram (CS7036), e o reparo gastou 15 min até estourar. Conferido à parte, o commit de integração `6f326c0`, com
   os testes do worker, compila e passa: 938 testes, 0 falhas, 166 pulados.
2. **O login do Claude expirou no servidor** ("Login expired · Run /login"), e o fim do job não diz isso. A mensagem só
   aparece em Grande `lex`, quando o Claude assumiu uma subtarefa. Os três reparos do Claude na rodada acabaram em 2 a
   3 s, com 0 tokens e o motivo gravado como `no changes`; os críticos do #53, também do Claude, acabaram em 2 a 3 s sem
   revisão. É provável que a causa seja a mesma.
3. **Os leads gratuitos não seguraram as tarefas grandes.** O modelo do Gemini usado no plano (`gemini-4-hydrogen`) tem
   20 pedidos por dia, e a cota acabou na segunda execução. O reserva (Nemotron Ultra, no OpenRouter) criou subtarefas de
   "explorar o código" em três execuções seguidas, e em duas delas repetiu o erro depois de receber a recusa. Mais tarde
   a cota do OpenRouter também acabou.
4. **900 s não bastaram para as três issues numa subtarefa só.** O worker mudou 11 arquivos e estourou, e o reparo, no
   mesmo modelo, estourou de novo: 30 min sem entrega.

## Limites

- Uma execução por célula, com modelos gratuitos que mudam de disponibilidade durante o dia.
- O PC não estava livre: houve suíte de testes e revisão de código durante Grande `stream`, e commits de outra sessão
  entre 14h13 e 14h27, período que vai do fim de Grande `lex` ao começo de #53 `wcc`. Não sei quanto isso pesou.
- A tarefa grande usou `-p:NuGetAudit=false`, porque a base não restaura sem isso; não é comparável às rodadas de 21/12.
- Uma primeira tentativa de três issues `base` foi descartada: o lead devolveu um plano de enchimento ("t", "d", "a") e
  o Capataz aceitou. Corrigido em `1f48676` antes de recomeçar.
- Os clones do ControlId.Net têm as branches remotas do repositório de origem, inclusive posteriores à base. Não
  verifiquei se algum worker as consultou.

## Antes de medir de novo

Refazer o login do Claude no servidor, resolver o item 1 e começar com as cotas do dia zeradas. Para `lex`, o lead da
primeira tentativa precisa ter cota. Para `wcc`, a tarefa precisa produzir erro de compilação: um teste dirigido responde
melhor que repetir esta rodada.

Dados brutos em `D:\cb\v3\runs`, só no PC em que a rodada foi feita. A configuração voltou ao padrão no fim, conferida em
`GET /config`.
