import type { PartialMeta } from '../types';

const EFFORT_LABELS = { none: 'Nenhum', minimal: 'Mínimo', low: 'Baixo', medium: 'Médio', high: 'Alto', xhigh: 'Muito alto', max: 'Máximo' };

const tries = 'Tentativas de reparo';
const models = 'Modelos do reparo';
const cost = 'Decisão por custo';
const fix = 'Correção e verificação';
const deps = 'Dependências';
const stuck = 'Workers travados';
const idle = 'Execuções sem progresso';
const pause = 'Pausa de workers com falha';

const depsOn = { path: 'DependencySync.Enabled' };
const stuckOn = { path: 'StuckDetection.Enabled' };
const pauseOn = { path: 'CircuitBreaker.Enabled' };

export const META: Record<string, PartialMeta> = {
  'Repair.Rung1Attempts': { group: tries, tier: 'essential', control: 'number', label: 'Tentativas de reparo barato', description: 'Quantas vezes tentar corrigir uma falha na primeira etapa, a mais barata.', min: 0, max: 5, step: 1, unit: 'tentativas' },
  'Repair.Rung2Attempts': { group: tries, tier: 'essential', control: 'number', label: 'Tentativas de reparo reforçado', description: 'Quantas vezes tentar na segunda etapa, com um modelo mais forte, depois que a primeira falha.', min: 0, max: 5, step: 1, unit: 'tentativas' },
  'Repair.MaxClaudeCalls': { group: tries, tier: 'essential', control: 'number', label: 'Máximo de chamadas ao Claude no reparo', description: 'Limita quantas vezes o Claude pode ser chamado para reparar uma falha.', min: 0, max: 10, step: 1, unit: 'chamadas' },
  'Repair.CrossModelRung1': { group: tries, tier: 'essential', control: 'switch', label: 'Reparar com outra família de modelo', description: 'A primeira tentativa de reparo vai para um worker de família de modelo diferente da que falhou. Depois de "sem mudança" ou de loop, na falta de outra família, vai para outro worker da mesma.' },
  'Repair.RaceAfterRung2': { group: tries, tier: 'essential', control: 'switch', label: 'Corrida se o reparo reforçado falhar', description: 'Se as tentativas acabarem, dois workers de famílias diferentes tentam em paralelo e fica o trabalho que passar na verificação.' },
  'Repair.ShrinkOnFailure': { group: tries, tier: 'essential', control: 'switch', label: 'Dividir a subtarefa que falhou', description: 'Se uma subtarefa grande falhar de vez (tempo ou passos esgotados, ou três arquivos ou mais), um líder a divide em duas ou três menores.' },

  'Repair.Rung1Worker': { group: models, tier: 'advanced', control: 'select', label: 'Worker fixo do reparo barato', description: 'Fixa qual worker faz a primeira etapa do reparo.' },
  'Repair.CleanCrossFamilyReset': { group: models, tier: 'advanced', control: 'switch', label: 'Recomeçar do zero ao trocar de família', description: 'Quando a próxima tentativa é de outra família de modelo, a branch volta ao ponto de partida antes dela, a não ser que uma checagem tenha visto melhora na última tentativa.' },
  'Repair.ClaudeRung1Model': { group: models, tier: 'advanced', control: 'text', label: 'Modelo do Claude no reparo barato', description: 'Modelo usado quando o Claude faz a primeira etapa do reparo.' },
  'Repair.ClaudeRung1Effort': { group: models, tier: 'advanced', control: 'select', label: 'Esforço do Claude no reparo barato', description: 'Nível de raciocínio pedido ao Claude na primeira etapa do reparo.', choiceLabels: EFFORT_LABELS },
  'Repair.ClaudeRung2Model': { group: models, tier: 'advanced', control: 'text', label: 'Modelo do Claude no reparo reforçado', description: 'Modelo usado quando o Claude faz a segunda etapa do reparo.' },
  'Repair.ClaudeRung2Effort': { group: models, tier: 'advanced', control: 'select', label: 'Esforço do Claude no reparo reforçado', description: 'Nível de raciocínio pedido ao Claude na segunda etapa do reparo.', choiceLabels: EFFORT_LABELS },

  'Repair.ByCostPerSuccess': { group: cost, tier: 'advanced', control: 'switch', label: 'Escolher o reparo pelo histórico', description: 'Deixa de fora o worker que costuma falhar nesse tipo de erro e escolhe o de menor custo por reparo que funciona.' },
  'Repair.HistoryDays': { group: cost, tier: 'expert', control: 'duration', durationUnit: 'd', label: 'Janela do histórico de reparos', description: 'Quantos dias de reparos entram na conta; os mais antigos são esquecidos.', min: 0, step: 1 },
  'Repair.MinRunsToJudge': { group: cost, tier: 'expert', control: 'number', label: 'Reparos mínimos para julgar um worker', description: 'Quantos reparos de um worker são necessários antes que ele possa ser deixado de fora.', min: 0, step: 1, unit: 'reparos' },
  'Repair.HalfLifeDays': { group: cost, tier: 'expert', control: 'duration', durationUnit: 'd', label: 'Meia-vida do histórico', description: 'Em quantos dias o peso de um reparo antigo no histórico cai pela metade.', min: 0, step: 1 },
  'Repair.RetestAfterDays': { group: cost, tier: 'expert', control: 'duration', durationUnit: 'd', label: 'Dar nova chance após', description: 'Depois desse prazo, um worker deixado de fora por falhar volta a ser tentado.', min: 0, step: 1 },
  'Repair.HandCostUsd': { group: cost, tier: 'advanced', control: 'currency', label: 'Valor de resolver à mão (US$)', description: 'Uma tentativa cujo custo esperado por reparo bem-sucedido passa desse valor não é feita; 0 desliga o limite.', min: 0, step: 0.5, unit: 'US$' },
  'Repair.DelayCostUsd': { group: cost, tier: 'expert', control: 'currency', label: 'Custo da espera por falha (US$)', description: 'Valor do tempo perdido quando o reparo barato falha; pesa na decisão de ir direto ao reparo reforçado.', min: 0, step: 0.1, unit: 'US$' },

  'Repair.DeterministicFix': { group: fix, tier: 'essential', control: 'switch', label: 'Tentar correção automática antes do modelo', description: 'Antes de chamar um modelo, roda o comando de correção do repositório e só mantém o resultado se a verificação passar.' },
  'Repair.AutoDetectFix': { group: fix, tier: 'essential', control: 'switch', label: 'Formatar projetos .NET automaticamente', description: 'Sem comando de correção próprio, um repositório .NET recebe o dotnet format nos arquivos C# alterados.' },
  'Repair.FailFastRepair': { group: fix, tier: 'essential', control: 'switch', label: 'Reparo rápido de falhas de teste', description: 'No reparo de falha de integração, roda primeiro só os testes que falharam; só roda a suíte completa se passarem.' },
  'Repair.JobVerifyTimeoutSeconds': { group: fix, tier: 'advanced', control: 'duration', durationUnit: 's', label: 'Tempo limite da verificação do job', description: 'Tempo máximo que a verificação do job pode levar.', min: 0, step: 30 },
  'Repair.FixTimeoutSeconds': { group: fix, tier: 'advanced', control: 'duration', durationUnit: 's', label: 'Tempo limite da correção automática', description: 'Tempo máximo que o comando de correção automática pode levar.', min: 0, step: 15 },
  'Repair.OutputTailLines': { group: fix, tier: 'expert', control: 'number', label: 'Linhas finais da saída com erro', description: 'Quantas linhas do fim da saída de uma verificação que falhou são guardadas e usadas no reparo.', min: 0, step: 10, unit: 'linhas' },

  'DependencySync.Enabled': { group: deps, tier: 'essential', control: 'switch', label: 'Atualizar lockfiles automaticamente', description: 'Quando um manifesto de dependências muda, roda o comando que atualiza o lockfile antes da verificação.' },
  'DependencySync.TimeoutSeconds': { group: deps, tier: 'advanced', control: 'duration', durationUnit: 's', label: 'Tempo limite da atualização de lockfiles', description: 'Tempo máximo que o comando de atualização do lockfile pode levar.', min: 15, step: 15, dependsOn: depsOn },
  'DependencySync.Rules': { group: deps, tier: 'essential', control: 'json', label: 'Regras de atualização de lockfiles', description: 'Define manifesto, lockfile e comando de cada regra; regras próprias substituem as padrão.', structuredEditor: 'dependency-sync-rules', dependsOn: depsOn },

  'StuckDetection.Enabled': { group: stuck, tier: 'essential', control: 'switch', label: 'Detectar workers travados', description: 'Identifica um worker que fica repetindo as mesmas ações ou saídas sem avançar.' },
  'StuckDetection.RepeatToolThreshold': { group: stuck, tier: 'advanced', control: 'number', label: 'Repetições da mesma ferramenta', description: 'Quantas vezes seguidas a mesma ferramenta pode se repetir antes de o worker ser considerado travado.', min: 2, step: 1, unit: 'vezes', dependsOn: stuckOn },
  'StuckDetection.RepeatOutputThreshold': { group: stuck, tier: 'advanced', control: 'number', label: 'Repetições da mesma saída', description: 'Quantas saídas iguais seguidas fazem o worker ser considerado travado.', min: 2, step: 1, unit: 'vezes', dependsOn: stuckOn },
  'StuckDetection.MaxIdleSeconds': { group: stuck, tier: 'advanced', control: 'duration', durationUnit: 's', label: 'Tempo máximo sem saída', description: 'Tempo sem nenhuma saída, fora de uma ferramenta em execução, até o worker ser parado e outro continuar o que ele deixou; 0 desliga.', min: 0, step: 15, dependsOn: stuckOn },
  'StuckDetection.PingPongWindow': { group: stuck, tier: 'expert', control: 'number', label: 'Janela para detectar vai e volta', description: 'Quantas ações recentes são olhadas para detectar um worker alternando entre as mesmas ações; 0 desliga.', min: 0, step: 1, dependsOn: stuckOn },

  'Trajectory.EarlyEscalate': { group: idle, tier: 'expert', control: 'switch', label: 'Interromper execuções sem progresso', description: 'Cancela a execução que não avança e passa a tarefa adiante; desligado, a regra só registra o que faria.' },
  'Trajectory.MaxCallsWithoutFileChange': { group: idle, tier: 'expert', control: 'number', label: 'Ações sem alterar arquivos', description: 'Quantas chamadas de ferramenta sem mudar nenhum arquivo contam como falta de progresso; 0 desliga.', min: 0, step: 5, unit: 'chamadas' },
  'Trajectory.MaxRepeatedCall': { group: idle, tier: 'expert', control: 'number', label: 'Repetições da mesma chamada', description: 'Quantas vezes a mesma chamada, fora as de edição, pode ser feita em uma execução; 0 desliga.', min: 0, step: 1, unit: 'vezes' },
  'Trajectory.MaxRepeatedError': { group: idle, tier: 'expert', control: 'number', label: 'Repetições do mesmo erro', description: 'Quantas vezes o mesmo erro de ferramenta pode aparecer em uma execução; 0 desliga.', min: 0, step: 1, unit: 'vezes' },
  'Trajectory.NudgeCallsWithoutFileChange': { group: idle, tier: 'expert', control: 'number', label: 'Primeiro aviso ao worker', description: 'Depois de quantas chamadas sem mudar nenhum arquivo o worker é avisado, na mesma sessão, para editar logo; 0 desliga.', min: 0, step: 5, unit: 'chamadas' },
  'Trajectory.SecondNudgeCallsWithoutFileChange': { group: idle, tier: 'expert', control: 'number', label: 'Segundo aviso ao worker', description: 'Depois de quantas chamadas sem mudar nenhum arquivo vem o aviso mais firme; 0 desliga.', min: 0, step: 5, unit: 'chamadas' },
  'Trajectory.MaxEditThrashPerFile': { group: idle, tier: 'expert', control: 'number', label: 'Edições do mesmo arquivo com o mesmo erro', description: 'Quantas edições de um arquivo, com o mesmo erro voltando depois de cada uma, fazem o worker ser avisado para mudar de abordagem; 0 desliga.', min: 0, step: 1, unit: 'edições' },
  'Trajectory.MaxNoChangeNudges': { group: idle, tier: 'advanced', control: 'number', label: 'Retornos ao worker que não mudou nada', description: 'Quantas vezes o worker que terminou sem mudar arquivos e sem dizer o motivo volta à mesma sessão antes de a tarefa falhar; 0 desliga.', min: 0, step: 1, unit: 'vezes' },

  'CircuitBreaker.Enabled': { group: pause, tier: 'essential', control: 'switch', label: 'Pausar workers que falham', description: 'Tira de uso por um tempo o worker ou provedor que está falhando repetidamente.' },
  'CircuitBreaker.FailureThreshold': { group: pause, tier: 'advanced', control: 'number', label: 'Falhas seguidas para pausar', description: 'Quantas falhas seguidas fazem o worker ser pausado.', min: 1, step: 1, unit: 'falhas', dependsOn: pauseOn },
  'CircuitBreaker.CooldownSeconds': { group: pause, tier: 'advanced', control: 'duration', durationUnit: 's', label: 'Pausa inicial', description: 'Duração da primeira pausa; as seguintes crescem de forma exponencial.', min: 10, step: 30, dependsOn: pauseOn },
  'CircuitBreaker.FatalCooldownSeconds': { group: pause, tier: 'advanced', control: 'duration', durationUnit: 's', label: 'Pausa máxima e de falha fatal', description: 'Teto da pausa crescente e duração da pausa após uma falha fatal.', min: 0, step: 60, dependsOn: pauseOn },
  'CircuitBreaker.WindowSeconds': { group: pause, tier: 'expert', control: 'duration', durationUnit: 's', label: 'Janela da taxa de falhas', description: 'Período recente considerado para calcular a taxa de falhas de um worker.', min: 0, step: 60, dependsOn: pauseOn },
  'CircuitBreaker.MinimumRequests': { group: pause, tier: 'expert', control: 'number', label: 'Execuções mínimas para medir a taxa', description: 'Quantas execuções na janela são necessárias antes de a taxa de falhas poder pausar o worker.', min: 1, step: 1, unit: 'execuções', dependsOn: pauseOn },
  'CircuitBreaker.FailureRateThreshold': { group: pause, tier: 'expert', control: 'ratio', label: 'Taxa de falhas para pausar', description: 'Fração de execuções com falha na janela a partir da qual o worker é pausado.', min: 0, max: 1, step: 0.05, dependsOn: pauseOn },
  'CircuitBreaker.HalfOpenSuccessesToClose': { group: pause, tier: 'expert', control: 'number', label: 'Sucessos para voltar ao normal', description: 'Quantas execuções de teste bem-sucedidas, depois da pausa, devolvem o worker ao uso normal.', min: 1, step: 1, unit: 'execuções', dependsOn: pauseOn },
  'CircuitBreaker.RateLimitDefaultSeconds': { group: pause, tier: 'expert', control: 'duration', durationUnit: 's', label: 'Pausa por limite de requisições', description: 'Duração padrão da pausa quando o provedor responde que há requisições demais.', min: 0, step: 30, dependsOn: pauseOn },
  'CircuitBreaker.OutOfCreditCooldownSeconds': { group: pause, tier: 'advanced', control: 'duration', durationUnit: 's', label: 'Pausa por conta sem crédito', description: 'Quanto tempo um worker sem crédito fica de fora; dobra enquanto a conta continuar vazia, até quatro vezes.', min: 0, step: 600, dependsOn: pauseOn },
  'CircuitBreaker.QuotaExhaustedMaxSeconds': { group: pause, tier: 'expert', control: 'duration', durationUnit: 's', label: 'Pausa máxima por cota esgotada', description: 'Teto do bloqueio de um worker cuja janela de cota se esgotou.', min: 0, step: 600, dependsOn: pauseOn },
  'CircuitBreaker.QuotaKnownResetMaxSeconds': { group: pause, tier: 'expert', control: 'duration', durationUnit: 's', label: 'Pausa máxima com renovação informada', description: 'Teto do bloqueio por cota quando o provedor informa a data em que ela renova.', min: 0, step: 3600, dependsOn: pauseOn },
  'Repair.WarmAttempts': { group: tries, tier: 'essential', control: 'number', label: 'Rodadas de reparo na própria worktree', description: 'Quantas vezes o worker corrige um erro de compilação na worktree ainda aberta, antes das etapas de reparo; 0, nenhuma.', min: 0, max: 5, step: 1, unit: 'tentativas' },
  'Repair.WarmCompileCheck': { group: fix, tier: 'advanced', control: 'switch', label: 'Compilar para o reparo imediato', description: 'Compila a subtarefa na própria worktree para decidir se o worker ganha outra rodada.' },
  'Repair.WorkerCompileTool': { group: fix, tier: 'advanced', control: 'switch', label: 'Worker pode compilar enquanto edita', description: 'Dá ao worker de código uma ferramenta que compila o que ele mudou, sem rodar testes. Vale para o Claude e os workers ACP.' },
};
