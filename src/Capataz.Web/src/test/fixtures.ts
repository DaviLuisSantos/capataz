// One request in each of the ways it can end (or be going), with the durable events that derive.ts reads.
// Used by the unit tests and by the development page (dev.html). All data is made up.
import type { CriticReview, JobEvent, JobState, PlanSubtask, SubtaskState, SubtaskStatus } from '../types';

type Fixture = { job: JobState; events: JobEvent[] };

const REPO = 'C:\\dev\\loja';
const TEST_CMD = 'npm test';
const START = Date.parse('2026-01-15T12:00:00Z');
const at = (seconds: number) => new Date(START + seconds * 1000).toISOString();

type EventSpec = [type: string, payload?: Record<string, unknown>, subtaskId?: string];

function sub(id: string, title: string, status: SubtaskStatus = 'succeeded', over: Partial<SubtaskState> = {}): SubtaskState {
  const done = status === 'succeeded';
  return {
    id, title, worker: 'codex', dependsOn: [], status,
    durationMs: done ? 84_000 : null,
    tokens: done ? { inputTokens: 18_000, outputTokens: 2_400, totalTokens: 20_400 } : null,
    costUsd: done ? 0.0213 : null,
    files: done ? [`src/${id.toLowerCase()}.ts`] : [],
    ...over,
  };
}

const planOf = (subs: SubtaskState[], summary: string): NonNullable<JobState['plan']> => ({
  summary,
  atomic: subs.length === 1,
  subtasks: subs.map((s): PlanSubtask => ({
    id: s.id, title: s.title, worker: s.worker, dependsOn: s.dependsOn,
    description: s.title, files: s.files, acceptance: 'Os testes do projeto passam.',
  })),
});

let seq = 0;

function make(key: string, prompt: string, over: Partial<JobState>, specs: EventSpec[]): Fixture {
  seq += 1;
  const events: JobEvent[] = specs.map(([type, payload = {}, subtaskId], i) => ({
    id: i + 1, type, at: at(seq * 600 + i * 7), subtaskId: subtaskId ?? null, payload,
  }));
  const job: JobState = {
    id: `fx-${key}`,
    status: 'completed',
    repoPath: REPO,
    prompt,
    estimatedCostUsd: 0.0482,
    durationMs: 193_000,
    createdAt: at(seq * 600),
    isTerminal: true,
    planAttempts: [],
    subtasks: [],
    tokens: { inputTokens: 42_000, outputTokens: 6_100, totalTokens: 48_100 },
    costByRole: { lead: 0.011, workers: 0.0372, escalation: 0, repair: 0 },
    completedSubtasks: [],
    lastTestOutput: [],
    lastEventId: events.length,
    ...over,
  };
  return { job, events };
}

const planned = (subs: SubtaskState[], summary: string): EventSpec =>
  ['plan.created', { plan: planOf(subs, summary) }];
const integrated: EventSpec[] = [
  ['integration.started', { branches: ['capataz/t1', 'capataz/t2'] }],
  ['integration.merged', {}],
];
const tested: EventSpec[] = [
  ['job.verify.started', { command: TEST_CMD }],
  ['job.verify.finished', { passed: true }],
];

/** Two subtasks done, integrated and tested: the body of most deliveries. */
function delivered(key: string, prompt: string, over: Partial<JobState> = {}, extra: EventSpec[] = []): Fixture {
  const subs = [sub('T1', 'Calcular o frete por faixa de CEP'), sub('T2', 'Mostrar o frete no carrinho')];
  return make(key, prompt, {
    plan: planOf(subs, 'Separar o cálculo da tela.'),
    planAttempts: [{ provider: 'claude', model: 'opus' }],
    subtasks: subs,
    completedSubtasks: ['T1', 'T2'],
    testCommand: TEST_CMD,
    integrationBranch: `capataz/job-${key}/integration`,
    ...over,
  }, [
    ['job.created'],
    planned(subs, 'Separar o cálculo da tela.'),
    ...integrated,
    ...(over.testCommand === null ? [] : tested),
    ...extra,
    ['job.completed'],
  ]);
}

function plannedJob(): Fixture {
  const subs = [
    sub('T1', 'Criar o endpoint de cupons', 'pending'),
    sub('T2', 'Validar o cupom no checkout', 'pending', { dependsOn: ['T1'] }),
  ];
  return make('planned', 'Quero cupons de desconto no checkout', {
    status: 'planned',
    plan: planOf(subs, 'Primeiro o endpoint, depois a validação.'),
    planAttempts: [{ provider: 'claude', model: 'opus' }],
    subtasks: subs,
    testCommand: TEST_CMD,
  }, [['job.created'], planned(subs, 'Primeiro o endpoint, depois a validação.'), ['job.completed', { planOnly: true }]]);
}

function runningJob(): Fixture {
  const subs = [sub('T1', 'Corrigir o arredondamento do total', 'running')];
  return make('running', 'O total do carrinho está arredondando errado', {
    status: 'running',
    isTerminal: false,
    plan: planOf(subs, 'Uma correção pontual.'),
    subtasks: subs,
    testCommand: TEST_CMD,
  }, [
    ['job.created'], planned(subs, 'Uma correção pontual.'),
    ['subtask.scheduled', { worker: 'codex' }, 'T1'], ['worker.started', { worker: 'codex' }, 'T1'],
  ]);
}

function running3Job(): Fixture {
  const subs = [
    sub('T1', 'Migrar a tabela de pedidos', 'running'),
    sub('T2', 'Atualizar a API de pedidos', 'verifying', { worker: 'opencode' }),
    sub('T3', 'Ajustar a lista de pedidos', 'running', { worker: 'dsh' }),
  ];
  return make('running3', 'Adicione o status "em separação" aos pedidos', {
    status: 'running',
    isTerminal: false,
    plan: planOf(subs, 'Três frentes independentes.'),
    subtasks: subs,
    testCommand: TEST_CMD,
  }, [
    ['job.created'], planned(subs, 'Três frentes independentes.'),
    ['worker.started', { worker: 'codex' }, 'T1'],
    ['worker.started', { worker: 'opencode' }, 'T2'],
    ['worker.started', { worker: 'dsh' }, 'T3'],
    ['verify.started', {}, 'T2'],
  ]);
}

function failedTestsJob(): Fixture {
  const subs = [sub('T1', 'Trocar a biblioteca de datas'), sub('T2', 'Atualizar os relatórios')];
  return make('failedTests', 'Troque moment por date-fns', {
    status: 'failed',
    reason: 'os testes falharam depois de 2 reparos',
    failureKind: 'tests_failed',
    plan: planOf(subs, 'Trocar e depois ajustar os usos.'),
    subtasks: subs,
    completedSubtasks: ['T1', 'T2'],
    testCommand: TEST_CMD,
    lastTestOutput: ['FAIL src/relatorios.test.ts', '  esperado "15/01/2026"', '  recebido "01/15/2026"', 'Tests: 1 failed, 48 passed'],
  }, [
    ['job.created'], planned(subs, 'Trocar e depois ajustar os usos.'), ...integrated,
    ['job.verify.started', { command: TEST_CMD }], ['job.verify.finished', { passed: false }],
    ['job.failed', { reason: 'os testes falharam depois de 2 reparos' }],
  ]);
}

function interruptedJob(): Fixture {
  const subs = [sub('T1', 'Extrair o serviço de e-mail'), sub('T2', 'Enviar o recibo por e-mail', 'cancelled', { dependsOn: ['T1'] })];
  return make('interrupted', 'Envie o recibo por e-mail depois da compra', {
    status: 'failed',
    reason: 'interrupted: o servidor parou',
    plan: planOf(subs, 'Extrair e depois usar.'),
    subtasks: subs,
    completedSubtasks: ['T1'],
    testCommand: TEST_CMD,
  }, [
    ['job.created'], planned(subs, 'Extrair e depois usar.'),
    ['task.completed', { approved: true }, 'T1'], ['worker.started', { worker: 'codex' }, 'T2'],
    ['job.failed', { reason: 'interrupted: o servidor parou' }],
  ]);
}

function oneSubFailure(key: string, prompt: string, failureKind: string, reason: string): Fixture {
  const subs = [sub('T1', prompt, 'failed', { reason })];
  return make(key, prompt, {
    status: 'failed',
    reason,
    failureKind,
    plan: planOf(subs, 'Uma subtarefa só.'),
    subtasks: subs,
    testCommand: TEST_CMD,
  }, [
    ['job.created'], planned(subs, 'Uma subtarefa só.'),
    ['worker.started', { worker: 'codex' }, 'T1'], ['task.failed', { reason }, 'T1'], ['job.failed', { reason }],
  ]);
}

function conflictJob(): Fixture {
  const subs = [sub('T1', 'Renomear Produto para Item'), sub('T2', 'Adicionar peso ao Produto')];
  return make('conflict', 'Renomeie Produto para Item e inclua o peso', {
    status: 'failed',
    reason: 'conflito ao integrar as subtarefas',
    failureKind: 'integration_conflict',
    plan: planOf(subs, 'Duas mudanças no mesmo modelo.'),
    subtasks: subs,
    completedSubtasks: ['T1', 'T2'],
    testCommand: TEST_CMD,
  }, [
    ['job.created'], planned(subs, 'Duas mudanças no mesmo modelo.'),
    ['integration.started', { branches: ['capataz/t1', 'capataz/t2'] }],
    ['integration.conflict', { conflictFiles: ['src/produto.ts'] }],
    ['job.failed', { reason: 'conflito ao integrar as subtarefas' }],
  ]);
}

const review = (approved: boolean, findings: CriticReview['findings']): CriticReview => ({
  approved, findings, provider: 'gemini', durationMs: 41_000,
  summary: approved ? 'Nada a apontar.' : 'Dois pontos merecem atenção antes do merge.',
});

const race = (winner: string | null): NonNullable<JobState['race']> => ({
  winner,
  reason: winner ? 'único concorrente com os testes passando' : 'nenhum concorrente passou nos testes',
  entries: [
    { subtaskId: 'R1', worker: 'codex', branch: 'capataz/race-1', status: winner ? 'passed' : 'failed_tests', detail: winner ? null : '3 testes falharam' },
    { subtaskId: 'R2', worker: 'opencode', branch: 'capataz/race-2', status: 'failed_build', detail: 'erro de tipo em busca.ts' },
  ],
  discardedBranches: ['capataz/race-2'],
});

function raceNoWinnerJob(): Fixture {
  const subs = [sub('R1', 'Concorrente 1', 'failed'), sub('R2', 'Concorrente 2', 'failed', { worker: 'opencode' })];
  return make('raceNoWinner', 'Deixe a busca tolerante a acentos', {
    status: 'failed',
    reason: 'nenhum concorrente passou nos testes',
    failureKind: 'race_no_winner',
    skipPlan: true,
    subtasks: subs,
    testCommand: TEST_CMD,
    race: race(null),
    raceSize: 2,
  }, [
    ['job.created'],
    ['race.started', { contestants: [{ worker: 'codex' }, { worker: 'opencode' }] }],
    ['race.finished', { winner: null, reason: 'nenhum concorrente passou nos testes' }],
    ['job.failed', { reason: 'nenhum concorrente passou nos testes' }],
  ]);
}

function answered(key: string, prompt: string, answer: string, over: Partial<JobState>): Fixture {
  const subs = [sub('T1', prompt, 'succeeded', { files: [] })];
  return make(key, prompt, { answer, subtasks: subs, completedSubtasks: ['T1'], ...over }, [
    ['job.created'], ['worker.started', { worker: 'codex' }, 'T1'], ['worker.finished', { durationMs: 21_000 }, 'T1'], ['job.completed'],
  ]);
}

export const FINALS: Record<string, Fixture> = {
  planned: plannedJob(),
  running: runningJob(),
  running3: running3Job(),
  approved: delivered('approved', 'Mostre o frete calculado no carrinho'),
  unverified: delivered('unverified', 'Atualize o texto da página de trocas', { testCommand: null, unverified: true }),
  partial: delivered('partial', 'Traduza o checkout para inglês e espanhol', { partial: 'a tradução para espanhol.' }),
  stepLimited: delivered('stepLimited', 'Revise todos os formulários de cadastro', { warning: 'step limit reached' }),
  failedTests: failedTestsJob(),
  failedPlan: make('failedPlan', 'Reescreva o módulo de estoque', {
    status: 'failed',
    reason: 'o lead não produziu um plano válido',
    failureKind: 'plan_failed',
    planAttempts: [{ provider: 'claude', model: 'opus' }, { provider: 'codex' }],
  }, [
    ['job.created'], ['plan.requested', { attempt: 1 }], ['plan.rejected', { reason: 'subtarefa sem arquivos' }],
    ['plan.requested', { attempt: 2 }], ['plan.rejected', { reason: 'dependência circular' }],
    ['job.failed', { reason: 'o lead não produziu um plano válido' }],
  ]),
  interrupted: interruptedJob(),
  needsHuman: oneSubFailure('needsHuman', 'Configure o gateway de pagamento', 'needs_human', 'falta a chave do gateway no ambiente'),
  outOfCredit: oneSubFailure('outOfCredit', 'Gere o sitemap da loja', 'worker_out_of_credit', 'o worker ficou sem saldo'),
  cancelled: make('cancelled', 'Migre as imagens para WebP', {
    status: 'cancelled', reason: 'cancelado por você',
  }, [['job.created'], ['plan.requested', { attempt: 1 }], ['job.cancelled']]),
  escalated: make('escalated', 'Corrija o menu no celular', {
    status: 'failed',
    reason: 'a execução direta não passou nos testes',
    skipPlan: true,
    escalatedTo: 'fx-escalated-next',
    subtasks: [sub('T1', 'Corrija o menu no celular', 'failed')],
    testCommand: TEST_CMD,
  }, [
    ['job.created'], ['worker.started', { worker: 'codex' }, 'T1'],
    ['job.verify.started', { command: TEST_CMD }], ['job.verify.finished', { passed: false }],
    ['job.escalated', { reason: 'a execução direta não passou nos testes' }],
  ]),
  conflict: conflictJob(),
  merged: delivered('merged', 'Ordene os produtos por mais vendidos', { merged: true }, [['job.merged', { commit: 'a1b2c3d4e5f6' }]]),
  discarded: delivered('discarded', 'Teste um banner animado na home', { discarded: true },
    [['job.discarded', { deleted: ['capataz/job-discarded/integration'] }]]),
  question: answered('question', 'Onde o frete é calculado?', 'O frete é calculado em `src/frete/calculo.ts`, na função `calcularFrete`.', { question: true }),
  doneOutside: answered('doneOutside', 'Adicione o filme na lista do servidor', 'Adicionei um filme; os outros dois já estavam lá.', {
    noChanges: true, unverified: true, skipPlan: true, warning: 'done outside the repository, not verified: added one movie',
  }),
  noChanges: answered('noChanges', 'Remova o console.log do checkout', 'Não há nenhum `console.log` no checkout; nada precisou mudar.', { noChanges: true, skipPlan: true }),
  chat: answered('chat', 'Me sugira três nomes para a newsletter', '1. Vitrine\n2. Balcão\n3. Sacola', { question: true, chat: true, repoPath: '', workspaceId: 'fx-workspace' }),
  raceWon: make('raceWon', 'Deixe a busca mais rápida', {
    skipPlan: true,
    subtasks: [sub('R1', 'Concorrente 1'), sub('R2', 'Concorrente 2', 'failed', { worker: 'opencode' })],
    completedSubtasks: ['R1'],
    testCommand: TEST_CMD,
    integrationBranch: 'capataz/job-raceWon/integration',
    race: race('codex'),
    raceSize: 2,
  }, [
    ['job.created'],
    ['race.started', { contestants: [{ worker: 'codex' }, { worker: 'opencode' }] }],
    ['race.finished', { winner: 'codex' }],
    ['integration.started', { branches: ['capataz/race-1'] }], ['integration.merged'], ...tested, ['job.completed'],
  ]),
  raceNoWinner: raceNoWinnerJob(),
  repro: delivered('repro', 'O cupom expirado ainda é aceito', {
    reproTest: true,
    repro: { outcome: 'reproduced', testFiles: ['src/cupom.test.ts'], outputTail: ['FAIL cupom expirado é recusado'], message: 'o teste falha antes da correção' },
  }, [['job.repro', { outcome: 'reproduced', message: 'o teste falha antes da correção' }]]),
  reviewFindings: delivered('reviewFindings', 'Permita editar o endereço depois do pedido', {
    review: true,
    reviewResult: review(false, [
      { severity: 'blocking', file: 'src/pedido.ts', message: 'O endereço pode mudar depois do envio.' },
      { severity: 'note', file: 'src/endereco.tsx', message: 'Falta o rótulo do campo de complemento.' },
    ]),
  }, [['critic.started', { provider: 'gemini' }], ['critic.finished', { review: { approved: false, findings: [{}, {}] } }]]),
  reviewSkipped: delivered('reviewSkipped', 'Adicione paginação às avaliações', {
    review: true,
    reviewSkipped: 'o revisor está sem cota',
  }, [['critic.finished', { skipped: 'o revisor está sem cota' }]]),
};
