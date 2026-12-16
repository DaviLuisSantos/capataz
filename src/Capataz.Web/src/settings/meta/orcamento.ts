import type { PartialMeta } from '../types';

export const META: Record<string, PartialMeta> = {
  'Budget.MonthlyMoneyUsd': { group: 'Limites de gasto', tier: 'essential', control: 'currency', label: 'Teto mensal pago (US$)', description: 'Limita quanto os workers pagos por uso podem gastar por mês; deixe vazio para não ter limite.', min: 0, step: 5 },
  'Budget.ClaudeCallsPerDay': { group: 'Limites de gasto', tier: 'essential', control: 'number', label: 'Chamadas ao Claude por dia', description: 'Número máximo de chamadas ao Claude em um dia; deixe vazio para não ter limite.', min: 1, step: 5, unit: 'chamadas' },
  'Budget.ClaudeCallsPerWeek': { group: 'Limites de gasto', tier: 'essential', control: 'number', label: 'Chamadas ao Claude por semana', description: 'Número máximo de chamadas ao Claude em uma semana; deixe vazio para não ter limite.', min: 1, step: 10, unit: 'chamadas' },
  'Budget.WarnFraction': { group: 'Limites de gasto', tier: 'essential', control: 'ratio', label: 'Avisar ao atingir a fração do orçamento', description: 'Fração do orçamento a partir da qual o Capataz avisa que o limite está perto.', min: 0.1, max: 1, step: 0.05 },
  'Budget.SubscriptionWindowThreshold': { group: 'Limites de gasto', tier: 'advanced', control: 'ratio', label: 'Janela de assinatura esgotada em', description: 'Fração usada de uma janela de assinatura a partir da qual o worker é tratado como esgotado.', min: 0.5, max: 1, step: 0.01 },
  'Budget.MoneyWorkers': { group: 'Tipos de cobrança e pesos', tier: 'advanced', control: 'ordered-list', label: 'Workers pagos por uso', description: 'Workers cujo gasto é cobrado em dinheiro a cada uso.' },
  'Budget.SubscriptionWorkers': { group: 'Tipos de cobrança e pesos', tier: 'advanced', control: 'ordered-list', label: 'Workers por assinatura', description: 'Workers cujo uso é limitado pelas janelas de cota de uma assinatura.' },
  'Budget.QuotaWeights': {
    group: 'Tipos de cobrança e pesos', tier: 'expert', control: 'segmented',
    label: 'Reserva de cota para execuções em curso',
    description: 'No modo ajustado, uma execução do Claude em curso já reserva a parte da cota que seus tokens devem consumir.',
    choiceLabels: { off: 'Desligada', fitted: 'Ajustada' },
  },
  'Budget.QuotaWeightsMinSamples': { group: 'Tipos de cobrança e pesos', tier: 'expert', control: 'number', label: 'Amostras mínimas para calcular os pesos', description: 'Abaixo dessa quantidade de chamadas medidas, os pesos de tokens da reserva de cota não são calculados.', min: 0, step: 1, unit: 'amostras', dependsOn: { path: 'Budget.QuotaWeights', equals: 'fitted' } },
  'Router.WarnAtPercent': { group: 'Ritmo de cota', tier: 'essential', control: 'percent', label: 'Evitar o worker a partir de', description: 'Com esse percentual da cota usado, o roteador passa a preferir outro worker.', min: 0, max: 100, step: 1 },
  'Router.AvoidAtPercent': { group: 'Ritmo de cota', tier: 'essential', control: 'percent', label: 'Excluir o worker a partir de', description: 'Com esse percentual da cota usado, o worker deixa de ser candidato.', min: 0, max: 100, step: 1 },
  'Router.QuotaPacing': { group: 'Ritmo de cota', tier: 'essential', control: 'switch', label: 'Ajustar limites ao ritmo da janela', description: 'Os limites de aviso e de exclusão sobem conforme a janela de cota avança; desligado, ficam fixos.' },
  'Router.PaceCeilingPercent': { group: 'Ritmo de cota', tier: 'advanced', control: 'percent', label: 'Teto perto da renovação da cota', description: 'Percentual de uso em que o worker é excluído logo antes de a janela de cota renovar.', min: 50, max: 100, step: 1, dependsOn: { path: 'Router.QuotaPacing' } },
  'Router.MinRemainingPercent': { group: 'Ritmo de cota', tier: 'advanced', control: 'percent', label: 'Cota mínima restante', description: 'Com menos cota real restante que isso, o worker é excluído seja qual for o ritmo; 0 desliga.', min: 0, max: 50, step: 1 },
  'Router.PreferIdleSubscription': { group: 'Ritmo de cota', tier: 'essential', control: 'switch', label: 'Aproveitar assinaturas ociosas primeiro', description: 'Põe uma assinatura com cota sobrando à frente dos workers pagos por uso.' },
  'Admission.PollSeconds': { group: 'Fila de espera', tier: 'advanced', control: 'duration', durationUnit: 's', label: 'Intervalo de checagem da fila', description: 'De quanto em quanto tempo a fila olha as cotas e os jobs em execução.', min: 10, step: 10 },
  'Admission.MaxWaitHours': { group: 'Fila de espera', tier: 'advanced', control: 'duration', durationUnit: 'h', label: 'Espera máxima na fila', description: 'Passado esse tempo, o job adiado roda assim que nenhum outro estiver rodando; 0 espera por cota ociosa sem prazo.', min: 0, step: 1 },
};
