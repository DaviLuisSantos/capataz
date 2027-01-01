import { batch, computed, effect, signal } from '@preact/signals';
import { applySettingsHash, isSettingsHash, openAdvanced, savedMode, settingsMode } from './settings/route';
import type { SettingsCategoryId } from './settings/types';
import { brandSvg } from './brand';
import { appearanceVars, iconColors, readAppearance } from './theme';
import type { Appearance } from './theme';
import { api, ApiError, getJson, isLostAnswer, postJson, sendJson } from './api';
import { tryLocalGit } from './localGit';
import {
  applyPending, clearLive, emptyPending, isCheckEvent, isPendingEmpty, jobKey, mergeCalls, mergeEvents, mergeMarks, parseDetail,
  parseView, startsRun,
} from './activity';
import { openPanel, panels } from './panel';
import { artifacts, kindBody, loadArtifacts, type Kind } from './panel/previewState';
import type { ActivityDetail, ActivityView, HistoryState, Pending } from './activity';
import { SYNC_UP_TO_DATE, attentionOf, buildThreads, describeEvent, endsPause, summaryOf, threadView, type ThreadPoint } from './derive';
import { baseName, clip, norm, unique, stepLimited } from './fmt';
import { locale, t as tr } from './i18n';
import { fromTurnMode, turnBody, type TurnMode } from './modes';
import { usageEntry } from './serverText';
import { ATTACH_LIMIT, canAttach, withAttachments, type Attachment } from './messageDocs';
import {
  loadWorkspaces,
  loadThreadMeta,
  threadMetaMap,
  workspaceHubId,
  workspaces,
} from './workspaces';
import { announce, notify } from './notice';
import type {
  AnswerDelta, AttentionKind, BudgetStatus, FolderMemory, HealthInfo, UpdateAvailability, JobBaseSyncResult, JobEvent, JobState, JobSummary, LayoutMode, LogLine, MergeResponse, ProjectInfo, Thread, ModeChoice, PlanChoice, WorkerChoice, WorkerInfo,
  RemoteBehind, ProjectGroup, RequestOptions, ToolCall, UsageEntry, JobBody, Plan,
} from './types';

// ---------------------------------------------------------------- small persistence helpers
const lsGet = (k: string) => { try { return localStorage.getItem(k); } catch { return null; } };
const lsSet = (k: string, v: string) => { try { localStorage.setItem(k, v); } catch { /* private mode */ } };

export { announce };

// ---------------------------------------------------------------- active view
export const STATS_HASH = '#/estatisticas';
export const BOARD_HASH = '#/quadro';
/** The statistics or board screen is shown instead of the sessions. Read from the address at load, before anything rewrites it. */
export const statsOpen = signal(location.hash === STATS_HASH);
export const boardOpen = signal(location.hash === BOARD_HASH);
export const PROJECTS_HASH = '#/projetos';
/** The page with every project. */
export const projectsOpen = signal(location.hash === PROJECTS_HASH);
export const SETTINGS_HASH = '#/config';
/** Address of a session, by any of its requests. */
export const SESSION_HASH = /^#\/(?:fio|job)\/(.+)$/;
/** The settings screen is shown instead of the sessions. */
export const settingsOpen = signal(isSettingsHash(location.hash));
if (settingsOpen.value) applySettingsHash(location.hash);
export { workspaceHubId, WORKSPACE_HASH_PREFIX } from './workspaces';
export const paletteOpen = signal(false);
export const activeDiff = signal<{ key: string; id: string; file?: string; line?: number } | null>(null);

export function openDiff(key: string, id: string, file?: string, line?: number) {
  activeDiff.value = file ? { key, id, file, line } : { key, id };
}

export function closeDiff() {
  activeDiff.value = null;
}

// ---------------------------------------------------------------- appearance
/** Theme, fonts and density of this browser. `capataz.theme` (the old setting) is only read, to migrate. */
export const appearance = signal<Appearance>(readAppearance(lsGet('capataz.appearance'), lsGet('capataz.theme')));
export function setAppearance(patch: Partial<Appearance>) {
  appearance.value = readAppearance(JSON.stringify({ ...appearance.value, ...patch }), null);
}
const resolvedAppearance = computed(() => appearanceVars(appearance.value));
export const themeIsLight = computed(() => resolvedAppearance.value.light);
export function toggleLightDark() { setAppearance({ theme: appearance.value.theme === 'cal' ? 'prumo' : 'cal' }); }
/** The page favicon follows the icon colors; reuses the static <link> of index.html. */
function setFavicon(colors: { ground: string; figure: string }) {
  const head = document.head as HTMLHeadElement | undefined;
  if (typeof document.querySelector !== 'function' || !head) return;
  let link = document.querySelector<HTMLLinkElement>('link[rel="icon"]');
  if (!link) {
    link = document.createElement('link');
    link.rel = 'icon';
    link.type = 'image/svg+xml';
    head.appendChild(link);
  }
  link.href = 'data:image/svg+xml,' + encodeURIComponent(brandSvg('small', colors));
}
// Runs at import time, so the variables are on the root before the first paint.
effect(() => {
  const a = appearance.value;
  const { light, vars } = resolvedAppearance.value;
  lsSet('capataz.appearance', JSON.stringify(a));
  const icon = iconColors(a);
  if (typeof document !== 'undefined') {
    const root = document.documentElement;
    root.dataset.theme = a.theme;
    const style = root.style as CSSStyleDeclaration | undefined;
    if (typeof style?.setProperty === 'function') {
      for (const [name, value] of Object.entries(vars)) style.setProperty(name, value);
      style.setProperty('--icon-ground', icon.ground);
      style.setProperty('--icon-figure', icon.figure);
      style.colorScheme = light ? 'light' : 'dark';
    }
    setFavicon(icon);
  }
  // The desktop app paints its window frame to match; in a browser there is no `webview`.
  // An older Desktop only knows `value`, and its light theme is called `light`.
  if (typeof window !== 'undefined') window.chrome?.webview?.postMessage({
    type: 'theme', value: a.theme === 'cal' ? 'light' : a.theme,
    background: vars['--g1'], foreground: vars['--ink'], accent: vars['--run'], caption: vars['--g0'], dark: !light,
    iconGround: icon.ground, iconFigure: icon.figure,
  });
});

export function openProjects() {
  batch(() => {
    statsOpen.value = false;
    boardOpen.value = false;
    settingsOpen.value = false;
    workspaceHubId.value = null;
    projectsOpen.value = true;
  });
}

export function openStats() {
  projectsOpen.value = false;
  boardOpen.value = false;
  settingsOpen.value = false;
  statsOpen.value = true;
  workspaceHubId.value = null;
}

export function openBoard() {
  projectsOpen.value = false;
  statsOpen.value = false;
  settingsOpen.value = false;
  boardOpen.value = true;
  workspaceHubId.value = null;
}

export function openSettings(category?: SettingsCategoryId) {
  batch(() => {
    if (category) openAdvanced(category);
    else settingsMode.value = savedMode();
    statsOpen.value = false;
    boardOpen.value = false;
    settingsOpen.value = true;
    projectsOpen.value = false;
    workspaceHubId.value = null;
  });
}

/** Leaves the settings for the focused session and takes the address with it. */
export function closeSettings() {
  const t = focused.value ? threadOfKey(focused.value) : null;
  history.replaceState(null, '', t ? '#/fio/' + encodeURIComponent(t.rootId) : location.pathname + location.search);
  settingsOpen.value = false;
}

// ---------------------------------------------------------------- server state
export const health = signal<HealthInfo | 'down' | null>(null);
export const budget = signal<BudgetStatus | null>(null);
export const usage = signal<UsageEntry[] | null>(null);
export const jobs = signal<JobSummary[]>([]);
export const jobsLoaded = signal(false);
export const extra = signal<Record<string, JobSummary>>({});
export const folders = signal<FolderMemory>({ last: null, recent: [] });
export const projectInfos = signal<Record<string, ProjectInfo>>({});

const DEFAULT_WORKERS: WorkerInfo[] = [
  { name: 'dsh', description: tr('shell.store.worker.dsh'), billing: 'money', costRank: 10, direct: false, needsPlan: true, answersInPlace: false },
  { name: 'opencode', description: tr('shell.store.worker.opencode'), billing: 'subscription', costRank: 15, direct: false, needsPlan: true, answersInPlace: false },
  { name: 'codex', description: tr('shell.store.worker.codex'), billing: 'subscription', costRank: 20, direct: false, needsPlan: false, answersInPlace: true },
  { name: 'claude', description: tr('shell.store.worker.claude'), billing: 'subscription', costRank: 90, direct: true, needsPlan: false, answersInPlace: false },
];
export const workers = signal<WorkerInfo[]>(DEFAULT_WORKERS);
export async function loadWorkers() {
  try {
    const list = await getJson<WorkerInfo[]>('/ui/workers');
    if (Array.isArray(list) && list.length > 0) workers.value = list;
  } catch { /* keep defaults */ }
}

export interface JobData {
  j: JobState | null;
  events: JobEvent[];
  /** Answer of a question as it is written (`answer.delta`, live only); the final answer replaces it. */
  draft: string;
  /** Worker actions per `jobKey` (`subtaskId ?? 'job'`), in order of start. */
  calls: Record<string, ToolCall[]>;
  /** Live test output per `jobKey` (last 200 lines); feeds only the last test run of that key. */
  live: Record<string, string[]>;
  /** Raw worker output for the Console (last 2000 lines). */
  raw: LogLine[];
  /** Milestones of the durable events (no test cards: those come from `checkRuns`). */
  marks: LogLine[];
  /** Whether the durable history of a finished request was read (`loadHistory`). */
  history: HistoryState;
  /** The actions were rebuilt from the raw log: their times are those of the start of the worker. */
  approximate?: boolean;
  /** Only the most recent actions came from the server. */
  truncated?: boolean;
}
export const jobData = signal<Record<string, JobData>>({});

// ---------------------------------------------------------------- activity preferences
export const activityDetail = signal<ActivityDetail>(parseDetail(lsGet('capataz.activityDetail')));
export const activityView = signal<ActivityView>(parseView(lsGet('capataz.activityView')));
export function setActivityDetail(v: ActivityDetail) { activityDetail.value = v; lsSet('capataz.activityDetail', v); }
export function setActivityView(v: ActivityView) { activityView.value = v; lsSet('capataz.activityView', v); }

const allSummaries = computed(() => {
  const map = new Map<string, JobSummary>();
  jobs.value.forEach((j) => map.set(j.id, j));
  Object.values(extra.value).forEach((j) => { if (!map.has(j.id)) map.set(j.id, j); });
  return [...map.values()];
});

const built = computed(() => buildThreads(allSummaries.value));
export const threads = computed(() => built.value.threads);
export const escalatedFrom = computed(() => built.value.escalatedFrom);
export const threadOfJob = computed(() => {
  const m = new Map<string, Thread>();
  threads.value.forEach((t) => t.jobs.forEach((j) => m.set(j.id, t)));
  return m;
});

/** The freshest state we have of a job: the detailed one when loaded, else the list summary. */
export function liveSummary(s: JobSummary): JobSummary {
  return jobData.value[s.id]?.j ?? s;
}

// ---------------------------------------------------------------- merge / discard marks (they come from the server)
/** The branches were deleted (job.discarded). The detailed state wins over the list summary. */
export const isDiscarded = (id: string) =>
  !!(jobData.value[id]?.j?.discarded ?? allSummaries.value.find((j) => j.id === id)?.discarded);
/** Merged by hand, by the CLI or MCP, or by the server's automatic merge (job.merged / automerge). */
export const isMerged = (id: string) =>
  !!(jobData.value[id]?.j?.merged ?? allSummaries.value.find((j) => j.id === id)?.merged);

export const canContinue = (s: JobSummary | null | undefined) =>
  !!s && (
    (s.status === 'completed' && (!!s.integrationBranch || !!s.question || !!s.noChanges))
    || s.status === 'planned'
    || s.status === 'failed'
    || s.status === 'cancelled'
  ) && !isDiscarded(s.id);

// ---------------------------------------------------------------- attention, unread & notifications
export const notifyEnabled = signal<boolean>(lsGet('capataz.notify') === '1');
export async function toggleNotify() {
  if (!notifyEnabled.value && typeof Notification !== 'undefined' && Notification.permission === 'default') {
    try {
      const res = await Notification.requestPermission();
      if (res !== 'granted') { notify(tr('shell.store.notifyDenied')); return; }
    } catch { return; }
  }
  notifyEnabled.value = !notifyEnabled.value;
  lsSet('capataz.notify', notifyEnabled.value ? '1' : '0');
  announce(notifyEnabled.value ? tr('shell.store.notifyOn') : tr('shell.store.notifyOff'));
}

export const unread = signal<Record<string, 'ok' | 'warn' | 'bad'>>({});
const prevTerminal = new Map<string, boolean>();
let threadMetaDebounceTimer: ReturnType<typeof setTimeout> | null = null;

export function markRead(rootId: string) {
  if (!rootId || !unread.value[rootId]) return;
  const { [rootId]: _, ...rest } = unread.value;
  unread.value = rest;
}

const notifiedApprovals = new Set<string>();
const notifiedQuestions = new Set<string>();

/** Announces each new approval request (once per approvalId) of a job that is stopped waiting for the user. */
function noteApprovals(j: JobState) {
  if (j.isTerminal) return;
  const fresh = (j.pendingApprovals ?? []).filter((a) => !notifiedApprovals.has(a.approvalId));
  if (!fresh.length) return;
  fresh.forEach((a) => notifiedApprovals.add(a.approvalId));
  const a = fresh[0];
  noteWaiting(j.id, tr('shell.store.notification.approval'),
    `${a.tool} · ${a.server}` + (fresh.length > 1 ? ` (+${fresh.length - 1})` : ''));
}

/** Announces each new question of a worker (once per question) of a job that is stopped waiting for the answer. */
function noteQuestions(j: JobState) {
  if (j.isTerminal) return;
  const fresh = (j.pendingQuestions ?? []).filter((q) => !notifiedQuestions.has(`${j.id}:${q.questionId}`));
  if (!fresh.length) return;
  fresh.forEach((q) => notifiedQuestions.add(`${j.id}:${q.questionId}`));
  noteWaiting(j.id, tr('common.store.notification.question'),
    clip(fresh[0].question, 90) + (fresh.length > 1 ? ` (+${fresh.length - 1})` : ''));
}

/** Marks the thread unread and, with the window hidden, shows a system notification. */
function noteWaiting(jobId: string, title: string, body: string) {
  const rootId = threadOfJob.value.get(jobId)?.rootId ?? jobId;
  const hidden = typeof document !== 'undefined' && document.hidden;
  const visibleFocus = !hidden && !statsOpen.value && !boardOpen.value && !projectsOpen.value && focused.value === rootId;
  if (!visibleFocus && unread.value[rootId] !== 'bad') unread.value = { ...unread.value, [rootId]: 'warn' };
  if (hidden && notifyEnabled.value && typeof Notification !== 'undefined' && Notification.permission === 'granted') {
    try {
      const n = new Notification(title, { body });
      n.onclick = () => { window.focus(); openSession(rootId); n.close(); };
    } catch { /* ignore */ }
  }
}

async function followAgain(id: string) {
  await refreshJob(id);
  const thread = threadOfJob.value.get(id);
  if (thread && panes.value.includes(thread.rootId)) await ensureJob(id);
}

function noteTransition(j: JobSummary) {
  // The list only says that the job waits; the requests and the questions come with the detail.
  const known = jobData.value[j.id]?.j;
  if (!j.isTerminal && ((j.waitingApproval && !known?.waitingApproval) || (j.waitingInput && !known?.waitingInput))) refreshJob(j.id);
  // Resumed by another device or by the server: what this page knows is the old end, and it follows nothing.
  if (!j.isTerminal && known?.isTerminal) void followAgain(j.id);
  const was = prevTerminal.get(j.id);
  // The list may show the end before the detail does: the transition is noted when the detail arrives (the next cycle retries a failed read).
  if (was === false && j.isTerminal && !jobData.value[j.id]?.j?.isTerminal) { refreshJob(j.id); return; }
  prevTerminal.set(j.id, j.isTerminal);
  if (was !== false || !j.isTerminal) return;
  const rootId = threadOfJob.value.get(j.id)?.rootId ?? j.id;
  const hidden = typeof document !== 'undefined' && document.hidden;
  const visibleFocus = !hidden && !statsOpen.value && !boardOpen.value && !projectsOpen.value && focused.value === rootId;
  if (!visibleFocus) {
    const tone: 'ok' | 'warn' | 'bad' =
      j.status === 'failed' && !j.escalatedTo ? 'bad'
        : (j.partial || stepLimited(j.warning) || /^interrupted/.test(j.reason || '')) ? 'warn'
          : 'ok';
    unread.value = { ...unread.value, [rootId]: tone };
  }
  if (hidden && notifyEnabled.value && typeof Notification !== 'undefined' && Notification.permission === 'granted') {
    const title = j.status === 'failed' ? tr('shell.store.notification.failed')
      : j.status === 'planned' ? tr('shell.store.notification.planned')
      : j.question ? tr('shell.store.notification.answered')
        : tr('shell.store.notification.done');
    try {
      const n = new Notification(title, { body: clip(j.prompt, 90) });
      n.onclick = () => { window.focus(); openSession(rootId); n.close(); };
    } catch { /* ignore */ }
  }
  flushQueued(rootId, j);
}

/**
 * Puts queued messages back in the draft of a thread: the texts after what is already typed, each one apart by a blank
 * line, and their attachments with the ones already there.
 */
function returnToDraft(k: string, items: QueuedPrompt[]) {
  setDraftText(k, [getDraftText(k), ...items.map((q) => q.text)].filter((t) => t.trim()).join('\n\n'));
  setAttachments(k, [...getAttachments(k), ...items.flatMap((q) => q.attachments ?? [])]);
}

/**
 * Sends the first message queued behind a running request once the thread's last request ended, one at a time: the next one
 * leaves when the one sent ends. A request that failed and was replanned (`escalatedTo`) is not the end: the messages keep
 * waiting for the replanned one. If the previous request did not conclude or the send fails, the queue goes back to the draft.
 */
async function flushQueued(rootId: string, fallback?: JobSummary): Promise<void> {
  if (autoSending.value[rootId]) return;
  const queued = queuedPrompts.value[rootId];
  if (!queued?.length) return;
  const t = threadOfJob.value.get(rootId);
  // Another version may still be running: a thread runs one request at a time.
  if (t && !liveSummary(t.last).isTerminal) return;
  const leaf = threadLeaf(rootId);
  const j = leaf ? liveSummary(leaf) : fallback;
  if (!j || !j.isTerminal) return;
  if (j.status === 'failed' && j.escalatedTo) return;
  if (!((j.status === 'completed' || j.status === 'planned') && canContinue(j))) {
    clearQueuedPrompts(rootId);
    returnToDraft(rootId, queued);
    announce(tr('shell.store.queueReturned'));
    return;
  }
  const [first] = queued;
  // Taken off the queue and flagged before the first await, so a concurrent call neither sends it twice nor skips ahead.
  removeQueuedPrompt(rootId, 0);
  setAutoSending(rootId, true);
  try {
    await sendPrompt(rootId, first.text, first.mode, first.planOverride, first.workerOverride, first.review, first.options, true, first.attachments);
  } catch (e) {
    const rest = queuedPrompts.value[rootId] ?? [];
    clearQueuedPrompts(rootId);
    returnToDraft(rootId, [first, ...rest]);
    const message = (e as Error).message;
    setPaneError(rootId, message);
    announce(message);
  } finally {
    setAutoSending(rootId, false);
  }
  // The request just sent may have ended while the flag was on, and that transition was ignored: check the queue again.
  await flushQueued(rootId);
}

export const attentionMap = computed<Record<string, AttentionKind>>(() => {
  const map: Record<string, AttentionKind> = {};
  for (const t of threads.value) {
    map[t.rootId] = attentionOf(liveSummary(t.last), isMerged, isDiscarded);
  }
  return map;
});

export const attentionThreads = computed(() => {
  const m = attentionMap.value;
  const running: Thread[] = [];
  const needsAttention: Thread[] = [];
  const readyMerge: Thread[] = [];
  for (const t of threads.value) {
    const k = m[t.rootId];
    if (k === 'running') running.push(t);
    else if (k === 'needs_attention') needsAttention.push(t);
    else if (k === 'ready_merge') readyMerge.push(t);
  }
  return { running, needsAttention, readyMerge };
});

// ---------------------------------------------------------------- header data
const USAGE_RETRY_MS = 3000;
const USAGE_MAX_RETRIES = 5;
let usageReq = 0;
let usageRetries = 0;
let usageRetry: ReturnType<typeof setTimeout> | null = null;

async function refreshUsage() {
  const req = ++usageReq;
  try {
    const list = await getJson<UsageEntry[]>('/usage');
    if (req !== usageReq) return;
    if (Array.isArray(list)) usage.value = list.map(usageEntry);
  } catch {
    /* keep the last value */
    if (req !== usageReq) return;
  }
  // The server answers at once with what it has: ask again shortly while a first reading is still running.
  if (usageRetry !== null) return;
  if (!usage.value?.some((e) => e.active && e.checking)) { usageRetries = 0; return; }
  if (usageRetries >= USAGE_MAX_RETRIES) return;
  usageRetries++;
  usageRetry = setTimeout(() => { usageRetry = null; void refreshUsage(); }, USAGE_RETRY_MS);
}

export async function refreshHealth() {
  // With a limit: on a dead connection the request would stay pending, and the page would look connected.
  const signal = typeof AbortSignal.timeout === 'function' ? AbortSignal.timeout(8000) : undefined;
  try { health.value = await getJson<HealthInfo>('/health', { signal }); } catch { health.value = 'down'; }
  void refreshUpdateAvailable();
}

/** Newer release the server found (it never applies one by itself); null while unknown or when the call fails. */
export const updateAvailable = signal<UpdateAvailability | null>(null);

export async function refreshUpdateAvailable() {
  try { updateAvailable.value = await getJson<UpdateAvailability>('/admin/update/available'); } catch { /* keep the last value */ }
}

export async function refreshHeader() {
  // Not awaited: the icons must not hold the rest of the header back.
  if (usageRetry === null) usageRetries = 0;
  void refreshUsage();
  refreshHealth();
  try { budget.value = await getJson<BudgetStatus>('/budget'); } catch { /* keep the last value */ }
  // The circuit breaker state of each worker lives in the same list.
  loadWorkers();
}

let jobsReq = 0;
export async function refreshJobs() {
  const req = ++jobsReq;
  try {
    const list = await getJson<JobSummary[]>('/jobs?limit=100');
    if (req !== jobsReq) return;
    const hadLoaded = jobsLoaded.value;
    const items = list || [];
    if (!hadLoaded) items.forEach((j) => prevTerminal.set(j.id, j.isTerminal));
    jobs.value = items;
    jobsLoaded.value = true;
    if (hadLoaded) items.forEach(noteTransition);
  } catch { /* offline: keep what we have */ }
}

export async function loadExtra(id: string): Promise<void> {
  try {
    const j = await getJson<JobState>('/jobs/' + encodeURIComponent(id));
    extra.value = { ...extra.value, [id]: summaryOf(j) };
    patchJob(id, (d) => ({ ...d, j }));
    const before = j.continuesFrom ?? j.versionOf;
    if (before && !threadOfJob.value.has(before)) await loadExtra(before);
  } catch { /* not found */ }
}

// ---------------------------------------------------------------- per-job live data (state + SSE)
const TYPES = [
  'job.created', 'job.resumed', 'scout.started', 'scout.finished', 'plan.requested', 'plan.created', 'plan.rejected', 'plan.waiting', 'swarm.decided', 'plan.amended', 'subtask.blocked', 'subtask.integrated', 'swarm.notice', 'subtask.scheduled', 'subtask.skipped', 'subtask.waiting',
  'subtask.retry.requested', 'worker.silent', 'worker.resumed', 'worker.nudged',
  'integration.started', 'integration.merged', 'integration.conflict', 'job.synced', 'job.automerge', 'job.verify.started', 'job.verify.finished',
  'critic.started', 'critic.finished',
  'repair.started', 'repair.waiting', 'repair.finished', 'escalation.started', 'budget.warning', 'budget.blocked',
  'job.completed', 'job.failed', 'job.cancelled',
  'worker.started', 'worker.finished', 'changes.committed', 'verify.started', 'verify.finished',
  'task.completed', 'task.failed', 'task.cancelled',
  'worker.output', 'verify.output', 'answer.delta', 'tool.call',
  'job.accepted', 'job.ready', 'plan.approved', 'job.escalated', 'race.started', 'race.finished', 'job.repro', 'contract.prepared', 'job.test_strength',
  'worktree.setup', 'dependencies.synced', 'job.merged', 'job.discarded', 'job.sync.started', 'subtask.steered',
  'approval.requested', 'approval.decided', 'mcp.skipped',
  'worker.question.asked', 'worker.question.answered', 'tests.updated', 'checkout.changed',
  'memory.injected', 'memory.feedback', 'memory.consolidated', 'sessions.injected', 'data.sent',
  'job.remote_behind', 'task.warm_repair',
  'artifact.stored', 'artifact.pruned', 'check.finished', 'visual.finished', 'text.finished',
  'job.pause.requested', 'job.pr', 'job.pr.round', 'hook.finished',
];
const TERMINAL = ['job.completed', 'job.failed', 'job.cancelled'];

interface Stream {
  es: EventSource | null; seen: Set<number>; timer: number | null; retry: number | null; fails: number; ended: boolean;
  /** Running while the server has an event that did not arrive here. */
  lag: number | null;
  /** The last event a new connection was already opened for. */
  lagged: number;
}
const streams = new Map<string, Stream>();

const newJobData = (): JobData => ({
  j: null, events: [], draft: '', calls: {}, live: {}, raw: [], marks: [], history: 'none',
});

function patchJob(id: string, f: (d: JobData) => JobData) {
  const cur = jobData.value[id] ?? newJobData();
  jobData.value = { ...jobData.value, [id]: f(cur) };
}

// ---------------------------------------------------------------- live frames, applied once per frame
interface Buffer { pending: Pending; raf: number | null; timer: number | null }
const buffers = new Map<string, Buffer>();

function bufferOf(id: string): Buffer {
  let b = buffers.get(id);
  if (!b) { b = { pending: emptyPending(), raf: null, timer: null }; buffers.set(id, b); }
  return b;
}

/** Applies what was buffered for a job, now. */
function flushFrames(id: string) {
  const b = buffers.get(id);
  if (!b) return;
  if (b.raf !== null) { cancelAnimationFrame(b.raf); b.raf = null; }
  if (b.timer !== null) { clearTimeout(b.timer); b.timer = null; }
  const p = b.pending;
  if (isPendingEmpty(p)) return;
  b.pending = emptyPending();
  patchJob(id, (d) => applyPending(d, p));
}

/** One redraw per animation frame; a hidden tab gets no frames, so it flushes on a 250 ms timer instead. */
function scheduleFrames(id: string) {
  const b = bufferOf(id);
  if (b.raf !== null || b.timer !== null) return;
  const hidden = typeof document !== 'undefined' && document.hidden;
  if (!hidden && typeof requestAnimationFrame === 'function') b.raf = requestAnimationFrame(() => { b.raf = null; flushFrames(id); });
  b.timer = window.setTimeout(() => { b.timer = null; flushFrames(id); }, 250);
}

/** Reads the actions of the request over HTTP and merges them with the ones already known (same id: the higher `seq` wins). */
async function fetchActivity(id: string): Promise<void> {
  const page = await getJson<{ items?: ToolCall[]; approximate?: boolean; truncated?: boolean }>('/jobs/' + encodeURIComponent(id) + '/activity');
  const items = Array.isArray(page?.items) ? page.items : [];
  patchJob(id, (d) => {
    const calls = mergeCalls(d.calls, items);
    const approximate = !!page?.approximate && items.length > 0;
    const truncated = !!page?.truncated;
    if (calls === d.calls && approximate === !!d.approximate && truncated === !!d.truncated) return d;
    return { ...d, calls, approximate, truncated };
  });
}

const histories = new Map<string, Promise<void>>();

/** Reads the durable events of a request over SSE, once. The server closes the stream after the last one. */
function readEvents(id: string, lastId: number): Promise<JobEvent[]> {
  return new Promise((resolve, reject) => {
    if (typeof EventSource === 'undefined') { reject(new Error(tr('shell.store.noEventSource'))); return; }
    const events: JobEvent[] = [];
    const es = new EventSource('/jobs/' + encodeURIComponent(id) + '/events');
    let done = false;
    const finish = (err?: Error) => {
      if (done) return;
      done = true;
      es.close();
      clearTimeout(timer);
      if (err && !events.length) reject(err); else resolve(events);
    };
    const timer = window.setTimeout(() => finish(new Error(tr('shell.store.historyTimeout'))), 20000);
    TYPES.forEach((t) => es.addEventListener(t, (e) => {
      let f: any;
      try { f = JSON.parse((e as MessageEvent).data); } catch { return; }
      if (!f || f.id === undefined || f.id === null) return;
      events.push({ id: f.id, type: t, at: f.occurredAt, subtaskId: f.subtaskId || null, payload: f.payload || {} });
      // A terminal event in the middle of a resumed request's history is not the end: only the last id is.
      if (lastId > 0 && f.id >= lastId) finish();
    }));
    es.onerror = () => finish(new Error(tr('shell.store.historyFailed')));
  });
}

/** Loads the actions and durable events of a request that is not being followed live. Safe to call again: it reads once. */
export function loadHistory(id: string): Promise<void> {
  const state = jobData.value[id]?.history;
  const running = histories.get(id);
  if (running) return running;
  if (state === 'ready') return Promise.resolve();
  patchJob(id, (d) => ({ ...d, history: 'loading' }));
  const run = (async () => {
    try {
      if (!jobData.value[id]?.j) await refreshJob(id);
      const last = jobData.value[id]?.j?.lastEventId ?? 0;
      const [events] = await Promise.all([readEvents(id, last), fetchActivity(id)]);
      const marks = events.filter((e) => !isCheckEvent(e.type)).map((e) => describeEvent(e, endsPause(events, e))).filter((l): l is LogLine => !!l);
      patchJob(id, (d) => ({ ...d, events: mergeEvents(d.events, events), marks: mergeMarks(d.marks, marks), history: 'ready' }));
    } catch {
      patchJob(id, (d) => ({ ...d, history: 'error' }));
    } finally {
      histories.delete(id);
    }
  })();
  histories.set(id, run);
  return run;
}

export async function refreshJob(id: string) {
  try {
    const j = await getJson<JobState>('/jobs/' + encodeURIComponent(id));
    const was = jobData.value[id]?.j;
    // Once the job ended, the final answer (in `j`) replaces the draft.
    patchJob(id, (d) => ({ ...d, j, draft: j.isTerminal ? '' : d.draft }));
    noteTransition(summaryOf(j));
    noteApprovals(j);
    noteQuestions(j);
    watchLag(id, j.lastEventId);
    if (was && !was.isTerminal && j.isTerminal) {
      refreshJobs();
      refreshHeader();
      // If this is a root job (!continuesFrom) that just became terminal, debounce loadThreadMeta
      // to capture background-generated titles (~1.5s).
      if (!j.continuesFrom) {
        if (threadMetaDebounceTimer) clearTimeout(threadMetaDebounceTimer);
        threadMetaDebounceTimer = window.setTimeout(() => { loadThreadMeta(); }, 1500);
      }
    }
    if (j.status === 'completed' && was && was.status !== 'completed') announce(
      j.partial ? tr('shell.store.delivered.partial')
        : stepLimited(j.warning) ? tr('shell.store.delivered.warning')
        : j.question ? tr('shell.store.delivered.answered')
          : j.noChanges && !j.unverified ? tr('shell.store.delivered.noChanges')
          : j.unverified ? tr('shell.store.delivered.unverified') : tr('shell.store.delivered.done'));
  } catch { /* ignore */ }
}

function outputText(data: unknown): string {
  if (typeof data === 'string') return data;
  if (data && typeof data === 'object') {
    const o = data as Record<string, unknown>;
    for (const k of ['line', 'text', 'data', 'message']) if (typeof o[k] === 'string') return o[k] as string;
  }
  return JSON.stringify(data);
}

function onFrame(id: string, type: string, e: MessageEvent) {
  const st = streams.get(id);
  if (!st) return;
  let f: any;
  try { f = JSON.parse(e.data); } catch { return; }
  if (!f) return;

  if (f.id === undefined || f.id === null) {
    // Live frames have no id (they are not stored).
    if (type === 'answer.delta') {
      const delta = f.data as AnswerDelta | undefined;
      if (!delta) return;
      // A reset brings the whole text until now, as on a connection that came back; empty, the answer starts over.
      patchJob(id, (d) => ({ ...d, draft: (delta.reset ? '' : d.draft) + (delta.text ?? '') }));
      return;
    }
    if (type === 'tool.call') {
      const call = f.data as ToolCall | undefined;
      if (!call?.id) return;
      bufferOf(id).pending.calls.push(call);
      scheduleFrames(id);
      return;
    }
    // Worker output goes to the Console, test output to the live lines of the run.
    if (type !== 'worker.output' && type !== 'verify.output') return;
    const raw = outputText(f.data).replace(/\s+$/, '');
    const at = f.occurredAt || new Date().toISOString();
    const pending = bufferOf(id).pending;
    if (type === 'verify.output') {
      if (!raw) return;
      const k = jobKey(f.subtaskId);
      (pending.live[k] ??= []).push(raw);
    } else {
      if (raw) {
        pending.raw.push({ key: 'r' + Math.random().toString(36).slice(2), at, subtaskId: f.subtaskId || null, tag: tr('shell.store.outputTag'), tone: 'muted', text: raw.length > 2000 ? raw.slice(0, 1999) + '…' : raw });
      }
    }
    scheduleFrames(id);
    return;
  }

  // A durable event: what was buffered before it is applied first, so the order of the frames is kept.
  flushFrames(id);
  if (st.seen.has(f.id)) return;
  st.seen.add(f.id);
  const ev: JobEvent = { id: f.id, type, at: f.occurredAt, subtaskId: f.subtaskId || null, payload: f.payload || {} };
  const line = describeEvent(ev, endsPause(jobData.value[id]?.events ?? [], ev));
  if (type === 'artifact.stored' || type === 'artifact.pruned') onArtifact(id, ev);
  patchJob(id, (d) => ({
    ...d, events: [...d.events, ev],
    marks: line && !isCheckEvent(type) ? mergeMarks(d.marks, [line]) : d.marks,
    // A new test run starts: the lines of the previous one in that key are dropped.
    live: startsRun(type) ? clearLive(d.live, jobKey(ev.subtaskId)) : d.live,
  }));
  if (st.timer) clearTimeout(st.timer);
  st.timer = window.setTimeout(() => { st.timer = null; refreshJob(id); }, 300);
  const curJob = jobData.value[id]?.j;
  const isPlanOnlyDone = type === 'job.completed' && !!f.payload?.planOnly;
  const isHistoricalBeforeRunning = !!curJob && !curJob.isTerminal && typeof f.id === 'number' && f.id <= curJob.lastEventId;
  if (TERMINAL.includes(type) && !isPlanOnlyDone && !isHistoricalBeforeRunning) {
    st.ended = true;
    st.es?.close();
  }
}

/** A file was stored or removed: reads the list again; the first final of a running job opens the preview. */
function onArtifact(id: string, ev: JobEvent) {
  const first = ev.type === 'artifact.stored' && (ev.payload as { role?: string }).role === 'final'
    && !jobData.value[id]?.j?.isTerminal && !artifacts.value[id]?.some((a) => a.role === 'final');
  void loadArtifacts(id);
  const thread = threadOfJob.value.get(id);
  const k = thread?.rootId ?? id;
  if (!first || !panes.value.includes(k) || panels.value[k]) return;
  const older = thread && threadLeaf(k)?.id !== id;
  openPanel(k, older ? { tab: 'preview', jobId: id } : { tab: 'preview' });
}

const lastSeen = (st: Stream) => st.seen.size ? Math.max(...st.seen) : 0;

/** (Re)connects the stream, asking only for the events after the last one seen. */
function connect(id: string, st: Stream) {
  const last = lastSeen(st);
  const es = new EventSource('/jobs/' + encodeURIComponent(id) + '/events' + (last > 0 ? `?lastEventId=${last}` : ''));
  st.es = es;
  TYPES.forEach((t) => es.addEventListener(t, (e) => { st.fails = 0; onFrame(id, t, e as MessageEvent); }));
  // Frames without an id are not replayed: on every (re)connection the actions are read over HTTP as well.
  es.onopen = () => { fetchActivity(id).catch(() => { /* the job may still be preparing */ }); };
  es.onerror = () => {
    // The server closes the stream after the job's terminal event; the browser would reconnect forever.
    if (jobData.value[id]?.j?.isTerminal || st.ended) { closeStream(id); return; }
    // Reconnect by hand so the address carries the last id seen (a job still being prepared answers 404 for a while).
    es.close();
    if (st.es !== es || st.retry) return;
    st.fails++;
    st.retry = window.setTimeout(() => {
      st.retry = null;
      if (streams.get(id) === st && !st.ended) connect(id, st);
    }, Math.min(10000, 1000 * 2 ** Math.min(st.fails, 4)));
  };
}

/** Changes the connection now, without waiting for the browser to notice that it died. */
function reconnect(id: string, st: Stream) {
  st.es?.close();
  if (st.retry) { clearTimeout(st.retry); st.retry = null; }
  st.fails = 0;
  connect(id, st);
}

/**
 * A network change (Wi-Fi to mobile) may leave a connection open that receives nothing, with no error. The state read over
 * HTTP gives it away: five seconds after it shows an event that did not arrive, the stream connects again. Once per event, so a
 * type the page does not listen to costs one connection and not one every five seconds.
 */
function watchLag(id: string, lastEventId: number) {
  const st = streams.get(id);
  if (!st || st.ended || st.lag || st.retry || lastEventId <= Math.max(lastSeen(st), st.lagged)) return;
  st.lag = window.setTimeout(() => {
    st.lag = null;
    if (streams.get(id) !== st || st.ended || st.retry || lastSeen(st) >= lastEventId) return;
    st.lagged = lastEventId;
    reconnect(id, st);
  }, 5000);
}

/** The network came back, or the page did after a while hidden: its connections may be dead. */
function reconnectAll() {
  streams.forEach((st, id) => { if (!st.ended) reconnect(id, st); });
}

function openStream(id: string) {
  if (typeof EventSource === 'undefined') return;
  const existing = streams.get(id);
  if (existing) {
    if (!existing.ended) return;
    closeStream(id);
  }
  // Events already shown are not added again when the stream replays the job's history.
  const st: Stream = { es: null, seen: new Set((jobData.value[id]?.events ?? []).map((e) => e.id)), timer: null, retry: null, fails: 0, ended: false, lag: null, lagged: 0 };
  streams.set(id, st);
  connect(id, st);
}

function closeStream(id: string) {
  const st = streams.get(id);
  if (!st) return;
  st.es?.close();
  if (st.timer) clearTimeout(st.timer);
  if (st.retry) clearTimeout(st.retry);
  if (st.lag) clearTimeout(st.lag);
  streams.delete(id);
  flushFrames(id);
  buffers.delete(id);
}

/** Loads the job and follows it live; a job that already ended gets no stream at all. */
export async function ensureJob(id: string) {
  if (!jobData.value[id]?.j) await refreshJob(id);
  if (!artifacts.value[id]) void loadArtifacts(id);
  if (jobData.value[id]?.j?.isTerminal) return;
  openStream(id);
}

/** Keeps streams open only for the jobs the visible panes show. */
export function syncStreams(wanted: string[]) {
  const keep = new Set(wanted);
  [...streams.keys()].forEach((id) => { if (!keep.has(id)) closeStream(id); });
  wanted.forEach(ensureJob);
}

// ---------------------------------------------------------------- projects (folders)
export const activeProject = signal<string | null>(lsGet('capataz.active'));
effect(() => { if (activeProject.value) lsSet('capataz.active', activeProject.value); });

export async function loadFolders() {
  try { folders.value = await getJson<FolderMemory>('/ui/folders'); } catch { /* keep */ }
}

/** Project groups of the sidebar; null until read, so a failed read is never saved over what the server has. */
export const groups = signal<ProjectGroup[] | null>(null);

export async function loadGroups() {
  try { groups.value = await getJson<ProjectGroup[]>('/ui/groups'); } catch { /* keep */ }
}

/** Shows the new groups at once and goes back to the previous ones when the server refuses them. */
async function saveGroups(next: ProjectGroup[]) {
  const before = groups.value;
  groups.value = next;
  try {
    groups.value = (await (await sendJson('PUT', '/ui/groups', { groups: next })).json()) as ProjectGroup[];
  } catch (e) {
    groups.value = before;
    notify(tr('shell.store.groupsSaveFailed'));
    throw e;
  }
}

const sameName = (a: string, b: string) => a.toLowerCase() === b.toLowerCase();
const without = (list: ProjectGroup[], path: string) =>
  list.map((g) => ({ ...g, projects: g.projects.filter((p) => norm(p) !== norm(path)) }));

export const groupOf = (path: string) => groups.value?.find((g) => g.projects.some((p) => norm(p) === norm(path)))?.name ?? null;

/** Puts a project in a group (created when it does not exist), or takes it out of any group with `null`. */
export async function moveToGroup(path: string, name: string | null) {
  if (!groups.value) return;
  const wanted = name?.trim();
  if ((wanted ?? '') && groupOf(path)?.toLowerCase() === wanted!.toLowerCase()) return;
  let next = without(groups.value, path);
  if (wanted) {
    if (!next.some((g) => sameName(g.name, wanted))) next = [...next, { name: wanted, projects: [] }];
    next = next.map((g) => (sameName(g.name, wanted) ? { ...g, projects: [...g.projects, path] } : g));
  }
  await saveGroups(next);
}

export async function createGroup(name: string) {
  if (!groups.value) throw new Error(tr('shell.store.groupsNotLoaded'));
  const wanted = name.trim();
  if (!wanted) throw new Error(tr('shell.shared.nameGroup'));
  if (groups.value.some((g) => sameName(g.name, wanted))) throw new Error(tr('shell.store.groupExists'));
  await saveGroups([...groups.value, { name: wanted, projects: [] }]);
}

export async function renameGroup(from: string, to: string) {
  if (!groups.value) return;
  const wanted = to.trim();
  if (!wanted) throw new Error(tr('shell.shared.nameGroup'));
  if (groups.value.some((g) => g.name !== from && sameName(g.name, wanted))) throw new Error(tr('shell.store.groupExists'));
  await saveGroups(groups.value.map((g) => (g.name === from ? { ...g, name: wanted } : g)));
}

/** Removes the group only: its projects stay in the sidebar, ungrouped. */
export async function deleteGroup(name: string) {
  if (groups.value) await saveGroups(groups.value.filter((g) => g.name !== name));
}

export async function ensureProject(path: string): Promise<ProjectInfo | null> {
  const key = norm(path);
  const cached = projectInfos.value[key];
  if (cached) return cached;
  try {
    const info = await getJson<ProjectInfo>('/ui/project?path=' + encodeURIComponent(path));
    projectInfos.value = { ...projectInfos.value, [key]: info };
    return info;
  } catch { return null; }
}

/** Asks the server again: what is cached about a folder (not a repository, refused) may no longer hold. */
export async function refreshProject(path: string): Promise<ProjectInfo> {
  const info = await getJson<ProjectInfo>('/ui/project?path=' + encodeURIComponent(path));
  projectInfos.value = { ...projectInfos.value, [norm(path)]: info };
  return info;
}

export const projectInfo = (path: string | null | undefined) => (path ? projectInfos.value[norm(path)] ?? null : null);

/** Whether the folder's branch is behind its upstream. Only a hint: any failure means no warning. */
export async function checkRemote(path: string): Promise<RemoteBehind | null> {
  try {
    return (await getJson<{ behind?: RemoteBehind | null }>('/ui/remote?path=' + encodeURIComponent(path))).behind ?? null;
  } catch { return null; }
}

/** How many files have uncommitted changes in the folder. Only a hint: any failure means 0. */
export async function checkPending(path: string): Promise<number> {
  try {
    const n = (await getJson<{ count?: number }>('/ui/pending?path=' + encodeURIComponent(path))).count;
    return typeof n === 'number' && n > 0 ? n : 0;
  } catch { return 0; }
}

export async function addFolder(path: string): Promise<ProjectInfo> {
  const info = await postJson<ProjectInfo>('/ui/folders', { path });
  projectInfos.value = { ...projectInfos.value, [norm(info.path)]: info };
  activeProject.value = info.path;
  await loadFolders();
  return info;
}

/** The key of an accepted folder: that folder only. Case counts, except in a Windows path. */
const folderKey = (path: string) => (/^([a-z]:|\\)/i.test(path) ? norm(path) : path.replace(/\/+$/, ''));
/**
 * Folders without git the user chose to use anyway: their requests go with `adoptFolder: true`. Kept in this browser;
 * the server still checks the folder of every request.
 */
export const acceptedFolders = signal<string[]>(readAccepted());
function readAccepted(): string[] {
  try {
    const saved: unknown = JSON.parse(lsGet('capataz.acceptedFolders') || '[]');
    return Array.isArray(saved) ? saved.filter((x): x is string => typeof x === 'string') : [];
  } catch { return []; }
}
export const folderAccepted = (path: string) => acceptedFolders.value.includes(folderKey(path));
export function acceptFolder(path: string) {
  if (folderAccepted(path)) return;
  acceptedFolders.value = [...acceptedFolders.value, folderKey(path)];
  lsSet('capataz.acceptedFolders', JSON.stringify(acceptedFolders.value));
}

/** The project picker is open while this is set; `onPick` receives the chosen repository. */
export const picker = signal<{ onPick: (path: string) => void } | null>(null);
export const openPicker = (onPick: (path: string) => void) => { picker.value = { onPick }; };

/** Which per-project panel (commands editor or group chooser) is open, and for which project. Lifted from the sidebar so other screens (the pane empty state) can open the commands editor too. */
export type ProjectPanel = { path: string; kind: 'commands' | 'group' } | null;
export const projectPanel = signal<ProjectPanel>(null);
export function openProjectPanel(path: string, kind: 'commands' | 'group' = 'commands') {
  projectPanel.value = { path, kind };
}
export function openProjectCommands(path: string) {
  openProjectPanel(path, 'commands');
}
export function closeProjectPanel() {
  projectPanel.value = null;
}
export function toggleProjectPanel(path: string, kind: 'commands' | 'group' = 'commands') {
  const cur = projectPanel.value;
  projectPanel.value = cur?.path === path && cur.kind === kind ? null : { path, kind };
}

/** Opens the server's folder dialog. Returns null when cancelled; throws ApiError 501/403 when there is no dialog. */
export async function pickFolder(): Promise<ProjectInfo | null> {
  const r = await api('/ui/pick-folder', {
    method: 'POST', headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(activeProject.value ? { initialPath: activeProject.value } : {}),
  });
  if (r.status === 204) return null;
  const { path } = (await r.json()) as { path: string };
  return addFolder(path);
}

export async function saveCommands(path: string, testCommand: string, buildCommand: string, autoMerge: boolean): Promise<void> {
  const info = (await (await sendJson('PUT', '/ui/project', {
    path, testCommand: testCommand.trim() || null, buildCommand: buildCommand.trim() || null, autoMerge,
  })).json()) as ProjectInfo;
  projectInfos.value = { ...projectInfos.value, [norm(info.path)]: info };
}

/** Toggles per-project automatic merge while preserving the saved test and build commands. */
export async function setProjectAutoMerge(path: string, autoMerge: boolean): Promise<ProjectInfo | null> {
  const current = projectInfo(path) ?? await ensureProject(path);
  const info = (await (await sendJson('PUT', '/ui/project', {
    path,
    testCommand: current?.testCommand ?? null,
    buildCommand: current?.buildCommand ?? null,
    autoMerge,
  })).json()) as ProjectInfo;
  projectInfos.value = { ...projectInfos.value, [norm(info.path)]: info };
  announce(autoMerge ? tr('shell.store.autoMergeOn') : tr('shell.store.autoMergeOff'));
  return info;
}

export interface ProjectEntry {
  path: string;
  name: string;
  threads: Thread[];
  lastActivity: number;
}

/** Every project we know: folders picked before plus the repositories of existing jobs. */
export const projectList = computed<ProjectEntry[]>(() => {
  const order: string[] = [];
  const names = new Map<string, string>();
  const add = (p: string | null | undefined) => {
    if (!p) return;
    const k = norm(p);
    if (!names.has(k)) { names.set(k, p); order.push(k); }
  };
  threads.value.forEach((t) => add(t.last.repoPath));
  add(folders.value.last);
  folders.value.recent.forEach(add);
  add(activeProject.value);
  // A grouped project stays listed after it leaves the recent folders.
  groups.value?.forEach((g) => g.projects.forEach(add));
  const entries = order.map((k) => {
    const ts = threads.value.filter((t) => norm(t.last.repoPath) === k);
    return {
      path: names.get(k)!, name: baseName(names.get(k)!), threads: ts,
      lastActivity: ts.length ? Date.parse(ts[0].last.createdAt) : 0,
    };
  });
  return entries.sort((a, b) => b.lastActivity - a.lastActivity || a.name.localeCompare(b.name));
});

// ---------------------------------------------------------------- layout: tabs, panes, focus, modes
/** A session not sent yet. `noFolder` is an explicit "Sem pasta": the session is a conversation that uses no folder. */
export interface Draft { projectPath: string | null; noFolder?: boolean; workspaceId?: string | null; baseRef?: string | null; initialPrompt?: string | null; defaultMode?: 'code' | 'chat' | null }
export const drafts = signal<Record<string, Draft>>({});
export const tabs = signal<string[]>([]);
export const panes = signal<string[]>([]);
export const focused = signal<string>('');
export const MAX_PANES = 6;
let draftCounter = 0;

const VALID_MODES: readonly LayoutMode[] = ['single', 'split', 'spotlight', 'grid'];
function readSavedLayout(): { tabs?: string[]; panes?: string[]; focused?: string; mode?: LayoutMode } {
  try { return JSON.parse(lsGet('capataz.layout') || '{}'); } catch { return {}; }
}
const initialMode = (() => {
  const m = readSavedLayout().mode;
  return m && VALID_MODES.includes(m) ? m : 'single';
})();

export const layoutMode = signal<LayoutMode>(initialMode);
export const maximizedPane = signal<string | null>(null);
/** Persisted pixel widths of the resizable side regions, each clamped to its own range. */
function clampWidth(v: number, min: number, max: number, fallback: number): number {
  return Number.isFinite(v) ? Math.min(max, Math.max(min, Math.round(v))) : fallback;
}
function readWidth(key: string, fallback: number, min: number, max: number): number {
  const raw = lsGet(key);
  return raw === null ? fallback : clampWidth(Number(raw), min, max, fallback);
}
function widthSignal(key: string, fallback: number, min: number, max: number) {
  const sig = signal<number>(readWidth(key, fallback, min, max));
  effect(() => {
    const clamped = clampWidth(sig.value, min, max, fallback);
    if (clamped !== sig.value) { sig.value = clamped; return; }
    lsSet(key, String(clamped));
  });
  return sig;
}
export const sidebarWidth = widthSignal('capataz.sidebarWidth', 276, 200, 420);
export function setSidebarWidth(v: number) { sidebarWidth.value = clampWidth(v, 200, 420, 276); }
export const diffSidebarWidth = widthSignal('capataz.diffSidebarWidth', 268, 200, 480);
export function setDiffSidebarWidth(v: number) { diffSidebarWidth.value = clampWidth(v, 200, 480, 268); }
export const inspectorWidth = widthSignal('capataz.inspectorWidth', 340, 280, 520);
export function setInspectorWidth(v: number) { inspectorWidth.value = clampWidth(v, 280, 520, 340); }

/**
 * Layout proportions. `split`/`spotlight` are the primary-pane share of the two-pane and spotlight layouts;
 * the optional arrays are the row weights of the secondary panes (spotlight) and the column/row weights (grid).
 * Older saved values only carry `split`/`spotlight` and load unchanged.
 */
export interface SplitRatios {
  split: number;
  spotlight: number;
  spotlightRows?: number[];
  gridCols?: number[];
  gridRows?: number[];
}
export type SplitWeightsField = 'spotlightRows' | 'gridCols' | 'gridRows';
const validWeights = (v: unknown): number[] | undefined => {
  if (!Array.isArray(v) || !v.length) return undefined;
  const ws = v.map((n) => (typeof n === 'number' && Number.isFinite(n) && n > 0 ? Number(n.toFixed(3)) : NaN));
  return ws.some(Number.isNaN) ? undefined : ws;
};
const equalWeights = (v: number[] | undefined): number[] => Array(v?.length ?? 2).fill(1);
const initialRatios = ((): SplitRatios => {
  const fallback: SplitRatios = { split: 0.5, spotlight: 0.62, spotlightRows: [1, 1], gridCols: [1, 1], gridRows: [1, 1] };
  try {
    const parsed = JSON.parse(lsGet('capataz.splitRatio') || '{}');
    const ok = (v: unknown, fb: number) => typeof v === 'number' && Number.isFinite(v) && v >= 0.3 && v <= 0.78 ? v : fb;
    return {
      split: ok(parsed.split, fallback.split),
      spotlight: ok(parsed.spotlight, fallback.spotlight),
      spotlightRows: validWeights(parsed.spotlightRows) ?? fallback.spotlightRows,
      gridCols: validWeights(parsed.gridCols) ?? fallback.gridCols,
      gridRows: validWeights(parsed.gridRows) ?? fallback.gridRows,
    };
  } catch { return fallback; }
})();
export const splitRatios = signal<SplitRatios>(initialRatios);
export const sidebarCollapsed = signal<boolean>(lsGet('capataz.sideCollapsed') === '1');

export function toggleSidebar() {
  sidebarCollapsed.value = !sidebarCollapsed.value;
  lsSet('capataz.sideCollapsed', sidebarCollapsed.value ? '1' : '0');
}

function saveSplitRatios(next: SplitRatios) {
  splitRatios.value = next;
  lsSet('capataz.splitRatio', JSON.stringify(next));
}

export function setSplitRatio(mode: 'split' | 'spotlight', r: number) {
  const clamped = Math.min(0.78, Math.max(0.3, r));
  saveSplitRatios({ ...splitRatios.value, [mode]: Number(clamped.toFixed(3)) });
}

export function setSplitWeights(field: SplitWeightsField, weights: number[]) {
  saveSplitRatios({ ...splitRatios.value, [field]: validWeights(weights) ?? [1, 1] });
}
export const setSpotlightRows = (weights: number[]) => setSplitWeights('spotlightRows', weights);
export const setGridCols = (weights: number[]) => setSplitWeights('gridCols', weights);
export const setGridRows = (weights: number[]) => setSplitWeights('gridRows', weights);

/** Equalizes the 2D weights (and, without a field, restores the primary shares too). The double-click reset of a splitter. */
export function resetSplitRatios(mode?: 'split' | 'spotlight' | 'spotlightRows' | 'grid' | 'gridCols' | 'gridRows') {
  const cur = splitRatios.value;
  let next: SplitRatios;
  if (mode === 'split') next = { ...cur, split: 0.5 };
  else if (mode === 'spotlight') next = { ...cur, spotlight: 0.62 };
  else if (mode === 'spotlightRows') next = { ...cur, spotlightRows: equalWeights(cur.spotlightRows) };
  else if (mode === 'gridCols') next = { ...cur, gridCols: equalWeights(cur.gridCols) };
  else if (mode === 'gridRows') next = { ...cur, gridRows: equalWeights(cur.gridRows) };
  else if (mode === 'grid') next = { ...cur, gridCols: equalWeights(cur.gridCols), gridRows: equalWeights(cur.gridRows) };
  else next = {
    split: 0.5, spotlight: 0.62,
    spotlightRows: equalWeights(cur.spotlightRows),
    gridCols: equalWeights(cur.gridCols),
    gridRows: equalWeights(cur.gridRows),
  };
  saveSplitRatios(next);
}
export function equalizeSplitRatios(mode?: Parameters<typeof resetSplitRatios>[0]) {
  resetSplitRatios(mode);
}

export const isDraft = (k: string) => k.startsWith('draft:');

function saveLayout() {
  const real = (a: string[]) => a.filter((k) => !isDraft(k));
  lsSet('capataz.layout', JSON.stringify({
    tabs: real(tabs.value),
    panes: real(panes.value),
    focused: isDraft(focused.value) ? '' : focused.value,
    mode: layoutMode.value,
  }));
}
effect(() => { tabs.value; panes.value; focused.value; layoutMode.value; saveLayout(); });

/** Folder and project of the session in focus, which a new session takes; null without one in focus. */
function focusedSessionPlace(): { path: string | null; workspaceId: string | null } | null {
  const f = focused.value;
  if (!f || !tabs.value.includes(f)) return null;
  const d = drafts.value[f];
  if (d) return { path: sessionFolder(f), workspaceId: d.workspaceId ?? null };
  const t = threadOfKey(f);
  if (!t) return null;
  return { path: sessionFolder(f), workspaceId: threadMetaMap.value[t.rootId]?.workspaceId ?? t.last.workspaceId ?? null };
}

/**
 * Opens a new session. Without a folder and a project given, it takes those of the session in focus (a session
 * without a folder gives one without a folder); with nothing in focus, the active project as before.
 */
export function newSession(projectPath?: string | null, opts?: { workspaceId?: string | null; baseRef?: string | null; initialPrompt?: string | null; defaultMode?: 'code' | 'chat' | null; noFolder?: boolean }) {
  const key = `draft:${++draftCounter}`;
  const inherited = projectPath === undefined && !opts?.workspaceId && !opts?.noFolder ? focusedSessionPlace() : null;
  const workspaceId = inherited ? inherited.workspaceId : opts?.workspaceId ?? null;
  const noFolder = !!opts?.noFolder || (!!inherited && !inherited.path);
  // A workspace never borrows the folder of another project: without its own folder it has none.
  const path = noFolder ? null
    : inherited ? inherited.path
      : opts?.workspaceId ? (projectPath ?? null) : (projectPath ?? activeProject.value ?? projectList.value[0]?.path ?? null);
  const defaultMode = opts?.defaultMode
    ?? (workspaceId ? workspaces.value.find((w) => w.workspace.id === workspaceId)?.workspace.defaultMode ?? null : null);
  drafts.value = {
    ...drafts.value,
    [key]: { projectPath: path, ...(noFolder ? { noFolder: true } : {}), workspaceId, baseRef: opts?.baseRef ?? null, initialPrompt: opts?.initialPrompt ?? null, defaultMode },
  };
  if (opts?.initialPrompt) {
    setDraftText(key, opts.initialPrompt);
  }
  openSession(key);
  if (path) ensureProject(path);
}

// ---------------------------------------------------------------- folder of a session
/**
 * Folder picked for the next message of a thread: a path changes the folder, null takes it out. Sent as `repoPath`
 * or `detachRepo` with that message and dropped once it is accepted. A draft keeps its folder in the draft itself.
 */
export const folderChanges = signal<Record<string, string | null>>({});

/** The folder the next message of a session uses: null for a conversation without a folder. */
export function sessionFolder(k: string): string | null {
  const d = drafts.value[k];
  if (d) return d.noFolder ? null : d.projectPath ?? null;
  if (k in folderChanges.value) return folderChanges.value[k];
  return threadLeaf(k)?.repoPath || null;
}

/** The folder change waits for the next message: undefined when there is none. */
export const pendingFolderChange = (k: string): string | null | undefined =>
  k in folderChanges.value ? folderChanges.value[k] : undefined;

/** Picks (path) or takes out (null) the folder of a session. On a thread it goes with the next message. */
export function setSessionFolder(k: string, path: string | null) {
  const d = drafts.value[k];
  if (d) {
    drafts.value = { ...drafts.value, [k]: { ...d, projectPath: path, noFolder: path === null } };
    if (path) { activeProject.value = path; ensureProject(path); }
  } else {
    const current = threadLeaf(k)?.repoPath || null;
    const { [k]: _, ...rest } = folderChanges.value;
    const same = path === null ? current === null : !!current && norm(current) === norm(path);
    folderChanges.value = same ? rest : { ...rest, [k]: path };
    if (path) ensureProject(path);
  }
  if (path !== null && getPaneMode(k) !== 'read' && panePrefs.value[k]?.options?.webSearch) {
    setPaneOptions(k, { webSearch: false });
  }
}

export const FOLDER_LOCKED: string = tr('shell.store.folderLocked');
export const NEEDS_FOLDER: string = tr('shell.store.needsFolder');

/**
 * The delivery the next message of a thread would carry and that is not merged nor discarded yet: the last request
 * that completed with changes. Questions, chats, requests without changes and unfinished ones carry the one before.
 */
export function pendingDelivery(t: Thread | null): JobSummary | null {
  if (!t) return null;
  for (let i = t.jobs.length - 1; i >= 0; i--) {
    const s = liveSummary(t.jobs[i]);
    if (s.status !== 'completed' || !s.integrationBranch || s.noChanges || s.question || s.chat) continue;
    return isMerged(s.id) || isDiscarded(s.id) ? null : s;
  }
  return null;
}

/** Why the folder of a session cannot change now; null when it can. */
export function folderLock(k: string): string | null {
  const t = shownThread(k);
  const leaf = t?.jobs.at(-1);
  if (!leaf || !canContinue(liveSummary(leaf))) return null;
  return pendingDelivery(t) ? FOLDER_LOCKED : null;
}

export function setLayoutMode(mode: LayoutMode) {
  projectsOpen.value = false;
  statsOpen.value = false;
  boardOpen.value = false;
  settingsOpen.value = false;
  maximizedPane.value = null;
  const cur = (focused.value && panes.value.includes(focused.value) ? focused.value : panes.value[0]) ?? '';
  if (mode === 'single') {
    if (cur) { panes.value = [cur]; focused.value = cur; }
    layoutMode.value = 'single';
    return;
  }
  const limit = mode === 'split' ? 2 : mode === 'spotlight' ? 4 : MAX_PANES;
  // Keep focused first for Spotlight so it sits in the main slot; otherwise keep order with focused included.
  const base = cur ? [cur, ...panes.value.filter((k) => k !== cur)] : [...panes.value];
  let next = unique(base).slice(0, limit);
  if (next.length < 2) {
    const fillTarget = mode === 'split' ? 2 : Math.min(limit, 4);
    for (const t of tabs.value) {
      if (next.length >= fillTarget) break;
      if (!next.includes(t)) next = [...next, t];
    }
  }
  panes.value = next;
  if (cur && next.includes(cur)) focused.value = cur;
  else if (next[0]) focused.value = next[0];
  layoutMode.value = mode;
}

export function promotePane(key: string) {
  if (!panes.value.includes(key)) return;
  panes.value = [key, ...panes.value.filter((k) => k !== key)];
  focused.value = key;
  markRead(key);
  maximizedPane.value = null;
}

export function toggleMaximize(key: string) {
  if (!panes.value.includes(key)) return;
  focused.value = key;
  markRead(key);
  maximizedPane.value = maximizedPane.value === key ? null : key;
}

export function addToGrid(key: string) {
  openSession(key, true);
  if (panes.value.length >= 2 && layoutMode.value === 'single') {
    layoutMode.value = panes.value.length === 2 ? 'split' : 'grid';
  }
}

/** A request a session was asked to show, and the words searched for in its answer. Each asking is a new object. */
export const revealed = signal<{ k: string; id: string; words: string[] } | null>(null);

/**
 * Shows the session a job belongs to, reading it first when it is not in the list; false when it no longer exists.
 * A job of another version, or found by a search, is brought to the screen; the last one of the conversation opens as usual.
 * With `address`, the id of a first request is the session's own, whichever version it shows.
 */
export async function openJobSession(id: string, words: string[] = [], address = false): Promise<boolean> {
  if (!threadOfJob.value.has(id)) await loadExtra(id);
  const thread = threadOfJob.value.get(id);
  if (!thread) return false;
  const k = thread.rootId;
  if (address && k === id) { openSession(k); return true; }
  if (!shownThread(k)?.jobs.some((j) => j.id === id)) setThreadPoint(k, { id });
  if (words.length || threadLeaf(k)?.id !== id) revealed.value = { k, id, words };
  openSession(k);
  return true;
}

/** Shows a session: focuses it when visible, otherwise puts it in the focused pane (or adds it with `side`). */
export function openSession(key: string, side = false) {
  statsOpen.value = false;
  boardOpen.value = false;
  settingsOpen.value = false;
  projectsOpen.value = false;
  workspaceHubId.value = null;
  markRead(key);
  if (maximizedPane.value && maximizedPane.value !== key) maximizedPane.value = null;
  if (!tabs.value.includes(key)) tabs.value = [...tabs.value, key];
  const repo = threadOfKey(key)?.last.repoPath ?? drafts.value[key]?.projectPath;
  if (repo) activeProject.value = repo;
  if (panes.value.includes(key)) { focused.value = key; return; }
  if (!panes.value.length) panes.value = [key];
  else if (side && panes.value.length < MAX_PANES) {
    const next = [...panes.value, key];
    panes.value = next;
    if (layoutMode.value === 'single') layoutMode.value = next.length === 2 ? 'split' : 'grid';
    else if (layoutMode.value === 'split' && next.length > 2) layoutMode.value = 'grid';
    else if (layoutMode.value === 'spotlight' && next.length > 4) layoutMode.value = 'grid';
  } else {
    const i = Math.max(0, panes.value.indexOf(focused.value));
    const old = panes.value[i];
    panes.value = panes.value.map((k, n) => (n === i ? key : k));
    // A replaced draft with nothing typed has nothing to keep: drop its tab too.
    if (old && isDraft(old) && old !== key && !getDraftText(old).trim() && !getAttachments(old).length) {
      tabs.value = tabs.value.filter((k) => k !== old);
      const { [old]: _, ...rest } = drafts.value;
      drafts.value = rest;
    }
  }
  focused.value = key;
}

export function closePane(key: string) {
  if (panes.value.length < 2) return;
  const i = panes.value.indexOf(key);
  const next = panes.value.filter((k) => k !== key);
  panes.value = next;
  if (maximizedPane.value === key) maximizedPane.value = null;
  if (focused.value === key) focused.value = next[Math.min(i, next.length - 1)];
  if (next.length <= 1) layoutMode.value = 'single';
}

export function closeTab(key: string) {
  const i = tabs.value.indexOf(key);
  tabs.value = tabs.value.filter((k) => k !== key);
  if (isDraft(key)) { const { [key]: _, ...rest } = drafts.value; drafts.value = rest; setAttachments(key, []); }
  if (maximizedPane.value === key) maximizedPane.value = null;
  if (panes.value.includes(key)) {
    const at = panes.value.indexOf(key);
    const rest = panes.value.filter((k) => k !== key);
    if (rest.length) {
      panes.value = rest;
      if (focused.value === key) focused.value = rest[Math.min(at, rest.length - 1)];
      if (rest.length <= 1) layoutMode.value = 'single';
    } else {
      layoutMode.value = 'single';
      const next = tabs.value[Math.min(i, tabs.value.length - 1)];
      if (next) { panes.value = [next]; focused.value = next; } else newSession();
    }
  }
}

function replaceKey(from: string, to: string) {
  if (from === to) return;
  const swap = (a: string[]) => unique(a.map((k) => (k === from ? to : k)));
  tabs.value = swap(tabs.value);
  panes.value = swap(panes.value);
  if (focused.value === from) focused.value = to;
  if (maximizedPane.value === from) maximizedPane.value = to;
  if (panePrefs.value[from]) {
    const { [from]: moving, ...rest } = panePrefs.value;
    panePrefs.value = { ...rest, [to]: moving };
  }
  if (draftTexts.value[from] !== undefined) {
    const { [from]: txt, ...rest } = draftTexts.value;
    draftTexts.value = { ...rest, [to]: txt };
  }
  if (draftAttachments.value[from]) {
    const moving = getAttachments(from);
    setAttachments(from, []);
    setAttachments(to, [...getAttachments(to), ...moving]);
  }
  if (queuedPrompts.value[from]) {
    const { [from]: q, ...rest } = queuedPrompts.value;
    queuedPrompts.value = { ...rest, [to]: [...(rest[to] ?? []), ...q] };
  }
  if (from in folderChanges.value) {
    const { [from]: change, ...rest } = folderChanges.value;
    folderChanges.value = { ...rest, [to]: change };
  }
  if (isDraft(from)) { const { [from]: _, ...rest } = drafts.value; drafts.value = rest; }
}

/** The thread a session shows (null for a draft or while it is still loading). */
export function threadOfKey(key: string): Thread | null {
  return threadOfJob.value.get(key) ?? null;
}

/** The version of the conversation each session shows; without one, the line with the newest request. */
export const threadPoints = signal<Record<string, ThreadPoint>>({});
export function setThreadPoint(k: string, point: ThreadPoint | null) {
  const { [k]: _, ...rest } = threadPoints.value;
  threadPoints.value = point ? { ...rest, [k]: point } : rest;
}

/** What a session shows of its thread, and the versions of each request. */
export function viewOfKey(k: string) {
  const t = threadOfKey(k);
  return t ? threadView(t, threadPoints.value[k]) : null;
}

/** The thread with only the requests the session shows (null like `threadOfKey`). */
export function shownThread(k: string): Thread | null {
  const t = threadOfKey(k);
  return t && { ...t, jobs: viewOfKey(k)!.jobs };
}

/** The request the next message of a session continues: the last one it shows. */
export const threadLeaf = (k: string): JobSummary | null => viewOfKey(k)?.jobs.at(-1) ?? null;

export async function restoreLayout() {
  const saved = readSavedLayout();
  const hash = SESSION_HASH.exec(location.hash);
  const wanted = unique([...(saved.tabs ?? []), ...(hash ? [decodeURIComponent(hash[1])] : [])]);
  const valid: string[] = [];
  for (const id of wanted) {
    if (!threadOfJob.value.has(id)) await loadExtra(id);
    const t = threadOfJob.value.get(id);
    if (t && !valid.includes(t.rootId)) valid.push(t.rootId);
  }
  // The address of a request of another version opens that version.
  const named = hash ? decodeURIComponent(hash[1]) : '';
  const namedRoot = threadOfJob.value.get(named)?.rootId;
  if (namedRoot && namedRoot !== named && !shownThread(namedRoot)!.jobs.some((j) => j.id === named)) setThreadPoint(namedRoot, { id: named });
  tabs.value = valid;
  const visible = (saved.panes ?? []).map((k) => threadOfJob.value.get(k)?.rootId).filter((k): k is string => !!k && valid.includes(k));
  let pane = unique(visible).slice(0, MAX_PANES);
  const target = namedRoot ?? null;
  if (target) pane = unique([target, ...pane]).slice(0, MAX_PANES);
  if (!pane.length && valid.length) pane = [valid[0]];
  if (pane.length) {
    panes.value = pane;
    focused.value = target ?? (saved.focused && pane.includes(saved.focused) ? saved.focused : pane[0]);
    const savedMode = saved.mode && VALID_MODES.includes(saved.mode) ? saved.mode : null;
    if (pane.length <= 1) layoutMode.value = 'single';
    else if (savedMode && savedMode !== 'single') layoutMode.value = savedMode;
    else layoutMode.value = pane.length === 2 ? 'split' : 'grid';
  } else {
    layoutMode.value = 'single';
    // The empty session made at startup must not leave the screen the address asked for.
    // Batched: an intermediate state would rewrite the address (and add a history entry).
    batch(() => {
      const stats = statsOpen.value;
      const board = boardOpen.value;
      const settings = settingsOpen.value;
      const projects = projectsOpen.value;
      const hub = workspaceHubId.value;
      newSession();
      projectsOpen.value = projects;
      statsOpen.value = stats;
      boardOpen.value = board;
      settingsOpen.value = settings;
      workspaceHubId.value = hub;
    });
  }
}

// ---------------------------------------------------------------- composer preferences (per-pane + defaults)
const stored = <T extends string>(key: string, valid: readonly T[]): T | 'auto' => valid.find((v) => v === lsGet(key)) ?? 'auto';
export const planChoice = signal<PlanChoice>(stored('capataz.planChoice', ['plan-only', 'plan', 'direct']));
export function setPlan(v: PlanChoice) { planChoice.value = v; lsSet('capataz.planChoice', v); }
export const workerChoice = signal<WorkerChoice>(lsGet('capataz.worker') || 'auto');
export function setWorker(v: WorkerChoice) { workerChoice.value = v; lsSet('capataz.worker', v); }

export interface PanePref { mode?: ModeChoice; plan?: PlanChoice; worker?: WorkerChoice; options?: RequestOptions; kind?: Kind }
export const panePrefs = signal<Record<string, PanePref>>({});
/** An old conversation (its last request a chat) and a draft of a project declared as chat open with the lock on. */
function defaultPaneMode(k: string): ModeChoice {
  const leaf = threadLeaf(k);
  if (leaf) return leaf.chat === true ? 'read' : 'auto';
  return drafts.value[k]?.defaultMode === 'chat' ? 'read' : 'auto';
}
export const getPaneMode = (k: string): ModeChoice => panePrefs.value[k]?.mode ?? defaultPaneMode(k);
export const setPaneMode = (k: string, mode: ModeChoice) => {
  const cur = panePrefs.value[k];
  const clearWebSearch = !!cur?.options?.webSearch && mode !== 'read' && (mode === 'change' || !!sessionFolder(k));
  panePrefs.value = {
    ...panePrefs.value,
    [k]: {
      ...cur,
      mode,
      ...(clearWebSearch ? { options: { ...cur.options, webSearch: false } } : {}),
    },
  };
};
export const getPanePlan = (k: string): PlanChoice => panePrefs.value[k]?.plan ?? planChoice.value;
/** The plan a session uses: without a folder only a plan picked in the session counts, never the saved default. */
export const getSessionPlan = (k: string): PlanChoice =>
  sessionFolder(k) ? getPanePlan(k) : panePrefs.value[k]?.plan ?? 'auto';
export const setPanePlan = (k: string, plan: PlanChoice) => {
  const cur = panePrefs.value[k];
  const clearWebSearch = !!cur?.options?.webSearch && plan !== 'auto' && getPaneMode(k) !== 'read';
  panePrefs.value = {
    ...panePrefs.value,
    [k]: {
      ...cur,
      plan,
      ...(clearWebSearch ? { options: { ...cur.options, webSearch: false } } : {}),
    },
  };
};
/** The single mode menu of the composer: one choice writes both the mode and the plan. */
export const setPaneTurn = (k: string, turn: TurnMode) => {
  const cur = panePrefs.value[k];
  const clearWebSearch = !!cur?.options?.webSearch && turn !== 'talk' && (turn !== 'auto' || !!sessionFolder(k));
  panePrefs.value = {
    ...panePrefs.value,
    [k]: {
      ...cur,
      ...fromTurnMode(turn),
      ...(clearWebSearch ? { options: { ...cur.options, webSearch: false } } : {}),
    },
  };
};
export const getPaneWorker = (k: string): WorkerChoice => panePrefs.value[k]?.worker ?? workerChoice.value;
export const setPaneWorker = (k: string, worker: WorkerChoice) => {
  panePrefs.value = { ...panePrefs.value, [k]: { ...panePrefs.value[k], worker } };
};

/** The kind of delivery asked for in a session with a folder. */
export const getPaneKind = (k: string): Kind => panePrefs.value[k]?.kind ?? 'code';
export const setPaneKind = (k: string, kind: Kind) => {
  panePrefs.value = { ...panePrefs.value, [k]: { ...panePrefs.value[k], kind } };
};

export const getPaneOptions = (k: string): RequestOptions => panePrefs.value[k]?.options ?? {};
export const setPaneOptions = (k: string, patch: RequestOptions) => {
  const options = { ...panePrefs.value[k]?.options, ...patch };
  if (options.profile?.trim() && options.webSearch) options.webSearch = false;
  panePrefs.value = { ...panePrefs.value, [k]: { ...panePrefs.value[k], options } };
};

export const draftTexts = signal<Record<string, string>>({});
export const getDraftText = (k: string) => draftTexts.value[k] ?? '';
export const setDraftText = (k: string, text: string) => {
  if (!text && draftTexts.value[k] === undefined) return;
  draftTexts.value = { ...draftTexts.value, [k]: text };
};

// ---------------------------------------------------------------- attachments of the message being written
/** `saved`: a copy was also kept in the project. */
export interface DraftAttachment extends Attachment { saved?: boolean }
export const draftAttachments = signal<Record<string, DraftAttachment[]>>({});
export const getAttachments = (k: string): DraftAttachment[] => draftAttachments.value[k] ?? [];
export function setAttachments(k: string, list: DraftAttachment[]) {
  if (!list.length && !draftAttachments.value[k]) return;
  const { [k]: _, ...rest } = draftAttachments.value;
  draftAttachments.value = list.length ? { ...rest, [k]: list } : rest;
}

const sameAttachment = (a: Attachment, b: Attachment) => a.name === b.name && a.text === b.text;
export const removeAttachment = (k: string, item: Attachment) =>
  setAttachments(k, getAttachments(k).filter((a) => !sameAttachment(a, item)));
export const markAttachmentSaved = (k: string, item: Attachment) =>
  setAttachments(k, getAttachments(k).map((a) => (sameAttachment(a, item) ? { ...a, saved: true } : a)));

/** Why these attachments cannot be sent together; null when they fit. */
export function attachmentsProblem(list: readonly Attachment[]): string | null {
  const total = list.reduce((n, a) => n + a.text.length, 0);
  if (total <= ATTACH_LIMIT) return null;
  return tr('shell.store.attachmentsTotal', { total: total.toLocaleString(locale()), limit: ATTACH_LIMIT.toLocaleString(locale()) });
}

/** Reads files into the attachments of a session. Returns why each refused file was left out. */
export async function addAttachments(k: string, files: readonly { name: string; size: number; text(): Promise<string> }[]): Promise<string[]> {
  const refused: string[] = [];
  const limit = ATTACH_LIMIT.toLocaleString(locale());
  for (const file of files) {
    // The type is checked before the file is read; a UTF-8 character takes up to 4 bytes.
    const wrongType = canAttach(file.name, 'x');
    if (wrongType) { refused.push(wrongType); continue; }
    if (file.size > ATTACH_LIMIT * 4) { refused.push(tr('shell.store.fileTooBig', { limit, name: file.name })); continue; }
    let text: string;
    try { text = await file.text(); } catch { refused.push(tr('shell.store.fileUnreadable', { name: file.name })); continue; }
    const why = canAttach(file.name, text);
    if (why) { refused.push(why); continue; }
    // Read again after the await: other files may have come in meanwhile.
    const list = getAttachments(k);
    const item = { name: file.name, text };
    if (list.some((a) => sameAttachment(a, item))) continue;
    if (attachmentsProblem([...list, item])) { refused.push(tr('shell.store.wouldExceed', { name: file.name, limit })); continue; }
    setAttachments(k, [...list, item]);
  }
  return refused;
}

export interface QueuedPrompt {
  text: string;
  /** Files sent along with the text; joined to it only when the message leaves. */
  attachments?: DraftAttachment[];
  mode: ModeChoice;
  planOverride?: PlanChoice;
  workerOverride?: WorkerChoice;
  /** Cross-model review asked with /revisar. */
  review?: boolean;
  options?: RequestOptions;
}
function readQueued(): Record<string, QueuedPrompt[]> {
  try {
    const parsed = JSON.parse(lsGet('capataz.queued') || '{}');
    const out: Record<string, QueuedPrompt[]> = {};
    for (const [k, v] of Object.entries(parsed as Record<string, QueuedPrompt | QueuedPrompt[]>)) {
      if (isDraft(k)) continue;
      // The first version kept a single message per thread.
      const list = (Array.isArray(v) ? v : [v]).filter((q) => q && typeof q.text === 'string' && q.text);
      if (list.length) out[k] = list;
    }
    return out;
  } catch { return {}; }
}
/** Kept in this browser: a reload does not lose the messages waiting behind a running request. */
export const queuedPrompts = signal<Record<string, QueuedPrompt[]>>(readQueued());
effect(() => { lsSet('capataz.queued', JSON.stringify(queuedPrompts.value)); });
export function queuePrompt(k: string, item: QueuedPrompt) {
  queuedPrompts.value = { ...queuedPrompts.value, [k]: [...(queuedPrompts.value[k] ?? []), item] };
}
export function removeQueuedPrompt(k: string, index: number) {
  const list = queuedPrompts.value[k];
  if (!list || index < 0 || index >= list.length) return;
  const { [k]: _, ...rest } = queuedPrompts.value;
  const next = list.filter((_q, i) => i !== index);
  queuedPrompts.value = next.length ? { ...rest, [k]: next } : rest;
}
export function clearQueuedPrompts(k: string) {
  if (!queuedPrompts.value[k]) return;
  const { [k]: _, ...rest } = queuedPrompts.value;
  queuedPrompts.value = rest;
}

/** The queue of the thread is being sent (one message at a time). */
export const autoSending = signal<Record<string, boolean>>({});
function setAutoSending(k: string, on: boolean) {
  if (!!autoSending.value[k] === on) return;
  const { [k]: _, ...rest } = autoSending.value;
  autoSending.value = on ? { ...rest, [k]: true } : rest;
}

/** Send error to show in the pane of a thread (the text stays in the draft). */
export const paneErrors = signal<Record<string, string>>({});
export function setPaneError(k: string, text: string) {
  if (!text) {
    if (paneErrors.value[k] === undefined) return;
    const { [k]: _, ...rest } = paneErrors.value;
    paneErrors.value = rest;
    return;
  }
  paneErrors.value = { ...paneErrors.value, [k]: text };
}

export const CMDS = [
  { name: 'planejar', desc: tr('shell.store.cmd.planejar'), arg: true },
  { name: 'executar', desc: tr('shell.store.cmd.executar') },
  { name: 'sem-plano', desc: tr('shell.store.cmd.semPlano'), arg: true },
  { name: 'pergunta', desc: tr('shell.store.cmd.pergunta'), arg: true },
  { name: 'revisar', desc: tr('shell.store.cmd.revisar'), arg: true },
  { name: 'diff', desc: tr('shell.store.cmd.diff') },
  { name: 'sincronizar', desc: tr('shell.store.cmd.sincronizar') },
  { name: 'merge', desc: tr('shell.store.cmd.merge') },
  { name: 'descartar', desc: tr('shell.store.cmd.descartar') },
  { name: 'retomar', desc: tr('shell.store.cmd.retomar') },
  { name: 'corrigir', desc: tr('shell.store.cmd.corrigir'), arg: true },
  { name: 'cancelar', desc: tr('shell.store.cmd.cancelar') },
  { name: 'separar', desc: tr('shell.store.cmd.separar'), arg: false },
  { name: 'novo', desc: tr('shell.store.cmd.novo') },
] as const;

// ---------------------------------------------------------------- actions on jobs
export interface Dialog { text: string; okLabel: string; danger?: boolean; onOk: () => void }
export const dialog = signal<Dialog | null>(null);

/** Requests whose answer never came, by where they were written: the same one sent again keeps its key. */
const unanswered = new Map<string, { request: string; idempotencyKey: string }>();

// Not randomUUID: over plain http from another device the browser does not offer it.
const newKey = () => [...crypto.getRandomValues(new Uint8Array(16))].map((b) => b.toString(16).padStart(2, '0')).join('');

/**
 * Creates a request once, even when the connection drops before the answer: it is asked again with the same key, and the server
 * returns the request it already has. `key` says where it was written (a session, a draft).
 */
export async function createRequest(key: string, body: JobBody): Promise<JobState> {
  const request = JSON.stringify(body);
  const before = unanswered.get(key);
  const idempotencyKey = before?.request === request ? before.idempotencyKey : newKey();
  unanswered.set(key, { request, idempotencyKey });
  for (let tries = 1; ; tries++) {
    try {
      const created = await postJson<JobState>('/jobs', { ...body, idempotencyKey });
      unanswered.delete(key);
      return created;
    } catch (e) {
      if (!isLostAnswer(e)) { unanswered.delete(key); throw e; }
      if (tries === 3) throw new Error(tr('shell.store.noAnswer'));
      await new Promise((r) => setTimeout(r, 1000 * tries));
    }
  }
}

export async function sendPrompt(
  key: string,
  text: string,
  mode: ModeChoice = 'auto',
  planOverride?: PlanChoice,
  workerOverride?: WorkerChoice,
  review?: boolean,
  options?: RequestOptions,
  keepDraft = false,
  attachments: readonly Attachment[] = [],
): Promise<string> {
  const tooBig = attachmentsProblem(attachments);
  if (tooBig) throw new Error(tooBig);
  const prompt = withAttachments(text, [...attachments]);
  const draftAtStart = getDraftText(key);
  const thread = threadOfKey(key);
  const leaf = threadLeaf(key);
  const last = leaf ? liveSummary(leaf) : null;
  if (last && !last.isTerminal || thread && !liveSummary(thread.last).isTerminal) throw new Error(tr('shell.store.requestRunning'));

  // Only explicit choices go in the body; whatever is missing the server decides.
  const opts = options ?? getPaneOptions(key);
  const profile = opts.profile?.trim();
  // The folder decides the kind of the message: without one it is a conversation (chat), with one the mode does.
  const folder = sessionFolder(key);
  const change = pendingFolderChange(key);
  const read = !profile && mode === 'read';
  if (folder && !read && !attachments.length && await tryLocalGit(folder, prompt)) return key;
  const plan = profile ? 'plan' : planOverride ?? getSessionPlan(key);
  const worker = workerOverride ?? getPaneWorker(key);
  if (!folder && (profile || !read && (mode === 'change' || plan !== 'auto' || review))) throw new Error(NEEDS_FOLDER);
  // A race does not plan: it takes neither a plan nor "plan only".
  const race = folder && !read && opts.race && opts.race >= 2 && plan !== 'plan-only' && plan !== 'plan' ? opts.race : 0;
  const body: JobBody = folder
    ? { prompt, chat: false, origin: { channel: 'ui' }, ...turnBody(profile ? 'change' : mode, plan, race) }
    : { prompt, chat: true, origin: { channel: 'ui' } };
  if (review) body.review = true;
  if (folder && !read) Object.assign(body, kindBody(getPaneKind(key)));
  // The workers see what is not committed in the folder; merging the result leaves it uncommitted.
  if (folder && !read) body.includeUncommitted = true;
  if (race) body.race = race;
  if (folder && !read && opts.reproTest) body.reproTest = true;
  if (opts.webSearch && !profile && !review && (!folder || read)) {
    if (worker !== 'auto' && worker !== 'claude') throw new Error(tr('session.composer.noWeb'));
    body.webSearch = true;
  }
  if (opts.model?.trim()) body.model = opts.model.trim();
  if (opts.effort) body.effort = opts.effort;
  if (profile) body.profile = profile;
  if (opts.approval) body.approval = opts.approval;
  // Absent inherits the workspace's MCPs; an empty array disables them for this turn.
  if (opts.mcpServers !== undefined) body.mcpServers = opts.mcpServers;
  if (worker !== 'auto') body.allowedWorkers = [worker];
  /**
   * The folder of a request: a repository, or one without git the user accepted; the commands go along unless the
   * message only talks.
   */
  const useFolder = async (path: string) => {
    const info = (await ensureProject(path)) ?? null;
    if (!info) throw new Error(tr('shell.store.projectUnreadable'));
    if (!info.isRepo) {
      if (!folderAccepted(info.path)) throw new Error(tr('shell.shared.notRepo'));
      body.adoptFolder = true;
    }
    body.repoPath = info.path;
    if (!read && info.testCommand) body.testCommand = info.testCommand;
    if (!read && info.buildCommand) body.buildCommand = info.buildCommand;
  };
  if (last && canContinue(last)) {
    body.continuesFrom = last.id;
    if (change === null) body.detachRepo = true;
    else if (change) await useFolder(change);
    // After a failure the commands may have been fixed: the current ones of the project count.
    else if (!read && (last.status === 'failed' || last.status === 'cancelled') && last.repoPath) {
      const info = await ensureProject(last.repoPath);
      if (info?.testCommand) body.testCommand = info.testCommand;
      if (info?.buildCommand) body.buildCommand = info.buildCommand;
    }
  } else {
    const draft = drafts.value[key];
    const workspaceId = draft?.workspaceId ?? null;
    if (folder) await useFolder(folder);
    if (workspaceId) body.workspaceId = workspaceId;
    // Without this the server would fill in the folder of the project.
    if (workspaceId && !folder) body.detachRepo = true;
    if (folder && draft?.baseRef) body.baseRef = draft.baseRef;
  }
  const s = await createRequest(key, body);
  // The line with the newest request is the one just sent to.
  setThreadPoint(key, null);
  // The folder change went with this message: the thread has it from now on.
  if (key in folderChanges.value) { const { [key]: _, ...rest } = folderChanges.value; folderChanges.value = rest; }
  // Known as running from now on: if it is already over in the next list, that still counts as a transition.
  prevTerminal.set(s.id, s.isTerminal);
  extra.value = { ...extra.value, [s.id]: summaryOf(s) };
  patchJob(s.id, (d) => ({ ...d, j: s }));
  // The draft is cleared only if it is still what was sent: what the user typed meanwhile is kept.
  if (!keepDraft && getDraftText(key) === draftAtStart) setDraftText(key, '');
  // Only what was sent leaves; a file attached meanwhile waits for the next message.
  if (attachments.length) setAttachments(key, getAttachments(key).filter((a) => !attachments.some((sent) => sameAttachment(a, sent))));
  await refreshJobs();
  const root = threadOfJob.value.get(s.id)?.rootId ?? s.id;
  replaceKey(key, root);
  // A race and a reproduction test are for one request; the next message starts without them.
  if (panePrefs.value[root]?.options?.race || panePrefs.value[root]?.options?.reproTest) setPaneOptions(root, { race: 0, reproTest: false });
  refreshHeader();
  // The key the session has from now on (a draft becomes its thread): where `modeAfterSend` applies.
  return root;
}

/** What the server answers to a correction: the subtask it went to and how (turn_interrupt, session_cancel or restart). */
export interface SteerResult { subtaskId: string; taskId: string; method: string }

/** Sends a correction to a running worker without cancelling the job; without a subtask, the one scheduled last. */
export async function steerJob(id: string, text: string, subtaskId?: string): Promise<SteerResult> {
  const path = '/jobs/' + encodeURIComponent(id)
    + (subtaskId ? '/subtasks/' + encodeURIComponent(subtaskId) : '') + '/steer';
  const res = await postJson<SteerResult>(path, { text });
  refreshJob(id).catch(() => { /* the event stream catches up */ });
  return res;
}

/** Answers one MCP action that waits for the user. */
export async function decideApproval(jobId: string, approvalId: string, allow: boolean) {
  try {
    await postJson('/jobs/' + encodeURIComponent(jobId) + '/approvals/' + encodeURIComponent(approvalId), { allow });
  } finally {
    // Also after an error: the request may have been answered in another window, or have expired.
    await refreshJob(jobId);
    refreshJobs();
  }
}

/** Answers one question of a running worker. */
export async function replyQuestion(jobId: string, questionId: string, answer: string): Promise<void> {
  try {
    await postJson('/jobs/' + encodeURIComponent(jobId) + '/questions/' + encodeURIComponent(questionId) + '/reply', { answer });
  } finally {
    // Also after an error: the question may have been answered in another window, or have expired.
    await refreshJob(jobId);
    refreshJobs();
  }
}

/** Stops the running attempt of a subtask and runs it again, with another worker, model or effort if given. */
export async function retrySubtask(
  jobId: string, subtaskId: string, opts: { worker?: string; model?: string; effort?: string; fromScratch?: boolean },
): Promise<void> {
  await postJson('/jobs/' + encodeURIComponent(jobId) + '/subtasks/' + encodeURIComponent(subtaskId) + '/retry', opts);
  refreshJob(jobId).catch(() => { /* the event stream catches up */ });
}

export async function cancelJob(id: string) {
  await api('/jobs/' + encodeURIComponent(id) + '/cancel', { method: 'POST' });
  await refreshJob(id);
  refreshJobs();
}

export async function pauseJob(id: string) {
  try {
    await api('/jobs/' + encodeURIComponent(id) + '/pause', { method: 'POST' });
  } catch (e) {
    // 409: it ended by itself meanwhile; reading it again shows how.
    if (!(e instanceof ApiError) || e.status !== 409) throw e;
  }
  await refreshJob(id);
  refreshJobs();
}

/** Starts a job that waits for others without waiting any longer. */
export async function releaseJob(id: string) {
  await api('/jobs/' + encodeURIComponent(id) + '/release', { method: 'POST' });
  await refreshJob(id);
  refreshJobs();
}

/** Pushes the integration branch and opens (or updates) its pull request. */
export async function openPullRequest(id: string) {
  try {
    await sendJson('POST', '/jobs/' + encodeURIComponent(id) + '/pr', {});
  } catch (e) {
    if (!(e instanceof ApiError)) throw e;
    // The refusal is a PullRequestResponse, whose `message` says why.
    let message = '';
    try { message = JSON.parse(e.body).message || ''; } catch { /* not JSON */ }
    throw new Error(message || e.message);
  }
  await refreshJob(id);
}

export async function resumeJob(id: string) {
  await api('/jobs/' + encodeURIComponent(id) + '/resume', { method: 'POST' });
  closeStream(id);
  await refreshJob(id);
  openStream(id);
  refreshJobs();
}

/** Workers chosen in place of the planned ones, per planned job: jobId -> (subtaskId -> worker). */
export const planWorkers = signal<Record<string, Record<string, string>>>({});
/** Full staged edits shared by the editor and its approval controls. */
export const planDrafts = signal<Record<string, Plan>>({});

export async function editPlan(id: string, plan: Plan) {
  await sendJson('PATCH', '/jobs/' + encodeURIComponent(id) + '/plan', plan);
  await refreshJob(id);
}
/** Picks the worker of one subtask of a plan waiting for approval; `null` goes back to the planned one. */
export function setPlanWorker(jobId: string, subtaskId: string, worker: string | null) {
  const { [subtaskId]: _, ...rest } = planWorkers.value[jobId] ?? {};
  const next = worker ? { ...rest, [subtaskId]: worker } : rest;
  const { [jobId]: __, ...others } = planWorkers.value;
  planWorkers.value = Object.keys(next).length ? { ...others, [jobId]: next } : others;
}

/** Executes the saved plan. `workers` (default: the swaps picked in the plan card) maps subtaskId -> worker. */
export async function executePlan(id: string, workers: Record<string, string> | undefined = planWorkers.value[id]) {
  if (planDrafts.value[id]) await editPlan(id, planDrafts.value[id]);
  const url = '/jobs/' + encodeURIComponent(id) + '/execute';
  if (workers && Object.keys(workers).length > 0) await sendJson('POST', url, { workers });
  else await api(url, { method: 'POST' });
  const { [id]: _done, ...left } = planWorkers.value;
  planWorkers.value = left;
  const { [id]: _draft, ...otherDrafts } = planDrafts.value;
  planDrafts.value = otherDrafts;
  closeStream(id);
  await refreshJob(id);
  openStream(id);
  refreshJobs();
}

export async function discardJob(id: string) {
  await api('/jobs/' + encodeURIComponent(id) + '/discard', { method: 'POST' });
  // The server records job.discarded; the state read back is what marks the job.
  await refreshJob(id);
  refreshJobs();
}

export async function mergeJob(id: string): Promise<MergeResponse> {
  const before = syncMark(id);
  const r = await fetch('/jobs/' + encodeURIComponent(id) + '/merge', { method: 'POST' });
  const text = await r.text();
  let body: any = null;
  try { body = JSON.parse(text); } catch { /* plain text */ }
  const res: MergeResponse = body?.status
    ? body
    : { status: r.status === 404 ? 'not_found' : 'error', message: body?.detail || body?.title || text || `HTTP ${r.status}` };
  if (res.status === 'merged') { await refreshJob(id); refreshJobs(); }
  // The server started a base sync, as the "update base" button does.
  if (res.status === 'outdated') { await refreshJob(id); void watchSync(id, before); }
  return res;
}

/** Tells one end of a sync from another: two in a row may end with the same result, so the last event counts too. */
function syncMark(id: string): string {
  const j = jobData.value[id]?.j;
  return JSON.stringify([j?.lastEventId ?? 0, j?.lastSync ?? null]);
}

const syncWatchers = new Map<string, Promise<void>>();

/** Follows a base sync that runs in the background: reads the job until it is no longer `syncing`. */
function watchSync(id: string, before: string): Promise<void> {
  const running = syncWatchers.get(id);
  if (running) return running;
  const done = new Promise<void>((resolve) => {
    let seenSyncing = false;
    let tries = 0;
    const tick = async () => {
      tries++;
      await refreshJob(id);
      const j = jobData.value[id]?.j;
      if (j?.syncing) seenSyncing = true;
      const changed = syncMark(id) !== before;
      if (!j || (!j.syncing && (seenSyncing || changed)) || tries >= 240) { resolve(); return; }
      setTimeout(tick, 1500);
    };
    setTimeout(tick, 600);
  }).finally(() => { syncWatchers.delete(id); refreshJobs(); });
  syncWatchers.set(id, done);
  return done;
}

/**
 * Starts the base sync (the server answers 202 at once and works in the background) and follows it through the job's
 * `syncing` / `lastSync` until it ends. The screens show `syncing` while it lasts, so nothing waits on this promise.
 */
export async function syncJobBase(id: string): Promise<JobBaseSyncResult> {
  const before = syncMark(id);
  const r = await fetch('/jobs/' + encodeURIComponent(id) + '/sync-base', { method: 'POST' });
  const text = await r.text();
  let body: any = null;
  try { body = JSON.parse(text); } catch { /* plain text */ }
  const status: string | undefined = typeof body?.status === 'string' ? body.status.toLowerCase().replace(/[-\s]/g, '_') : undefined;
  if (r.status === 404 || status === 'not_found') return { status: 'not_found', repaired: false, reason: tr('shell.shared.requestNotFound') };
  if (status === 'running') return { status: 'failed', repaired: false, reason: tr('shell.store.stillRunning') };
  if (!r.ok && status !== 'already_syncing') {
    return { status: 'failed', repaired: false, reason: body?.detail || body?.title || text || `HTTP ${r.status}` };
  }
  await refreshJob(id);
  await watchSync(id, before);
  const sync = jobData.value[id]?.j?.lastSync;
  if (!sync) return { status: 'failed', repaired: false, reason: tr('shell.store.syncNoResult') };
  const { baseCommit, integrationCommit, repaired } = sync;
  // Nothing to bring is recorded as the reason of a sync that verified nothing, but it is not a failure.
  if (sync.reason === SYNC_UP_TO_DATE) return { status: SYNC_UP_TO_DATE, baseCommit, integrationCommit, repaired };
  return { status: sync.reason && !sync.verified ? 'failed' : 'ok', baseCommit, integrationCommit, repaired, reason: sync.reason };
}

export async function fetchDiff(id: string): Promise<string> {
  return (await api('/jobs/' + encodeURIComponent(id) + '/diff')).text();
}

// ---------------------------------------------------------------- startup and polling
export async function start() {
  refreshHeader();
  loadGroups();
  loadWorkers();
  await loadFolders();
  // Load workspaces and thread metadata without blocking initial render
  loadWorkspaces();
  loadThreadMeta();
  await refreshJobs();
  if (!activeProject.value && folders.value.last) activeProject.value = folders.value.last;
  await restoreLayout();
  // Nothing is polled while the tab is hidden; coming back reads everything once. The list is read again even with
  // nothing running here: a job created elsewhere (CLI, MCP, another window) is only known by asking.
  setInterval(() => { if (!document.hidden) { refreshHeader(); refreshJobs(); } }, 15000);
  setInterval(() => {
    if (document.hidden) return;
    refreshHealth();
    const h = health.value;
    if (jobs.value.some((j) => !j.isTerminal) || (h && h !== 'down' && (h.runningJobs ?? 0) > 0)) refreshJobs();
    panes.value.forEach((k) => threadOfKey(k)?.jobs.forEach((s) => {
      const d = jobData.value[s.id]?.j;
      if (d && !d.isTerminal) refreshJob(s.id);
    }));
  }, 5000);
  const resume = () => { if (!document.hidden) { refreshJobs(); refreshHeader(); loadGroups(); } };
  let hiddenAt = 0;
  window.addEventListener('focus', resume);
  document.addEventListener('visibilitychange', () => {
    if (document.hidden) { hiddenAt = Date.now(); return; }
    if (hiddenAt && Date.now() - hiddenAt > 15000) reconnectAll();
    resume();
  });
  // Asked and not assumed: without internet, a server on this machine still answers.
  window.addEventListener('offline', () => { void refreshHealth(); });
  window.addEventListener('online', () => { reconnectAll(); resume(); });
  // A message queued before a reload may be due already.
  Object.keys(queuedPrompts.value).forEach((k) => flushQueued(k));
}
