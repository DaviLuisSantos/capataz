# Ponderação da cota de assinatura Claude por tipo de token e modelo (estado em 25-nov-2026)

Legenda: [OFICIAL] = Anthropic; [COMUNIDADE] = medição ou opinião não oficial; [IMPRENSA] = reportagem. Várias páginas foram lidas via WebFetch (resumo por modelo pequeno, não transcrição literal); issues do repo `claudeissues.com` (espelho) não puderam ser abertas (DNS falhou), então só há snippets de busca para elas. Complementa `Custo do lead no Capataz/cota_claude.md` (que já tinha Wokey de forma resumida e o status oficial de `-p`).

## 1. A Anthropic diz como o limite é calculado (tokens, compute, modelo, cache)?

### Takeaway
Não. Oficialmente só se diz que o uso depende de modelo, tamanho/complexidade da conversa, recursos usados e nível de esforço; não há fórmula, nem menção a cache, nem razão entre modelos. A única regra oficial de "cache read não conta" existe para os rate limits da API (ITPM), não para a cota de assinatura.

### Cited Findings
- [OFICIAL] A página "How do usage and length limits work" lista como fatores: modelo escolhido, tamanho/complexidade da conversa, recursos usados, nível de esforço (mais esforço = mais tokens). Não menciona cache, nem compute, nem peso por modelo. Limites compartilhados entre claude.ai, Claude Code e Desktop. Página marcada só como "Updated over 3 weeks ago". — [Support 11647753](https://support.claude.com/en/articles/11647753-how-do-usage-and-length-limits-work)
- [OFICIAL] Docs de rate limits da API: para a maioria dos modelos, `cache_read_input_tokens` não contam para o ITPM (mas são cobrados); Haiku 3.5 conta. Isso é rate limit de API, não cota de assinatura. — [Rate limits](https://platform.claude.com/docs/en/api/rate-limits.md) (via snippet de busca)
- [OFICIAL] `/usage` local mostra o "custo de sessão" calculado a preço de lista; os docs de custo chamam isso de medida de tamanho, não a fatura nem o medidor da cota. — [Claude Code docs: costs](https://code.claude.com/docs/en/costs.md) (conforme resumo em [handbook](https://joeyyu23.github.io/claude-code-handbook/en/book2-advanced/16-tokens-limits-caching))
- [OFICIAL/IMPRENSA, 31-mar a 13-abr-2026] Anthropic reconheceu que usuários batiam limites "way faster than expected"; Boris Cherny (Claude Code) atribuiu parte a "prompt cache misses" com janela de 1M tokens (são caros) e a sessões antigas retomadas após o TTL do cache (miss completo). Isso diz que MISS de cache pesa na cota, mas não quantifica read vs write. Texto exato da fonte primária (post no Discord/Reddit) não verificado; só secundárias. — [The Register 13-abr-2026](https://www.theregister.com/2026/04/13/claude_code_cache_confusion/); [DevClass 1-abr-2026](https://www.devclass.com/ai-ml/2026/04/01/anthropic-admits-claude-code-users-hitting-usage-limits-way-faster-than-expected/5213575)
- [COMUNIDADE] Post dev.to que lê o código do Claude Code afirma que a cota é calculada no servidor e que o cliente só otimiza o hit de cache; sem fórmula nem pesos. — [dev.to johnib](https://dev.to/johnib/the-5-hour-quota-boriss-tweet-and-what-the-source-code-actually-reveals-39ic)

### Inferences
- A cota é medida no servidor e a única forma de saber os pesos é por experimento (headers `anthropic-ratelimit-unified-5h/7d-utilization` ou o campo `rate_limit_event...utilization` do stream-json de `claude -p`).

### Gaps
- Nenhuma declaração oficial sobre ponderação por tipo de token. Não li a fonte primária do post de Cherny.

## 2. Medições de terceiros: input vs cache write vs cache read vs output

### Takeaway
Três fontes independentes convergem qualitativamente: cache read pesa ~0 a muito pouco; cache write ≈ input novo (não 1,25x); output ≈ 4-7x input. Só uma (Gist, dez-2025) dá números por token, mas é um experimento minúsculo e contaminado. Há também reclamações de usuários de que cache read contaria cheio (issues no GitHub), mas são hipóteses sem confirmação e contradizem as medições controladas.

### Cited Findings
- [COMUNIDADE, Gist de 18-dez-2025, medição por headers de utilização 5h] Pesos derivados: input = 1x (6,07e-8), output ≈ 5,0x (3,03e-7), cache write 5m ≈ 1,0x (não 1,25x), cache read ≈ 0,002x (1,26e-10, "praticamente grátis"). Método: sondas mínimas pelo Claude Code lendo `anthropic-ratelimit-unified-5h-utilization` e comparando com `usage`. Amostra, plano e modelo NÃO informados; o autor admite que o delta do cache read foi contaminado pelos tokens dummy de input/output, então 0,002x é um teto, não valor medido limpo. — [Gist andrew-kramer-inno](https://gist.github.com/andrew-kramer-inno/34f9303a5cc29a14af7c2e729b676fc9)
- [COMUNIDADE, Wokey, semana 16-23-nov-2026] "Um token de cache read usa perto de nada do limite"; cache write ≈ input não cacheado; output ≈ 4-7x input dentro de um modelo; cache reads são 73-92% dos tokens. Ajusta pesos por tipo de token semanalmente a partir de contas reais atrás de gateway (spans com alta de ≥10 pontos semanais, ≥10 requisições, ≥5 contas). Valora todos os planos com split fixo ~92% cache-read. Não publica tabela completa nem separa cache write 5m/1h. — [Wokey](https://wokey.ai/claude-usage-limits)
- [COMUNIDADE/ANÁLISE PAGA, SemiAnalysis, 5-out-2026] Mede por experimento isolando um tipo de token por vez e vendo quanto o medidor anda; regra declarada: "se o medidor não mexe depois de 500M tokens de cache read, assumimos que cache reads são grátis". Descreve output como o tipo mais caro e cache read como "extremamente barato". Os pesos numéricos estão em gráficos (paywall), não no texto. O texto não diz se cache read foi de fato ≈0 em Claude. — [SemiAnalysis](https://newsletter.semianalysis.com/p/anthropic-subscriptions-offer-5x.md)
- [COMUNIDADE, hipótese de issue] Uma issue propõe pesos 1x input / 1,25x cache write / 0,1x cache read / 5x output (os mesmos multiplicadores do preço de API) como modelo ajustado a transcrições locais; é suposição do reportante. — [issue 92201 (snippet)](https://claudeissues.com/issue/92201-bug-rate-limit-consumption-disproportionate-to-measured-token-usage-for-opus-5-1)
- [COMUNIDADE, contra] Várias issues (#24147 fev-2026, #45756, #59872, #75290, #49302 sobre Opus 4.7) alegam que cache read é contado a taxa cheia de input ou desproporcional e que isso esgota a cota. São relatos de usuários, inferências a partir de totais locais, sem experimento isolado; #49302 é descrito como regressão específica do Opus 4.7 vs 4.6; um resumo diz que uma análise de telemetria comunitária ajustou melhor com cache read baixo, contradizendo a hipótese de taxa cheia. Todas sem confirmação da Anthropic. — [#75290](https://claudeissues.com/issue/75290-bug-max-5x-plan-70m-cache-read-tokens-counted-against-quota-62-day-on-a-100-mont), [#59872](https://claudeissues.com/issue/59872-opus-4-6-cache-read-tokens-counted-at-full-rate-despite-cache-hits-on-max-20x), [#49302](https://claudeissues.com/issue/49302-bug-opus-4-7-metering-cache-read-input-tokens-consuming-5-hour-bucket-at-input-t), [#24147](https://claudeissues.com/issue/24147-cache-read-tokens-consume-99-93-of-usage-quota-architectural-scaling-issue-with) (só snippets)
- [COMUNIDADE, medição indireta] Preços de lista da API (consulta 4-out-2026): cache write 1,25x (5m) ou 2x (1h), cache read 0,1x na maioria, 0,05x no Opus 5.5, 0,025x no Fable 5.1. Os pesos de cota medidos (read ≈0, write ≈1x) NÃO seguem esses múltiplos de preço. — [handbook](https://joeyyu23.github.io/claude-code-handbook/en/book2-advanced/16-tokens-limits-caching)

### Inferences
- Teste do seu dado. Usando os pesos do Gist (input 1, cache write 1, cache read ~0,002, output 5), em unidades de "token de input equivalente": planner ≈ 85k (write médio) + 5×12k (output) ≈ 145k; sessão direta ≈ 120k + 5×23k ≈ 235k + (4M×0,002 ≈ 8k) ≈ 245k. Ou seja, mesma ordem de grandeza (razão ~1,7x), enquanto o custo em dólar de API difere 2-5x porque a sessão direta tem ~10-15x mais cache read. Isso é compatível com "mesmos pontos de cota apesar de 2-5x mais custo". Se cache read pesasse 0,1x: planner ≈ 145k + 0,1×320k ≈ 177k vs direta ≈ 235k + 0,1×4M ≈ 635k (razão ~3,6x), o que NÃO combina com sua observação. Se pesasse 1x seria ainda pior. Portanto sua observação favorece cache read ≈ 0-0,02x. (Aritmética minha sobre médias estimadas; faixas reais dos dados são largas; com 1 par de observações não é prova.)
- "Cache read é quase grátis na cota" é, portanto, a hipótese mais bem apoiada (3 medições de terceiros + seu dado), mas não é oficial e há issues dissidentes.
- O que direciona a cota: output (5x) e tokens novos escritos/lidos sem cache (input e cache write ≈ 1x), mais fatores de modelo e entrypoint (seções 3 e 4). Cache miss (re-escrita após TTL) vira cache write ≈ 1x, por isso sessões longas ociosas custam caro.

### Gaps
- Nenhum experimento controlado, replicado, com intervalo de confiança e modelo/plano declarado para cache write 5m vs 1h nem para cache read exato (0 vs 0,002 vs 0,02). Tabela numérica do SemiAnalysis inacessível (paywall/gráficos). Issues do GitHub só via snippet.

## 3. Multiplicadores de modelo (Opus vs Sonnet vs Haiku) na assinatura

### Takeaway
Não há razão oficial nem boa medição de Sonnet vs Opus. Existem apenas estimativas soltas (3x a 5x, mais velhas ou de fontes fracas) e um fato mais firme: Opus 5.5 pesa menos que Opus anteriores. Haiku não tem nenhum dado.

### Cited Findings
- [OFICIAL] O modelo escolhido afeta o uso, mas nenhuma razão é publicada. — [Support 11647753](https://support.claude.com/en/articles/11647753-how-do-usage-and-length-limits-work)
- [COMUNIDADE, Wokey, nov-2026] Opus 5.5 usa ~0,6x do limite por token de Opus/Fable anteriores; Fable pesa mais por dólar de lista e só pode usar até 50% do limite; Sonnet e Haiku não cobertos. — [Wokey](https://wokey.ai/claude-usage-limits)
- [COMUNIDADE, SemiAnalysis, out-2026] A queda no "valor equivalente de API" entre Sonnet 5.5 e Opus 5.5 é "pequena" (frase única, sem número). Esse é o único indício de que Sonnet 5.5 e Opus 5.5 pesam parecido no limite, e é fraco. Opus 5.5 teve limite aumentado (~20% em Max, ~50% em Pro) na janela de 5h em 22-set-2026. — [SemiAnalysis](https://newsletter.semianalysis.com/p/anthropic-subscriptions-offer-5x.md)
- [COMUNIDADE, fraco] Guias dizem Opus ~3x mais que Sonnet por pedido; um desenvolvedor cita ~5x, valor vindo da era Opus 4.1 (precificação antiga, já descontinuado), sem medição. Sem fonte primária verificada. — [resultado de busca: dev.to alexdobrushskiy](https://dev.to/alexdobrushskiy/claude-max-100-vs-200-what-you-actually-get-measured-not-guessed-3kjd) (a página em si afirma que NÃO tem medição de Sonnet/Haiku; só cita o 5x de terceiros), [inventivehq](https://inventivehq.com/blog/opus-vs-sonnet-claude-code)
- [COMUNIDADE, fev-mar-2026, Opus ~95%] Max 5x: encher a janela de 5h consome ~8-9% do semanal; Max 20x: ~15%. Útil para relacionar 5h e semanal, não modelos. — [dev.to alexdobrushskiy](https://dev.to/alexdobrushskiy/claude-max-100-vs-200-what-you-actually-get-measured-not-guessed-3kjd)
- Preços de lista da API (4-out-2026), útil só como proxy: Opus 5.5 US$4/20 (in/out), Sonnet 5.5 US$2/10, Haiku 4.5 US$1/5, Opus 5 US$5/25, Fable 5.1 US$10/50. — [handbook](https://joeyyu23.github.io/claude-code-handbook/en/book2-advanced/16-tokens-limits-caching) (fonte secundária da página de preços)

### Inferences
- Se a cota segue aproximadamente o preço de lista por tipo de token (hipótese, apoiada só pelo fato de que Wokey fala em "dólar de lista" e Opus 5.5 ser mais barato e pesar menos), Sonnet 5.5 deve custar ~0,5x o Opus 5.5 na cota e Haiku ~0,25x, mas isso é extrapolação minha sem medição.
- O planner em Sonnet 5.5 vs lead em Opus: só um teste A/B próprio responde. Seu dado "mesmos pontos de cota" vem do mesmo modelo? A pergunta não especifica; se as duas execuções usaram o mesmo modelo, o efeito de modelo não explica a igualdade.

### Gaps
- Nenhuma razão Opus:Sonnet:Haiku confiável para assinatura em nov-2026. Sem dado de Haiku. Se existe diferença entre Sonnet 5.5 e Opus 5.5 na cota, é desconhecida.

## 4. `claude -p` (headless) conta igual ao interativo?

### Takeaway
Pelo texto oficial conta no mesmo pool, mas há evidência comunitária consistente (issue aberta, sem resposta da Anthropic) de que sessões marcadas como `sdk-cli` (`claude -p`) drenam ~1,3x a 3x mais cota por token/dólar do que o TUI interativo. Isso é relevante: seu planner via `claude -p` talvez pague um prêmio por entrypoint que a sessão direta não paga, o que tornaria a igualdade observada ainda mais surpreendente para o cache read.

### Cited Findings
- [OFICIAL] Agent SDK e `claude -p` logados com a assinatura "ainda consomem" os limites da assinatura; mudança planejada para 15-jun-2026 (crédito separado) foi pausada. Sem menção a pesos diferentes. — [Support 15036540](https://support.claude.com/en/articles/15036540-use-the-claude-agent-sdk-with-your-claude-plan) (já em `cota_claude.md`)
- [COMUNIDADE, issue #97074 anthropics/claude-code, aberta 25-set-2026, ainda aberta, sem comentário de mantenedor, lida via GitHub] A/B controlado (Max, Opus 5, esforço high, mesma carga: 1 turno com ~250k tokens + 40 perguntas curtas): headless gastou US$12,74 (valor de API) para 52%→60% da janela de 5h (~US$1,6 por 1%); interativo US$12,91 para 60%→65% (~US$3,0 por 1%): ~1,8-1,9x. Réplica por proxy: 0,69 vs 1,59 US$/1% (~2,3x). Réplica em Pro (27-set, Opus 5.5 low, cache DESLIGADO): 0,68 vs 1,34 (~2,0x). Team plan (17-out, 2.1.300): `sdk-ts` ~80k e `sdk-cli` ~84k tokens ponderados por 1% vs VS Code ~238k (~2,8-3,0x). App Desktop (passivo): 1,3x-2,3x. Variação 1,3x-3x conforme a carga. — [issue 97074](https://github.com/anthropics/claude-code/issues/97074)
- [COMUNIDADE, mesma issue] Hipótese mais apoiada: ponderação por entrypoint (`cc_entrypoint=sdk-cli` vs `cli` no header `x-anthropic-billing-header` e User-Agent); controle com `CLAUDE_CODE_ENTRYPOINT=sdk-cli` no TUI reproduziu o dreno do headless (amostra pequena, 2 pontos cada). Descartados pelos reportantes: classificador do modo auto, prompt de sistema maior, retries, lag do medidor. Cache TTL não testado isoladamente (a réplica Pro com cache desligado ainda mostrou a diferença). Entre 14-24-nov-2026 projetos terceiros (pi-anthropic-auth, opencode) mudaram o rótulo de entrypoint para evitar isso (verificação do efeito não demonstrada na thread). — [issue 97074](https://github.com/anthropics/claude-code/issues/97074)
- [COMUNIDADE, Wokey] A página não diz se `-p` é medido diferente. — [Wokey](https://wokey.ai/claude-usage-limits)

### Inferences
- Se o prêmio headless de ~1,8-2x for real, os pontos de cota por "dólar de API" do planner `-p` ficam ~2x maiores do que os de uma sessão interativa equivalente. Isso explicaria parte da igualdade observada (2-5x mais barato em dólar, mesma cota) sem precisar que cache read seja o único fator; os dois efeitos se somam. Não dá para separar os dois com os dados disponíveis.
- Para o Capataz, vale um teste direto: mesmo prompt via `claude -p` vs TUI, lendo o `utilization` do `rate_limit_event` do stream-json.

### Gaps
- Sem posição oficial sobre o prêmio por entrypoint. Não confirmei se ainda ocorre no fim de nov-2026 (último dado direto: 16-nov, desktop passivo; pergunta "está corrigido?" de 22-nov sem resposta).

## Síntese para a pergunta principal

- "Cache reads são quase grátis na cota": SUPORTADO por medições de terceiros (Gist dez-2025 ≈0,002x; Wokey nov-2026 "perto de nada"; SemiAnalysis assume ≈0 quando o medidor não anda) e pela sua observação (cota igual com 10-15x mais cache read). NÃO é oficial. Existem issues dissidentes dizendo taxa cheia, sem experimento isolado.
- Pesos aproximados (comunidade, qualitativos): input novo 1x; cache write ≈1x (não 1,25x); output 4-7x; cache read ≈0 a 0,02x. Convergência vem de fontes pequenas ou metodologia parcial; trate como ordem de grandeza.
- Modelo: sem razão confiável Opus/Sonnet/Haiku; Opus 5.5 ≈0,6x de Opus anteriores (Wokey).
- Modificadores adicionais: entrypoint `sdk-cli` (`claude -p`) ~1,3-3x mais cota por token (issue 97074); nível de esforço e miss de cache após TTL (oficial/qualitativo).
- Prioridade para medir no Capataz: (1) output + cache write + input novo por plano, (2) rótulo de entrypoint, (3) modelo.
