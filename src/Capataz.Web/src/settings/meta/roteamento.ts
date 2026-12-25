import type { PartialMeta } from '../types';

const ROUTER = 'Roteador';
const CHEAP = 'Planejamento para workers econômicos';
const MULTI = 'Seleção multidimensional';
const BANDIT = 'Bandit';
const CONTEXT = 'Contexto';
const DUELS = 'Duelos';

const cheap = { path: 'Router.PlanForCheapWorkers' };
const pacing = { path: 'Router.Bandit.Pacing' };
const knn = { path: 'Router.Bandit.KnnPrior' };
const context = { path: 'ContextRouting.Enabled' };
const duel = { path: 'Duel.Enabled' };

/** `KeepVariables` of a `Command` or ACP worker: the worker name is part of the path, so index.ts matches it. */
export const KEEP_VARIABLES: PartialMeta = {
  label: 'Variáveis mantidas',
  description: 'Chaves de provedor que este worker pode herdar do ambiente do servidor; as demais são retiradas.',
};

export const META: Record<string, PartialMeta> = {
  // Roteador
  'Router.Enabled': { group: ROUTER, tier: 'essential', control: 'switch', label: 'Ativar roteador automático', description: 'O roteador analisa cada pedido e decide como ele será atendido e por qual worker.' },
  'Router.Providers': { group: ROUTER, tier: 'essential', control: 'ordered-list', label: 'Provedores do roteador', description: 'Provedores que classificam o pedido, tentados em ordem; vale o primeiro que responder.', choiceLabels: { custom: 'Personalizado' } },
  'Router.Advisor': {
    group: ROUTER, tier: 'essential', control: 'select',
    label: 'Como o worker é recomendado',
    description: 'Combina regras, modelo e histórico na escolha; em observação (shadow), só registra o que escolheria.',
    choiceLabels: { off: 'Desligado', shadow: 'Observação (só registra)', hybrid: 'Híbrido (regras + modelo)', on: 'Ativo (regras)', bandit: 'Bandit (aprende com o histórico)' },
  },
  'Router.WorkerByRules': { group: ROUTER, tier: 'essential', control: 'switch', label: 'Escolher o worker por regras', description: 'O worker sai de regras de custo, cota e histórico; desligado, o modelo do roteador também o escolhe.' },
  'Router.ComplexOnly': { group: ROUTER, tier: 'essential', control: 'ordered-list', label: 'Workers só para tarefas complexas', description: 'Workers guardados para tarefas complexas; ainda rodam se o pedido os citar pelo nome.' },
  'Router.Model': { group: ROUTER, tier: 'advanced', control: 'text', label: 'Modelo do roteador', description: 'Modelo que classifica os pedidos.' },
  'Router.TimeoutSeconds': { group: ROUTER, tier: 'advanced', control: 'duration', durationUnit: 's', label: 'Tempo máximo do roteador', description: 'Quanto tempo a classificação de um pedido pode levar.', min: 0, step: 5 },
  'Router.HistoryDays': { group: ROUTER, tier: 'advanced', control: 'duration', durationUnit: 'd', label: 'Janela do histórico', description: 'Quantos dias de execuções passadas entram no histórico usado pelo roteador.', min: 0, step: 1 },
  'Router.HistoryMinRuns': { group: ROUTER, tier: 'expert', control: 'number', label: 'Mínimo de execuções no histórico', description: 'Com menos execuções que isso, o histórico não é mostrado ao roteador.', min: 0, step: 1, unit: 'execuções' },
  'Router.HalfLifeDays': { group: ROUTER, tier: 'expert', control: 'duration', durationUnit: 'd', label: 'Meia-vida do histórico', description: 'Idade em que uma execução passada passa a pesar metade nas estatísticas.', min: 0, step: 1 },
  'Router.Executable': { group: ROUTER, tier: 'expert', control: 'text', label: 'Executável do roteador', description: 'Comando usado para chamar o provedor do roteador.' },
  'Router.FallbackExecutable': { group: ROUTER, tier: 'expert', control: 'text', label: 'Executável dos provedores reserva', description: 'Comando para Codex ou Dsh quando não são o primeiro da lista; vazio, usa o nome do provedor no PATH.' },
  'Router.Provider': { group: ROUTER, tier: 'expert', legacy: true, control: 'select', label: 'Provedor do roteador (antigo)', description: 'Opção antiga; só vale quando a lista de provedores do roteador está vazia.', choiceLabels: { custom: 'Personalizado' } },
  'Router.Fallback': { group: ROUTER, tier: 'expert', legacy: true, control: 'select', label: 'Reserva do roteador (antiga)', description: 'Opção antiga; só vale quando a lista de provedores do roteador está vazia.', choiceLabels: { custom: 'Personalizado' } },

  // Planejamento para workers econômicos
  'Router.PlanForCheapWorkers': { group: CHEAP, tier: 'essential', control: 'switch', label: 'Planejar antes de usar worker econômico', description: 'Mudanças enviadas a um worker econômico recebem sempre um plano do Lead antes.' },
  'Router.PlanForWorkers': { group: CHEAP, tier: 'essential', control: 'ordered-list', label: 'Quais workers são econômicos', description: 'Workers que sempre recebem um plano antes de executar; o que você listar se soma ao padrão.', dependsOn: cheap },
  'Router.PlanTrialRate': { group: CHEAP, tier: 'advanced', control: 'ratio', label: 'Fração que roda sem plano', description: 'Parcela sorteada dessas mudanças que roda direto, para medir se o plano compensa; 0, nenhuma.', min: 0, max: 1, step: 0.05, dependsOn: cheap },

  // Seleção multidimensional
  'Router.Multidimensional.Mode': {
    group: MULTI, tier: 'essential', control: 'segmented',
    label: 'Seletor multidimensional',
    description: 'Escolhe provedor, modelo e esforço juntos; em observação (shadow), só registra onde discordaria.',
    choiceLabels: { legacy: 'Legado', shadow: 'Observação', active: 'Ativo' },
  },
  'Router.Multidimensional.ActiveActions': {
    group: MULTI, tier: 'advanced', control: 'ordered-list',
    label: 'Etapas em que ele decide',
    description: 'Etapas em que o seletor ativo manda; lista vazia vale para todas.',
    choiceLabels: { Triage: 'Triagem', Scout: 'Scout', Answer: 'Resposta', Plan: 'Planejamento', Direct: 'Execução direta', Subtask: 'Subtarefa', Review: 'Revisão', Repair: 'Reparo' },
    dependsOn: { path: 'Router.Multidimensional.Mode', equals: 'active' },
  },
  'Router.Multidimensional.QualityPriors': { group: MULTI, tier: 'expert', control: 'json', label: 'Qualidade esperada por modelo', description: 'Nota inicial de 0 a 1 por worker e trecho do nome do modelo; o histórico vai ajustando.' },
  'Router.Multidimensional.ComplexityQualityFloors': { group: MULTI, tier: 'expert', control: 'json', label: 'Qualidade mínima por complexidade', description: 'Qualidade mínima (0 a 1) associada a cada nível de complexidade da tarefa.' },
  'Router.Multidimensional.ModelCostWeights': { group: MULTI, tier: 'expert', control: 'json', label: 'Peso de custo por modelo', description: 'Custo relativo de cada modelo, por worker, usado na comparação entre opções.' },
  'Router.Multidimensional.EffortMultipliers': { group: MULTI, tier: 'expert', control: 'json', label: 'Multiplicadores por esforço', description: 'Fator de custo de cada nível de esforço de raciocínio.' },
  'Router.Multidimensional.ImplicitEffortMultiplier': { group: MULTI, tier: 'expert', control: 'number', label: 'Multiplicador sem esforço definido', description: 'Fator de custo usado quando o esforço não está definido e vale o nível padrão do worker.', min: 0, step: 0.05 },
  'Router.Multidimensional.CriticalReservePercent': { group: MULTI, tier: 'expert', control: 'percent', label: 'Reserva crítica de cota', description: 'Percentual de uso da cota a partir do qual o seletor trata o que resta como reserva.', min: 0, max: 100, step: 1, unit: '%' },
  'Router.Multidimensional.IdleShadowPrice': { group: MULTI, tier: 'expert', control: 'number', label: 'Preço da cota ociosa', description: 'Custo atribuído a gastar cota de assinatura que está sobrando.', min: 0, step: 0.01 },
  'Router.Multidimensional.BaseShadowPrice': { group: MULTI, tier: 'expert', control: 'number', label: 'Preço base da cota', description: 'Custo de referência atribuído a gastar cota de assinatura na comparação entre opções.', min: 0, step: 0.01 },
  'Router.Multidimensional.ShadowSteepness': { group: MULTI, tier: 'expert', control: 'number', label: 'Encarecimento da cota escassa', description: 'Inclinação com que o custo atribuído à cota sobe conforme ela se esgota.', min: 0, step: 0.1 },
  'Router.Multidimensional.DefaultFiveHourPoints': { group: MULTI, tier: 'expert', control: 'number', label: 'Reserva padrão na janela de 5 h', description: 'Pontos reservados na janela de 5 horas enquanto os pesos de cota não foram calibrados.', min: 0, step: 0.1 },
  'Router.Multidimensional.DefaultSevenDayPoints': { group: MULTI, tier: 'expert', control: 'number', label: 'Reserva padrão na janela de 7 dias', description: 'Pontos reservados na janela de 7 dias enquanto os pesos de cota não foram calibrados.', min: 0, step: 0.1 },
  'Router.Multidimensional.CacheAffinityBonus': { group: MULTI, tier: 'expert', control: 'number', label: 'Bônus por cache aproveitável', description: 'Vantagem dada à opção que pode reaproveitar o cache de prompt.', min: 0, step: 0.01 },
  'Router.Multidimensional.CacheBonusFullTokens': { group: MULTI, tier: 'expert', control: 'number', label: 'Tokens para o bônus cheio', description: 'Quantos tokens em cache são necessários para o bônus de cache valer por inteiro.', min: 0, step: 1000, unit: 'tokens' },

  // Bandit
  'Router.Bandit.LambdaPerUsd': { group: BANDIT, tier: 'advanced', control: 'number', label: 'Peso do custo em dinheiro', description: 'O Bandit aprende qual worker acerta mais; este valor diz quanto cada dólar gasto pesa contra o acerto.', min: 0, step: 0.1 },
  'Router.Bandit.MuPerSec': { group: BANDIT, tier: 'expert', control: 'number', label: 'Peso do tempo', description: 'Quanto cada segundo de execução pesa contra um worker na escolha.', min: 0, step: 0.0001 },
  'Router.Bandit.QuotaPenalty': { group: BANDIT, tier: 'expert', control: 'number', label: 'Peso do uso de cota', description: 'Penalidade dada a um worker por consumir cota.', min: 0, step: 0.05 },
  'Router.Bandit.ExploreFloor': { group: BANDIT, tier: 'expert', control: 'ratio', label: 'Exploração mínima', description: 'Parcela mínima de chance reservada para experimentar workers que não são o favorito.', min: 0, max: 1, step: 0.01 },
  'Router.Bandit.PriorKappa': { group: BANDIT, tier: 'expert', control: 'number', label: 'Força da estimativa inicial', description: 'Quantas execuções a estimativa inicial de um worker vale antes de o histórico dominar.', min: 0, step: 1 },
  'Router.Bandit.Samples': { group: BANDIT, tier: 'expert', control: 'number', label: 'Amostras por decisão', description: 'Quantos sorteios o Bandit faz para estimar a chance de cada worker.', min: 1, step: 100 },
  'Router.Bandit.PolicyVersion': { group: BANDIT, tier: 'expert', control: 'text', label: 'Versão da política', description: 'Identificador da versão da política do Bandit.' },
  'Router.Bandit.Pacing': { group: BANDIT, tier: 'advanced', control: 'switch', label: 'Ajustar o peso do custo ao orçamento', description: 'Uma vez por dia, sobe ou desce o peso do custo conforme o gasto e o limite mensal em dinheiro.' },
  'Router.Bandit.PacingEta': { group: BANDIT, tier: 'expert', control: 'number', label: 'Passo do ajuste diário', description: 'Quanto o peso do custo se move a cada ajuste diário.', min: 0, step: 0.05, dependsOn: pacing },
  'Router.Bandit.LambdaMinPerUsd': { group: BANDIT, tier: 'expert', control: 'number', label: 'Piso do peso do custo', description: 'Valor mínimo a que o ajuste diário pode levar o peso do custo.', min: 0, step: 0.1, dependsOn: pacing },
  'Router.Bandit.KnnPrior': { group: BANDIT, tier: 'advanced', control: 'switch', label: 'Aprender com tarefas parecidas', description: 'Soma à estimativa de cada worker o resultado dele em tarefas passadas com pedido parecido.' },
  'Router.Bandit.KnnK': { group: BANDIT, tier: 'expert', control: 'number', label: 'Quantas tarefas parecidas', description: 'Quantas execuções passadas mais parecidas de cada worker entram na conta.', min: 1, step: 1, dependsOn: knn },
  'Router.Bandit.KnnMaxWeight': { group: BANDIT, tier: 'expert', control: 'number', label: 'Peso máximo das tarefas parecidas', description: 'Teto, em número de execuções, do quanto as tarefas parecidas pesam na estimativa de um worker.', min: 0, step: 0.5, dependsOn: knn },
  'Router.Bandit.KnnMinSimilarity': { group: BANDIT, tier: 'expert', control: 'ratio', label: 'Semelhança mínima', description: 'Uma tarefa passada só entra na conta se for pelo menos tão parecida quanto este valor.', min: 0, max: 1, step: 0.05, dependsOn: knn },

  // Contexto
  'ContextRouting.Enabled': { group: CONTEXT, tier: 'essential', control: 'switch', label: 'Filtrar workers por tamanho de contexto', description: 'Deixa de fora os workers cuja janela de contexto não comporta a tarefa.' },
  'ContextRouting.CharsPerToken': { group: CONTEXT, tier: 'expert', control: 'number', label: 'Caracteres por token', description: 'Média de caracteres por token usada para estimar o tamanho da tarefa.', min: 0.5, step: 0.1, dependsOn: context },
  'ContextRouting.SafetyFactor': { group: CONTEXT, tier: 'expert', control: 'number', label: 'Margem de segurança', description: 'Fator multiplicado sobre o tamanho estimado antes de comparar com a janela do worker.', min: 1, step: 0.05, dependsOn: context },
  'ContextRouting.ReserveTokens': { group: CONTEXT, tier: 'expert', control: 'number', label: 'Tokens reservados', description: 'Tokens guardados na janela do worker além do tamanho estimado da tarefa.', min: 0, step: 1000, unit: 'tokens', dependsOn: context },
  'ContextRouting.PromptOverheadChars': { group: CONTEXT, tier: 'expert', control: 'number', label: 'Sobra para o prompt', description: 'Caracteres somados à estimativa por conta das instruções que acompanham o pedido.', min: 0, step: 500, unit: 'caracteres', dependsOn: context },

  // Duelos
  'Duel.Enabled': { group: DUELS, tier: 'essential', control: 'switch', label: 'Ativar duelos entre workers', description: 'Num Duelo, workers diferentes fazem o mesmo job e o resultado serve para comparar qual é melhor.' },
  'Duel.Rate': { group: DUELS, tier: 'advanced', control: 'ratio', label: 'Fração dos jobs que vira duelo', description: 'Parcela dos jobs elegíveis que é sorteada para virar duelo.', min: 0, max: 1, step: 0.05, dependsOn: duel },
  'Duel.MinDuels': { group: DUELS, tier: 'expert', control: 'number', label: 'Duelos antes de usar o placar', description: 'O placar só influencia o Bandit depois de registrados pelo menos esses duelos.', min: 0, step: 1, unit: 'duelos', dependsOn: duel },
  'Duel.PriorStrength': { group: DUELS, tier: 'expert', control: 'number', label: 'Peso do placar no Bandit', description: 'Quantas execuções o placar dos duelos vale na estimativa de cada worker; 0, não é usado.', min: 0, step: 0.5, dependsOn: duel },
  'Duel.Smoothing': { group: DUELS, tier: 'expert', control: 'number', label: 'Suavização do placar', description: 'Partidas virtuais, metade vencida, somadas a cada worker para o placar não ir a extremos.', min: 0, step: 0.5, dependsOn: duel },
};
