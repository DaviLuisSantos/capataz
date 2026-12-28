# Economia de chamadas gratuitas — OpenRouter e Gemini

1. Reservar a última vaga diária sob o lock do tracker. Compartilhar o teto OpenRouter por conta e separar Gemini por modelo. Respeitar Retry-After e retryDelay. Serializar alternativas OpenRouter. Validar com HTTP simulado e relógio controlado.
2. Propagar o identificador da tarefa e da sessão do agendador até cada envio, inclusive gateway. Persistir a reserva antes do envio e reconciliar cancelamento, reinício e resposta. Expor cobertura parcial de executores externos.
3. Adicionar modo econômico configurável. Preservar 80% do saldo conhecido por sessão e provedor, limitar a três envios por tarefa quando desconhecido e pausar no primeiro 429. Testar concorrência e retomada sem renovar o teto.
4. Pausar antes da terceira ação idêntica sem mudança de resultado ou estado. Salvar etapa, diff, teste pendente e horário de retomada. Comparar chamadas por tarefa aprovada e taxa de aprovação com o histórico.

## Implementação e verificação

O modo econômico está habilitado em config/base.json. A configuração Capataz:FreeCalls aceita Enabled, ReservePercent (80) e UnknownLimit (3). Uma sessão corresponde a um job. O limite conhecido é calculado uma vez por saldo inicial, com arredondamento para baixo. As rotas gratuitas do OpenRouter dividem o teto. Cada modelo Gemini tem o próprio saldo. Quando o saldo é desconhecido, as rotas compartilham três envios por subtarefa. O limite configurado no tracker é uma estimativa local quando a conta não foi sincronizada.

O banco free-calls/reservations.db fica no diretório de dados. Cada reserva registra a sessão, a subtarefa lógica, o provedor, o modelo e o horário antes do HTTP. O status diferencia resposta, falha de transporte e envio sem confirmação após interrupção. Uma tentativa ambígua continua consumindo vaga. A retomada do mesmo job preserva o teto.

No primeiro 429, a sessão bloqueia os próximos envios e usa o fluxo de pausa do Capataz. O comando normal de retomada verifica o horário salvo. O trabalhador recupera o diff no worktree isolado antes de continuar. O checkpoint contém a etapa, o teste pendente e o horário, quando conhecido. O detector compara leituras e falhas de ferramenta consecutivas do Gemini e do OpenCode. Processos externos que não passam pelo gateway têm cobertura parcial.

Para comparar períodos, consulte GET /stats/efficiency?from=AAAA-MM-DD&to=AAAA-MM-DD. PreviousPeriod informa chamadas por job aprovado, taxa de aprovação e tamanho da amostra anterior. PartialCoverage sinaliza estimativas de chamadas. Preserve o mesmo tamanho de janela e confira o número de aprovações antes de concluir que houve economia. O processo em execução precisa carregar a nova compilação para produzir dados posteriores à mudança.

Validação local com HTTP simulado, SQLite, relógio virtual e repositório Git temporário. Foram exercitados concorrência, interrupção, reinício, troca de modelo, primeiro 429, retomada do diff e histórico. O teste que depende de porta local requer um ambiente com HttpListener disponível.

## Coleta local de chamadas gratuitas

O servidor registra o início da coleta em UTC e mantém o histórico em free-calls/reservations.db no diretório de dados. A tabela de chamadas guarda identificadores de job e subtarefa, modelo, provedor, horário, teto e estado do envio. Nenhum prompt, corpo HTTP ou chave é necessário no relatório. Os checkpoints ficam em arquivos separados.

- GET /stats/free-calls inclui os sete dias anteriores à consulta e os sete dias imediatamente anteriores a esses. Use from e to em ISO 8601, início inclusivo e fim exclusivo. jobId filtra uma única tarefa.
- A entrada no período usa a primeira execução. As retomadas contam no mesmo job. O resultado é o último conhecido. Tarefas só de planejamento ficam fora da conta. O numerador inclui tentativas dos jobs com chamadas gratuitas, inclusive os fracassos e cancelamentos. O denominador conta entregas completas.
- Requests mede tentativas de envio, incluindo erros de transporte. RateLimited conta HTTP 429. Unconfirmed indica interrupção sem confirmação. Refused conta bloqueios locais e Pauses registra pausas. Um bloqueio não representa automaticamente uma chamada economizada.
- SavingsPercent compara as chamadas por aprovação com a janela anterior. Sem denominador, com execução pendente, cobertura parcial, registros históricos ausentes ou mistura de modos em uma janela, o percentual fica indisponível. Compare também ApprovalRate e o número de tarefas. Uma variação entre períodos é observacional.
- Para uma linha de base futura sem imposição de limites, mantenha CollectTelemetry ligado e configure Enabled como false durante a janela de controle. O modo econômico está ativo por padrão nesta instalação. Execuções externas fora dos caminhos instrumentados têm cobertura parcial.
