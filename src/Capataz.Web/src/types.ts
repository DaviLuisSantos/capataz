// Shapes returned by the Capataz server (camelCase JSON). Only the fields the UI reads are listed.

export type JobStatus = 'preparing' | 'planning' | 'planned' | 'running' | 'completed' | 'failed' | 'cancelled';
export type SubtaskStatus = 'pending' | 'queued' | 'running' | 'verifying' | 'succeeded' | 'failed' | 'skipped' | 'cancelled';

// Composer choices: "auto" sends nothing and the server decides.
export type ModeChoice = 'auto' | 'read' | 'change';
export type PlanChoice = 'auto' | 'plan-only' | 'plan' | 'direct';
export type WorkerChoice = string;
export type LayoutMode = 'single' | 'split' | 'spotlight' | 'grid';

/** Extra options of a request (composer pills). Only what is set goes in the body. */
export interface RequestOptions {
  /** Contestants of a race between model families (2 or 3); 0 or absent = no race. */
  race?: number;
  /** Ask for a test that reproduces the bug before the fix. */
  reproTest?: boolean;
  model?: string;
  effort?: string;
  /**
   * @deprecated The web no longer sends it: the folder of the session decides (no folder is a chat, see `sessionFolder`).
   * Kept so saved options still parse.
   */
  chat?: boolean;
  /** MCP servers for this request: absent inherits the workspace's, an empty array disables MCPs for the turn. */
  mcpServers?: string[];
  /** Named team profile for a planned team run. */
  profile?: string;
  approval?: 'automatic' | 'staged';
  /** Allow Claude WebSearch for this chat/question turn (never sent on file-change turns). */
  webSearch?: boolean;
}

export interface WorkerInfo {
  name: string;
  description: string;
  billing: 'money' | 'subscription';
  costRank: number;
  direct: boolean;
  needsPlan: boolean;
  answersInPlace: boolean;
  healthy?: boolean;
  circuitOpenUntil?: string | null;
  /** First line of why the worker is not healthy. */
  unhealthyReason?: string | null;
}

/** A worker left out of an automatic choice, and why. */
export interface ExcludedWorker {
  worker: string;
  reason: string;
  usedPercent?: number | null;
  resetsAt?: string | null;
}

/** How the server routed a prompt. */
export interface RouteDecision {
  question: boolean;
  worker: string;
  model?: string | null;
  effort?: string | null;
  plan: boolean;
  reason: string;
  source: string;
  autoWorkers?: boolean;
  exit?: string;
  usage?: { costUsd?: number | null; durationMs?: number; model?: string | null; provider?: string | null } | null;
  excluded?: ExcludedWorker[] | null;
}

export interface RouteResolution {
  role: string;
  plannedWorker: string;
  plannedModel?: string | null;
  plannedEffort?: string | null;
  worker: string;
  model?: string | null;
  effort?: string | null;
  reason: string;
  diverged?: boolean;
}

export interface JobRoute {
  target: string;
  route: RouteResolution;
}

export interface AdvisorSuggestion {
  exit: string;
  worker: string;
  effort?: string | null;
  rule: string;
  confidence?: string;
}

/** The checkout is behind its upstream branch. */
export interface RemoteBehind {
  upstream: string;
  remoteCommit: string;
}

export interface JobSummary {
  teamProfile?: string | null;
  merged?: boolean;
  id: string;
  status: JobStatus;
  repoPath: string;
  prompt: string;
  estimatedCostUsd: number;
  durationMs: number;
  createdAt: string;
  isTerminal: boolean;
  deferred?: boolean;
  /** Why it waits: busy, no_idle_quota or project_paused; absent while it waits for other jobs. */
  deferredReason?: string | null;
  /** The jobs it waits for before it starts, and what each must reach; absent once the wait ended. */
  waitsFor?: { jobs: string[]; until: string } | null;
  /** A run of a comparison (`capataz paired`): true in the job list, which run in the job itself. */
  paired?: boolean | { set: string; task: string; arm: string } | null;
  /** Cancelled by a pause: it goes on with resume. */
  paused?: boolean;
  reason?: string | null;
  failureKind?: string | null;
  skipPlan?: boolean;
  unverified?: boolean;
  escalatedTo?: string | null;
  continuesFrom?: string | null;
  /** The first request this one is another version of. */
  versionOf?: string | null;
  integrationBranch?: string | null;
  question?: boolean;
  chat?: boolean;
  warning?: string | null;
  decision?: RouteDecision | null;
  noChanges?: boolean;
  /** What the workers said is left to do; absent when all of it was done. */
  partial?: string | null;
  /** Subtasks that failed and stayed out of a delivery that ended all the same. */
  missing?: string[];
  swarm?: { split: boolean; reason: string; speedup: number; workers: number } | null;
  /** The earlier conversation did not fit and was cut. */
  contextCut?: boolean;
  /** The checkout was behind its upstream when the job was created. */
  behind?: RemoteBehind | null;
  /** The job.discarded event was recorded: the branches were deleted. */
  discarded?: boolean;
  /** An MCP action waits for the user. */
  waitingApproval?: boolean;
  /** A question of a worker waits for an answer. */
  waitingInput?: boolean;
}

/** A question of a running worker that waits for an answer. */
export interface WorkerQuestionAsked {
  questionId: string;
  subtaskId: string;
  question: string;
  options?: string[] | null;
  expiresAt?: string | null;
}

/** An MCP action that waits for the user; `input` is the whole input, as indented JSON. */
export interface ApprovalRequested {
  approvalId: string;
  server: string;
  tool: string;
  input: string;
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
  partial?: string | null;
  waiting?: { worker: string; reason: string; until?: string | null } | null;
  /** The running worker has written nothing since this instant; absent while it writes. */
  silentSince?: string | null;
  continuesFrom?: string | null;
  /** Why the plan gained this subtask while the job ran, and after which one; absent for the first plan. */
  addedBy?: string | null;
  addedFor?: string | null;
  /** Its work was already merged with the others'. */
  integrated?: boolean;
  /** Why the last thing it asked for was refused. */
  blocked?: string | null;
}

export interface PlanSubtask {
  id: string;
  title: string;
  worker: string;
  description?: string;
  files?: string[];
  dependsOn?: string[];
  acceptance?: string;
  verifyAlone?: boolean;
  decisions?: string[] | null;
  contextFiles?: string[] | null;
  filesGuessed?: boolean;
  model?: string | null;
  effort?: string | null;
  rolePrompt?: string | null;
  assignee?: string | null;
  kind?: string | null;
  objective?: string | null;
  inScope?: string[] | null;
  verify?: string | null;
}

export interface Plan {
  subtasks: PlanSubtask[];
  summary?: string | null;
  atomic?: boolean;
}

export interface CriticFinding {
  severity: 'blocking' | 'warning' | 'note' | string;
  file: string;
  message: string;
  timeSeconds?: number | null;
  scene?: string | null;
}

/** One finding of a check; the box, when there is one, is in pixels of the composition. */
export interface CheckFinding {
  severity: 'blocking' | 'warning' | 'note' | string;
  rule: string;
  message: string;
  file?: string | null;
  selector?: string | null;
  timeSeconds?: number | null;
  x?: number | null;
  y?: number | null;
  width?: number | null;
  height?: number | null;
}

export interface CheckFinished {
  stage: string;
  passed: boolean;
  exitCode: number;
  timedOut: boolean;
  elapsedMs: number;
  findings: CheckFinding[];
  outputTail: string[];
  artifacts?: string[] | null;
}

/** The visual review of the frames; `review` is null when it did not happen. */
export interface VisualFinished {
  review?: CriticReview | null;
  skipped?: string | null;
  unverified?: boolean;
  /** Artifact id of the contact sheet. */
  sheet?: string | null;
}

/** The review of the text of a delivery; `review` is null when it did not happen. */
export interface TextFinished {
  review?: CriticReview | null;
  skipped?: string | null;
  unverified: boolean;
  commit: string;
  /** What the critic read only in part, for its size: the request, BRIEF.md or files. */
  cut?: string[] | null;
  /** It approved without reading enough: prose was cut or a file could not be read. */
  partial?: boolean;
  /** Files left outside the place of the outputs, which the merge would bring too. */
  misplaced?: string[] | null;
}

export interface CriticReview {
  approved: boolean;
  summary: string;
  findings: CriticFinding[];
  provider: string;
  durationMs: number;
  tokens?: TokenUsage | null;
  costUsd?: number | null;
}

export interface RaceEntry {
  subtaskId: string;
  worker: string;
  branch: string;
  status: string;
  detail?: string | null;
  review?: CriticReview | null;
  outputTail?: string[] | null;
}

export interface RaceFinished {
  winner?: string | null;
  reason: string;
  entries: RaceEntry[];
  discardedBranches: string[];
}

export interface ReproChecked {
  outcome: string;
  testFiles: string[];
  syntheticCommit?: string | null;
  outputTail: string[];
  message: string;
}

export interface ContractPrepared {
  durationSeconds: number;
  scenes: number;
  commit: string;
  /** Only when the duration asked for differs from the one made. */
  requestedSeconds?: number | null;
}

export interface TestStrengthChecked {
  /** strong, weak, skipped or error. */
  outcome: string;
  tried: number;
  caught: number;
  /** "file:line: original -> swapped" of each break that no test caught. */
  survivors: string[];
  message: string;
  elapsedMs?: number | null;
}

/** The last base sync that finished. */
export interface JobSynced {
  baseRef: string;
  baseCommit: string;
  integrationCommit: string;
  repaired: boolean;
  verified: boolean;
  reason?: string | null;
}

/** One run of a scout: of a subtask, or of an explorer before the plan (`explorer`, `explorer-2`...). */
export interface ScoutFinished {
  subtaskId: string;
  worker: string;
  ok: boolean;
  files: number;
  costUsd: number;
  durationMs: number;
  reason?: string | null;
}

/** A provider that received content of the job. */
export interface DataSent {
  provider: string;
  model?: string | null;
}

export interface JobState extends JobSummary {
  verdicts?: Record<string, { verdict: string; summary: string }>;
  merged?: boolean;
  scouts?: ScoutFinished[];
  autoMerge?: AutoMergeResult | null;
  answer?: string | null;
  answerSessionId?: string | null;
  answerResumedFrom?: string | null;
  testCommand?: string | null;
  buildCommand?: string | null;
  plan?: Plan | null;
  planAttempts: { model?: string | null; provider?: string | null }[];
  subtasks: SubtaskState[];
  tokens: TokenUsage;
  costByRole: { lead: number; workers: number; escalation: number; repair: number; review?: number };
  completedSubtasks: string[];
  lastTestOutput: string[];
  lastEventId: number;
  review?: boolean;
  /** The request turned the critic off, whatever the configuration. */
  reviewOff?: boolean;
  reviewResult?: CriticReview | null;
  /** Why the critic did not review (it did not run or failed); absent when it reviewed. */
  reviewSkipped?: string | null;
  /** The last run of each check stage. */
  checks?: CheckFinished[];
  visual?: VisualFinished | null;
  /** Only in a job that delivers text. */
  textReview?: TextFinished | null;
  /** The request of a video speaks of a voice and the job made none. */
  voiceNotMade?: boolean;
  /** What the job delivers: code, motion, document or general. */
  kind?: string;
  /** A base sync started and has not finished. */
  syncing?: boolean;
  lastSync?: JobSynced | null;
  race?: RaceFinished | null;
  raceSize?: number | null;
  repro?: ReproChecked | null;
  reproTest?: boolean;
  contract?: ContractPrepared | null;
  testStrength?: TestStrengthChecked | null;
  routes?: JobRoute[];
  /** Who received content of the job, in order; jobs of before it was recorded have none. */
  sentTo?: DataSent[];
  advice?: AdvisorSuggestion | null;
  pendingApprovals?: ApprovalRequested[];
  pendingQuestions?: WorkerQuestionAsked[];
  /** Blocking findings of the review that nobody fixed in a job that completed. */
  unresolvedBlocking?: number;
  integrationWarning?: string | null;
  /** What the failure said beyond its reason. */
  failureDetail?: string | null;
  /** The planning waits for the quota of a lead. */
  waiting?: { lead: string; reason: string; until?: string | null } | null;
  /** The last pull request opened or updated for this job. */
  pullRequest?: JobPullRequest | null;
}

/** Payload of `job.pause.requested`. */
export interface JobPauseRequested {
  source: string;
}

/** Payload of `job.pr`; `action` is opened or updated. */
export interface JobPullRequest {
  number: number;
  url: string;
  branch: string;
  commit?: string | null;
  action: string;
  source: string;
}

/** Payload of `job.pr.round`; `cause` is ci or review. */
export interface JobPrRound {
  number: number;
  round: number;
  cause: string;
  keys: string[];
  jobId?: string | null;
}

/** Payload of `hook.finished`. */
export interface HookFinished {
  hook: string;
  command: string;
  exitCode: number;
  timedOut: boolean;
  durationMs: number;
  outputTail: string[];
}

/** The answer of POST /jobs/{id}/pr. */
export interface PullRequestResponse {
  status: string;
  number?: number | null;
  url?: string | null;
  branch?: string | null;
  message?: string | null;
}

/** The answer of POST /jobs/{id}/pause: paused, requested, notFound or notRunning. */
export interface PauseResponse {
  status: string;
}

export interface ProjectGroup {
  name: string;
  projects: string[];
}

/** Body of POST /jobs: its fields vary with the message; only the ones listed here are typed. */
export interface JobBody extends Record<string, unknown> {
  /** The folder is not a git repository and the user chose to use it anyway. */
  adoptFolder?: boolean;
  /** Allow Claude WebSearch for this chat/question turn. */
  webSearch?: boolean;
}

export interface ProjectInfo {
  path: string;
  name: string;
  isRepo: boolean;
  testCommand?: string | null;
  buildCommand?: string | null;
  autoMerge?: boolean;
  /** Why a folder without git cannot be used; absent when it can. */
  refusal?: string | null;
  /** The kind of delivery its `.capataz.json` asks for. */
  kind?: string | null;
}

export interface FolderMemory {
  last?: string | null;
  recent: string[];
}

export interface ProviderSpend {
  provider: string;
  spentUsd: number;
  calls: number;
}

export interface BudgetStatus {
  moneySpentUsd: number;
  moneyLimitUsd?: number | null;
  subscriptionEquivalentUsd: number;
  claudeCallsToday: number;
  month?: string;
  claudeCallsPerDay?: number | null;
  claudeCallsThisWeek?: number;
  claudeCallsPerWeek?: number | null;
  moneyBlocked: boolean;
  claudeBlocked: boolean;
  moneyByProvider?: ProviderSpend[] | null;
}

/** A subscription limit window; `/claude/usage` and `/codex/usage` share this shape. */
export interface ClaudeUsageWindow {
  /** Claude: session or week. Codex: primary or secondary, with the window length in `resetsText`. Money: the monthly budget of the pay-per-use worker (`resetsText` says spent of limit). */
  kind: 'session' | 'week' | 'primary' | 'secondary' | 'money';
  scope?: string | null;
  usedPercent: number;
  resetsAt?: string | null;
  resetsText?: string | null;
}

export interface ClaudeUsageStatus {
  windows: ClaudeUsageWindow[];
  fetchedAt: string;
  error?: string | null;
  loginRequired?: boolean;
}

export interface UsageWindow {
  label: string;
  usedPercent: number;
  resetsAt?: string | null;
  detail?: string | null;
  /** May be drawn as an arc. */
  ring: boolean;
  /** Average usage at this point of past windows; absent or null without enough history. */
  normalPercent?: number | null;
}

export interface UsageAmount {
  label: string;
  amount: number;
  /** ISO code, or '' for a plain number. */
  currency: string;
  calls?: number | null;
}

/** One entry of `GET /usage`. */
export interface UsageEntry {
  id: string;
  name: string;
  short: string;
  mark: 'claude' | 'codex' | 'gemini' | 'thirdparty' | 'openrouter' | 'opencode' | 'deepseek' | 'money' | 'letter';
  /** `#rrggbb`, only for custom meters. */
  color?: string | null;
  kind: 'subscription' | 'free' | 'api' | 'money' | 'custom';
  active: boolean;
  checking: boolean;
  blocked: boolean;
  windows: UsageWindow[];
  balance?: UsageAmount | null;
  breakdown: UsageAmount[];
  workers: string[];
  fetchedAt?: string | null;
  error?: string | null;
  note?: string | null;
  statsOnly: boolean;
  /** Command that logs in again; absent or null when no login is needed. */
  loginCommand?: string | null;
}

export interface Totals {
  inputTokens: number;
  outputTokens: number;
  cost: { moneyUsd: number; subscriptionEquivalentUsd: number };
  durationMs: number;
  calls: number;
  cachedInputTokens?: number;
  cacheWriteInputTokens?: number;
  callsWithoutUsage?: number;
}

export interface ProviderStats {
  provider: string;
  paid: boolean;
  totals: Totals;
}

export interface ActivityStats {
  activity: string;
  jobs: number;
  totals: Totals;
  averageLatencyMs: number;
  byModel: { model: string; totals: Totals }[];
}

/** `/stats` */
export interface StatsReport {
  from: string;
  to: string;
  jobs: number;
  approved: number;
  /** 0 to 1. */
  approvalRate: number;
  total: Totals;
  byRole: { lead: Totals; workers: Totals; escalation: Totals };
  byWorker: { worker: string; paid: boolean; totals: Totals }[];
  byProvider?: ProviderStats[] | null;
  /** `date` is yyyy-MM-dd (UTC). */
  byDay: { date: string; totals: Totals; jobs: number }[];
  lead?: {
    plans: number;
    turns: number;
    cacheReadTokens: number;
    cacheWriteTokens: number;
    plansByModel: Record<string, number>;
    codexPlans: number;
  } | null;
  routes?: { calls: number; diverged: number; byReason: Record<string, number> } | null;
  byOutcome?: { outcome: string; jobs: number; totals: Totals }[];
  byActivity?: ActivityStats[] | null;
}

export interface Installation { id: string; name: string; version: string }

/** `/fleet` */
export interface FleetStatus {
  installation: Installation;
  receiving: boolean;
  /** The others, whose data this server has. */
  installations: (Installation & { firstSeenAt: string; lastSeenAt: string; events: number })[];
  /** Absent when this installation sends nothing. */
  sending?: { hub: string; lastSuccessAt?: string | null; error?: string | null } | null;
}

/** `/stats/advisor` */
export interface AdvisorReport {
  decisions: number;
  agreed: number;
  /** 0 to 1. */
  rate: number;
  claudeOverCheap: number;
  readyToEnable: boolean;
  byRule: { rule: string; decisions: number; agreed: number }[];
  divergences: { jobId: string; at: string; suggested: string; chosen: string; rule: string }[];
}

export interface WorkerMemoryInfo {
  name: string;
  pid: number;
  bytes: number;
}

/** GET /admin/update/available. */
export interface UpdateAvailability {
  current: string;
  latest: string | null;
  channel: string;
  available: boolean;
  checkedAt: string | null;
}

export interface HealthInfo {
  status: string;
  workingSetBytes: number;
  workersBytes?: number;
  totalBytes?: number;
  systemTotalBytes?: number | null;
  systemAvailableBytes?: number | null;
  workers?: WorkerMemoryInfo[] | null;
  /** Jobs the server is running now, whoever created them. */
  runningJobs?: number;
}

export interface AutoMergeResult {
  status: string;
  branch: string;
  commit?: string | null;
  message?: string | null;
}

export interface MergeResponse {
  status: string;
  branch?: string | null;
  commit?: string | null;
  message?: string | null;
}

/** The answer of POST /jobs/{id}/sync-base: the sync runs in the background (status "started"). */
export interface JobBaseSyncResult {
  status: string;
  baseCommit?: string | null;
  integrationCommit?: string | null;
  repaired: boolean;
  reason?: string | null;
}

/** A durable job event as received over SSE. */
export type MemoryKind = 'fact' | 'decision' | 'pitfall';
export type MemoryStatus = 'candidate' | 'active' | 'superseded' | 'rejected';

/** One lesson about a repository, as `GET /memory` returns it. */
export interface MemoryItem {
  id: number;
  repoKey: string;
  polarity: string;
  text: string;
  files: string[];
  sourceJobId: string;
  createdAt: string;
  expiresAt: string;
  workspaceId?: string | null;
  kind: MemoryKind;
  reason?: string | null;
  citations?: { path: string; symbol?: string | null }[] | null;
  status: MemoryStatus;
  supersededBy?: number | null;
  origin?: string | null;
  helpful: number;
  harmful: number;
  lastConfirmedAt?: string | null;
}

/** One item of a `memory.injected` event. */
export interface MemoryInjectedItem {
  id: string;
  source: string;
  score: number;
  why: string;
  warning?: string | null;
}

export interface JobEvent {
  id: number;
  type: string;
  at: string;
  subtaskId: string | null;
  payload: Record<string, any>;
}

/** A piece of the answer of a question as it is written (`answer.delta`, live only). `reset` discards the draft. */
export interface AnswerDelta {
  text: string;
  reset?: boolean;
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
export type AttentionKind = 'running' | 'needs_attention' | 'ready_merge' | 'idle';

export interface Thread {
  rootId: string;
  jobs: JobSummary[];
  last: JobSummary;
  /** The request each one continues, for the ones that continue some. */
  parents?: Record<string, string>;
}

export interface DiffLine {
  k: 'hunk' | 'add' | 'del' | 'ctx';
  t: string;
  oldNum?: number | null;
  newNum?: number | null;
}

export interface DiffFile {
  name: string;
  add: number;
  del: number;
  lines: DiffLine[];
}


export interface FolderEntry { name: string; path: string; isRepo: boolean }
export interface FolderListing { path?: string | null; parent?: string | null; isRepo: boolean; entries: FolderEntry[] }

// ---------------------------------------------------------------- settings (GET /config and friends)
export type ConfigFieldType = 'bool' | 'int' | 'number' | 'string' | 'list' | 'map' | 'object';
export type ConfigOrigin = 'default' | 'base' | 'detected' | 'machine' | 'env' | 'cli';

/** One setting with the value of every layer. Secret values are never sent: API-key fields carry only the variable name. */
export interface ConfigField {
  path: string;
  type: ConfigFieldType;
  description?: string | null;
  choices?: string[] | null;
  default?: unknown;
  base?: unknown;
  detected?: unknown;
  machine?: unknown;
  effective?: unknown;
  origin: ConfigOrigin;
  nullable?: boolean;
  secret?: boolean;
}

export interface ConfigView {
  fields: ConfigField[];
  basePath?: string | null;
  baseOrigin: string;
  baseError?: string | null;
  baseDirty: boolean;
  pendingRestart: boolean;
  /** Only after a write to the base: `git diff` of config/base.json. */
  diff?: string | null;
  dataDirectory?: string | null;
  machinePath?: string | null;
}

/** Body of PUT /config/machine and PUT /config/base: dotted paths. */
export interface ConfigPatch {
  set: Record<string, unknown>;
  remove: string[];
}

export interface MachineCapabilities {
  ollamaUp: boolean;
  openCodeFound: boolean;
  openRouterKey: boolean;
  agyPath?: string | null;
  dshPath?: string | null;
  claudeFound?: boolean;
  codexFound?: boolean;
  geminiKey?: boolean;
  notes: Record<string, string>;
}

export interface ApplyResult {
  status: 'restarting' | 'waiting' | 'launch_failed' | string;
  runningJobs: number;
}

// ---------------------------------------------------------------- Workspaces (Projetos)

export type MemoryMode = 'inherit' | 'project_only';
export type InstructionsMode = 'manual' | 'suggest' | 'auto';
export type ContextKind = 'repo_path' | 'note' | 'file';

export type WorkspaceMode = 'code' | 'chat';

export interface McpServerCatalogItem {
  name: string;
  type: string;
  url?: string | null;
  command?: string | null;
}

/** A ready-made request offered on the empty screen of a project. */
export interface WorkspaceStarterPrompt {
  title: string;
  prompt: string;
}

export interface Workspace {
  id: string;
  name: string;
  description?: string | null;
  icon?: string | null;
  color?: string | null;
  repoPath?: string | null;
  defaultBaseRef?: string | null;
  instructions?: string | null;
  memoryMode: MemoryMode;
  defaultWorker?: string | null;
  defaultModel?: string | null;
  testCommand?: string | null;
  buildCommand?: string | null;
  autoMerge?: boolean | null;
  archivedAt?: string | null;
  createdAt: string;
  updatedAt: string;
  instructionsMode?: InstructionsMode | string | null;
  pendingInstructions?: string | null;
  pendingInstructionsReason?: string | null;
  pendingInstructionsAt?: string | null;
  previousInstructions?: string | null;
  instructionsUpdatedAt?: string | null;
  jobsSinceInstructionsUpdate?: number | null;
  defaultMode?: WorkspaceMode;
  mcpServers?: string[] | null;
  starterPrompts?: WorkspaceStarterPrompt[] | null;
  pause?: WorkspacePause | null;
}

/** A paused project starts no job; `until` takes it back by itself. */
export interface WorkspacePause {
  at: string;
  reason?: string | null;
  until?: string | null;
}

export interface WorkspaceSummary {
  workspace: Workspace;
  activeThreads: number;
  contextItemCount: number;
}

export interface WorkspaceContextItem {
  id: string;
  workspaceId: string;
  kind: ContextKind;
  label: string;
  value: string;
  pinned: boolean;
  sortOrder: number;
  createdAt: string;
}

export interface WorkspaceDetail {
  workspace: Workspace;
  contextItems: WorkspaceContextItem[];
}

/** Status of one context item inside the budget: sizes and what was cut or left out. */
export interface WorkspaceContextItemBudget {
  itemId: string;
  label: string;
  kind: ContextKind;
  pinned: boolean;
  includedChars: number;
  originalChars: number;
  truncated: boolean;
  overflow: boolean;
  missing: boolean;
}

/** The context budget of a workspace (GET /workspaces/{id}/context-budget); no raw content. */
export interface WorkspaceContextBudget {
  totalChars: number;
  budgetChars: number;
  instructionsChars: number;
  instructionsTruncated: boolean;
  items: WorkspaceContextItemBudget[];
}

/** Body of PATCH /workspaces/{id}/context/{itemId}: only what is set is changed. */
export interface WorkspaceContextItemPatch {
  label?: string | null;
  value?: string | null;
  pinned?: boolean | null;
  sortOrder?: number | null;
}

/** Text of a stored context file or note (GET /workspaces/{id}/files/{itemId}). */
export interface WorkspaceFilePreview {
  id: string;
  label: string;
  content: string;
}

export interface WorkspaceUpsert {
  name: string;
  description?: string | null;
  icon?: string | null;
  color?: string | null;
  repoPath?: string | null;
  defaultBaseRef?: string | null;
  instructions?: string | null;
  memoryMode?: string | null;
  defaultWorker?: string | null;
  defaultModel?: string | null;
  testCommand?: string | null;
  buildCommand?: string | null;
  autoMerge?: boolean | null;
  archived?: boolean | null;
  instructionsMode?: InstructionsMode | string | null;
  defaultMode?: WorkspaceMode | null;
  mcpServers?: string[] | null;
  /** Absent or null keeps what is stored; an empty list clears it. */
  starterPrompts?: WorkspaceStarterPrompt[] | null;
}

export interface InstructionsRefreshResult {
  updated: boolean;
  applied: boolean;
  instructions?: string | null;
  reason?: string | null;
  provider?: string | null;
  workspace: WorkspaceDetail;
}

export interface WorkspaceContextItemCreate {
  kind: ContextKind;
  label: string;
  value: string;
  pinned?: boolean;
  sortOrder?: number | null;
}

export interface ThreadMetadata {
  rootJobId: string;
  workspaceId?: string | null;
  title?: string | null;
  pinned: boolean;
  archived: boolean;
  movedFromWorkspaceId?: string | null;
  summaryCheckpoint?: string | null;
  createdAt: string;
  updatedAt: string;
}

export interface ThreadMetadataPatch {
  workspaceId?: string | null;
  clearWorkspace?: boolean;
  title?: string | null;
  clearTitle?: boolean;
  pinned?: boolean | null;
  archived?: boolean | null;
  summaryCheckpoint?: string | null;
}

export interface ThreadSplitSeed {
  sourceRootJobId: string;
  workspaceId?: string | null;
  repoPath?: string | null;
  suggestedBaseRef?: string | null;
  summaryCheckpoint: string;
  contextCut: boolean;
}

export interface JobSummary {
  merged?: boolean;
  id: string;
  status: JobStatus;
  repoPath: string;
  prompt: string;
  estimatedCostUsd: number;
  durationMs: number;
  createdAt: string;
  isTerminal: boolean;
  deferred?: boolean;
  reason?: string | null;
  failureKind?: string | null;
  skipPlan?: boolean;
  unverified?: boolean;
  escalatedTo?: string | null;
  continuesFrom?: string | null;
  /** The first request this one is another version of. */
  versionOf?: string | null;
  integrationBranch?: string | null;
  question?: boolean;
  chat?: boolean;
  warning?: string | null;
  decision?: RouteDecision | null;
  noChanges?: boolean;
  partial?: string | null;
  contextCut?: boolean;
  behind?: RemoteBehind | null;
  discarded?: boolean;
  workspaceId?: string | null;
}

export type ToolCallKind = 'read' | 'search' | 'edit' | 'command' | 'web' | 'other';
export type ToolCallState = 'running' | 'ok' | 'error' | 'unknown';
export type ToolCallSource = 'worker' | 'repair' | 'lead' | 'answer';

/** One action of a worker (`tool.call` over SSE, `GET /jobs/{id}/activity` over HTTP). `unknown` = ended without a reported result. */
export interface ToolCall {
  id: string;
  seq: number;
  taskId: string;
  subtaskId?: string | null;
  source: ToolCallSource;
  worker?: string | null;
  kind: ToolCallKind;
  tool: string;
  target?: string | null;
  scope?: string | null;
  description?: string | null;
  state: ToolCallState;
  at: string;
  endedAt?: string | null;
  durationMs?: number | null;
  exitCode?: number | null;
  error?: string | null;
}

/** A token with a name, or a browser session opened with a token (`parent`, its id). */
export interface RemoteGrant {
  id: string;
  kind: 'token' | 'session';
  name?: string | null;
  parent?: string | null;
  address?: string | null;
  createdAt: string;
  expiresAt: string;
}

export interface RemoteAction {
  at: string;
  action: string;
  target?: string | null;
  origin: string;
  token?: string | null;
  result: string;
}

/** GET /remote/access */
export interface RemoteAccessView {
  enabled: boolean;
  mainToken?: string | null;
  grants: RemoteGrant[];
  actions: RemoteAction[];
}
