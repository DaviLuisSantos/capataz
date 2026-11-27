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

## Terceira rodada: tarefa grande em outro projeto + hipótese da revisão final (25/11/2026)

job-radar-au, base `bd6bbf3` (pai do commit `57f50ee`, que implementou à mão boa parte do pedido e serve de
referência). Pedido: #41 sem "Agregadores", #39 parte 1, #33 item 3 (`prompts/jr.txt` do teste). Juiz:
`dotnet build -c Release` (o projeto já tem `TreatWarningsAsErrors`) e `dotnet test -c Release`. Linha de base:
0 avisos, 770 passam, 166 pulados (contratos de banco, exigem Docker). Clones sem remoto.

Tentativa descartada: a primeira rodada partiu de `57f50ee`, onde as issues já estavam quase feitas. O lead percebeu
("quase todo o escopo já está no commit base") e só fez 4 subtarefas com as lacunas (US$ 1,05, 5m41s). Bom sinal do
lead, mas não mede tarefa grande; por isso a base foi trocada para `bd6bbf3`.

| | Capataz (DSH) | + revisão final do Claude | Claude Code direto |
|---|---|---|---|
| Estado | ✅ completed, 16 subtarefas no DSH, sem reparo | revisou tudo, **nada a corrigir** | ✅ sucesso (100 turnos, 5 negações) |
| Build + testes (conferido) | ✅ 0 avisos; 799 passam | igual | ✅ 0 avisos; 774 passam |
| Tempo | 14m21s | +2m29s | 9m40s |
| Custo (US$) | 1,27 (lead 1,13; DSH 0,14) | +1,12 → **2,39** | **3,53** |
| Claude usado | 1,13 | 2,25 | 3,53 |
| Diff | 38 arq., +828 −73 (29 testes novos) | igual | 25 arq., +319 −41 |
| Cota (sessão 5 h) | 38% → 41% | 41% → 42% | 42% → 46% |

Revisão às cegas (diffs como X/Y): **Capataz melhor e mergeável praticamente como está**; Claude Code não mergeável:
nome de exibição só em 3 de 10 lugares (7 telas com o nome técnico, contra "em toda a interface"). Vantagens reais do
Claude Code: fila da `/status` dinâmica por fonte e respeitando `Enabled` (no Capataz a lista é fixa, com teste que
avisa) e "também em" nos dois sentidos. Testes de contrato de banco não rodaram em nenhum braço (Docker parado).

Hipótese da #14 (revisão final pelo Claude sobre o diff): **aqui não agregou**. Achou o diff certo, custou US$ 1,12 e
mesmo assim o braço Capataz ficou abaixo do direto (2,25 × 3,53 de Claude). Sem a revisão, 1,13 × 3,53.

### Veredito
| Critério | Resultado |
|---|---|
| 1. Build e testes | ✅ |
| 2. Sem intervenção | ✅ |
| 3. Cobre o pedido | ✅ (revisor: mais completo que o direto) |
| 4. Menos Claude que o direto | ✅ 1,13 (2,25 com revisão) × 3,53 |

**Aprovado.** Junto com a segunda rodada: o Capataz com DSH passou em 3 de 3 tarefas novas (duas pequenas, uma grande),
sempre com menos Claude que o direto e preferido pelo revisor às cegas nas três, ao custo de ~1,5 a 2,5× mais tempo.
Limites: uma execução por braço; revisor do mesmo fornecedor de um dos autores; contratos de banco não rodados.
Patches: `m5b-jr2-*.patch`.

## Quarta rodada: Capataz mais rápido (`9966193`, 25/11/2026)

Mudanças: concorrência padrão 4 limitada pela RAM livre (subiu com 4, 13 GB livres); lead com `effort low` e
`MaxTurns 15`; decisor trata issue com uma mudança principal como `plan=false`; lead dsh-only devolve uma subtarefa só
para job pequeno. Mesmas tarefas e bases; desta vez sem `skipPlan` no pedido (o decisor decide). Antes, A e B rodaram
com `skipPlan:false` forçado pelo pedido.

| | Antes | Agora | Qualidade (revisão às cegas, antes × agora) |
|---|---|---|---|
| A (#51) | 7m01s, US$ 0,475, plano + 3 subtarefas | **2m35s, US$ 0,021**, sem plano, 1 subtarefa | **pior:** agora só um teste redundante; não fez o que faltava (método por firmware no COBERTURA, log). Insuficiente. |
| B (#53) | 5m00s, US$ 0,532 | **3m57s, US$ 0,039**, sem plano | **pior:** só docs e testes; não cobriu o REP por DI. Aceitável pela letra da issue. |
| Grande (job-radar-au) | 14m21s, US$ 1,27 (lead 1,13), 16 subtarefas | **7m13s, US$ 0,84** (lead 0,76; plano 2m07s), 11 subtarefas | **quase igual:** cobre todos os itens; antes mais robusto e testado; agora mergeável com < 1 h de ajustes (`TryCreate`, menu que fecha, teste da lista de fontes). |

Build estrito e todos os testes passaram nas três. Cota: 50% → 51% (A+B) → 53% (grande).

Leitura:
- **Concorrência 4 + lead `low`/15 turnos:** ganho real na tarefa grande (metade do tempo, -34% de custo) sem perda
  relevante de qualidade.
- **Pular o lead em tarefa pequena:** 2–3× mais rápido e ~20× mais barato, mas perdeu justamente o que o lead fazia:
  explorar a base e achar o que ainda falta (as duas issues já estavam quase feitas na base). O DSH sozinho fez o mínimo.
- O `num_turns` do lead foi 49 com `--max-turns 15` (passado à CLI): a contagem parece incluir subagentes do próprio
  `claude`. Não investigado.

Próximo passo sugerido: tarefa pequena **com** lead (agora barato, `effort low`) mas com a regra de uma subtarefa só;
ou seja, voltar o decisor a planejar issues e manter o lead sem corrente. Patches: `m5b-*-r2.patch`, `m5b-jr3-capataz.patch`.

## Investigação: por que a tarefa pequena sem lead perdeu qualidade, e a solução (26/11/2026)

**Causa.** O DSH sozinho não errou: a resposta dele mostra que verificou a base, viu que o obrigatório da #51 já existia
e só reforçou um teste. Ele segue o texto ao pé da letra. O lead fazia outra coisa: explorava a base, achava o que
ainda faltava (método por firmware no COBERTURA, REP por DI na #53) e escrevia uma subtarefa precisa. Sem lead, esse
trabalho sumiu.

**Hipótese descartada: ferramentas do lead.** O `claude -p` do lead carrega todas as ferramentas (menos as de edição).
Restringir a `--tools Read,Grep,Glob` cortou 3× a releitura de contexto numa sonda pequena, mas no lead real ficou no
ruído (planos A/B/grande: US$ 0,21/0,43/0,69 → 0,25/0,42/0,75). O custo do lead é escrita de cache (arquivos lidos) e
saída, não definição de ferramentas. Mudança desfeita. O `num_turns` (49 com `--max-turns 15`) não é a mesma unidade
do limite: uma sonda com `--max-turns 2` terminou com sucesso e `num_turns` 4.

**Solução medida: lead + uma subtarefa.** Com o lead barato (`effort low`) e a regra "job pequeno = uma subtarefa":

| | Plano completo (r1) | Sem lead (r2) | Lead + 1 subtarefa (r3) | idem, decisor decide (r4) |
|---|---|---|---|---|
| A (#51) | 7m01s, US$ 0,48 | 2m35s, 0,02 | 4m19s, 0,32 | **1m28s, 0,23** |
| B (#53) | 5m00s, 0,53 | 3m57s, 0,04 | 3m25s, 0,43 | **3m10s, 0,45** |
| Revisão às cegas | melhor | insuficiente (A) / lacuna REP (B) | mergeável nas duas, "bom o bastante" | A: documentou o que faltava e justificou não fazer o opcional; B: subtarefa direto no REP por DI |

Build estrito e todos os testes passaram em todas. **Regra adotada** (`5a377e9`): mudança roteada para worker barato
(`Router:PlanForWorkers`, padrão `dsh`) sempre passa pelo lead (`Router:PlanForCheapWorkers=true`); o lead mantém
tarefa pequena em uma subtarefa. Pular o lead só faz sentido com worker mais forte.

Resultado do conjunto de mudanças de velocidade: tarefa grande 14m21s → 7m13s; tarefas pequenas 5–7 min → 1,5–3,5 min,
com o lead ainda explorando a base.

## Pesquisa de cota e velocidade: o que foi testado (26/11/2026)

Relatório: `reports/Cota do lead e velocidade do Capataz.md`. Testado aqui, por custo-benefício:

- **Cache do lead entre planos** (`CLAUDE_CODE_DISABLE_GIT_INSTRUCTIONS=1`, sem `--exclude-dynamic-system-prompt-sections`):
  dois planos seguidos da tarefa A no mesmo clone. Antes: cache write 48,6k → 55,6k; depois: 54,6k → 62,8k. **Sem
  ganho**: a gravação de cache é quase toda o conteúdo lido na exploração, novo a cada turno; o prefixo reaproveitável
  é pequeno. Revertido (`7195f50`).
- **Medição fracionária da cota:** o `rate_limit_event` do `claude -p --output-format stream-json` existe, mas trouxe
  `utilization` 0.08 / 0.3, a mesma resolução de pontos inteiros do `/usage`. Não resolve.
- **Velocidade:** `MaxConcurrency` padrão 6 e `MaxConcurrentVerifications` 3 (semáforo no `Verifier`, a espera não conta
  no timeout; `f73aca4`, com teste). **Não medido na tarefa grande:** com o Firefox e o WSL ocupando ~7 GB, sobraram
  5 GB livres e o limite automático baixou a concorrência para 2 (comportamento correto). Medir com a RAM livre.

Conclusão para a cota: os dois ganhos baratos de configuração não existem; o que resta para reduzir a cota do lead é
ler menos (contexto pré-montado ou explorador fora da cota, como o Codex) e escrever menos saída — mudanças maiores e
que exigem A/B de qualidade.

## Lead Codex × lead Sonnet (26/11/2026)

Servidor com `Lead:Provider=codex` (Codex CLI, assinatura ChatGPT Go), mesmo pedido e mesmas bases.

| Plano (`planOnly`) | Codex | Sonnet |
|---|---|---|
| A (#51) | 26 s, 0 Claude; "já atendida, nada a fazer" | 21–27 s, US$ 0,21–0,29; achou o método por firmware que faltava |
| B (#53) | 37 s; só documentar o HttpClient próprio | 54–62 s, US$ 0,42–0,43; achou o REP por DI |
| Grande | 63 s; 10 subtarefas, DisplayName só em 3 telas | 2–2,5 min, US$ 0,69–0,75 |

Tarefa grande completa com lead Codex: ✅ completed, 25m27s (concorrência 2 pela RAM), Claude US$ 0,001 (só o
decisor), DSH US$ 0,49, cota do Codex +1 ponto (80% → 81%); build e 787 testes passam. **Revisão às cegas contra o
lead Sonnet (jr3): Codex não mergeável** (faltou a tecla `s`, DisplayName em 4 de 10 telas, desempate quebra com
nulos no Postgres, fila da /status não é a fila real; 1–2 h de retrabalho). Sonnet cobre tudo, ~30 min de ajuste.

**Conclusão:** o Codex como lead zera o Claude, mas planeja raso, a mesma perda de qualidade de pular o lead. O lead
fica no Sonnet. O que sobra para cortar cota do lead é contexto pré-montado e saída menor, sem atalho barato provado.

## Tarefa grande com 6 workers e no máximo 3 verificações (26/11/2026)

Mesma tarefa grande (job-radar-au, base `bd6bbf3`), lead Sonnet, `MaxConcurrency` 6 (13,4 GB livres, o limite
automático manteve 6) e `MaxConcurrentVerifications` 3.

| | Concorrência 4 (`9966193`) | Concorrência 6 + gate de verificação |
|---|---|---|
| Tempo | 7m13s | 7m35s |
| Plano | — | 143 s, US$ 0,91, 11 subtarefas |
| Workers / reparo | — | US$ 0,25 / 0 |
| Total | — | US$ 1,16 |
| Resultado | — | ✅ 11/11 subtarefas, build sem avisos, 786 testes passam (0 falhas) |

**Conclusão:** de 4 para 6 workers não há ganho de tempo; o gargalo é o plano (~2,4 min) e a cadeia de dependências
entre subtarefas, não o número de workers. A configuração fica (não piora nada). O que resta para acelerar e baratear
é o lead: planos com menos subtarefas e mais independentes, e contexto pré-montado.

## Lead com passos independentes e descrições curtas (26/11/2026)

Outra máquina, mesma tarefa grande (job-radar-au, base `bd6bbf3`). O `prompts/jr.txt` não estava nela: o pedido foi
remontado do escopo (#41 sem "Agregadores", #39 parte 1, #33 item 3) com o texto das issues, então os números não se
comparam direto com as rodadas anteriores.

Medição de partida do plano: a saída era 21–25 mil tokens, o JSON do plano 18–23 mil caracteres (13–16 mil só de
descrições), 51–60 leituras e buscas e cadeia de dependências de 5–6 passos.

Mudança (`LeadPrompt`, só com `dsh` como único worker): dividir por funcionalidade, `dependsOn` só quando preciso,
cadeia alvo de 3; descrição com menos de 900 caracteres, sem repetir o pedido; explorar menos, ler em lote, sem texto
entre chamadas.

| Plano apenas (média de 2) | Antes | Depois |
|---|---|---|
| Tempo | 150 s | 117 s (−22%) |
| Custo (US$) | 0,90 | 0,73 (−19%) |
| Tokens de saída | 23,3 mil | 17,5 mil (−25%) |
| Cache write | 149 mil | 119 mil (−20%) |
| Subtarefas | 12 e 10 | 9 e 8 |
| Maior cadeia | 6 e 5 | 3 e 2 |

| Job completo (1 execução por braço) | Antes | Depois |
|---|---|---|
| Resultado | ✅ 9 subtarefas, sem reparo | ✅ 7 subtarefas, 1 reparo no DSH |
| Build `-warnaserror` e testes | ✅ | ✅ |
| Plano | 137 s, US$ 0,90 | 131 s, US$ 0,83 |
| Total (US$) | 1,01 | 0,96 |
| Tempo | 9m58s | 14m52s |

O tempo total não vale como comparação: o braço "depois" rodou primeiro, com o cache de build frio (verificação final
93 s contra 35 s). Mas os passos por funcionalidade também ficaram mais longos no worker (o maior levou 351 s, contra
213 s), então não há prova de ganho de tempo no job inteiro. No job completo o ganho de plano também foi bem menor que
na média de plano apenas.

Revisão às cegas (um agente; testes de contrato com PostgreSQL e SQL Server nos dois): **"depois" melhor e mergeável**
(30–60 min de polimento: altura da linha, menu "mais", skill `site-web` não atualizada). "Antes" não mergeável: o menu
"Mais" fica coberto ou cortado (1–2 h). Testes de contrato: 200/200 e 196/196.

**Decisão:** mudança mantida (plano mais barato, qualidade não piorou). Tempo do job medido abaixo. Patches:
`m5b-jr4-*.patch`.

### Tempo do job com cache quente, ordem alternada (26/11/2026)

Mesma máquina, tarefa e base. Um aquecimento de build e teste, depois antigo (B1), novo (N1), novo (N2), antigo (B2),
um servidor limpo por execução, concorrência 6 nas quatro. As quatro terminaram `completed` (juiz: `dotnet test -c Release`).

| | B1 antigo | N1 novo | N2 novo | B2 antigo |
|---|---|---|---|---|
| Tempo total | 15m54s | 10m51s | 9m53s | 11m37s |
| Plano | 159 s | 93 s | 98 s | 149 s |
| Subtarefas / maior cadeia | 12 / 7 | 8 / 2 | 7 / 2 | 10 / 6 |
| Worker mais longo | 131 s | 272 s | 243 s | 132 s |
| Verificação média por subtarefa | 75 s | 33 s | 42 s | 41 s |
| Reparos | 0 | 1 (conflito de merge) | 0 | 0 |
| Custo (US$) lead + workers | 0,83 + 0,10 | 0,62 + 0,17 | 0,67 + 0,12 | 0,88 + 0,09 |
| Custo total (US$) | 0,93 | 0,79 | 0,79 | 0,96 |

Média: 13m46s → 10m22s (−25%), US$ 0,95 → 0,79 (−16%), lead −24%. A média de tempo está inflada pela B1, que teve
verificações quase 2× mais lentas (causa não investigada); contra a B2, o ganho é de 7% a 15%. O plano ficou ~55 s mais
rápido nas duas, mas os passos maiores quase dobram o worker mais longo e devolvem parte do ganho. Um conflito de merge
na N1 (`AboutYouPage.razor`), resolvido pelo DSH: passos paralelos podem tocar o mesmo arquivo mais do que o previsto.
O código destas quatro execuções não passou por revisão às cegas.

Achado à parte: no Windows, uma `DataDirectory` com caminho longo faz o `git worktree add` falhar com
"Filename too long". Corrigido: o `GitClient` passa `core.longpaths=true` em toda chamada (`LongPathTests`).

## Lead DeepSeek V4 Pro (dsh) × Sonnet × Codex (26/11/2026)

`Lead:Provider=dsh` (novo `DshLead`: `dsh --profile headless` no preset `read-only`, modelo trocado por `--patch`
para `deepseek-v4-pro`, schema no prompt). Mesmos pedidos, `allowedWorkers=["dsh"]`, `planOnly`, clones limpos
(`po-*-dsh`), servidor separado na porta 5318. Uma execução por tarefa.

| Plano | dsh V4 Pro | Codex | Sonnet |
|---|---|---|---|
| A (#51) | 1m52s, US$ 0,05, 8 passos; **refaz o que já existe** (troca `MapPost` por `MapMethods`, já presente na base); não achou o método por firmware no COBERTURA | 26 s; "nada a fazer" | 21–27 s, US$ 0,21–0,29; achou o que faltava |
| B (#53) | 3m38s, US$ 0,11, 16 passos; viu que a base já cumpre, com evidência por arquivo e linha; propôs o opcional (prazo por lote), não o REP por DI | 37 s; só documentar | 54–62 s, US$ 0,42–0,43; achou o REP por DI |
| Grande | 9m17s, US$ 0,30 (1ª tentativa estourou os 300 s, 2ª passou); 8 subtarefas | 63 s; 10 subtarefas | 2–2,5 min, US$ 0,69–0,75; 12 subtarefas |

Tarefa grande, o que pesou na revisão às cegas do Codex:
- Tecla `s` (abrir na fonte): ✅ (o Codex não fez).
- DisplayName: barra, gaveta, Hoje e triagem, ~4 telas (Sonnet: as ~10, incluindo vaga, calibragem, captura,
  requisitos e "sobre você"). Mesma lacuna do Codex.
- ❌ Põe `DisplayName` em `MatchingProfile`, que entra no `RulesHash` (`ProfileCatalog.cs:177`): trocar o nome
  exibido reavaliaria todas as vagas. O Sonnet evitou isso de forma explícita.
- ❌ Fila da /status conta toda vaga sem descrição, sem `minScore` nem `postedSince` de `ListToFetchAsync`: o mesmo
  "não é a fila real" do Codex. O Sonnet usa as fontes que buscam descrição e os mesmos filtros.
- Desempate sem tratar nulos de `PostedAt` (o Codex quebrou nos nulos no Postgres); não conferido.

**Conclusão:** o V4 Pro planeja melhor que o Codex do Go na tarefa grande e custa 25–40% do Sonnet em dólar, sem
cota do Claude, mas repete as lacunas que tornaram o Codex não mergeável e erra a tarefa A. É 2 a 4 vezes mais lento
e o `Lead:TimeoutSeconds` de 300 s não basta para tarefa grande. O lead fica no Sonnet. 💭 Uma execução por braço;
não rodei o job completo nem a revisão às cegas do V4 Pro.
