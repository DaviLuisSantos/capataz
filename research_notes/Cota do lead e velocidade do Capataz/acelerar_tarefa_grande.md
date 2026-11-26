# Acelerar tarefa grande no orquestrador local (pesquisa em 2026-11-25)

Nota: "medido" = número observado pelo autor da fonte; "alegado" = afirmação sem medição. Nenhuma fonte encontrada mede o caso exato (DAG de subtarefas + worktrees + dotnet build).

## 1. Modelos DeepSeek / dsh: latência, qualidade, pico vs fora de pico, seleção de modelo

### Takeaway
Dois modelos de API: `deepseek-flash` (V4.1-Flash) e `deepseek-v4-pro`. Desde 16/08/2026 existe preço de pico e fora de pico (fora de pico = metade). Throughput público (Artificial Analysis) é ~115-120 tok/s e TTFT ~1,2 s no modo não-thinking; thinking aumenta muito a latência. Dados de qualidade Flash vs Pro para edições pequenas: não encontrados.

### Cited Findings
- Modelos: `deepseek-flash` (DeepSeek-V4.1-Flash-1017) e `deepseek-v4-pro` (DeepSeek-V4-Pro-0813); contexto 1M, saída máx 384K, limite de concorrência 2500 (flash) e 500 (pro); thinking é o padrão (há modo non-thinking); Pro sem visão. — [DeepSeek pricing](https://api-docs.deepseek.com/quick_start/pricing)
- Preço por 1M tokens (fora de pico / pico): flash entrada cache-hit $0.003/$0.006, cache-miss $0.15/$0.30, saída $0.60/$1.20; pro cache-hit $0.022/$0.044, miss $0.66/$1.32, saída $1.98/$3.96. — [DeepSeek pricing](https://api-docs.deepseek.com/quick_start/pricing)
- Horário de pico: 01:00-04:00 e 06:00-10:00 UTC, seg-sex, exceto feriados chineses; todo o resto é fora de pico (fim de semana inteiro). Fora de pico = 0,5x. — [DeepSeek pricing](https://api-docs.deepseek.com/quick_start/pricing)
- Novo preço vigente desde 16:00 UTC de 16/08/2026. — [DeepSeek news 260813](https://api-docs.deepseek.com/news/news260813)
- A página oficial de preços não traz informação de latência/throughput. — [DeepSeek pricing](https://api-docs.deepseek.com/quick_start/pricing)
- Medido por terceiro (Artificial Analysis, mediana P50 de 72h, carga padrão 10k tokens de entrada) para V4 Flash non-reasoning: API DeepSeek ~116-120 tok/s e TTFT ~1,2-1,3 s; Makora 149-235 tok/s e TTFT 0,7-1,0 s; CoreWeave 38-61 tok/s. Variantes com reasoning (Max effort) têm latência até primeira resposta de dezenas de segundos (32-68 s) por incluir o raciocínio. Números variam entre snapshots. — [Artificial Analysis, Flash non-reasoning](https://artificialanalysis.ai/models/deepseek-v4-flash-non-reasoning/providers)
- dsh headless: `dsh --profile headless "tarefa"` imprime só a resposta final, sai 0/1, não abre porta; raciocínio vai para stderr; desde v0.1.7 lê tarefa de stdin, retoma com `--session-id`, emite eventos NDJSON com `--json`. — [eesel.ai](https://www.eesel.ai/blog/deepseek-harness) (blog de terceiros, não a doc oficial)
- Perfis: web, headless, sdk, acp, sdk-minimal. Camadas de config (a última vence): patch de cada bundle, `cordis.patch.yml` do perfil, `$DSH_HOME/cordis.patch.yml`, arquivo `--patch` na linha de comando; `dsh --profile web --dump-config` mostra a config composta; um patch substitui o `config` da linha inteira (sem merge profundo). — [eesel.ai](https://www.eesel.ai/blog/deepseek-harness)
- Seleção de modelo: adaptador de modelo é plugin; nomes `deepseek-flash` e `deepseek-v4-pro`; o nome antigo `deepseek-v4-flash` ainda funciona (servido pelo V4.1 Flash, cobrado como Flash). — [eesel.ai](https://www.eesel.ai/blog/deepseek-harness)
- Com Ollama, `--model` e `~/.ollama/launch/dsh/settings.yaml` definem modelo/provedor; Ollama não toca em `~/.dsh/settings.yaml`. — [Ollama docs](https://docs.ollama.com/integrations/deepseek-harness)
- Subagentes dsh: padrão 8 filhos vivos, profundidade 1; times de agentes experimentais (limite 16 desde v0.1.7). — [eesel.ai](https://www.eesel.ai/blog/deepseek-harness)
- README oficial do repositório não cobre perfis, headless, modelo ou esforço de thinking; remete a `docs/user/guide/index.md` e `docs/development.md`. — [README dsh](https://raw.githubusercontent.com/deepseek-ai/deepseek-harness/HEAD/README.md)
- Imprensa: DeepSeek aumentou preços do V4 em alguns casos mais de 10x citando demanda/capacidade (agosto 2026). — [InfoWorld](https://www.infoworld.com/article/4209439/deepseek-raises-some-v4-prices-by-more-than-10x-as-ai-demand-strains-capacity.html) (só snippet lido)

### Inferences
- Para edições pequenas, `deepseek-flash` em non-thinking tende a ser o ponto mais rápido (TTFT ~1 s, ~120 tok/s); thinking padrão provavelmente é boa parte dos 45-80 s por subtarefa. Hipótese a testar: desligar/reduzir thinking via patch de config (não confirmei a chave exata).
- Rodar jobs grandes fora do horário de pico (noite/fim de semana no fuso de Brasília cai fora de 01-04 e 06-10 UTC em boa parte) corta custo pela metade; a evidência de que também seja mais rápido (menos fila) não foi encontrada.
- Limite de concorrência da API (2500/500) está muito acima de 4-8 agentes; o gargalo é local, não da API.

### Gaps
- Nenhuma comparação de qualidade Flash vs Pro em edições pequenas de código.
- Nenhuma medição de latência pico vs fora de pico.
- Chave de config exata do dsh para modelo/thinking em headless não encontrada (ler `dsh --profile headless --dump-config` localmente).
- Flags/perfil do Codex CLI não pesquisados.

## 2. Aceleração do build .NET em muitos worktrees

### Takeaway
UseArtifactsOutput centraliza saídas, mas por si só não acelera; a documentação não promete ganho de desempenho. O ganho real viria de não repetir restore/compilação (cache de NuGet compartilhado, `--no-restore`, build incremental) ou de pular o build por subtarefa. Nenhuma fonte mede isso em worktrees.

### Cited Findings
- .NET 8+: `UseArtifactsOutput=true` em Directory.Build.props junta saídas em `artifacts/<tipo>/<projeto>/<pivot>` (ex.: `artifacts\bin\MyApp\debug`), ao lado do Directory.Build.props; `ArtifactsPath` define local customizado; `ArtifactsPivots`/`ArtifactsProjectName` personalizam. — [Microsoft Learn, Artifacts output layout](https://learn.microsoft.com/en-us/dotnet/core/sdk/artifacts-output)
- A doc não afirma benefício de velocidade; alegações de cache/desempenho vêm só de páginas de terceiros sem benchmark. — [skills.sh managedcode](https://skills.sh/managedcode/dotnet-skills/build-perf-baseline) (alegado)
- O MSBuild server cacheia trabalho entre builds; o ganho aparece em builds repetidos, e a Microsoft diz que ele geralmente não ajuda em CI com ambientes descartáveis. — [MSBuild server](https://learn.microsoft.com/en-us/visualstudio/msbuild/msbuild-server)
- Controle: `/nr:false` desliga reuso de nó por build; `dotnet build-server shutdown` encerra servidores; `dotnet build --disable-build-servers` ignora servidores persistentes. — [dotnet build-server](https://learn.microsoft.com/dotnet/core/tools/dotnet-build-server)
- Fontes divergem sobre o padrão do MSBuild server: uma página diz habilitado por padrão a partir do SDK .NET 11, outra diz que exige `DOTNET_CLI_USE_MSBUILD_SERVER=1`. Verificar o SDK instalado. — [MSBuild server](https://learn.microsoft.com/en-us/visualstudio/msbuild/msbuild-server)
- Nó reutilizado pode manter DLLs de tasks travadas durante a vida do servidor (issue de terceiros). — [dotnet/msbuild issue 14289](https://github.com/dotnet/msbuild/issues/14289) (só snippet)

### Inferences
- Compartilhar a pasta `obj`/`bin` entre worktrees é arriscado: com UseArtifactsOutput o caminho é relativo ao Directory.Build.props de cada worktree, então cada worktree teria seu próprio `artifacts/` (sem compartilhamento por padrão). Apontar `ArtifactsPath` para um diretório comum geraria colisão entre subtarefas concorrentes (mesmo projeto/pivot). Sugestão segura: um ArtifactsPath por slot de worker (reutilizado entre subtarefas do mesmo slot) para permitir build incremental, em vez de worktree limpo a cada vez. Não validado.
- Dos ~13-15 s por build limpo, parte provável é restore + compilação inicial do Roslyn/analisadores; `--no-restore` com `NUGET_PACKAGES` compartilhado e um restore único antes do fan-out deve cortar o restore. Magnitude não medida.
- Pular o build por subtarefa e verificar só na integração economiza ~13-15 s x N (em concorrência 4, ~1 min de 7 em 16 subtarefas por conta aritmética simples), ao custo de falha detectada tarde e mais difícil de atribuir; um meio-termo é compilar só o projeto afetado ou verificar por onda.

### Gaps
- Sem benchmark público de build incremental vs limpo em worktrees; sem medição de MSBuild server em muitos worktrees.
- Docs de `--no-restore`/NuGet global cache e Directory.Build.props compartilhado não lidas nesta rodada.

## 3. Agendamento e evidência de orquestradores

### Takeaway
Evidência pública é fraca e majoritariamente qualitativa: Cursor migrou para planejador + workers simples, sem integrador; aceleração medida de ~3,2-3,5x com 4 agentes em um artigo acadêmico, comparada à soma serial, não ao caminho crítico.

### Cited Findings
- Cursor: coordenação plana (pares com locks) falhou; passou a planejador + workers; planejador usa modelo mais forte e workers modelos mais rápidos/baratos; papel de integrador criou gargalo e foi removido. Relatos secundários: workers respondem por 69%+ (geralmente 90%+) dos tokens; centenas de workers no mesmo branch com poucos conflitos. — [Cursor, Scaling agents](https://cursor.com/blog/scaling-agents) (post primário não aberto; detalhes de resumos secundários)
- Medido (arXiv): 4 agentes em worktrees paralelos deram speedup ~3,2x e ~3,5x; linha de base estimada pela soma dos tempos por agente, não caminho crítico. — [arXiv 2605.15221](https://arxiv.org/pdf/2605.15221)
- Guias práticos descrevem ondas por dependência e começar pelo grafo de dependências; nenhum mede caminho crítico. — [DEV: Claude Code multi-agent coordination](https://dev.to/akaranjkar08/claude-code-multi-agent-coordination-build-ai-teams-that-ship-2026-16b9) (alegado)
- Worktrees: cada um precisa de branch único; dependências (ex. npm install) são por worktree. — [DEV: parallel AI coding with worktrees](https://dev.to/jsmanifest/parallel-ai-coding-with-git-worktrees-run-multiple-agents-without-conflicts-11na) (alegado)

### Inferences
- Dado o seu resultado medido (14 min a c=2, 7 min a c=4 = escala ~linear), o limite ainda não é o caminho crítico do DAG; subir de 4 para 6-8 slots provavelmente continua ajudando até a RAM/CPU do build saturar. Número do plano: 16 subtarefas, mediana ~60 s => soma ~16 min de agente + builds ~4 min; com c=8 o piso é planejamento (~2 min) + cadeia mais longa + merge/testes.
- Escalonamento por caminho crítico primeiro (maior cadeia restante de dependentes) e pipeline (iniciar subtarefas sem dependências enquanto o plano ainda é gerado em streaming) são práticas padrão de scheduling; não achei medições em orquestradores de código. Planejamento de ~2 min (14-29% do total) é o maior alvo serial: pedir ao lead emitir subtarefas raízes primeiro e usar effort baixo.
- Minimizar dependências no plano (preferir arquivos disjuntos) reduz a profundidade; custo é mais risco de conflito de merge.
- Cursor sugere evitar etapa integradora/revisora serial.

### Gaps
- Sem dados de Roo Orchestrator, OpenHands ou subagentes do Claude Code sobre speedup e contenção; não pesquisados a fundo.
- Sem evidência medida de pipelining com plano em streaming.

## 4. Limites de recursos (16 núcleos / 32 GB, Windows)

### Takeaway
Não há RSS publicado por processo de agente CLI; os relatos apontam que filhos (MCP/node) dominam a memória, não o CLI. A conta para dotnet build é mais crítica.

### Cited Findings
- Issue pede que o Codex limite processos de subagentes em máquinas de 16 GB e respeite pressão de memória. — [openai/codex issue 34685](https://github.com/openai/codex/issues/34685)
- Relatos de subagentes Codex gerando muitas instâncias MCP e consumindo a RAM (um relato Windows: 147 processos node, ~13,9 GiB, app desktop). — [OpenAI community](https://community.openai.com/t/codex-subagents-spawn-tons-of-mcp-instances-eating-all-the-ram/1377268); [DEV](https://dev.to/terminalblog/beware-codex-desktop-on-windows-is-silently-crashing-and-leaking-139-gib-of-node-processes-3lp2)
- 5-6 agentes simultâneos usaram 50-60% de RAM numa máquina de 98 GB (relato de usuário, medido por ele). — [Cursor forum](https://forum.cursor.com/t/title-cursor-reaches-98gb-memory-with-6-parallel-background-agents-macos-memory-pressure-system-freeze-16gb-mac/168061.md)

### Inferences
- Em 32 GB, 6-8 agentes dsh/Codex (cada um tipicamente centenas de MB, a medir) mais 2-4 builds dotnet simultâneos (cada MSBuild/VBCSCompiler pode usar centenas de MB a >1 GB) parecem viáveis; o limite provável é o pico de builds simultâneos, não os agentes. Regra: limitar builds a ~3-4 por semáforo separado do limite de agentes (agentes são I/O-bound esperando a API; builds são CPU-bound).
- A sua regra atual (concorrência 4 limitada pela RAM livre) está conservadora; medir RSS real com um job de 8 e ajustar.

### Gaps
- Sem RSS por processo de `dsh` ou `codex exec` em Windows; precisa medição local (Get-Process durante um job).
- Sem dados de CPU por build dotnet em worktrees concorrentes.

## Resumo de ações candidatas (ordem sugerida, todas a validar localmente)
1. Subir o semáforo de agentes para 6-8 e separar um semáforo de builds (3-4); medir RSS.
2. Restore único + `--no-restore` com NuGet compartilhado nos builds por subtarefa; ArtifactsPath por slot para incremental.
3. Testar dsh headless com thinking reduzido/non-thinking em subtarefas pequenas e comparar tempo e taxa de aprovação.
4. Agendar por caminho crítico e iniciar raízes durante o streaming do plano.
5. Verificar por onda em vez de por subtarefa se a taxa de falha de build por subtarefa for baixa.
