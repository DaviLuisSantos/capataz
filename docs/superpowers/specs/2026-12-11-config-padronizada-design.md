# Config padronizada entre máquinas: base versionada + exceções + tela de configurações

Data: 2026-12-11 · Status: proposta, aguardando aprovação

## Por quê

O Capataz roda em dois PCs (casa e trabalho) com um `config.json` inteiro em cada um. Os dois andaram em
direções diferentes: cada um tem otimizações que o outro não recebeu, e as diferenças legítimas (casa roda
Ollama/qwen, trabalho tem OpenCode/OpenRouter e o dsh num caminho próprio) estão misturadas com escolhas que
deveriam valer em todo lugar. Hoje a única forma prática de mudar configuração é pedir pelo chat da IA.

Objetivo: **uma config base poderosa, com todo o progresso de otimização, igual nos dois PCs, e exceções por
máquina pequenas e fáceis de editar por uma tela no app.**

## Metas

- Uma base única, versionada no repo, que chega a cada PC pelo `git pull`.
- Exceções por máquina mínimas: o que dá pra detectar (Ollama no ar, `opencode` instalado, chave do OpenRouter)
  é detectado, não escrito.
- Tela de Configurações no app web (aparece também no desktop, que embute o web) para ver o valor efetivo de
  cada opção, de onde ele vem e mudar sem editar JSON e sem chat.
- Promover uma exceção para a base pela tela.

## Não-metas

- Editar chaves de API na tela (a tela só mostra se a variável existe).
- Sincronizar estado de tempo de execução (cotas, telemetria, histórico de jobs).
- Subir os padrões do `CapatazOptions.cs` para os valores otimizados (a base resolve isso; pode vir depois).
- Push automático para o git.

## Antimetas (falharia mesmo funcionando)

- Um PC aplicar valores do outro sem querer (ex.: trabalho tentando usar Ollama, casa com o caminho do dsh do
  trabalho).
- A tela gravar algo que quebre a subida do servidor sem aviso.
- Desligar à mão o que já é controlado por cota (ex.: AGY abaixo de 10% semanal). O roteador já evita qualquer
  worker acima de `Router.AvoidAtPercent` pela `QuotaSource`; a tela mostra a cota, não oferece "desligar".

## Como funciona hoje (fatos do código)

- `src/Capataz.Server/Program.cs:21-28`: lê `<DataDirectory>/config.json` (`%LOCALAPPDATA%\Capataz`), depois
  variáveis de ambiente e linha de comando. `reloadOnChange: false`.
- 44 consumidores usam `IOptions<CapatazOptions>`; nenhum usa `IOptionsMonitor`. Mudança só vale após reiniciar.
- Instalação: `dotnet publish` single-file → `%LOCALAPPDATA%\Capataz\bin`, servidor sobe pela tarefa agendada
  `Capataz` (`schtasks /run /tn Capataz`), parada por `capataz.exe stop` / `POST /admin/stop`.
- Repo em caminhos diferentes por máquina (`D:\Projetos\capataz` em casa, `D:\Desenvolvimento\capataz` no
  trabalho).
- Web em Preact (`src/Capataz.Web`), endpoints minimal API (`app.MapGet/MapPost` em `*Endpoints.cs`).

## Abordagens consideradas

1. **Base = padrões do código.** Simples, mas a base só muda via C#; a tela nunca mexeria na base. Descartada.
2. **Base = arquivo versionado no repo** (`config/base.json`). Camadas: padrões → base → máquina → ambiente.
   Tela edita exceções e promove para a base; a mudança vira commit pendente. **Escolhida pelo Davi.**
3. **Base numa pasta sincronizada (OneDrive).** Sync imediato, mas sem histórico e com risco de conflito.
   Descartada.

## Design

### Camadas e ordem de carga

```
padrões do código (CapatazOptions)
  → base           <repo>/config/base.json   (fallback: cópia embutida no binário)
  → detectado      capacidades da máquina (só desliga o que falta)
  → máquina        %LOCALAPPDATA%\Capataz\config.json   (só exceções)
  → ambiente / linha de comando
```

- **Base vem do repo, não do binário.** No build, o caminho do repo é gravado no assembly (metadado); em
  runtime o servidor lê `<repo>/config/base.json`. Assim um `git pull` atualiza a base sem rebuild, e "promover"
  vale na hora. Se o arquivo não existir, usa a cópia embutida no build. Override do caminho:
  `Capataz:BaseConfigPath` na camada máquina ou env.
- **Merge de arrays substitui, não mescla por índice.** O `ConfigurationBuilder` do .NET mescla arrays por
  índice (base `[a,b,c]` + máquina `[x]` vira `[x,b,c]`). Base e máquina são pré-mescladas como documentos JSON
  com regra "objeto mescla por chave, array e escalar substituem", e o resultado entra como uma única fonte.
  `null` explícito na máquina apaga o valor da base.
- **Detectado** é uma camada calculada na subida que **só pode desligar** o que a base liga e a máquina não tem:
  - Ollama não responde em `Ollama.BaseUrl` → `Ollama.Enabled=false` e `ollama` sai das listas de provedores
    (`Router.Providers`, `Memory.Providers`).
  - `opencode` ausente → `OpenCode.Enabled=false`; variável do OpenRouter ausente → `OpenRouter.Enabled=false` e
    `openrouter` sai das listas de provedores.
  - Executáveis (`agy`, `dsh`) procurados no PATH e nos locais de instalação padrão; sem achar, o worker fica
    indisponível com motivo.
  - A camada máquina sempre vence a detecção (dá pra forçar).
- **Aplicar mudanças:** salvar grava o arquivo e o servidor reinicia sozinho (mesmo caminho do `stop` + tarefa
  agendada). Se houver job rodando, a tela avisa e oferece "reiniciar quando ficar ocioso". Migrar os 44
  consumidores para `IOptionsMonitor` fica fora deste trabalho.

### Provedores do roteador e da memória como lista

Hoje o roteador tem `Router.Provider` + `Router.Fallback` (dois níveis, `ClaudeRouter.cs:49-219`) e a memória tem
`Memory.UseOllama`/`UseOpenRouter`. Passam a ser listas ordenadas:

- `Router.Providers: ["...", "..."]`: tenta em ordem; esgotada a lista, regras (`RuleRouter`), como hoje.
  `Provider`/`Fallback` continuam aceitos e viram a lista `[Provider, Fallback]` quando `Providers` não existe.
- `Memory.Providers`: mesma ideia para a memória do repo.
- Na tela, a lista aparece como itens arrastáveis com um switch por item.

**Ordem inicial: `gemini → openrouter → ollama`**, a partir da telemetria dos dois PCs em 2026-12-11 (evento
`job.created`, campo `decision.usage`):

| PC | Provedor / modelo | Chamadas | p50 | p90 | US$/chamada | Jobs ok/falhos |
|---|---|---|---|---|---|---|
| trabalho | gemini / `gemini-3.8-flash` | 7 | 3,0 s | 3,5 s | 0,0008 | 7 / 0 |
| casa | gemini / `gemini-4-hydrogen` | 6 | 3,8 s | 19,9 s | 0,0061 | 5 / 1 |
| casa | ollama / `qwen3:8b` | 7 | 1,5 s | 19,0 s | 0 | 2 / 5 |
| trabalho | openrouter | 0 | – | – | – | – |

- Gemini primeiro: com o flash, custa ~US$ 0,0008 por job (US$ 0,80 a cada mil); a vantagem de custo zero do
  OpenRouter é desprezível diante da estabilidade (7/7, p90 3,5 s) e do limite de 20 req/min + cota diária
  do free.
- **`Gemini.RouterModel` na base = `gemini-3.8-flash`** (padrão do código). Casa usava `gemini-4-hydrogen` no
  roteador: 7,5× mais caro e p90 5× maior, sem ganho observado.
- OpenRouter antes do Ollama: o qwen tem p90 de 19 s e 5 de 7 jobs falhos (amostra pequena, mas é o pior
  sinal); fica como último recurso local e gratuito.
- Amostra pequena (um dia, 20 chamadas) e o OpenRouter nunca foi exercitado como roteador: a ordem é revisável
  pela tela e pela telemetria de tentativas abaixo.

**Lacuna de telemetria a fechar junto:** quando o primário falha e o fallback acerta, `job.created` só guarda o
`source` e o `usage` de quem acertou; a falha do primário (motivo, tempo gasto) se perde. A decisão passa a
registrar cada tentativa (`attempts: [{provider, model, durationMs, costUsd, error}]`), para a ordem da lista
poder ser revista com dado.

### Conteúdo inicial

`config/base.json` = união das otimizações dos dois PCs:

- Lead: `Provider gemini`, `Fallback claude`, `EscalationProvider claude`, `EscalatePriorFailure`,
  `GeminiGoogleSearch`, `WebResearch`, `Primer`, `ReusePlans`, `PlanSkipSignals`, Explorer
  (`ExplorerTrialRate 1.0`, `ExplorerSingleShot`, `ExplorerMaxContextChars 40000`).
- Critic: `gemini` com fallback `claude`.
- Router: `Providers [gemini, openrouter, ollama]` (detecção corta o que falta), `WorkerByRules`,
  `AvoidAtPercent 88`, `WarnAtPercent 75`, `PlanTrialRate 0.5`, `PreferIdleSubscription`,
  `PlanForWorkers [opencode]`, `Multidimensional` ativo com as `ActiveActions` e `QualityPriors` do dsh.
- Gemini: `Model gemini-4-carbon`, `RouterModel gemini-3.8-flash`, `CriticModel/ResearchModel gemini-4-hydrogen`,
  `RouterEffort low`, `CriticEffort high`.
- Ollama: `qwen3:8b`, `NumCtx 24576`, `Think false`, `KeepAlive 5m` (ligado; detecção desliga onde não há).
- Antigravity: `Pooled`, `IdleSeconds 600`, perfis `agy-gemini` (`gemini-4-hydrogen-medium`) e `agy-claude`
  (`claude-sonnet-5-5-low`, ligado, CostRank 15). Cota decide quando usar.
- Workers: `codex` desligado, `gemini` **ligado**, `claude` `Direct false` `CostRank 20`, `opencode` `CostRank 5`.
- OpenCode/OpenRouter ligados; `Memory.Providers [ollama, openrouter]` (detecção corta). Sem telemetria de memória para comparar; local
  primeiro porque a memória roda fora do caminho do job, então latência pesa pouco e custo/privacidade pesam mais.
- Budget: `ClaudeCallsPerDay 40`, `ClaudeCallsPerWeek 150`.

Exceções esperadas depois da migração:

- Casa: `Budget.MonthlyMoneyUsd 25`.
- Trabalho: `Budget.MonthlyMoneyUsd 10`, `Dsh.Executable` (caminho em `D:\Programas\...`).

### API

- `GET /config` → por opção: caminho (`Router.Provider`), tipo, descrição (doc comment do `CapatazOptions`),
  valor efetivo, valor em cada camada, origem (`padrão|base|detectado|máquina|ambiente`).
- `GET /config/capabilities` → o que a detecção achou e por quê.
- `PUT /config/machine` e `PUT /config/base` → recebem um patch (caminho → valor | remover), validam, gravam.
  `base` grava no arquivo do repo e responde com o diff e o status git do arquivo.
- `POST /config/apply` → reinicia (agora ou quando ocioso).
- Escrita só em loopback; em modo remoto, `/config` é somente leitura.

### Tela (Configurações)

- Entrada nova na Sidebar/CommandPalette. Seções = seções do `CapatazOptions` (Lead, Router, Critic, Gemini,
  Workers, Antigravity, Budget, Memory...).
- Cada campo: controle pelo tipo (bool → switch, enum/provider → select com os providers conhecidos,
  número → input, lista → editor de lista, dicionário de perfis/workers → sub-cartões), selo de origem, e ações
  "voltar pra base" (remove da máquina) e "promover pra base".
- Filtro "só o que difere da base" e busca por nome.
- Painel "Esta máquina": capacidades detectadas, chaves de API presentes (sim/não), cota atual dos workers
  por assinatura ao lado do worker.
- Antes de salvar: diff do que muda; depois: botão de aplicar (reinício) e aviso de base com alteração não
  commitada (mostra o comando `git` para commit; sem push).
- Ação "limpar redundâncias": remove da camada máquina chaves cujo valor é igual ao efetivo sem elas.

### Migração

1. Criar `config/base.json` com o conteúdo acima.
2. Na primeira subida com a base, se a camada máquina tiver chaves iguais à base, a tela sugere
   "limpar redundâncias" (não apaga sozinha). Backup `config.json.bak-<data>` antes de qualquer reescrita.
3. Rodar em casa e no trabalho; conferir com `capataz doctor` (passa a mostrar base, máquina e detecção).

## Validação

- Patch inválido (tipo errado, provider desconhecido) é recusado pela API com mensagem por campo.
- Antes de gravar, o servidor monta a config resultante e roda a validação existente das opções; se falhar,
  não grava.

## Calls meus (revisar)

- Base lida do repo em runtime (caminho gravado no build), não só embutida.
- Arrays substituem em vez de mesclar por índice.
- Detecção só desliga; nunca liga além da base.
- Aplicar = reiniciar o servidor; sem hot reload por enquanto.
- Tela não faz commit nem push; mostra o status e o comando.
- Escrita bloqueada em modo remoto.
- `Budget.MonthlyMoneyUsd` fica como exceção por máquina.
- `Router.Provider`/`Fallback` antigos continuam aceitos (convertidos para a lista).

## Deixado para quem implementar

- Formato exato do metadado de caminho do repo no build.
- Como gerar a lista de opções (reflection sobre `CapatazOptions` + XML docs).
- Layout visual da tela, seguindo o estilo existente do web.
