# Modelos free: teto por job, rotação e medição

Data: 2027-01-01
Status: Onda 1 e tarefa 2.1 feitas em 01/01/2027; próxima é a 2.2

Continua `2026-12-30-resiliencia-modelos-free-e-harness.md`, que já está todo no código. Aqui entra só o que sobrou ou apareceu depois.

## Estado atual: comece por aqui

| Onda | Tarefa | Issue | Status |
| :--- | :--- | :--- | :--- |
| 1 | 1.1 Registrar o 429 do OpenRouter como 429 | sem issue | feito |
| 1 | 1.2 Teto ou 429 troca de modelo; o job só pausa quando não sobra rota | sem issue | feito |
| 1 | 1.3 Saldo da rota olha todos os modelos do worker | sem issue | feito |
| 1 | 1.4 O teto se renova com a cota do dia | sem issue | feito |
| 2 | 2.1 Papel da chamada na telemetria | #115 | feito |
| 2 | 2.2 Linha de base e calibração do teto | #115 | roteiro pronto; falta rodar |
| 3 | 3.1 Medir o plano dos leads free | #91 | pendente |
| 3 | 3.2 Resultados longos de ferramenta | #129, #115 | pendente |
| 3 | 3.3 Medir o registro na troca de worker | #103 | código entregue no #180; falta medir |
| 4 | 4.1 Limites corretos dos providers já integrados | #56 | pendente |

## O que foi encontrado

Nenhum issue aberto tem o rótulo `bug`. Os defeitos abaixo vieram da leitura do código a partir da #115 e da #56, e ainda não têm issue.

`config/base.json` liga `FreeCalls:Enabled`. Com os padrões (`ReservePercent` 80, `UnknownLimit` 3), cada job pode gastar:

| Rota | Limite do dia | Teto por job | Uma execução pode pedir |
| :--- | ---: | ---: | ---: |
| Gemini `gemini-4-hydrogen` | 20 | 4 | 25 turnos (`GeminiWorker`) |
| OpenRouter free, todos os modelos juntos | 50 | 10 | 50 turnos (`free-http`) |
| Outros modelos Gemini, cada um | 250 | 50 | 25 turnos |
| Provider sem limite diário conhecido (`cerebras`) | – | 3 por subtarefa | 50 turnos (`free-http`) |

O teto é calculado sobre o que resta no dia da primeira chamada, então pode ser ainda menor.

1. **O teto pausa o job mesmo com outro modelo livre.** Na primeira chamada de uma subtarefa ainda há troca de worker. Da segunda em diante, `FreeCallScope.SendReservedAsync` chama `Stop` e o job inteiro pausa. O Hydrogen para na 5ª chamada, embora os outros modelos Gemini tenham teto próprio.
2. **O primeiro 429 pausa o job.** A rotação do `GeminiWorker`, do `GeminiLead`, do `OpenRouterClient` e do `OpenCodeWorker` não chega a agir. Só o `free-http` passa ao próximo modelo (`returnRateLimit`, decisão de 30/12), e ele vem desligado.
3. **Retomar não resolve.** O teto fica gravado por job em `reservations.db` e não muda quando a cota do dia volta. Quem parou no teto para de novo na primeira chamada àquela rota, e a pausa não traz data de retomada.
4. **O 429 do OpenRouter se perde.** Sob o teto, `SendReservedAsync` só registra o 429 do Gemini. No OpenRouter, o cliente e o gateway recebem um cancelamento e gravam `rateLimited: false, dailyExhausted: false`. O job seguinte escolhe o mesmo modelo e pausa também.
5. **O saldo do `opencode` olha só o primeiro modelo.** `RouteBalance` recusa o worker quando o OpenRouter está no teto, mesmo com os três modelos `opencode/*` de `base.json` disponíveis. Para o `free-http` ele não calcula nada.

**Evidência:** leitura do código e 45 testes que passam hoje e fixam os itens 1 a 3, entre eles `Pf_motion_pilot_and_compiler_share_the_session_ceiling_after_restart` (4/4 continua recusado com 250 por dia) e `First_429_blocks_all_followups`. Os itens 4 e 5 vêm só da leitura.

**O que não foi medido:** quantos jobs reais pararam por isso. O servidor em `127.0.0.1:5317` não tinha nenhum job em 01/01, e o banco visto pelo shell do app é uma cópia privada, que não deve ser aberta (tarefa 1.1 do plano anterior).

## D1: decisão do Davi (aprovada em 01/01/2027)

Em 30/12 ficou decidido que o teto por job continua. Este plano mantém o teto, mas muda duas regras dele:

- Ao bater no teto ou num 429, o worker tenta a próxima rota gratuita, e o job pausa só quando não sobra nenhuma.
- O teto vale por job **e por dia de cota**, em vez de por job para sempre.

Consequência: um job difícil pode gastar mais cota gratuita no mesmo dia, somando modelos, e volta a gastar no dia seguinte. Nada passa a ser pago.

Os valores 80 e 3 ficam como estão até a tarefa 2.2, que os calibra com medição.

## Onda 1: o job para de travar com cota disponível

### 1.1 Registrar o 429 do OpenRouter
- Em `FreeCallScope.SendReservedAsync`, registrar o 429 também para `openrouter`, com `dailyExhausted` e a espera já calculados ali.
- Evitar contagem dupla: o `catch` de `OpenRouterClient` e o de `OpenRouterGateway` não registram de novo a mesma chamada.
- No gateway, manter o aviso de subprovedor com falha (`NoteSubProviderFailure`), que hoje também é pulado.
- Teste: depois de um 429 diário, `GetSnapshot` mostra o modelo esgotado e o uso do dia subiu 1.

### 1.2 Trocar de modelo antes de pausar
- Generalizar o que o `free-http` já faz: a recusa por teto e o 429 voltam a quem chamou, com o saldo e a hora de retorno. `Stop` fica para quando não sobra rota.
- Trocar o bloqueio geral (`blocked`) por um bloqueio por provider e modelo, para um 429 não fechar as outras rotas.
- `GeminiWorker`, `GeminiClient`/`GeminiLead`: recusa por teto tira o modelo da rotação desta execução.
- `OpenRouterClient`: o teto é da conta, então a recusa encerra a lista; o 429 passa ao próximo modelo.
- `OpenCodeWorker`: o gateway responde com um sinal próprio de teto, e o worker segue nos modelos `opencode/*`. Não reutilizar o texto do limite diário: ele deixaria os modelos do OpenRouter de fora para todos os jobs até 00:00 UTC.
- Sem modelo no worker, `ModelPolicy` tenta outro worker gratuito, preservando o trabalho parcial (`PriorAttempt`), e só depois pausa.
- Toda rota nova passa por `DataScope.Refusal`, para a troca não sair do nível de privacidade do repositório (#183).
- As chamadas `opencode/*` não passam pelo gateway e continuam marcando o job como medição parcial.
- Testes: (a) Hydrogen no teto continua em outro modelo Gemini, sem pausa; (b) OpenRouter no teto segue num modelo `opencode/*`; (c) sem nenhuma rota, pausa uma vez, com a hora de retorno mais próxima. `First_429_blocks_all_followups` muda de propósito.

### 1.3 Saldo da rota
- `RouteBalance` permite o worker se algum modelo configurado puder ser chamado, e passa a cobrir o `free-http`.
- Modelo fixado pelo usuário continua avaliado sozinho.
- Teste: OpenRouter no teto, `opencode` com um modelo `opencode/*` é permitido; sem ele, recusado.

### 1.4 Teto por dia de cota
- Gravar o dia de cota em cada chamada (coluna nova e opcional em `calls`) e contar o teto só no dia atual. O dia segue o provider: Los Angeles no Gemini, UTC nos demais.
- Linhas antigas, sem o dia, usam a data de `started`.
- Pausa por teto grava `ResumeAt` na próxima renovação. O job pausado continua sem voltar sozinho, como diz `docs/jobs.md`.
- Teste: 4/4 hoje é recusado; depois da renovação, é aceito. No mesmo dia, reiniciar não devolve saldo. Ajustar o teste `Pf_motion_pilot…` a essa regra.

**Como ficou, e o que não cobre:**
- Um lead gratuito sem chamadas passa o plano só a outro lead gratuito; sem nenhum, o job pausa.
- Um 429 da busca do Google no Gemini não pausa: a cota é da busca, e o plano sai sem ela.
- Reparo, crítica e exploradores trocam de modelo dentro do próprio worker, mas, se ele ficar sem nenhum no meio da execução, o job pausa. O reparo troca de worker apenas na escolha de cada tentativa.
- O OpenRouter avisa o OpenCode com status 422, para o CLI não repetir a chamada.

**Fim da onda:** atualizar `docs/config.md` (tabela `FreeCalls` e seção `FreeHttp`), `dotnet build Capataz.sln --nologo` e `dotnet test tests/Capataz.Tests`.

## Onda 2: medir antes de ajustar (#115)

### 2.1 Papel da chamada
- Hoje tudo que não é subtarefa aparece como `lead`, inclusive a revisão. Gravar o papel (`plan`, `worker`, `repair`, `review`) em coluna opcional e mostrá-lo em `/stats/free-calls`.
- Como ficou: `role` em cada tarefa e o total em `byRole`. Exploradores e pesquisa na web contam como `plan`; o batedor de uma subtarefa e a resposta direta, como `worker`; os três críticos, como `review`. Chamadas antigas, ou que ninguém marcou, aparecem como `unknown`.
- O conserto que o worker faz na própria execução, antes de entregar, conta como `worker`, não como `repair`.

### 2.2 Linha de base e teto
- Roteiro, tarefas e comandos: `docs/B7-teto-free/roteiro.md`. Falta salvar as chaves do Gemini e do OpenRouter nesta máquina e rodar.
- Rodar de 4 a 6 tarefas reais com `capataz paired`, duas vezes cada, no servidor iniciado pelo terminal do usuário.
- Registrar por papel e provider: chamadas, 429, pausas, aprovação e tempo.
- Escolher `ReservePercent` e `UnknownLimit` para que a maioria das execuções aprovadas caiba no teto. Gravar só se diferir do padrão do código.
- Saída: relatório em `docs/`, que também serve de "antes" para a Onda 3.

## Onda 3: gastar menos chamadas por tarefa aprovada

Uma mudança por vez, comparada com a linha de base. Fica só o que reduzir chamadas sem baixar a aprovação.

### 3.1 Plano dos leads free (#91)
- Rodar as tarefas A, B e grande do M5 em `planOnly` com os leads Gemini e OpenRouter atuais.
- Conferir: lugares afetados listados, nada refeito, cada requisito em alguma subtarefa.
- Se o plano for raso, exigir a lista de ocorrências antes da divisão e medir de novo. Se continuar raso em tarefa grande, o roteador manda esse plano a um lead mais forte.

### 3.2 Resultados longos (#129)
- Vale para `free-http` e `gemini`, que têm ferramentas próprias; nos CLIs externos, só documentar.
- Medir o tamanho dos resultados por ferramenta. Hoje `read_file` do `free-http` devolve até 24 mil caracteres.
- Encurtar com começo, fim, erros completos e uma referência para ler o resto. Desligado por padrão até a comparação.

### 3.3 Troca de worker (#103)
- O registro das últimas tentativas já foi entregue no #180 (`PriorWork`): motivo da parada, commit, resultado dos comandos e última mensagem.
- Falta o critério de pronto da issue: comparar tokens, chamadas e sucesso na retomada, com e sem o registro.

## Onda 4: providers já integrados (#56)

`cerebras`, `groq` e `nvidia` já têm preset e funcionam no `free-http`; o texto da issue está desatualizado.

### 4.1 Limites corretos
- Conferir na documentação de cada provider os limites citados na issue antes de gravar qualquer número.
- Preencher `DailyRequestLimit` do `cerebras`, que hoje cai no teto de 3.
- Acrescentar limite de tokens por minuto em `OpenAiCompatibleOptions`, aplicado antes do envio. O `groq` depende disso.
- O catálogo anuncia 128 mil tokens para o `free-http` mesmo quando só há rota de 8.192: usar o maior contexto entre as rotas disponíveis.
- Provider novo só depois disso, e só se a Onda 2 mostrar falta de cota.

## Fora deste plano

| Issue | Motivo |
| :--- | :--- |
| #55 | Boa parte já existe (contratos, subtarefas pequenas, compilação na sessão). Reavaliar depois da Onda 2 |
| #126, #110, #169 | Marcadas como `guardado` |
| #89, #134 | Dependem de medição; fazem mais sentido depois da Onda 1 |
| #90, #92 | Qualidade da verificação, não específicas de modelo free |

## Regras

- Começar de `origin/main` atualizado. Em 01/01 o `main` local estava 8 commits atrás (#177 a #184). Os cinco defeitos continuam lá: `FreeCallScope.cs`, `FreeCallContext.cs` e `config/base.json` não mudaram.
- Por tarefa, rodar só as classes tocadas: `FreeCallScopeTests`, `FreeHttpWorkerTests`, `GeminiRotationTests`, `OpenRouterClientTests`, `OpenRouterGatewayTests`, `OpenCodeWorkerTests`. Suíte inteira uma vez no fim da onda.
- `Workers` não depende de `Budget` nem de `Jobs`: o que os dois lados usam fica em `Contracts/FreeCallContext.cs`.
- Chaves de configuração e nomes de eventos não mudam; colunas novas são opcionais.
- Os arquivos da Onda 1 se sobrepõem: fazer 1.1 a 1.4 em sequência, não em paralelo.
