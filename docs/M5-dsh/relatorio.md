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

## Segunda rodada: tarefas pequenas (25/11/2026)

ControlId.Net em `a75cd9f` (mesmo repo e base da primeira rodada). Duas issues pequenas, cada uma um job:
**A** = #51 (`device_is_alive.fcgi`/`session_is_valid.fcgi` por GET e POST) e **B** = #53 (`ConnectTimeout`).
Ajustes pedidos na #14: `buildCommand` = build da CI (`dotnet build -c Release -warnaserror`); revisão às cegas.

- Braço Capataz: `allowedWorkers=["dsh"]`, com plano (lead Sonnet 5.5; decisor Haiku escolheu DSH com plano),
  teste `dotnet test -c Release`. Clones sem remoto. Texto do pedido = texto da issue.
- Braço Claude Code: `claude -p` (`logs/run-claude.sh`, `--max-budget-usd 3`), mesmo texto, clone sem remoto.
- Fases separadas para medir a cota pelo próprio Capataz (`GET /claude/usage`).

| | A: Capataz | A: Claude Code | B: Capataz | B: Claude Code |
|---|---|---|---|---|
| Estado | ✅ completed, sem intervenção | ✅ sucesso | ✅ completed, sem intervenção | ✅ sucesso (3 negações) |
| Build `-warnaserror` + todos os testes (conferido) | ✅ | ✅ | ✅ | ✅ |
| Tempo | 7m01s | 2m49s | 5m00s | 2m52s |
| Custo (US$) | 0,475 (lead 0,443; DSH 0,025; reparo DSH 0,007) | 1,172 | 0,532 (lead 0,501; DSH 0,031) | 1,098 |
| Subtarefas | 3 (DSH) | — (29 turnos) | 2 (DSH) | — (36 turnos) |
| Diff | 8 arq., +326 −5 | 7 arq., +101 −4 | 7 arq., +121 −5 | 7 arq., +63 −7 |

Cota (Max, `/claude/usage`): início 26% sessão / 25% semana → depois do Capataz (A+B) 28% / 26% → depois do
Claude Code (A+B) 30% / 26%. As leituras incluem a conversa de controle.

### Revisão às cegas (um revisor por tarefa, diffs como X/Y)
- **Achado comum:** a base já cumpria os itens obrigatórios das duas issues (rotas GET/POST com teste e linha no
  COBERTURA; `ConnectTimeout` com handler, exceção e testes). Sobrou o opcional da #51 (aviso em falhas repetidas do
  alive) e o REP via DI na #53. As issues estavam desatualizadas: o teste mediu tarefas ainda menores que o previsto.
- **A (#51):** Capataz melhor. Capataz mergeável como está (tracker com teste unitário e 5 de integração, incluindo
  equipamento desconhecido; tabela de método por firmware fiel ao repo). Claude Code: código correto, mas reescreveu no
  COBERTURA que a documentação diz POST, contradizendo o texto existente (GET), e apagou a observação do iDFace 6.9.12;
  ~10 min para corrigir.
- **B (#53):** código de produção praticamente igual. Capataz melhor: testes de ponta a ponta pelo DI contra endereço
  que não responde (falha perto do `ConnectTimeout` com `ControlIdConnectionException`) e documentação com exemplos;
  Claude Code só confere a estrutura do handler. Os dois mergeáveis.

### Veredito da segunda rodada
| Critério | A | B |
|---|---|---|
| 1. Build estrito e testes | ✅ | ✅ |
| 2. Sem intervenção | ✅ | ✅ |
| 3. Cobre o pedido | ✅ (revisor: melhor que o direto) | ✅ (revisor: melhor que o direto) |
| 4. Menos Claude que o direto | ✅ 0,44 × 1,17 | ✅ 0,50 × 1,10 |

**Aprovado nas duas tarefas pequenas.** Custo total do Capataz 41–48% do Claude Code, com o build estrito como
juiz. Tempo 2 a 2,5 vezes maior. Limites: uma execução por braço; tarefas que a base quase já resolvia; o revisor é do
mesmo fornecedor de um dos autores; a hipótese "revisão final pelo Claude sobre o diff" não foi necessária aqui.
Patches: `m5b-*.patch`.
