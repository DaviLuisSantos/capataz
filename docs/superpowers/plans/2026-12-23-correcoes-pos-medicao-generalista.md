# Plano de Correções Pós-Medição — Agente Generalista (23/12/2026)

## Situação em 28/12/2026

- Feito: `FirstOutputTimeoutSeconds` e teto de modelos mortos (ficou 4, não 2), `DeclaredGaps.cs`, números rebaixados a `note`, contrato em
- `.capataz-work/`, guarda no `ReviewStep` (`UndoAsync`), aviso do chat por `VerifiedByTests`. Rodada 3 registrada em `docs/M-generalista/relatorio.md`.
- Feito no plano de pendências (28/12, T1): aviso quando o vídeo narrado sai com duração diferente da pedida (item 1 aberto da Rodada 3). Não confirmado em job real.
- Falta (medição): guarda do crítico em job real e os 30 s até o primeiro evento com o serviço de pé: não confirmado.

**Origem:** itens abertos em `docs/M-generalista/relatorio.md` e pontos críticos da análise pós-execução (96 commits em `2c779eb..df9b9fc`).

**Objetivo:** resolver tudo que não ficou bom nas rodadas reais de medição — em especial a latência de ~9 min do `opencode` indisponível, o vazamento de "canais genéricos inventados" e contradições de fonte em documentos/textos, o lixo de arquivos de trabalho (`BRIEF.md` e `parts/`) na pasta do usuário, a regressão em reparos disparados por crítico, o ruído do `facts` e a validação real dos itens ainda não exercitados em campo.

## Restrições Globais
- **`kind = code` intacto**: nenhuma mudança em prompts, eventos ou comportamento de jobs `code`.
- **Dependências do Core**: `Kinds`, `Artifacts` e `Media` continuam sem depender de `Jobs`, `Workers` ou `Budget` (`ArchitectureTests`).
- **Configurações e i18n**: qualquer opção nova cobre `Options/`, `CapatazOptions`, `ConfigSchema.cs`, `settings/meta/{,en/}` e `docs/config.md`; textos visíveis em `pt` e `en`.
- **Testes**: unitários rápidos com executores falsos; provas reais em servidor isolado na Fase 5.

---

## Fase 1 — Fail-fast e circuit breaker real no `OpenCodeWorker` (maior gargalo de tempo)

**Problema medido:** quando o `opencode` (OpenRouter free) está fora do ar ou sem resposta, cada chamada segura o job por ~9 minutos varrendo todos os modelos da lista (aconteceu 5 vezes na 2ª rodada, transformando jobs de 1m30 em 12–20 min). Mesmo modelos que acabaram de falhar (`_coolingUntil`) continuam sendo tentados no fim da fila.

### Tarefa 1.1 — Timeout de primeiro evento separado do `IdleTimeoutSeconds`
- **Arquivos:** `src/Capataz.Core/Workers/OpenCodeWorker.cs`, `src/Capataz.Core/Options/OpenCodeOptions.cs` (ou onde `OpenCodeOptions` está definido), `src/Capataz.Core/Config/ConfigSchema.cs`, `src/Capataz.Web/src/settings/meta/`, `docs/config.md`, `tests/Capataz.Tests/OpenCodeWorkerTests.cs`.
- **Mudança:**
  - Adicionar `FirstOutputTimeoutSeconds` (padrão `30` s) em `OpenCodeOptions`: enquanto nenhum evento JSON válido de stdout chegar do modelo (`!receivedOutput`), o timer de stall usa `FirstOutputTimeoutSeconds` em vez de `IdleTimeoutSeconds`. Assim que o modelo começa a responder, o timer passa para `IdleTimeoutSeconds`.
  - Reduzir o tempo morto por modelo travado de ~90–120 s para ~30 s sem cortar gerações longas que já começaram.

### Tarefa 1.2 — Pular modelos em cooldown e abortar cedo quando o upstream está fora do ar
- **Arquivos:** `src/Capataz.Core/Workers/OpenCodeWorker.cs`, `tests/Capataz.Tests/OpenCodeWorkerTests.cs`.
- **Mudança:**
  - Modelos em `_coolingUntil` (falha recente ou cota diária esgotada) são **pulados** quando há outros modelos disponíveis; se **todos** estiverem em cooldown, tenta apenas 1 probe (o de cooldown mais antigo) com `FirstOutputTimeoutSeconds` em vez de varrer a lista inteira.
  - Adicionar teto de falhas consecutivas sem nenhum token (`MaxDeadModelsPerRun = 2`): se 2 modelos seguidos falharem por `stalled`/`ServerError`/`ModelUnavailable` sem produzir nenhum token (`run.Tokens is null`), encerrar a tentativa imediatamente sinalizando `down = true` para o `IWorkerHealth` abrir o circuito do `opencode` e escalar rápido para o próximo worker da escada.
- **Verificação:** `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~OpenCodeWorkerTests"` provando que (1) modelo travado antes do primeiro evento cai em `FirstOutputTimeoutSeconds`, (2) 2 modelos mortos consecutivos abortam a lista sem tentar o 3º, (3) modelo em cooldown não é retentado enquanto houver outro saudável.

---

## Fase 2 — Fidelidade de conteúdo: barrar canais genéricos inventados e expor contradições da fonte

**Problema medido:**
1. Em Marp e Typst, quando o pedido não informa contato, o worker escreve *"procure na reunião"* ou *"acesse o grupo oficial do bairro"*, e nenhum crítico barrou.
2. No manual com 5 fontes, a fonte chamava de sábado duas datas que não são sábado; o worker avisou na mensagem final, mas não registrou no documento entregue e o crítico não percebeu.

### Tarefa 2.1 — Regra explícita contra canais/destinos genéricos inventados
- **Arquivos:** `src/Capataz.Core/Kinds/DeclaredGaps.cs`, `src/Capataz.Core/Kinds/DocumentKind.cs`, `src/Capataz.Core/Kinds/GeneralKind.cs`, `tests/Capataz.Tests/DocumentKindTests.cs`, `tests/Capataz.Tests/GeneralKindTests.cs`.
- **Mudança:**
  - Atualizar `DeclaredGaps` e as `WorkerRules` de `DocumentKind` e `GeneralKind`: quando faltar um contato, endereço, horário ou canal, **declarar a lacuna diretamente** (ex.: *"Contato: a confirmar / não informado"*); **nunca** encaminhar o leitor a um canal ou lugar não mencionado nas fontes (*"grupo oficial"*, *"reunião"*, *"site"*, *"fale com a equipe"*).
  - Atualizar a rubrica `grounding` (visual e textual) para tratar encaminhamento a canal/local não dado nas fontes como **fato inventado bloqueante** (`blocking`).

### Tarefa 2.2 — Contradições internas da fonte vão para o documento entregue
- **Arquivos:** `src/Capataz.Core/Kinds/GeneralKind.cs`, `src/Capataz.Core/Kinds/DocumentKind.cs`, `src/Capataz.Core/Jobs/TextCritic.cs`.
- **Mudança:**
  - Incluir nas `WorkerRules` de `GeneralKind` e `DocumentKind`: se as fontes trazem uma contradição interna (ex.: data incompatível com dia da semana, valores conflitantes entre duas fontes), **registrar uma nota curta e explícita no próprio documento entregue** em vez de escolher silenciosamente ou comentar só na mensagem final.
  - Reforçar o critério `grounding` do `GeneralKind` para que contradições óbvias entre fonte e texto (ou datas/dias inconsistentes mantidos sem nota) gerem ao menos `warning` (ou `blocking` quando alteram o sentido).

### Tarefa 2.3 — Reduzir o ruído do `FactualAudit` e congelar novas heurísticas
- **Arquivos:** `src/Capataz.Core/Kinds/FactualAudit.cs`, `src/Capataz.Core/Options/CheckOptions.cs`, `tests/Capataz.Tests/FactualAuditTests.cs`, `docs/kinds.md`.
- **Mudança:**
  - Congelar a expansão heurística de `DerivedFigures.cs` e `PhoneCues.cs` (que hoje somam ~1.400 linhas sem terem detectado erros reais em 23 jobs).
  - Rebaixar o aviso agregado de "números calculados ou não encontrados nas fontes" de `warning` para `note` (mantendo `blocking` apenas para contatos explícitos inventados e marcadores de rascunho `TODO`/`TBD`), eliminando ruído nos relatórios e nos prompts de reparo.
- **Verificação:** `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~FactualAudit|DocumentKind|GeneralKind|TextCritic"`.

---

## Fase 3 — Higiene da pasta do usuário em `general` multi-partes

**Problema medido:** quando um job `general` divide em subtarefas (`BRIEF.md` + `parts/*.md`), após o merge os 6 arquivos de trabalho ficam soltos na raiz da pasta do usuário (`PlainFolders`).

### Tarefa 3.1 — Manter arquivos de trabalho fora da raiz visível do usuário
- **Arquivos:** `src/Capataz.Core/Kinds/GeneralKind.cs`, `src/Capataz.Core/Jobs/JobIntegrator.cs` (ou `BranchMerger.cs` / `JobMerger.cs`), `src/Capataz.Core/Kinds/StrayFiles.cs`, `docs/kinds.md`, `tests/Capataz.Tests/GeneralDeliveryTests.cs`, `tests/Capataz.Tests/BranchMergerIgnoredTests.cs`.
- **Mudança:**
  - Mover o contrato e as partes de `general` de `BRIEF.md` e `parts/` para `.capataz/work/BRIEF.md` e `.capataz/work/parts/` **ou** (alternativa mais simples e retrocompatível) no estágio final de entrega/merge de `general`, remover `WorkingFiles` (`BRIEF.md` e `parts/**`) da pasta de trabalho do usuário quando não forem saídas declaradas, preservando-os no histórico/branch do job para auditoria.
  - Garantir que `ContractGuard` e `TextReviewStep` continuem lendo `BRIEF.md` normalmente durante o job.
  - Se um projeto já tiver `BRIEF.md` criado pelo próprio usuário no `BaseCommit`, nunca removê-lo.
- **Verificação:** teste em `GeneralDeliveryTests` e `BranchMergerIgnoredTests` provando que (1) um job `general` com contrato + 2 partes entrega apenas `out/...` na pasta do usuário após o merge, (2) um `BRIEF.md` pré-existente do usuário é preservado intacto.

---

## Fase 4 — Guarda contra regressão em reparos de crítico e polimento de CLI/mensagens

**Problemas medidos:**
1. A guarda contra regressão (`CheckScore`/`RepairUndo`) só atua sobre estágios determinísticos (`CheckStep`), não sobre reparos disparados pelo `ReviewStep` (crítico visual/textual), onde ocorreram as duas pioras reais da 1ª rodada.
2. O `capataz chat` ainda exibe aviso de que o job terminará sem verificação em pastas `general`, onde os jobs terminam verificados.
3. Conferir que o motivo `narration_voice_missing` (e não `test_command_not_found`) e o texto corrigido estão consistentes em CLI, API e Web UI.

### Tarefa 4.1 — Guarda contra regressão no `ReviewStep`
- **Arquivos:** `src/Capataz.Core/Jobs/JobRunner/ReviewStep.cs`, `src/Capataz.Core/Jobs/RepairUndo.cs`, `tests/Capataz.Tests/TextReviewStepTests.cs`, `tests/Capataz.Tests/VisualStepTests.cs`.
- **Mudança:**
  - Em `ReviewStep.RunAsync`, guardar `(bestCommit, bestBlockingCount)` a cada rodada do crítico.
  - Se após um reparo disparado pelo crítico o commit seguinte tiver **mais** achados `blocking` do que `bestBlockingCount`, desfazer o reparo voltando a branch para `bestCommit` (via `RepairUndo`) e encerrar o loop deixando `bestCommit` (marcado como `unverified`) em vez de entregar o commit piorado.

### Tarefa 4.2 — Corrigir aviso de verificação no `capataz chat` e consistência de `narration_voice_missing`
- **Arquivos:** `src/Capataz.Cli/InteractiveSession.cs` (ou onde `capataz chat` imprime o aviso de falta de comando de teste), `src/Capataz.Core/Jobs/JobRunner.cs` / `ContractPreparer.cs`, `tests/Capataz.Tests/InteractiveSessionTests.cs`, `tests/Capataz.Tests/NarrationRequestTests.cs`.
- **Mudança:**
  - Suprimir o aviso de "sem comando de teste / sem verificação" no `capataz chat` quando o `kind` efetivo do workspace/pasta for `motion`, `document` ou `general` (alinhando com o que já foi feito em `capataz run` e na Web UI).
  - Confirmar em teste que a falha por falta de `kokoro-onnx` grava motivo `narration_voice_missing` (nunca `test_command_not_found`) e mensagem gramaticalmente correta em `pt` e `en`.

- **Verificação:** `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~ReviewStep|TextReviewStep|VisualStep|InteractiveSession|NarrationRequest"`.

---

## Fase 5 — Mini-rodada de fechamento com jobs reais

**Objetivo:** provar em execução real (servidor isolado) tanto as correções das Fases 1–4 quanto os itens corrigidos após a 2ª rodada que ainda não foram exercitados em campo.

### Tarefa 5.1 — Bateria focada (6 jobs reais) e adendo em `docs/M-generalista/relatorio.md`
1. **`opencode` fora do ar / degradado (1 job):** confirmar que o fail-fast desiste em < 90 s (contra os ~9 min atuais) e escala rápido.
2. **Vídeo 2 cenas com crítico `gemini` (1 job):** validar em campo o rótulo de quadro de entrada (`0f2b665`) — meta: zero alarme falso em frame de entrada (0,2 s após corte).
3. **Vídeo narrado completo (1 job, após instalar `kokoro-onnx` + `soundfile`):** provar `tts` → `transcribe` → `timeline.json` → `render` → checagem de áudio (`audio_none`/`no_audio`).
4. **Marp de fidelidade aos fatos (1 job):** confirmar que sem contato informado o documento declara a lacuna sem inventar canal genérico (*"grupo oficial"*, *"reunião"*).
5. **`general` citando pasta com `/` (`atas/`) + contradição na fonte (1 job):** validar envio de todos os arquivos da pasta ao `TextCritic` (`0f2b665`) e registro explícito da contradição no texto entregue.
6. **`general` multi-partes em `PlainFolders` (1 job):** confirmar que após o merge a pasta do usuário recebe apenas a entrega limpa em `out/` (sem `BRIEF.md` e `parts/` soltos na raiz).

### Tarefa 5.2 — Atualizar documentação
- **Arquivos:** `docs/M-generalista/relatorio.md` (seção "Rodada 3 — Fechamento"), `docs/kinds.md`, `docs/config.md`.

---

## Critérios de Replanejamento ("Re-plan if")
- **Replanejar se** o `OpenCodeWorker` continuar levando mais de 2 minutos para falhar mesmo com `FirstOutputTimeoutSeconds` e `MaxDeadModelsPerRun = 2`: investigar se o processo filho `opencode` não está encerrando a árvore de processos no Windows (`ProcessRunner` kill tree) ou travando no `OPENCODE_DB`.
- **Replanejar se** remover `BRIEF.md`/`parts/` no merge de `general` quebrar jobs de continuação (`continuesFrom`) que precisam reler o plano anterior: nesse caso, manter `BRIEF.md`/`parts/` em `.capataz/work/` (oculto/ignorado fora da raiz) em vez de removê-los.
- **Replanejar se** o crítico `gemini` continuar reprovando frames de entrada mesmo com o rótulo explícito: considerar excluir frames de entrada (< 0,4 s após corte) da contact sheet do crítico visual, deixando apenas frames estabilizados.
