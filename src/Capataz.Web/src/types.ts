// Shapes returned by the Capataz server (camelCase JSON). Only the fields the UI reads are listed.

export type JobStatus = 'planning' | 'planned' | 'running' | 'completed' | 'failed' | 'cancelled';
export type SubtaskStatus = 'pending' | 'queued' | 'running' | 'verifying' | 'succeeded' | 'failed' | 'skipped' | 'cancelled';

// Composer choices: "auto" sends nothing and the server decides.
export type ModeChoice = 'auto' | 'read' | 'change';
export type PlanChoice = 'auto' | 'plan' | 'direct';
export type WorkerChoice = 'auto' | 'dsh' | 'codex' | 'claude';

/** How the server routed a prompt. */
export interface RouteDecision {
  question: boolean;
  worker: string;
  model?: string | null;
  effort?: string | null;
  plan: boolean;
  reason: string;
  source: 'haiku' | 'rules';
}

export interface JobSummary {
  id: string;
  status: JobStatus;
  repoPath: string;
  prompt: string;
  estimatedCostUsd: number;
  durationMs: number;
  createdAt: string;
  isTerminal: boolean;
  reason?: string | null;
  failureKind?: string | null;
  skipPlan?: boolean;
  unverified?: boolean;
  escalatedTo?: string | null;
  continuesFrom?: string | null;
  integrationBranch?: string | null;
  question?: boolean;
  warning?: string | null;
  decision?: RouteDecision | null;
  noChanges?: boolean;
}

export interface TokenUsage {
  inputTokens: number;
  outputTokens: number;
  totalTokens: number;
}

export interface SubtaskState {
  id: string;
  title: string;
  worker: string;
  dependsOn: string[];
  status: SubtaskStatus;
  durationMs?: number | null;
  tokens?: TokenUsage | null;
  costUsd?: number | null;
  reason?: string | null;
  files: string[];
  warning?: string | null;
}

export interface PlanSubtask {
  id: string;
  title: string;
  worker: string;
}

export interface JobState extends JobSummary {
  answer?: string | null;
  testCommand?: string | null;
  buildCommand?: string | null;
  plan?: { subtasks: PlanSubtask[]; summary?: string | null; atomic?: boolean } | null;
  planAttempts: { model?: string | null }[];
  subtasks: SubtaskState[];
  tokens: TokenUsage;
  costByRole: { lead: number; workers: number; escalation: number; repair: number };
  completedSubtasks: string[];
  lastTestOutput: string[];
  lastEventId: number;
}

export interface ProjectInfo {
  path: string;
  name: string;
  isRepo: boolean;
  testCommand?: string | null;
  buildCommand?: string | null;
}

export interface FolderMemory {
  last?: string | null;
  recent: string[];
}

export interface BudgetStatus {
  moneySpentUsd: number;
  moneyLimitUsd?: number | null;
  subscriptionEquivalentUsd: number;
  claudeCallsToday: number;
  moneyBlocked: boolean;
  claudeBlocked: boolean;
}

/** A subscription limit window; `/claude/usage` and `/codex/usage` share this shape. */
export interface ClaudeUsageWindow {
  /** Claude: session or week. Codex: primary or secondary, with the window length in `resetsText`. */
  kind: 'session' | 'week' | 'primary' | 'secondary';
  scope?: string | null;
  usedPercent: number;
  resetsAt?: string | null;
  resetsText?: string | null;
}

export interface ClaudeUsageStatus {
  windows: ClaudeUsageWindow[];
  fetchedAt: string;
  error?: string | null;
}

export interface HealthInfo {
  status: string;
  workingSetBytes: number;
}

export interface MergeResponse {
  status: string;
  branch?: string | null;
  commit?: string | null;
  message?: string | null;
}

/** A durable job event as received over SSE. */
export interface JobEvent {
  id: number;
  type: string;
  at: string;
  subtaskId: string | null;
  payload: Record<string, any>;
}

/** What a worker is doing right now (`worker.activity`, live only). */
export interface WorkerActivity {
  step?: number | null;
  tool: string;
  target?: string | null;
  scope?: string | null;
  description?: string | null;
}

/** One line of the live log: a durable event or a line of live worker output. */
export interface LogLine {
  key: string;
  at: string;
  subtaskId: string | null;
  tag: string;
  tone: Tone;
  text: string;
}

export type Tone = 'ok' | 'run' | 'bad' | 'warn' | 'info' | 'muted';

export interface Thread {
  rootId: string;
  jobs: JobSummary[];
  last: JobSummary;
}

export interface DiffFile {
  name: string;
  add: number;
  del: number;
  lines: { k: 'hunk' | 'add' | 'del' | 'ctx'; t: string }[];
}
