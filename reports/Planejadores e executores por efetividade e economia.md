# Planejadores e executores do Capataz por efetividade e economia

Data: 01/12/2026.

**Mantenha o Sonnet como planejador e use o DeepSeek (`dsh`) como executor padrão.** O Antigravity com Claude Sonnet 5.5
Low é um bom candidato para tarefas pequenas e bem descritas, mas ainda tem pouca prova.

## Como ler os números

- Os custos não são todos comparáveis. O `dsh` cobra dinheiro. No Claude, o valor é o equivalente de API, descontado da
  assinatura. Codex e Antigravity consomem cotas que o Capataz mede pouco (Codex) ou não mede (Antigravity).
- As comparações de 24 a 26/11 têm uma execução por braço: são indício, não benchmark. Os revisores às cegas são do mesmo
  fornecedor de um dos autores.
- Preços e versões são os da época de cada teste.

## Planejadores

| Planejador | Custo por plano (US$) | Tempo | Qualidade observada | Veredito |
|---|---|---|---|---|
| Sonnet 5.5 | 0,21–0,43 (pequeno), 0,69–0,75 (grande) | 21 s a 2,5 min | melhor: achou o que faltava | **padrão** |
| Opus 5.5 | em duas tarefas, total igual ao do Sonnet (0,89 × 0,85) | não comparado | entregou as duas | sem ganho demonstrado |
| DeepSeek V4 Pro | 0,05–0,30 | 2 a 9 min | lacunas; errou uma tarefa pequena; estourou o prazo de 300 s uma vez | reserva fraca |
| Codex | fora da cota Claude | 26–63 s | plano raso; resultado grande não mergeável | só se faltar Claude |
| Sem planejador | zero | o mais rápido | com `dsh`, fez o mínimo nas duas tarefas pequenas | só com pedido preciso e executor forte |

Ajustes no lead (instruções para passos independentes e descrições curtas) reduziram, na média de duas execuções, o
tempo do plano em 22% e o custo em 19%, sem piorar a revisão do job comparado.

## Executores

Os números de aprovação vêm do log local de eventos. Misturam tarefas, configurações e defeitos já corrigidos. Aprovar
significa passar na verificação da tarefa, não passar por revisão.

| Executor | Aprovadas | Tempo mediano | Custo | Observação |
|---|---|---|---|---|
| `dsh` | 36 de 43 | 153 s | cerca de US$ 0,03 por tarefa | a maior amostra, inclusive tarefas grandes |
| Antigravity, todas as configurações | 11 de 13 | 40 s | cota da assinatura | inclui testes de brinquedo |
| Antigravity, Sonnet Low (configuração final) | 7 de 7 | cerca de 40 s ou menos | cota da assinatura | só #18, #19 e #20, com repetições |
| Antigravity, Gemini 4 | falhou na única tarefa real | não comparável | cota esgotada | reteste pendente |
| Codex | 2 de 2 | cerca de 68 s | cota do ChatGPT Go | amostra pequena demais |
| Claude (reparo e escalada) | resolve parte das falhas | não comparado | cerca de US$ 0,20 em média (0,03 a 0,68) | só como último degrau |

Ressalvas do 7 de 7: os pedidos foram escritos com detalhes que ajudam o executor, não houve revisão às cegas, e um dos
testes escritos pelo worker (repetição da #20) ficou mais fraco que o pedido, sem passar pela CLI. Duas dessas sete
tarefas estavam em jobs que falharam por um comando de teste errado, não pelo código.

## Capataz com Sonnet e `dsh` contra o Claude Code sozinho

| Cenário (25/11) | Capataz (US$, tempo) | Claude Code direto (US$, tempo) |
|---|---|---|
| Tarefa pequena A (#51 do ControlId.Net) | 0,48, 7 min | 1,17, cerca de 3 min |
| Tarefa pequena B (#53 do ControlId.Net) | 0,53, 5 min | 1,10, cerca de 3 min |
| Tarefa grande (job-radar-au) | 1,27, 14 min | 3,53, 10 min |

Nas três, o revisor às cegas preferiu o Capataz. Em uma tarefa grande anterior, com requisito de segurança, nenhum dos
dois braços entregou algo mergeável. Ajustes posteriores reduziram o tempo e o custo do Capataz (tarefa grande:
7 min, US$ 0,84, com qualidade quase igual).

## O que usar

| Tipo de pedido | Planejador | Executor |
|---|---|---|
| Pequeno e preciso (arquivo e critério claros) | nenhum | Antigravity Sonnet Low |
| Pequeno e vago, que exige explorar | Sonnet, esforço baixo | `dsh` |
| Grande, várias partes | Sonnet | `dsh` em paralelo |
| Segurança ou risco alto | Sonnet | qualquer um, com revisão humana obrigatória |

A tabela é uma recomendação a partir dos indícios acima, não um resultado medido por categoria.

## Onde economizar

1. **Planejador:** é o maior custo do Claude. Nos 12 planos com dados de uso, a média foi de US$ 0,32 em equivalente de
   API. Na cota da assinatura, o que mais pesa parece ser escrita de cache e saída (fontes não oficiais, ver
   [Cota do lead e velocidade do Capataz](Cota%20do%20lead%20e%20velocidade%20do%20Capataz.md)).
2. **Comando de teste:** um comando errado na #18 custou US$ 0,335 em reparo, novo plano e escalada. Valide o comando
   antes do job.
3. **Antigravity no roteamento:** com `CostRank` 30, o assessor ainda sugere `dsh`. Manter a escolha manual até haver
   umas 20 tarefas reais variadas.
4. **Hipótese a testar:** planejar com o Sonnet pelo Antigravity tiraria o planejador da cota do Claude. O Capataz não
   suporta esse planejador, e a falta de busca no `agy` pode piorar o plano.

## Em aberto

- **Prazo:** o `docs/PLANO.md` marca 09/12 para o downgrade do Max para o Pro, e a tabela de medição semanal que
  decidiria isso está vazia.
- Reteste dos modelos Gemini 4 Carbon e Hydrogen no Antigravity.
- Preço do Codex a confirmar (issue #17).
- Tamanho das cotas do Antigravity: desconhecido. A dos Gemini acabou durante os testes de 01/12, depois de várias
  execuções em paralelo; a do Sonnet seguiu disponível.

## Totais registrados (24/11 a 01/12)

35 jobs, 28 aprovados (80%), inclusive testes e jobs de brinquedo. Dinheiro (workers pagos): US$ 1,38. Equivalente de
assinatura: US$ 5,18, dos quais US$ 3,79 do planejador.

## Fontes

- `docs/PLANO.md` (M4 e A/B Opus × Sonnet de 24/11; preços da DeepSeek).
- `docs/M5-dsh/relatorio.md` (comparações com o Claude Code, leads Codex e DeepSeek, velocidade).
- `capataz stats --from 2026-11-01 --to 2026-12-01` e o log de eventos local (`capataz.db`), em 01/12.
- Issue #8 (testes do Antigravity).
