# Velocidade: Capataz direto × Claude Code sozinho × Claude Code chamando o Capataz (21/12/2026)

Mesmas quatro tarefas da landing page (`docs/M5-dsh/relatorio.md`): ControlId.Net em `a75cd9f` (#51, #53 e #64–66) e
job-radar-au em `bd6bbf3` (#41 sem "Agregadores", #39 parte 1, #33 item 3). Clone limpo sem remoto por execução, mesmo
texto (o das issues) e os mesmos comandos de verificação no fim do pedido. Uma execução por vez, ordem dos braços
alternada. Uma execução por braço: indício, não benchmark. Sem revisão às cegas desta vez.

- **Capataz direto:** `capataz run "<pedido>"`, com `.capataz.json` dando build e teste.
- **Claude Code sozinho:** `claude -p` (Sonnet 5.5, padrão da conta), `acceptEdits`.
- **Claude Code + Capataz:** `claude -p` com só o MCP do Capataz (`capataz mcp`) e a skill `delegate-to-capataz`,
  instruído a criar o job, esperar, ler o diff e fazer o merge, sem escrever o código.

## Resultado

| Tarefa | Capataz direto | Claude Code sozinho | Claude Code + Capataz |
|---|---|---|---|
| #51 rotas GET e POST | 1m59s, US$ 0,00, nada mudou | **1m20s**, US$ 0,26, nada mudou | 2m20s, US$ 0,14, nada mudou |
| #53 prazo de conexão | 2m11s, US$ 0,00, nada mudou | **1m15s**, US$ 0,31, nada mudou | 6m39s, US$ 0,16, 4 arq. (REP por DI + testes) |
| Grande (job-radar-au) | 14m27s, US$ 0,23, 21 arq.; job `needs_human` | **6m39s**, US$ 1,35, 23 arq. | 16m15s, ~US$ 0,81, 26 arq. |
| Três issues (#64–66) | 16m56s, US$ 0,49; **sem entrega** | **10m46s**, US$ 2,15, 14 arq. | 44m01s, US$ 4,33, 22 arq. |

Custo é o equivalente em preço de API (Claude) mais o custo estimado dos jobs.

- **#51 e #53:** a base já cumpre quase tudo (como no M5). O tempo mede quanto cada braço leva para concluir isso.
  O Capataz direto mandou as duas para `agy-gemini` sem plano.
- **Capataz direto, primeira tentativa (lead Gemini, configuração atual):** falhou antes de executar nas duas tarefas
  grandes: 503 do Gemini (15 s) e plano rejeitado por "acceptance repeats the description" (14 s), sem nova tentativa
  nem uso do `Lead:Fallback=codex`. Na repetição, a cota diária gratuita do Gemini já tinha acabado (429). Os números
  da tabela são da repetição com `Lead.Provider=claude` (Sonnet), como no M5; depois a configuração voltou para `gemini`.
- **Grande, Capataz direto:** plano de 4 subtarefas, todas concluídas; a verificação final falhou no `restore` por
  NU1903 (aviso de vulnerabilidade em `Microsoft.Extensions.Validation`, já presente na base) e o reparo pelo opencode
  deu HTTP 400. Conferido à parte com `-p:NuGetAudit=false`: build sem erros e testes passando.
- **Três issues, Capataz direto:** #64 e #65 concluídas; #66 estourou `max_steps`, reparo opencode com HTTP 400 e
  reparo Claude sem mudanças. Job `needs_human`, sem branch de integração.
- **Claude Code + Capataz:** só terminou porque o Claude contornou as falhas: jobs sem plano, workers escolhidos à mão
  e jobs de continuação. Três issues: 12 jobs, 10 falharam; o merge foi feito sem ler o diff inteiro (87 mil caracteres)
  e a revisão do Capataz deixou três pontos abertos (mascaramento de JSON truncado, testes de objeto secreto e
  `Set-Cookie`, observador sem prazo). Grande: fez merge de jobs marcados `failed` depois de conferir build e teste.
- **job-radar-au:** a base não compila mais como está por causa do NU1903; os dois braços com Claude contornaram com
  `-p:NuGetAudit=false`.

## Leitura

O Claude Code sozinho foi o mais rápido nas quatro, de 1,3 a 4 vezes. Contra novembro, o Capataz direto com lead
Sonnet ficou parecido na tarefa grande (14m27s; era 14m21s) e mais rápido nas três issues (16m56s; era 33m11s), mas
não entregou nenhuma das duas: os bloqueios foram a base quebrada (NU1903), o reparo pelo opencode e o `max_steps`.
Claude Code chamando o Capataz é o mais lento: soma o tempo do job ao do orquestrador e, quando o job falha, o
Claude refaz a orquestração à mão.

💭 A achar e corrigir, por ordem: lead que falha (503, plano rejeitado) não cai no `Lead:Fallback`; reparo pelo
opencode com HTTP 400; dependência quebrada na base deveria virar aviso no job, não `needs_human`.

Limites: uma execução por braço; servidor atualizado de beta.3 para beta.4 no meio da rodada (#51 e #53 rodaram na
beta.3); custo do braço Claude Code + Capataz na tarefa grande é aproximado (a lista de jobs da pasta pode incluir
jobs de uma primeira tentativa abortada, com base errada).
