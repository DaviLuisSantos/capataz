# Teste: Claude planeja em passos pequenos, DSH executa

Data: 2026-11-25. Tarefa: "Implemente as issues #64, #65 e #66" no ControlId.Net, a partir de `origin/main` (`a75cd9f`).
Uma execução por braço: indício, não benchmark.

## Critério (definido antes de rodar)
O braço Capataz vale se, ao mesmo tempo:
1. entrega uma branch com `dotnet build` e `dotnet test` passando;
2. sem intervenção humana;
3. cobre o que as três issues pedem (revisão do diff contra o texto das issues);
4. gasta menos Claude que o braço Claude Code direto.

## Braços
- Capataz: `allowedWorkers=["dsh"]`, com plano; reparo no DSH e depois no Claude (padrão, até 2 chamadas).
- Claude Code: `claude -p` num clone sem remoto, mesmo texto e mesmas issues, `--max-budget-usd 5`.

## Linha de base
Clone limpo em `a75cd9f`: build com 0 avisos; todos os testes passam, nenhum pulado.

## Resultado

### Braço Capataz (parcial, antes do fim da verificação)
- Job `01a2146cd71e7126a6f42bbecd633cf8`, branch `capataz/job-cd633cf8/integration` (`ce119dd`).
- 14 de 14 subtarefas no DSH concluídas sem reparo. Concorrência 2.
- Até aqui: US$ 1,54 (lead US$ 1,12; DSH US$ 0,42), cerca de 33 min.
- Teste do job sobre a integração: em andamento. Braço Claude Code: não rodado.

### Braço Capataz (final)
- ✅ `completed`: integração `ce119dd`, `dotnet test` passou, sem reparo nem escalonamento, sem intervenção.
- Tempo 33m11s (concorrência 2). Custo US$ 1,54: Claude (lead) US$ 1,12, DSH US$ 0,42 (27,3 milhões de tokens, 95% em cache).
- 14 subtarefas, de 59 s a 409 s, US$ 0,009 a 0,066 cada. Diff: 27 arquivos, +3374 −115.

### Braço Claude Code (final)
- `claude -p`, modelo padrão da conta (`claude-sonnet-5-5`; no M4 era Opus), 156 turnos, 6 negações de permissão.
- 12m49s. US$ 2,56 (equivalente de API): entrada 64, cache read 5.605.726, cache write 254.572, saída 98.467.
- Diff: 23 arquivos (código +905, testes +451, docs +123). Sem commit.
- Verificação independente em clone limpo: `dotnet build -warnaserror` passa; todos os testes passam.

### Verificação independente do braço Capataz
- Diff: 27 arquivos (código +1236, testes +1859, docs +279). Todos os testes passam.
- ❌ `dotnet build -warnaserror` falha: CS8603 em `CallbackMasking.cs(32)`. O job verificou só com `dotnet test`.

### Custo e cota
- Claude: Capataz US$ 1,12 × Claude Code US$ 2,56 (o Capataz usou 44%). Total em dinheiro/cota: US$ 1,54 × US$ 2,56.
- Janela de 5 h do Max: 12% antes do Capataz, 14% depois dele (17:09 → 18:09 local), 18% depois do Claude Code. A leitura
  inclui a conversa de controle, em Sonnet/Opus, rodando no meio: não isola nenhum braço. Semana: 24% do começo ao fim.

### Revisão às cegas dos dois diffs
Um agente revisor (Claude) recebeu os diffs como A (Claude Code) e B (Capataz), sem saber a origem. Os itens "provados"
foram reproduzidos por ele com teste; não os reproduzi de novo.

| | Claude Code | Capataz |
|---|---|---|
| Mergeável como está | não | não ("não aceitável como está") |
| Esforço estimado pelo revisor | ~meio dia | ~1 dia ou mais, com mudança estrutural |

Capataz, provado: PIN em claro na auditoria (`pin`, `pin_value`); observador não chamado quando a rota autoriza pelo
`device_id` do formulário ou do multipart; bind de configuração apaga dados do fallback; `FallbackEvent` aceita 8, 11,
12 e 15. Por leitura: cabeçalhos como `X-Api-Key` repassados; desfecho incerto marcado como `Failed`; omite os eventos
16 a 18; build com `-warnaserror` falha.

Claude Code, provado: observador recebe o corpo antes de o token ser validado; multipart chega como `***` (evento
perdido para reprocessamento). Por leitura: `FallbackEvent` mantém ações em um caso; teste do critério da #65 passa
sem exercitar a falha de parse; CHANGELOG sem a mudança de comportamento.

## Veredito
| Critério | Resultado |
|---|---|
| 1. Build e testes passando | ✅ nos comandos definidos; ❌ com `-warnaserror` |
| 2. Sem intervenção | ✅ |
| 3. Cobre o que as issues pedem | ❌ requisito de mascaramento não atendido e observador com furos |
| 4. Menos Claude que o direto | ✅ US$ 1,12 × 2,56 (sem contar revisão e correção) |

**Reprovado**: o critério exigia os quatro.

Leitura: os 14 passos passaram porque os testes eram dos próprios workers; os defeitos estão em segurança e em como as
peças se juntam, que ninguém revisou. Hipótese não testada: uma revisão final pelo Claude sobre o diff da integração,
com correção, fecharia a diferença por menos que os US$ 1,44 de folga.

## Limites
Uma execução por braço; um revisor, do mesmo fornecedor de um dos autores; o comando de build do job não era o mais
estrito do repositório; o Claude Code rodou Sonnet 5.5.
