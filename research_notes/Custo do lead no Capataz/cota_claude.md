# Cota de assinatura Claude (Pro vs Max) para `claude -p` como planner de orquestrador (estado em 24-nov-2026)

Legenda: [OFICIAL] = Anthropic (support.claude.com, code.claude.com, claude.com/pricing); [IMPRENSA] = reportagem; [COMUNIDADE/TERCEIRO] = medicao ou estimativa nao oficial. Paginas oficiais foram lidas via WebFetch (resumidas por modelo pequeno; nao sao transcricoes literais).

## 1. Limites atuais Pro vs Max (5h, semanal, por modelo, como medidos)

### Takeaway
Pro e Max tem janela de 5 horas + limite semanal, ambos compartilhados entre todos os modelos e superficies; Max (antigo "Max 5x", US$100) e 5x o Pro, e o Ultra (antigo "Max 20x", US$200) agora e listado como 10x semanal. A Anthropic NAO publica numeros absolutos (horas/tokens); so medicoes de terceiros existem (Pro aprox. US$163/semana em valor de API, aprox. US$13 por janela de 5h).

### Cited Findings
- [OFICIAL] Pro e Max tem limite de sessao de 5 horas (comeca na primeira mensagem, reseta 5h depois) e limites semanais que se aplicam a todos os modelos; Max e Ultra tem ainda um limite semanal separado para Fable. Ultra verificado nao tem limite de 5h. — [Support: using Claude Code with Pro/Max](https://support.claude.com/en/articles/11145838-using-claude-code-with-your-pro-or-max-plan); [Support: usage and length limits](https://support.claude.com/en/articles/11647753-how-do-usage-and-length-limits-work)
- [OFICIAL] O uso e afetado por: tamanho/complexidade da conversa, recursos usados, modelo escolhido e nivel de esforco. Anthropic pode ajustar limites a criterio proprio. O artigo nao traz numeros por plano nem detalhes de cache. — [Support: usage and length limits](https://support.claude.com/en/articles/11647753-how-do-usage-and-length-limits-work)
- [OFICIAL] Tabela de precos (24-nov-2026): Pro US$20 mensal (US$17 no anual) = 1x a cada 5h e semanal; Max US$100 = 5x a cada 5h e semanal; Ultra US$200 = 10x semanal, sem limite de 5h para contas verificadas. Max inclui US$100/mes de creditos de API (Claude Platform), Ultra US$200; Pro so "usage credits". — [claude.com/pricing](https://claude.com/pricing)
- [IMPRENSA] Renomeacao (reportada como 30-out-2026): "Max 5x" virou "Max" (US$100), "Max 20x" virou "Ultra" (US$200); precos inalterados; Ultra era 20x e agora a pagina diz 10x sem anuncio explicito; limites semanais "inalterados". — [The Next Web](https://thenextweb.com/news/claude-ultra-max-plan-rename-five-hour-limit)
- [OFICIAL, legado, agosto/2025] Estimativas antigas (Pro ~40-80 h de Sonnet 4/semana; Max 5x 140-280 h Sonnet + 15-35 h Opus; Max 20x 240-480 h Sonnet + 24-40 h Opus) vieram da introducao dos limites semanais; fontes recentes dizem que nao sao mais numeros vigentes. — resumo de busca citando [support.anthropic.com/en/articles/11145838](https://support.anthropic.com/en/articles/11145838); [TechCrunch 28-jul-2025](https://techcrunch.com/2025/07/28/anthropic-unveils-new-rate-limits-to-curb-claude-code-power-users/)
- [OFICIAL] Mensagens de erro distinguem "session limit"/"weekly limit" (compartilhados entre todos os modelos; trocar de modelo nao restaura acesso) de "Opus limit"/"Sonnet limit" especificos de familia (trocar para outra familia continua funcionando). — [Claude Code docs: costs](https://code.claude.com/docs/en/costs.md)
- [COMUNIDADE/TERCEIRO] Medicao Wokey (gateway; semana 16-23-nov-2026, atualizada 23-nov): Pro aprox. US$163 de valor de API por semana (21,3M tokens nao-cacheados/sem; aprox. US$13 por janela de 5h); Max 5x aprox. US$844/sem (100M tokens nao-cache; aprox. US$70 por 5h); Ultra aprox. US$1.570/sem (aprox. US$275 por 5h). Max aprox. 5,2x Pro; Ultra aprox. 9,6x Pro. Metodologia: variacao do % semanal em spans reais, valorizando trafego a precos de API com split fixo de ~92% cache-read. Nao e numero oficial. — [Wokey](https://wokey.ai/claude-usage-limits)
- [COMUNIDADE/TERCEIRO] Fonte secundaria diz que houve promocao de +50% nos limites semanais de 13-mai a 13-set-2026 e depois +25% sobre o nivel pre-promocao a partir de 14-set-2026. Nao confirmado em pagina oficial. — resumo de busca citando [handbook joeyyu23](https://joeyyu23.github.io/claude-code-handbook/en/book2-advanced/16-tokens-limits-caching)
- [IMPRENSA] Anthropic deu a Pro/Team Standard uma semana de Fable incluido (ate 50% do limite semanal) que terminou em 16-nov-2026; Max/Ultra receberam 1-3 resets. — resumo de busca citando [requesty.ai](https://www.requesty.ai/blog/claude-max-plans-5-hour-limit-removed) (fonte unica, baixa confianca)

### Inferences
- Se o planner custa "equivalente" US$0,32-0,50 por chamada e se esse valor for comparavel ao "valor de API" da Wokey (ambos a preco de lista com cache), o Pro comportaria em tese ~26-40 chamadas por janela de 5h (US$13) e ~330-510 por semana (US$163) SE o planner fosse o unico uso. Max: ~1.700-2.600/semana. Isso e extrapolacao de uma medicao de terceiro; a Wokey mede com split fixo 92% cache-read, e o split real do Capataz (600-900k tokens, "maior parte cache") pode diferir. Tratar como ordem de grandeza.
- O limite de 5h do Pro (~US$13) e o gargalo provavel em rajadas (muitos jobs em sequencia), mais do que o semanal.

### Gaps
- Nenhum numero absoluto oficial de tokens/horas atual para Pro/Max. Nao achei confirmacao oficial da promocao +50%/+25%. Nao confirmei se ainda existe limite semanal separado so para Opus (hoje o documentado separado e Fable, mais "Opus limit"/"Sonnet limit" por familia nas mensagens de erro).

## 2. Compartilhamento de pool, `claude -p`, Agent SDK e politica de uso automatizado

### Takeaway
Os limites sao compartilhados entre claude.ai (web/desktop/mobile) e Claude Code. `claude -p` e Agent SDK, quando autenticados com o login da assinatura, consomem os limites da assinatura; uma mudanca planejada para 15-jun-2026 (credito mensal separado) foi PAUSADA no mesmo dia. Uso por terceiros/harnesses que roteiam credenciais de assinatura e proibido.

### Cited Findings
- [OFICIAL] Limites compartilhados entre Claude (web, desktop, mobile) e Claude Code. — [Support 11145838](https://support.claude.com/en/articles/11145838-using-claude-code-with-your-pro-or-max-plan)
- [OFICIAL] Agent SDK e `claude -p` logados com plano Claude consomem os limites da assinatura. Atualizacao de 15-jun-2026: mudancas anunciadas para uso do Agent SDK estao pausadas; Agent SDK, `claude -p` e apps de terceiros continuam a consumir limites da assinatura. Atualizacao de 7-out-2026: planos Max, Ultra e Team incluem creditos mensais de API que cobrem Agent SDK/`claude -p` quando rodados com uma API key da organizacao Console vinculada (Pro nao e mencionado). — [Support: Use the Claude Agent SDK with your Claude plan](https://support.claude.com/en/articles/15036540-use-the-claude-agent-sdk-with-your-claude-plan)
- [IMPRENSA] Em meados de maio/2026 a Anthropic anunciou que `claude -p`/Agent SDK sairiam dos limites da assinatura para um credito mensal separado a partir de 15-jun (reportado: US$20 Pro, US$100 Max 5x, US$200 Max 20x, a preco de API); foi pausado em 15-jun. Uma versao em cache da pagina de suporte ainda mostra o texto antigo (superada). — [DigitalApplied](https://digitalapplied.com/blog/anthropic-claude-credit-overhaul-june-15-2026); [The New Stack](https://thenewstack.io/anthropic-pauses-claude-agent-sdk-subscription-change/); [DevOps.com](https://devops.com/anthropic-hits-pause-on-claude-agent-sdk-billing-change-for-now/) (titulos vistos em busca; os dois ultimos deram 403 no fetch)
- [OFICIAL] Limites anunciados de Pro/Max/Ultra "assumem uso comum e individual de Claude Code e do Agent SDK". OAuth de assinatura e destinado a uso ordinario do Claude Code e apps nativos; desenvolvedores que constroem produtos/servicos (inclusive com Agent SDK) devem usar API key; a Anthropic nao permite terceiros oferecerem login claude.ai nem rotearem requisicoes por credenciais Free/Pro/Max/Ultra em nome de usuarios. Cada usuario final pode logar o binario Claude Code nao modificado com a propria assinatura. — [Claude Code docs: legal and compliance](https://code.claude.com/docs/en/legal-and-compliance.md)
- [IMPRENSA] Fev/2026: Anthropic proibiu formalmente tokens OAuth de planos de consumidor em ferramentas de terceiros; abril/2026: aplicacao (OpenClaw etc.) empurrando esse uso para "extra usage". — [Gigazine](https://gigazine.net/gsc_news/en/20260220-anthropic-third-party-block); [Winbuzzer](https://winbuzzer.com/2026/02/19/anthropic-bans-claude-subscription-oauth-in-third-party-apps-xcxwbn/); [VentureBeat](https://venturebeat.com/ai/anthropic-reinstates-openclaw-and-third-party-agent-usage-on-claude-subscriptions-with-a-catch/) (apenas titulos/snippets de busca; detalhes nao verificados)
- [OFICIAL] Se o limite de 5h estoura no meio, ha pequena "wrap-up allowance" que conta no semanal. — [Support 11145838](https://support.claude.com/en/articles/11145838-using-claude-code-with-your-pro-or-max-plan)

### Inferences
- Um orquestrador pessoal do proprio dono, rodando o binario `claude` nao modificado na maquina dele com o login dele, esta dentro do que a politica descreve como uso individual; o risco aumenta se o Capataz for oferecido a terceiros ou rodar de forma massiva/24x7 ("ordinary, individual usage" e termo vago). Isto e interpretacao, nao afirmacao da Anthropic.
- A politica de `-p` ja mudou duas vezes em 2026 e foi "pausada, nao cancelada"; ha risco real de reversao (credito separado de ~US$20 no Pro seria bem menor que a cota atual, ~US$163/sem de valor de API pela medicao Wokey). Nao achei nada pos-jun/2026 sobre retomada, exceto a atualizacao de 7-out.

### Gaps
- Texto literal integral da pagina 15036540 e do artigo de creditos mensais nao lido; valores dos creditos Max/Ultra de out/2026 nao obtidos. Nao confirmei se a pausa de 15-jun foi revertida depois de out/2026.

## 3. Sonnet/Haiku vs Opus no consumo; como o cache conta

### Takeaway
O modelo escolhido afeta o consumo (oficial), mas a Anthropic nao publica a razao. Medicao de terceiro: cache-read pesa muito pouco no limite, cache-write aprox. input normal, output 4-7x input.

### Cited Findings
- [OFICIAL] "Sonnet handles most coding tasks well and costs less than Opus"; recomenda reservar Opus para decisoes complexas; `/model` troca; subagentes herdam modelo. Nenhuma razao numerica de limite. — [Claude Code docs: costs](https://code.claude.com/docs/en/costs.md)
- [OFICIAL] Com prompt cache, o historico e relido a taxa de cache; uma pergunta curta numa sessao longa ainda consome limite pelo contexto inteiro; miss de cache apos o TTL reprocessa o contexto completo. Cache TTL de 1h aparece em `/usage`. — [Claude Code docs: costs](https://code.claude.com/docs/en/costs.md)
- [OFICIAL] Esforco (`low`..`max`) e thinking afetam uso; thinking nao pode ser desligado em Opus 5.5, Sonnet 5.5, Haiku 5.5, Fable; `--effort` e `CLAUDE_CODE_EFFORT_LEVEL` existem; padrao `medium` para os modelos 5.5. — [Claude Code docs: model-config](https://code.claude.com/docs/en/model-config.md); [costs](https://code.claude.com/docs/en/costs.md)
- [COMUNIDADE/TERCEIRO] Wokey: cache-reads "mal contam" para o limite (embora custem em API); cache-writes aprox. input nao cacheado; output custa ~4-7x input por token; Opus 5.5 usa ~0,6x do limite por token de outros Opus/Fable; Fable pesa mais por dolar. Sonnet/Haiku nao cobertos. — [Wokey](https://wokey.ai/claude-usage-limits)

### Inferences
- Para um planner com 600-900k tokens "mais cache-read", se a medicao Wokey vale, o consumo real do limite e dominado por output + cache-write + input novo, nao pelos 600-900k brutos; isso sugere que US$0,32-0,50 "equivalente" pode superestimar a fracao de cota usada se o valor foi calculado ao preco cheio de cache-read. Falta medir no proprio Capataz (ver secao 6).
- Mudar para Sonnet 5.5 reduz o consumo (preco de lista de Sonnet e menor), mas nao achei razao oficial; medir.

### Gaps
- Sem razao Opus:Sonnet:Haiku oficial ou de terceiro confiavel para o limite de assinatura. Sem confirmacao oficial de que cache-read quase nao conta (apenas uma medicao de terceiro; a doc oficial diz so que e "cheaper rate").

## 4. Modelos disponiveis no Pro no Claude Code e comportamento padrao

### Takeaway
Opus esta disponivel no Pro e e o padrao: `default` resolve para Opus 5.5 em Pro, Max, Ultra, Team, Enterprise e API (Pro e Max com o mesmo padrao). Fable nao e padrao e no Pro e cobrado por usage credits.

### Cited Findings
- [OFICIAL] `default` = Opus 5.5 para Pro e Max (antes da v2.1.280, Pro e Team Standard tinham Sonnet 5 como padrao). Requer Claude Code v2.1.280+. — [Claude Code docs: model-config](https://code.claude.com/docs/en/model-config.md)
- [OFICIAL] Tabela de precos: Opus "Yes" em Pro, Max e Ultra; Claude Code incluido nos tres; Fable no Pro e "paid with usage credits", em Max/Ultra incluido ate metade do limite semanal. — [claude.com/pricing](https://claude.com/pricing)
- [OFICIAL] Aliases com `-p`: `claude -p --model opus|sonnet`; `--model`/`ANTHROPIC_MODEL` valem so para a execucao. Fable em `-p` cobra usage credits sem pedir consentimento. Opus 4.6 com 1M de contexto exige usage credits no Pro. — [Claude Code docs: model-config](https://code.claude.com/docs/en/model-config.md)
- [OFICIAL] `/model` e a "fonte da verdade" dos modelos da conta. — [Support: Models, usage, and limits in Claude Code](https://support.claude.com/en/articles/14552983-models-usage-and-limits-in-claude-code)

### Inferences
- Como o padrao do Pro e Opus 5.5, um `claude -p` sem `--model` no Pro ja gasta cota de Opus; fixar `--model sonnet` explicitamente e a alavanca principal. Nunca usar `--model fable` no `-p` do Pro (cobra creditos extras sem aviso).

### Gaps
- Ultima parte (34k caracteres) da pagina model-config nao foi lida.

## 5. Cobranca: ANTHROPIC_API_KEY e como garantir a assinatura

### Takeaway
Em modo `-p`, se `ANTHROPIC_API_KEY` estiver definida, a chave e SEMPRE usada (cobranca de API, nao da assinatura). Para usar a assinatura: remover a variavel e usar login `/login` ou token de longa duracao `CLAUDE_CODE_OAUTH_TOKEN`.

### Cited Findings
- [OFICIAL] Precedencia: provedores de nuvem > `ANTHROPIC_AUTH_TOKEN` > `ANTHROPIC_API_KEY` > `apiKeyHelper` > `CLAUDE_CODE_OAUTH_TOKEN` > perfis Anthropic > OAuth de assinatura do `/login`. "In non-interactive mode (-p), the key is always used when present." No modo interativo pede aprovacao uma vez. — [Claude Code docs: authentication](https://code.claude.com/docs/en/authentication.md)
- [OFICIAL] `unset ANTHROPIC_API_KEY` volta a assinatura; `/status` mostra o metodo ativo e marca a credencial nao usada. — [Claude Code docs: authentication](https://code.claude.com/docs/en/authentication.md); [Support 11145838](https://support.claude.com/en/articles/11145838-using-claude-code-with-your-pro-or-max-plan)
- [OFICIAL] `claude setup-token` gera token OAuth de 1 ano para scripts/CI (`CLAUDE_CODE_OAUTH_TOKEN`), autentica com a assinatura (exige Pro/Max/Ultra/Team/Enterprise), so faz requisicoes de modelo. `--bare` nao le `CLAUDE_CODE_OAUTH_TOKEN` (so API key/apiKeyHelper). — [Claude Code docs: authentication](https://code.claude.com/docs/en/authentication.md)
- [OFICIAL] `claude auth status --text` mostra a data de fim do login (`Sign-in ends`); com <10 dias, `claude -p` imprime aviso no stderr; login expirado faz requisicoes falharem ou usarem outra credencial salva (cobrada na organizacao dela). — [Claude Code docs: authentication](https://code.claude.com/docs/en/authentication.md)
- [OFICIAL] Credenciais guardadas em `%USERPROFILE%\.claude\.credentials.json` no Windows. — [Claude Code docs: authentication](https://code.claude.com/docs/en/authentication.md)

### Inferences
- No Capataz (Windows), checar que o ambiente do processo orquestrador nao herda `ANTHROPIC_API_KEY`, `ANTHROPIC_AUTH_TOKEN`, `apiKeyHelper` nem `CLAUDE_CODE_USE_*`; rodar `claude -p` com env limpo e conferir `claude auth status`/`/status`. Evitar `--bare` se quiser usar a assinatura.
- Se a cota do Pro acabar, "usage credits" (extra usage) pode cobrar em dinheiro se habilitada; deixar desligada ou com limite baixo em Settings > Usage para o orquestrador falhar em vez de gastar.

### Gaps
- Nao confirmei o comportamento exato de `claude -p` ao bater o limite (codigo de saida/mensagem) nem se `autoContinueAtUsageLimit` se aplica ao modo `-p`.

## 6. Ferramentas para medir o % semanal

### Takeaway
`/usage` (barras do plano, atribuicao por skill/subagente/MCP, ultimas 24h/7d) e `/status`; Settings > Usage no claude.ai mostra % de sessao e semana. Contagens locais nao incluem outros dispositivos nem claude.ai.

### Cited Findings
- [OFICIAL] Em Pro/Max/Ultra, `/usage` mostra barras de uso do plano, estatisticas de atividade e breakdown (atribuicao, recomendacoes, loops); alterna 24h/7d com `d`/`w`; valores aproximados, calculados do historico local desta maquina (nao inclui outros dispositivos nem claude.ai). O bloco "Session" (US$ estimado) e para usuarios de API e irrelevante para cobranca de assinatura. — [Claude Code docs: costs](https://code.claude.com/docs/en/costs.md)
- [OFICIAL] Se o endpoint de uso sofre rate limit, `/usage` mostra ultimas barras (ate 60 min) com aviso; `r` repete. — [Claude Code docs: costs](https://code.claude.com/docs/en/costs.md)
- [OFICIAL] Settings > Usage no claude.ai mostra a sessao atual; `/usage-credits` abre a gestao de creditos (gasto mensal e limite). — [Support 11647753](https://support.claude.com/en/articles/11647753-how-do-usage-and-length-limits-work); [costs](https://code.claude.com/docs/en/costs.md)
- [OFICIAL] `/usage` Session mostra por modelo tokens de input, output, cache read e cache write e uma estatistica de cache (% de tokens de entrada vindos de cache, misses), requer v2.1.251+. Observabilidade via OpenTelemetry. — [Claude Code docs: costs](https://code.claude.com/docs/en/costs.md)
- ccusage (ferramenta de terceiros que le JSONL locais) nao foi verificado nesta rodada.

### Inferences
- Metodo de calibracao para o Capataz: ler o % semanal e o % da sessao (Settings > Usage) antes e depois de um lote de N jobs com `claude -p`; dividir a variacao por N da % por job, e 100/(% por job) da jobs por semana. Mais confiavel que extrapolar o "custo equivalente".
- Como `/usage` local nao inclui claude.ai nem outros dispositivos, usar a pagina de Settings > Usage para o total real.

### Gaps
- ccusage (GitHub) nao consultado; nao confirmei se mapeia % de assinatura (provavelmente estima tokens/US$ de API, nao o limite oficial).

## Resumo para a decisao (Max -> Pro antes de 10-dez-2026)
- Oficial: Pro tem Opus e Claude Code; `-p` consome a cota da assinatura (mudanca de jun/2026 pausada); limite e compartilhado com o chat; ha 5h + semanal.
- Estimativa de terceiro (Wokey, 23-nov-2026): Pro aprox. US$163/sem e US$13/5h em valor de API; Max aprox. 5,2x. A US$0,32-0,50/job equivalente, isso daria ordem de centenas de jobs/semana no Pro se nada mais usar a cota; cache-read pesa pouco no limite, entao o consumo real pode ser menor que o "custo equivalente" sugere. Validar medindo o % antes/depois de um lote.
- Riscos: reversao da politica do `-p` (credito mensal separado, antes anunciado ~US$20 para Pro); gargalo de 5h no Pro em rajadas; padrao Opus 5.5 no Pro (usar `--model sonnet` se a qualidade permitir); `ANTHROPIC_API_KEY` no ambiente desvia para cobranca de API; Fable em `-p` cobra creditos.
