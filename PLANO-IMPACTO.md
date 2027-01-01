# Capataz | Menos repetição, conversas com contexto e geração com Remotion

Base de análise em 29/12/2026, commit `1099fef8`. Plano de implementação. Os limites e metas abaixo são propostas para validar. O incidente é evidência de uma sequência de falhas, não uma estimativa de frequência.

## O que entregar primeiro

| Ordem | Mudança que o usuário percebe | Dependência | Esforço relativo |
|---|---|---|---|
| 1 | O agente para de repetir, preserva o trabalho e explica o que aconteceu | Reproduzir o incidente | Alto |
| 2 | O reparo e a retomada deixam de escolher uma rota já esgotada | Estado por tentativa do item 1 | Médio |
| 3 | Chat Only responde sobre o trecho certo e respeita as permissões selecionadas | Pode começar junto com 1 | Médio |
| 4 | Usar a composição e as props do projeto Remotion em todas as etapas | Contrato de motion | Alto |
| 5 | Revisar uma cena, conferir a prévia e gerar a composição final | Identidade de cena e composição | Médio |

Começar por 1 e 2 antes de ampliar a geração de vídeos. Uma única correção de vídeo deve custar uma operação localizada. O primeiro marco é reproduzir o caso PF Motion do piloto até a etapa seguinte sem intervenção manual quando houver outra rota gratuita autorizada.

## 1. Interromper uma tentativa que perdeu o rumo

**PR 1 — Reprodução e medição.** Transformar [o incidente PF Motion](reports/2026-12-28-pf-motion-pausa-gemini-172dda07.md) em teste de integração com relógio controlado, banco temporário e executores simulados. Reproduzir duas tentativas de 60 chamadas sem alteração, reparo com Gemini em 4/4 na sessão apesar de 4/250 no dia, retomada e tarefa dependente. Caracterizar o comportamento atual antes de trocar a política. Incluir uma tarefa irmã saudável. Não usar contas reais.

Registrar por tentativa o motivo da parada, número de chamadas desde o último avanço, classe de ação, duração, rota, saldo de sessão e destino do reparo. Reutilizar eventos do job e estatísticas de trajetória. Manter argumentos, texto, caminhos pessoais e mídia fora da telemetria. Comparar chamadas por **entrega verificada**, falhas e tempo até resposta útil. Contar também tentativas abortadas no custo.

**PR 2 — Separar os motivos de parada.** Em `src/Capataz.Core`, revisar `Workers/GeminiWorker.cs:487`, `Workers/OpenCodeWorker.cs:631`, `Budget/FreeCallScope.cs:131` e `Orchestration/TaskOrchestrator.cs:454–578,684–687`. Hoje uma repetição local pode chamar Stop no escopo compartilhado. Já o caminho de tarefa travada pode terminar sem o mesmo tratamento dado ao trabalho interrompido por silêncio.

| Sinal | Alcance e ação |
|---|---|
| Ferramenta ou resposta em ciclo | Cancelar apenas a tentativa. Capturar alterações isoladas, verificar o diff e informar o próximo passo ainda pendente. |
| Sem saída | Aplicar timeout de silêncio. Diferenciar falta de eventos de processo externo com progresso comprovado. |
| Teto local ou 429 | Suspender a rota afetada conforme o escopo da cota. Respeitar Retry-After e regras explícitas de pausa. |
| Cancelamento humano ou orçamento global | Parar o job. Nenhuma retomada automática. |

Criar um resultado tipado que atravesse worker, orquestrador e scheduler. Separar o token da tentativa do token do job. Encerrar a leitura do stream e aguardar término do processo antes de liberar a worktree. Em disputa, cancelamento humano prevalece. Emitir um único evento terminal. Não reaplicar operações externas cujo resultado ficou incerto. Conferir o estado antes de repetir.

**PR 3 — Detectar falta de avanço pelo resultado.** Unificar a decisão hoje distribuída entre `Contracts/RequestFingerprint.cs`, `Workers/StuckDetector.cs` e `Workers/TrajectoryTracker.cs`. Preservar proteções existentes durante a migração.

1. Normalizar ferramenta, alvo, parâmetros relevantes e resultado. Ignorar IDs efêmeros. Distinguir páginas, intervalos, arquivos e versões diferentes. Uma edição só conta como avanço se mudou o conteúdo. Leitura inédita útil, teste que mudou de resultado e posição crescente de render também contam.
2. Manter janela limitada por tentativa. Testar inicialmente três repetições completas de períodos de 1 a 4 ações sem avanço. Na segunda, devolver uma orientação curta com o erro e o que já foi tentado, se o protocolo permitir. Na terceira, interromper no próprio evento. Manter teto absoluto de duração e chamadas para variações sem padrão. Calibrar por tipo de tarefa.
3. Em `OpenRouterClient` e `GeminiClient`, remontar deltas antes de detectar blocos longos repetidos. Começar em observação com três blocos idênticos consecutivos de pelo menos 256 caracteres. Separar resposta parcial da nova tentativa. Nunca concatenar duas respostas como se fossem uma.
4. Persistir no histórico da subtarefa as rotas tentadas, a estratégia e o último avanço. Permitir inicialmente uma recuperação automática com estratégia diferente e contexto reduzido. Compartilhar esse limite entre retry, reparo e resume sem progresso. Com modelo fixado, respeitar a escolha. Sem saída segura, mostrar o trecho repetido de forma resumida, o trabalho salvo e ações manuais.

**Aceite.** Nos replays A, AB, ABC e ABCD, parar até a 3ª volta, no máximo 12 ações. Zero cancelamentos de irmãos e zero chamadas pagas automáticas em modo gratuito. Cobrir erros JSON, texto fragmentado, reinício do servidor, edição sem efeito e stream que nunca fecha. Controles negativos incluem leitura paginada, listas, tabelas, geração de código repetitivo legítimo e render longo. Rodar o detector novo em observação antes de habilitar interrupção por texto.

## 2. Escolher uma rota que consegue concluir

**PR 4 — Mesma regra na escolha e no envio.** `Jobs/ModelPolicy.cs:440` consulta exclusões do catálogo no modo automático. `Budget/FreeCallScope.cs:224–284` aplica limites locais na reserva. Extrair uma consulta sem consumo que use a mesma chave e o mesmo cálculo da reserva, inclusive limite desconhecido por tarefa. Aplicá-la ao agendamento, reparo e retomada. Manter a reserva transacional como autoridade final. Se outra tarefa pegar a última vaga, reavaliar uma vez sem disparar HTTP para a rota recusada.

- Filtrar por permissões, capacidade, custo permitido, saldo e janela de espera antes de ordenar candidatos. Outra etiqueta no mesmo grupo de cota não é uma alternativa independente. Não trocar modelo fixado sem autorização.
- Sem rota elegível, persistir motivo, dependências concluídas, saldo e próximo horário conhecido. Exibir “Gemini · sessão 4/4 · dia 4/250” e distinguir pausa de cancelamento na Web, CLI e MCP. Retomar apenas trabalho pendente. Sem mudança de elegibilidade, não emitir nova chamada.
- Conferir separadamente a resposta vazia do MCP relatada no incidente. Simular perda da resposta após criação e recuperar o job por identificador idempotente antes de repetir o pedido.

**Aceite.** Quatro reservas no piloto impedem a quinta no compilador. Com alternativa autorizada, concluir e verificar a montagem. Sem alternativa, uma pausa coerente nos três clientes. Testar duas reservas concorrentes para uma vaga, 429 temporário, limite diário, saldo desconhecido e cancelamento durante espera. Conferir que as etapas já aprovadas não rodam de novo.

## 3. Chat Only com contexto do projeto e do vídeo

**PR 5 — Contexto por pergunta.** Em `Jobs/DirectAnswerer.cs:221–274`, o prompt completo seleciona conteúdo pela pergunta. A retomada envia a nova mensagem e atualizações de sessões. `Workspaces/WorkspaceContextBuilder.cs:336` limita documentos grandes. Uma parte omitida no primeiro turno pode continuar ausente.

Separar chave estável da conversa e seleção por turno. Indexar seções de documentos e blocos de transcrição com versão, origem e tempo. A cada pergunta, priorizar a cena de referência e os trechos relevantes e vizinhos dentro do orçamento. Enviar apenas diferenças ainda ausentes. Invalidar trechos alterados mesmo depois do prefixo truncado. Ao perder a sessão, reconstruir o prompt uma vez, sem duplicar mensagens. Se faltarem dados, declarar o que não foi lido.

**PR 6 — Permissões efetivas.** Alinhar `Composer.tsx`, `store.ts` e `DirectAnswerer.cs:194–206,242–245`. Mostrar antes do envio se o executor pode consultar a web, arquivos, transcrição ou conector. Diferenciar indisponibilidade, incompatibilidade e falta de aprovação. Quando o recurso for indispensável, interromper antes da inferência e oferecer uma escolha explícita.

Revisar a pré-aprovação ampla de servidores confiáveis em `Approvals/McpAccess.cs:29–48` e seu uso em `Workers/ClaudeWorker.cs:111–118`. Garantir leitura no servidor e no executor, inclusive via API com pasta, sessão retomada e MCP confiável. Permitir apenas ferramentas de leitura identificadas. Se não houver isolamento confiável, enviar contexto extraído sem acesso direto ao projeto. Não confiar só no prompt ou numa comparação de arquivos posterior. Uma revisão no chat pode apontar uma cena e seus tempos. Alterar o código exige uma ação separada fora do Chat Only.

**Aceite.** Em `ChatSessionTests` e `ChatTests`, perguntar pela abertura e depois pelo desfecho de um roteiro maior que a janela. Alterar só o final e confirmar a nova referência. Testar queda da sessão, troca de permissões, web incompatível e conector falso que oferece escrita. Zero mutações, zero troca silenciosa de executor e nenhuma citação de tempo ausente da fonte.

## 4. Gerar vídeo em um projeto Remotion

Escopo corrigido em 30/12 conforme orientação do usuário. O Capataz orquestra o código e os renders do Remotion. Não criar um editor de gravações.

**PR 7 — Composição e dados do projeto.** Detectar Remotion, respeitar o identificador real da composição e usar o mesmo arquivo de props em geometria, prévia e render final. Validar configurações antes de chamar o CLI. Evitar comandos construídos com conteúdo arbitrário. Conferir duração, fps e dimensões da composição contra a timeline para que os quadros vistos sejam os que serão entregues. Preservar projetos existentes sem configuração adicional.

**PR 8 — Revisão de cena.** Permitir plano de uma tarefa para ajuste de um arquivo de cena existente quando o contrato for preservado. Validar essa exceção no planejamento e manter as proteções de arquivos. Em mudanças de duração, narração ou estilo compartilhado, manter o fluxo completo. Seguir o estilo visual do projeto. Reutilizar o identificador da cena e o tempo dos quadros na conversa.

## 5. Conferir a cena e entregar o vídeo

**PR 9 — Prévia localizada.** Gerar uma prévia leve da cena escolhida com margens para conferir transições, sem renderizar o vídeo inteiro durante a iteração. Coletar como artefato de prévia, separado do vídeo final. Manter verificação e render completos na entrega. Medir o tempo com um projeto Remotion sintético e validar que a cena, props e quadros do resultado correspondem à solicitação.

## Liberação e decisão de continuidade

Executar testes focados por PR e a suíte integrada antes da liberação. Comparar a mesma bateria antes e depois, separando chat, código, motion e render. Publicar tamanho da amostra e resultados brutos. Não classificar uma tarefa parcial como sucesso só porque emitiu `job.completed`. Exigir evidência específica do pedido, como resposta fundamentada, alteração conferida ou mídia reproduzível.

| Indicador | Critério inicial de avanço |
|---|---|
| Ciclos e cota | Todos os replays passam, nenhum falso bloqueio nos controles e nenhuma queda na taxa de entregas verificadas da bateria |
| Chat | Acertar os trechos de referência em todas as retomadas controladas, sem escrita e dentro do orçamento configurado |
| Edição | Medir mediana e p95 até a primeira prévia no mesmo equipamento. Buscar mediana pelo menos 50% menor que renderizar tudo nos mesmos projetos longos |
| Remotion | Verificar props, quadro inicial e final da prévia, composição e duração na entrega |

Habilitar separadamente detecção por texto, troca de rota e prévia localizada. Em regressão, voltar o detector a observação, desligar a troca ou restaurar o fluxo completo de render. Preservar limites de custo, permissões, checkpoints, originais e propostas salvas.
