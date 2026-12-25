// English layer over ../roteamento.ts, keyed by the same option paths.
const ROUTER = 'Router';
const CHEAP = 'Planning for low-cost workers';
const MULTI = 'Multidimensional selection';
const BANDIT = 'Bandit';
const CONTEXT = 'Context';
const DUELS = 'Duels';

export const EN_KEEP_VARIABLES = {
  label: 'Kept variables',
  description: "Provider keys this worker may inherit from the server's environment; the others are removed.",
};

export const EN: Record<string, { label?: string; description?: string; group?: string }> = {
  // Router
  'Router.Enabled': { group: ROUTER, label: 'Enable automatic router', description: 'The router analyzes each request and decides how it will be handled and by which worker.' },
  'Router.Providers': { group: ROUTER, label: 'Router providers', description: 'Providers that classify the request, tried in order; the first one to answer counts.' },
  'Router.Advisor': { group: ROUTER, label: 'How the worker is recommended', description: 'Combines rules, model and history in the choice; in shadow mode, only records what it would choose.' },
  'Router.WorkerByRules': { group: ROUTER, label: 'Choose the worker by rules', description: "The worker comes from cost, quota and history rules; when off, the router's model also chooses it." },
  'Router.ComplexOnly': { group: ROUTER, label: 'Workers for complex tasks only', description: 'Workers kept for complex tasks; they still run if the request names them.' },
  'Router.Model': { group: ROUTER, label: 'Router model', description: 'Model that classifies the requests.' },
  'Router.TimeoutSeconds': { group: ROUTER, label: 'Maximum router time', description: 'How long classifying a request can take.' },
  'Router.HistoryDays': { group: ROUTER, label: 'History window', description: 'How many days of past runs go into the history used by the router.' },
  'Router.HistoryMinRuns': { group: ROUTER, label: 'Minimum runs in history', description: 'With fewer runs than this, the history is not shown to the router.' },
  'Router.HalfLifeDays': { group: ROUTER, label: 'History half-life', description: 'Age at which a past run starts to weigh half in the statistics.' },
  'Router.Executable': { group: ROUTER, label: 'Router executable', description: "Command used to call the router's provider." },
  'Router.FallbackExecutable': { group: ROUTER, label: 'Backup providers executable', description: 'Command for Codex or Dsh when they are not first in the list; empty uses the provider name on PATH.' },
  'Router.Provider': { group: ROUTER, label: 'Router provider (old)', description: 'Old option; only applies when the list of router providers is empty.' },
  'Router.Fallback': { group: ROUTER, label: 'Router backup (old)', description: 'Old option; only applies when the list of router providers is empty.' },

  // Planning for low-cost workers
  'Router.PlanForCheapWorkers': { group: CHEAP, label: 'Plan before using a low-cost worker', description: 'Changes sent to a low-cost worker always get a plan from the Lead first.' },
  'Router.PlanForWorkers': { group: CHEAP, label: 'Which workers are low-cost', description: 'Workers that always get a plan before executing; what you list is added to the default.' },
  'Router.PlanTrialRate': { group: CHEAP, label: 'Fraction that runs without a plan', description: 'Randomly drawn share of these changes that runs directly, to measure whether the plan pays off; 0 means none.' },

  // Multidimensional selection
  'Router.Multidimensional.Mode': { group: MULTI, label: 'Multidimensional selector', description: 'Chooses provider, model and effort together; in shadow mode, only records where it would disagree.' },
  'Router.Multidimensional.ActiveActions': { group: MULTI, label: 'Steps where it decides', description: 'Steps where the active selector is in charge; an empty list means all of them.' },
  'Router.Multidimensional.QualityPriors': { group: MULTI, label: 'Expected quality per model', description: 'Initial score from 0 to 1 per worker and part of the model name; history adjusts it over time.' },
  'Router.Multidimensional.ComplexityQualityFloors': { group: MULTI, label: 'Minimum quality per complexity', description: 'Minimum quality (0 to 1) tied to each task complexity level.' },
  'Router.Multidimensional.ModelCostWeights': { group: MULTI, label: 'Cost weight per model', description: 'Relative cost of each model, per worker, used when comparing options.' },
  'Router.Multidimensional.EffortMultipliers': { group: MULTI, label: 'Multipliers per effort', description: 'Cost factor of each reasoning effort level.' },
  'Router.Multidimensional.ImplicitEffortMultiplier': { group: MULTI, label: 'Multiplier without a set effort', description: "Cost factor used when the effort is not set and the worker's default level applies." },
  'Router.Multidimensional.CriticalReservePercent': { group: MULTI, label: 'Critical quota reserve', description: 'Quota usage percentage from which the selector treats what is left as a reserve.' },
  'Router.Multidimensional.IdleShadowPrice': { group: MULTI, label: 'Price of idle quota', description: 'Cost assigned to spending subscription quota that is going spare.' },
  'Router.Multidimensional.BaseShadowPrice': { group: MULTI, label: 'Base price of quota', description: 'Reference cost assigned to spending subscription quota when comparing options.' },
  'Router.Multidimensional.ShadowSteepness': { group: MULTI, label: 'Price rise of scarce quota', description: 'How steeply the cost assigned to quota rises as it runs out.' },
  'Router.Multidimensional.DefaultFiveHourPoints': { group: MULTI, label: 'Default reserve in the 5 h window', description: 'Points reserved in the 5-hour window while the quota weights have not been calibrated.' },
  'Router.Multidimensional.DefaultSevenDayPoints': { group: MULTI, label: 'Default reserve in the 7-day window', description: 'Points reserved in the 7-day window while the quota weights have not been calibrated.' },
  'Router.Multidimensional.CacheAffinityBonus': { group: MULTI, label: 'Bonus for reusable cache', description: 'Advantage given to the option that can reuse the prompt cache.' },
  'Router.Multidimensional.CacheBonusFullTokens': { group: MULTI, label: 'Tokens for the full bonus', description: 'How many cached tokens are needed for the cache bonus to apply in full.' },

  // Bandit
  'Router.Bandit.LambdaPerUsd': { group: BANDIT, label: 'Weight of money cost', description: 'The Bandit learns which worker succeeds more often; this value sets how much each dollar spent weighs against success.' },
  'Router.Bandit.MuPerSec': { group: BANDIT, label: 'Weight of time', description: 'How much each second of execution weighs against a worker in the choice.' },
  'Router.Bandit.QuotaPenalty': { group: BANDIT, label: 'Weight of quota use', description: 'Penalty given to a worker for consuming quota.' },
  'Router.Bandit.ExploreFloor': { group: BANDIT, label: 'Minimum exploration', description: 'Minimum share of chance reserved for trying workers that are not the favorite.' },
  'Router.Bandit.PriorKappa': { group: BANDIT, label: 'Strength of the initial estimate', description: "How many runs a worker's initial estimate is worth before history takes over." },
  'Router.Bandit.Samples': { group: BANDIT, label: 'Samples per decision', description: "How many draws the Bandit makes to estimate each worker's chance." },
  'Router.Bandit.PolicyVersion': { group: BANDIT, label: 'Policy version', description: 'Identifier of the Bandit policy version.' },
  'Router.Bandit.Pacing': { group: BANDIT, label: 'Adjust cost weight to the budget', description: 'Once a day, raises or lowers the cost weight according to spend and the monthly money limit.' },
  'Router.Bandit.PacingEta': { group: BANDIT, label: 'Daily adjustment step', description: 'How much the cost weight moves at each daily adjustment.' },
  'Router.Bandit.LambdaMinPerUsd': { group: BANDIT, label: 'Cost weight floor', description: 'Lowest value the daily adjustment can take the cost weight to.' },
  'Router.Bandit.KnnPrior': { group: BANDIT, label: 'Learn from similar tasks', description: "Adds to each worker's estimate its results on past tasks with a similar request." },
  'Router.Bandit.KnnK': { group: BANDIT, label: 'How many similar tasks', description: 'How many of the most similar past runs of each worker are counted.' },
  'Router.Bandit.KnnMaxWeight': { group: BANDIT, label: 'Maximum weight of similar tasks', description: "Cap, in number of runs, on how much similar tasks weigh in a worker's estimate." },
  'Router.Bandit.KnnMinSimilarity': { group: BANDIT, label: 'Minimum similarity', description: 'A past task is only counted if it is at least as similar as this value.' },

  // Context
  'ContextRouting.Enabled': { group: CONTEXT, label: 'Filter workers by context size', description: 'Leaves out workers whose context window cannot hold the task.' },
  'ContextRouting.CharsPerToken': { group: CONTEXT, label: 'Characters per token', description: 'Average characters per token used to estimate the task size.' },
  'ContextRouting.SafetyFactor': { group: CONTEXT, label: 'Safety margin', description: "Factor multiplied over the estimated size before comparing it with the worker's window." },
  'ContextRouting.ReserveTokens': { group: CONTEXT, label: 'Reserved tokens', description: "Tokens set aside in the worker's window beyond the estimated task size." },
  'ContextRouting.PromptOverheadChars': { group: CONTEXT, label: 'Prompt overhead', description: 'Characters added to the estimate for the instructions that go along with the request.' },

  // Duels
  'Duel.Enabled': { group: DUELS, label: 'Enable duels between workers', description: 'In a Duel, different workers do the same job and the result is used to compare which is better.' },
  'Duel.Rate': { group: DUELS, label: 'Fraction of jobs that become duels', description: 'Share of eligible jobs randomly drawn to become a duel.' },
  'Duel.MinDuels': { group: DUELS, label: 'Duels before using the scoreboard', description: 'The scoreboard only influences the Bandit after at least this many duels are recorded.' },
  'Duel.PriorStrength': { group: DUELS, label: 'Scoreboard weight in the Bandit', description: "How many runs the duel scoreboard is worth in each worker's estimate; 0 means it is not used." },
  'Duel.Smoothing': { group: DUELS, label: 'Scoreboard smoothing', description: 'Virtual matches, half of them won, added to each worker so the scoreboard does not go to extremes.' },
};
