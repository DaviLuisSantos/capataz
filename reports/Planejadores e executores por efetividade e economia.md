# Planejadores e executores do Capataz por efetividade e economia

Data: 01/12/2026.

**Mantenha o Sonnet como planejador e use o DeepSeek (`dsh`) como executor padrão.** O Antigravity com Claude Sonnet 5.5
Low é um bom candidato para tarefas pequenas e bem descritas, mas ainda tem pouca prova. No
[teste comparativo](#teste-comparativo-nas-mesmas-tarefas-0112) feito depois, nenhum executor entregou, sem planejador,
um diff grande pronto para merge. O Antigravity foi o mais rápido e passou na tarefa grande, mas parou sem alterar
nada na média, duas vezes seguidas.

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
| Antigravity, Gemini 4 (reteste com a configuração nova) | 2 de 4 variantes na #20 | ver abaixo | cota da assinatura | antes, falhou na única tarefa real |
| Codex | 2 de 2 | cerca de 68 s | cota do ChatGPT Go | amostra pequena demais |
| GitHub Copilot CLI | não testado | não testado | não testado | a conta não tem modelos liberados na CLI (ver "Em aberto") |
| Claude (reparo e escalada) | resolve parte das falhas | não comparado | cerca de US$ 0,20 em média (0,03 a 0,68) | só como último degrau |

Ressalvas do 7 de 7: os pedidos foram escritos com detalhes que ajudam o executor, não houve revisão às cegas, e um dos
testes escritos pelo worker (repetição da #20) ficou mais fraco que o pedido, sem passar pela CLI. Duas dessas sete
tarefas estavam em jobs que falharam por um comando de teste errado, não pelo código.

### Reteste dos Gemini 4 (01/12, 15h)

Issue #20 a partir de `6623cd6`, uma execução por variante, chamadas diretas ao `agy` (não pelo Capataz), com a regra e
a lista de comandos aceitos usadas com o Sonnet, limite de 600 s e `dotnet test` como verificação. Nenhum comando negado
apareceu.

| Modelo | Resultado | Tempo do worker |
|---|---|---|
| Carbon low | passou (813 testes) | 558 s, perto do limite |
| Carbon medium | sem alteração em 600 s | estourou o limite |
| Hydrogen low | não compilou (erros no teste escrito) | 73 s |
| Hydrogen medium | passou (811 testes) | 135 s |

Para comparação, o Sonnet low passou 2 de 2 nas mesmas condições, em 38 a 57 s. Os diffs dos Gemini não foram revisados.

## Capataz com Sonnet e `dsh` contra o Claude Code sozinho

| Cenário (25/11) | Capataz (US$, tempo) | Claude Code direto (US$, tempo) |
|---|---|---|
| Tarefa pequena A (#51 do ControlId.Net) | 0,48, 7 min | 1,17, cerca de 3 min |
| Tarefa pequena B (#53 do ControlId.Net) | 0,53, 5 min | 1,10, cerca de 3 min |
| Tarefa grande (job-radar-au) | 1,27, 14 min | 3,53, 10 min |

Nas três, o revisor às cegas preferiu o Capataz. Em uma tarefa grande anterior, com requisito de segurança, nenhum dos
dois braços entregou algo mergeável. Ajustes posteriores reduziram o tempo e o custo do Capataz (tarefa grande:
7 min, US$ 0,84, com qualidade quase igual).

## Teste comparativo nas mesmas tarefas (01/12)

Cinco tarefas refeitas a partir de commits reais deste repositório, cada uma num repositório isolado, sem o histórico
com a solução. Mesmo pedido para os três, sem citar arquivos. Uma tarefa por vez, com `capataz run --worker` (sem
planejador, reparo ou escalada) e `dotnet test Capataz.sln` como verificação. Depois, revisão às cegas dos diffs (um
revisor Claude por tarefa, só por leitura) e os testes originais do commit onde compilaram.

| Tarefa | Commit de referência (partida) |
|---|---|
| T1: o assessor por regras reconhecer perguntas | `6984f04` (`ca15e52`) |
| T2: remoção de acentos no binário publicado | `236334e` (`1705fcd`) |
| T3: gasto do lead DeepSeek e `--help` | `f72c920` (`2310987`) |
| T4: texto das issues para o worker (média) | `fb3ddf6` (`d11fc63`) |
| T5: pull e push pelo servidor (grande) | `1705fcd` (`6984f04`) |

### Por tarefa (verificação e nota da revisão, 0 a 10)

| Tarefa | `dsh` | Antigravity Sonnet Low | Codex |
|---|---|---|---|
| T1 | aprovada, 4,5 | aprovada, 6 | aprovada, 3,5 |
| T2 | aprovada, 9,5 | reprovada (teste próprio), 6,5 | reprovada (teste próprio), 3,5 |
| T3 | reprovada (não compilou), 6 | aprovada, 5,5 | aprovada, 7 |
| T4 | reprovada (limite de 80 passos; não compilou), 8 | **sem alteração**, 2 de 2 tentativas (o Capataz marcou como aprovada, com aviso) | aprovada, 2 |
| T5 | reprovada (limite de 80 passos; não compilou), 5 e 8,5 (duas revisões) | aprovada, 7 | reprovada (teste próprio), 1 |

### Consolidado

| | `dsh` | Antigravity | Codex |
|---|---|---|---|
| Aprovadas na verificação | 2 de 5 | 3 de 5 | 3 de 5 |
| Nota média em T1–T3 | 6,7 | 6,0 | 4,7 |
| Nota média nos diffs entregues | 6,6 (5 diffs) | 6,3 (4 diffs; a T4 não teve diff) | 3,4 (5 diffs) |
| Tempo médio do worker em T1–T3 | cerca de 4 min | 46 s | cerca de 2,8 min |
| Tempo do worker na T5 | 10m48s (parou no limite) | 3m48s | 2m20s |
| Custo nas tarefas rodadas | US$ 0,30 em dinheiro | cota (a do Sonnet esgotou na primeira rodada) | US$ 1,11 estimado; cota de 88% para 94% |

### Testes originais do commit

- T1: Antigravity passou nos 26; `dsh` e Codex falharam em 2 (perguntas que pedem mudança tratadas como pergunta).
- T3: os três passaram nos 24 testes de estatísticas e orçamento.
- T4: nenhum compilou, por diferença de nomes na API; sem conclusão.
- T2 e T5: não aplicados.

### Principais achados da revisão

- T4, Codex: aprovado nos testes sem atender o requisito principal. Quando o pedido não cita issues, o worker continua
  sem receber o texto, e o README afirma o contrário.
- T3, `dsh`: falta um `using` num teste; a revisão o considera o melhor depois desse ajuste.
- T5, `dsh`: quase completo, mas não compila (falta um `using`) e tem riscos no push (envia o `HEAD` do momento, não o
  commit testado; continuação sem comando de teste publica sem testar).
- T5, Codex: entregou só o reconhecimento do pedido; nada foi ligado ao fluxo do job.
- T5, Antigravity: ligado ao fluxo e com testes sobre repositório remoto. Defeito principal: toda parada (conflito,
  comando falho, sem upstream) é gravada como job concluído com a mensagem na resposta, em vez de falha.
- T5, `dsh`: duas revisões deram notas diferentes (5 e 8,5). A de 8,5 não viu o erro de compilação que a verificação
  confirmou.
- T4, Antigravity: encerrou em 16 a 20 s com uma frase de intenção ("vou começar explorando o repositório") e sem
  alterar arquivo. O Capataz tratou como concluído sem alterações e mostrou "verified and approved", embora a
  verificação não tenha rodado (aviso "no files changed"). Um resultado assim passa como aprovado numa leitura rápida.
  Causa (investigada depois): o `agy` tentou um comando de leitura que a regra de permissão negou (primeiro
  `-CaseSensitive:$false`, depois `Group-Object`), e a negação encerra a sessão sem aviso quando já houve texto na
  saída. Com a regra ampliada e a reprovação por negação (`FailOnOutput`), a T4 passou pelo Capataz: 7 arquivos, testes
  verdes, 1m43s de worker (uma execução; não houve revisão às cegas desse diff).

### Limites

- Uma execução por combinação.
- Sem planejador: nas tarefas grandes isso prejudica o `dsh`, que no uso normal recebe subtarefas do Sonnet.
- Os revisores são do mesmo fornecedor do modelo usado no Antigravity, embora não soubessem a autoria. Os defeitos
  apontados vêm de leitura.
- O Antigravity recebe também a lista de comandos aceitos no prompt.
- A T4 e a T5 do Antigravity rodaram numa segunda rodada, depois de a cota dos modelos de terceiros do `agy` voltar. A T4 foi repetida uma vez e deu o mesmo resultado.
- Não foi encontrado, nos logs dos workers, acesso ao repositório com as soluções.

### Efeito sobre a recomendação

Em tarefa pequena, Antigravity ou `dsh`, sempre com revisão do diff. Em tarefa média ou grande, o teste não aprova
nenhum executor sem planejador: o Antigravity passou na grande, mas parou sem alterar nada na média, e o `dsh` bateu
no limite de passos nas duas. O Codex não deve ser o padrão. Qualquer resultado "concluído sem alterações" deve ser
tratado como falha.

## O que usar

| Tipo de pedido | Planejador | Executor |
|---|---|---|
| Pequeno e preciso (arquivo e critério claros) | nenhum | Antigravity Sonnet Low |
| Pequeno e vago, que exige explorar | Sonnet, esforço baixo | `dsh` |
| Grande, várias partes | Sonnet | `dsh` em paralelo |
| Segurança ou risco alto | Sonnet | qualquer um, com revisão humana obrigatória |

A tabela é uma recomendação a partir dos indícios acima, não um resultado medido por categoria. O teste comparativo
não cobriu as linhas com planejador.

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
- O Capataz ainda aprova um worker de outro tipo que termina sem alterar arquivo mas com mensagem; só a negação de permissão do `agy` passou a reprovar.
- Preço do Codex a confirmar (issue #17).
- **GitHub Copilot CLI sem teste (01/12):** a conta é `individual` por cota educacional, com cobrança por token. Na CLI
  (1.0.118, depois de atualizar e refazer o login), todos os modelos respondem "not available", inclusive no terminal do
  usuário. O catálogo da API lista `gpt-5.6-luna`, `gpt-6-luna`, `mai-code-1.1-flash`, `mai-code-2-flash`, `kimi-k3`,
  `claude-haiku-4.5` e `gpt-4.1` como permitidos, mas nenhum vem habilitado no seletor. Para testar como worker é preciso
  um plano com modelos liberados (Pro ou superior) ou uma conta de organização; a CLI também aceita modelos próprios (BYOK),
  o que não testaria o serviço Copilot. As permissões já mapeadas para o worker: `--allow-tool=write` para editar,
  `--deny-tool` e `--no-ask-user` para o resto, e `--usage-output-file` para tokens e créditos.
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
- Teste comparativo de 01/12: log de eventos local e diffs em pasta temporária (não versionados).
