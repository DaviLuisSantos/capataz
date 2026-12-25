import { Component } from 'preact';
import { useEffect, useLayoutEffect, useMemo, useRef, useState } from 'preact/hooks';
import { buildGroup, callText, checkRuns, decisiveCheck, effectiveKind, failuresLabel, jobKey } from './activity';
import type { ActivityDetail, CheckRun, TimelineGroup, TimelineRow } from './activity';
import { hms } from './derive';
import { providerModelLabel, routeFor, secs } from './fmt';
import { t, tn } from './i18n';
import { activityDetail, activityView, announce, jobData, loadHistory, setActivityDetail, setActivityView } from './store';
import type { JobData } from './store';
import type { JobEvent, JobState, JobSummary, LogLine, Tone, ToolCall } from './types';
import { Dot, Elapsed, Icon } from './ui';

// ---------------------------------------------------------------------------------------------------------------------
// Model of the view

type Filter = 'all' | 'edits' | 'tests' | 'failures';

const FILTERS: [Filter, string, string][] = [
  ['all', t('session.timeline.filterAll'), t('session.timeline.emptyAll')],
  ['edits', t('session.timeline.filterEdits'), t('session.timeline.emptyEdits')],
  ['tests', t('session.timeline.filterTests'), t('session.timeline.emptyTests')],
  ['failures', t('session.timeline.filterFailures'), t('session.timeline.emptyFailures')],
];

const ROW_STEP = 200;
const TAIL = 8;
const NEAR_PX = 40;

const NO_CALLS: Record<string, ToolCall[]> = {};
const NO_LIVE: Record<string, string[]> = {};
const NO_EVENTS: JobEvent[] = [];
const NO_LINES: LogLine[] = [];
const NO_LIST: ToolCall[] = [];

const SUB_STATE: Record<string, [string, Tone]> = {
  succeeded: [t('session.timeline.succeeded'), 'ok'], running: [t('session.timeline.running'), 'run'],
  verifying: [t('session.timeline.verifying'), 'run'], failed: [t('session.timeline.failed'), 'bad'],
  skipped: [t('session.timeline.skipped'), 'muted'], cancelled: [t('session.timeline.cancelled'), 'muted'],
  pending: [t('session.timeline.pending'), 'muted'], queued: [t('session.timeline.queued'), 'muted'],
};
const SUB_ENDED = new Set(['succeeded', 'failed', 'skipped', 'cancelled']);
const NAMES: Record<string, string> = { lead: t('session.timeline.lead'), answer: t('session.timeline.answer'), job: t('session.timeline.request') };
const CHECK_NAMES: Record<CheckRun['kind'], string> = {
  verify: t('session.timeline.test'), jobVerify: t('session.timeline.requestTests'), dependencies: t('session.timeline.dependencies'),
};

/** What the header of a group says. Only primitives, so two of them compare field by field. */
interface GroupMeta {
  id: string;
  title: string;
  label: string;
  tone: Tone;
  who: string;
  running: boolean;
  failed: boolean;
  files: number;
  since: string;
  durationMs: number | null;
}

const timeOf = (iso: string | null | undefined): number => {
  const ms = iso ? Date.parse(iso) : NaN;
  return Number.isNaN(ms) ? 0 : ms;
};

/** Free text from a worker or an event may carry a JSON body: it is cut here, the Console has it whole. */
function noJson(text: string | null | undefined, fallback: string): string {
  const s = text ?? '';
  const at = s.search(/\{\s*["}]|\[\s*[{["]/);
  return (at < 0 ? s : s.slice(0, at).replace(/[\s:,;-]+$/, '')) || fallback;
}

function markText(l: LogLine): string {
  const text = l.subtaskId && l.text.startsWith(l.subtaskId) ? l.text.slice(l.subtaskId.length).replace(/^[:\s]+/, '') : l.text;
  return noJson(text, t('session.timeline.noDetails'));
}

const exitText = (code: number | null | undefined): string => (code === null || code === undefined ? '' : t('session.timeline.exit', { code }));

function checkState(c: CheckRun): [string, Tone] {
  if (c.state === 'running') return [t('session.timeline.running'), 'run'];
  if (c.state === 'ok') return [c.kind === 'dependencies' ? t('session.timeline.installed') : t('session.timeline.passed'), 'ok'];
  return [c.timedOut ? t('session.timeline.timedOut') : t('session.timeline.failed'), 'bad'];
}

function matches(row: TimelineRow, filter: Filter): boolean {
  switch (filter) {
    case 'all': return true;
    case 'edits': return row.type === 'call' && effectiveKind(row.call) === 'edit';
    case 'tests': return row.type === 'check' && row.check.kind !== 'dependencies';
    case 'failures': return (row.type === 'call' && row.call.state === 'error') || (row.type === 'check' && row.check.state === 'error')
      || (row.type === 'mark' && row.line.tone === 'bad');
  }
}

/** The row that decided a failure: the last test run if it failed, otherwise the last failure of any kind. */
function decisiveRow(rows: TimelineRow[]): string | null {
  const key = decisiveCheck(rows);
  if (key) {
    const later = rows.slice(rows.findIndex((r) => r.key === key) + 1);
    if (!later.some((r) => r.type === 'check' && r.check.kind !== 'dependencies' && r.check.state === 'ok')) return key;
  }
  for (let i = rows.length - 1; i >= 0; i--) if (rows[i].type !== 'check' && matches(rows[i], 'failures')) return rows[i].key;
  return null;
}

/** Whether nothing else will happen in a group: its actions still `running` are then shown as `unknown`. */
function groupEnded(key: string, job: JobState | null, jobEnded: boolean): boolean {
  if (jobEnded) return true;
  const s = job?.subtasks.find((x) => x.id === key);
  if (s) return SUB_ENDED.has(s.status);
  return key === 'lead' && !!job && job.status !== 'planning' && job.status !== 'preparing';
}

function metaOf(key: string, group: TimelineGroup, job: JobState | null, jobEnded: boolean): GroupMeta {
  const s = job?.subtasks.find((x) => x.id === key);
  let state: [string, Tone];
  let running: boolean;
  if (s) {
    state = SUB_STATE[s.status] ?? [s.status, 'muted'];
    running = !jobEnded && (s.status === 'running' || s.status === 'verifying');
    if (jobEnded && state[1] === 'run') state = [t('session.timeline.interrupted'), 'muted'];
  } else {
    running = !groupEnded(key, job, jobEnded);
    state = running ? [t('session.timeline.running'), 'run']
      : key === 'lead' && job?.plan ? [t('session.timeline.planReady'), 'ok']
        : key === 'answer' && job?.answer ? [t('session.timeline.answered'), 'ok']
          : (key === 'lead' || key === 'answer') && job?.status === 'failed' ? [t('session.timeline.failed'), 'bad']
            : [t('session.timeline.ended'), 'muted'];
  }

  const calls: ToolCall[] = [];
  for (const r of group.rows) if (r.type === 'reads') calls.push(...r.calls); else if (r.type === 'call') calls.push(r.call);
  const route = routeFor(job?.routes, key === 'lead' || key === 'answer' ? key : `subtask:${key}`);
  const edited = new Set(calls.filter((c) => effectiveKind(c) === 'edit' && c.state !== 'error' && c.target).map((c) => c.target));
  const since = calls[0]?.at ?? group.startedAt;
  let end = 0;
  for (const c of calls) end = Math.max(end, timeOf(c.endedAt ?? c.at));
  return {
    id: NAMES[key] ? '' : key,
    title: NAMES[key] ?? s?.title ?? '',
    label: state[0],
    tone: state[1],
    who: route ? providerModelLabel(route.worker, route.model, route.effort) : providerModelLabel(s?.worker ?? calls[calls.length - 1]?.worker),
    running,
    failed: state[1] === 'bad',
    files: s?.files.length || edited.size,
    since,
    durationMs: s?.durationMs ?? (end && timeOf(since) ? Math.max(0, end - timeOf(since)) : null),
  };
}

// ---------------------------------------------------------------------------------------------------------------------
// Groups kept between redraws: a group whose inputs did not change is the same object, so it is not drawn again

const sameItems = <T,>(a: T[], b: T[]): boolean => a === b || (a.length === b.length && a.every((x, i) => x === b[i]));

const sameChecks = (a: CheckRun[], b: CheckRun[]): boolean => a.length === b.length && a.every((x, i) => {
  const y = b[i];
  return x.key === y.key && x.state === y.state && x.durationMs === y.durationMs && x.exitCode === y.exitCode && sameItems(x.lines, y.lines);
});

const sameFields = <T extends object>(a: T, b: T): boolean => (Object.keys(a) as (keyof T)[]).every((k) => a[k] === b[k]);

interface Cached { calls: ToolCall[]; checks: CheckRun[]; marks: LogLine[]; ended: boolean; group: TimelineGroup }

function cachedGroup(
  cache: Map<string, Cached>, slot: string, key: string, calls: ToolCall[], checks: CheckRun[], marks: LogLine[], ended: boolean,
): TimelineGroup {
  const c = cache.get(slot);
  if (c && c.calls === calls && c.ended === ended && sameChecks(c.checks, checks) && sameItems(c.marks, marks)) return c.group;
  const group = buildGroup(key, calls, checks, marks, { ended });
  cache.set(slot, { calls, checks, marks, ended, group });
  return group;
}

function bySubtask<T extends { subtaskId: string | null }>(list: T[]): Map<string, T[]> {
  const map = new Map<string, T[]>();
  for (const x of list) {
    const k = jobKey(x.subtaskId);
    const cur = map.get(k);
    if (cur) cur.push(x); else map.set(k, [x]);
  }
  return map;
}

// ---------------------------------------------------------------------------------------------------------------------
// What the reader opened or closed, per request. It outlives the component, so hiding the timeline does not forget it.

type Toggles = Map<string, boolean>;
const togglesOf = new Map<string, Toggles>();

function togglesFor(jobId: string): Toggles {
  let toggles = togglesOf.get(jobId);
  if (!toggles) { toggles = new Map(); togglesOf.set(jobId, toggles); }
  return toggles;
}

/** Open state with an automatic default: once the reader touches it, only the reader changes it. */
function useToggle(store: Toggles, key: string, auto: boolean) {
  const [user, setUser] = useState<boolean | undefined>(() => store.get(key));
  return { open: user ?? auto, touched: user !== undefined, set: (v: boolean) => { store.set(key, v); setUser(v); } };
}

// ---------------------------------------------------------------------------------------------------------------------
// Rows

function CopyButton({ text, label, what }: { text: () => string; label: string; what: string }) {
  const [state, setState] = useState<'ok' | 'bad' | null>(null);
  const timer = useRef<ReturnType<typeof setTimeout> | null>(null);
  useEffect(() => () => { if (timer.current) clearTimeout(timer.current); }, []);
  const copy = async () => {
    if (timer.current) clearTimeout(timer.current);
    try {
      await navigator.clipboard.writeText(text());
      setState('ok');
      announce(t('session.timeline.copiedAnnounce', { what }));
      timer.current = setTimeout(() => setState(null), 1800);
    } catch { setState('bad'); }
  };
  return (
    <>
      <button type="button" class={`act-btn${state === 'ok' ? ' copied' : ''}`} title={`${label}: ${what}`} onClick={copy}>
        <Icon name={state === 'ok' ? 'check' : 'copy'} size={12} />
        <span>{state === 'ok' ? t('session.timeline.copied') : label}</span>
      </button>
      {state === 'bad' && <span class="tl-copy-err t-bad" role="alert">{t('session.timeline.copyFailed')}</span>}
    </>
  );
}

const CALL_STATE: Record<ToolCall['state'], string> = {
  running: t('session.timeline.callRunning'), ok: t('session.timeline.callOk'), error: t('session.timeline.failed'),
  unknown: t('session.timeline.callUnknown'),
};

function CallState({ state }: { state: ToolCall['state'] }) {
  return (
    <span class={`tl-state s-${state}`} title={CALL_STATE[state]}>
      {state === 'ok' ? <Icon name="check" size={12} /> : state === 'error' ? <Icon name="close" size={12} />
        : state === 'running' ? <Dot tone="run" /> : <span aria-hidden="true">–</span>}
      <span class="sr-only">{CALL_STATE[state]}</span>
    </span>
  );
}

const KIND_ICON = { read: 'eye', search: 'search', edit: 'pencil', command: 'terminal', web: 'globe', other: 'wrench' } as const;

type OpenFile = (file: string) => void;

function CallRow({ call, openFile }: { call: ToolCall; openFile: OpenFile | null }) {
  const kind = effectiveKind(call);
  const text = callText(call);
  const file = kind === 'edit' && call.state !== 'error' ? call.target : null;
  return (
    <li class={`tl-row k-${kind} s-${call.state}`}>
      <span class="tl-time mono">{hms(call.at)}</span>
      <span class="tl-ic"><Icon name={KIND_ICON[kind]} size={13} /></span>
      <div class="tl-main">
        {file && openFile
          ? <button type="button" class="tl-file" title={t('session.timeline.openInDiff')} onClick={() => openFile(file)}>{text}</button>
          : <span class="tl-text">{text}</span>}
        {call.source === 'repair' && <span class="tl-note">{t('session.timeline.repair')}</span>}
        {call.state === 'error' && <div class="tl-error">{noJson(call.error, t('session.timeline.actionFailed'))}</div>}
      </div>
      <span class="tl-end mono">
        {call.exitCode ? <span class="t-bad">{exitText(call.exitCode)}</span> : null}
        {call.state === 'running' ? <span><Elapsed since={call.at} /></span> : call.durationMs != null ? <span>{secs(call.durationMs)}</span> : null}
        <CallState state={call.state} />
      </span>
    </li>
  );
}

interface RowContext {
  store: Toggles;
  /** Prefix of the toggle keys: each filter remembers its own. */
  scope: string;
  /** The reader is opening or closing something inside the group. */
  onTouch?: () => void;
  openFile: OpenFile | null;
}

function ReadsRow({ row, store, scope, onTouch, openFile }: RowContext & { row: Extract<TimelineRow, { type: 'reads' }> }) {
  const { open, set } = useToggle(store, scope + row.key, false);
  if (row.calls.length === 1) return <CallRow call={row.calls[0]} openFile={openFile} />;
  const running = row.calls.filter((c) => c.state === 'running').pop();
  const state = running ? 'running' : row.calls.some((c) => c.state === 'unknown') ? 'unknown' : 'ok';
  return (
    <li class="tl-row k-reads">
      <span class="tl-time mono">{hms(row.calls[0].at)}</span>
      <span class="tl-ic"><Icon name={row.calls.every((c) => effectiveKind(c) === 'search') ? 'search' : 'eye'} size={13} /></span>
      <div class="tl-main">
        <button type="button" class="tl-reads" aria-expanded={open} onClick={() => { onTouch?.(); set(!open); }}>
          <span class="tl-text">{row.text}</span>
          <span class={`chev${open ? ' open' : ''}`}><Icon name="chevron" size={11} /></span>
        </button>
        {open && (
          <ul class="tl-sublist">
            {row.calls.map((c) => <li key={c.id}><span class="tl-text">{callText(c)}</span><CallState state={c.state} /></li>)}
          </ul>
        )}
      </div>
      <span class="tl-end mono">{running && <span><Elapsed since={running.at} /></span>}<CallState state={state} /></span>
    </li>
  );
}

function CheckCard({ check, auto, store, scope, onTouch }: Omit<RowContext, 'openFile'> & { check: CheckRun; auto: boolean }) {
  const { open, set } = useToggle(store, `${scope}check:${check.key}`, auto);
  const full = useToggle(store, `${scope}output:${check.key}`, false);
  const [label, tone] = checkState(check);
  const name = CHECK_NAMES[check.kind];
  const lines = full.open ? check.lines : check.lines.slice(-TAIL);
  const last = check.state === 'running' && !open ? check.lines[check.lines.length - 1] : '';
  return (
    <li class={`tl-check b-${tone}`}>
      <button type="button" class="tl-check-head" aria-expanded={open} onClick={() => { onTouch?.(); set(!open); }}>
        <span class={`chev${open ? ' open' : ''}`}><Icon name="chevron" size={11} /></span>
        <span class="tl-ic"><Icon name={check.kind === 'dependencies' ? 'box' : 'flask'} size={13} /></span>
        <span class="tl-check-name">{name}</span>
        <span class="tl-cmd mono">{check.command}</span>
        <span class="tl-end mono">
          {check.state !== 'running' && check.exitCode !== undefined && <span>{exitText(check.exitCode)}</span>}
          {check.state === 'running' ? <span><Elapsed since={check.at} /></span> : check.durationMs !== undefined ? <span>{secs(check.durationMs)}</span> : null}
          <span class={`state t-${tone}`}><Dot tone={tone} /> {label}</span>
        </span>
      </button>
      {last && <div class="tl-check-last mono">{last}</div>}
      {open && (
        <div class="tl-check-body">
          {lines.length > 0
            ? <pre class={`tl-output mono${full.open ? ' full' : ''}`} tabIndex={0} aria-label={t('session.timeline.outputOf', { name })}>{lines.join('\n')}</pre>
            : <div class="muted">{check.state === 'running' ? t('session.timeline.noOutputYet') : t('session.timeline.noOutput')}</div>}
          <div class="tl-check-actions">
            {check.lines.length > TAIL && (
              <button type="button" class="act-btn" aria-expanded={full.open} onClick={() => { onTouch?.(); full.set(!full.open); }}>
                {full.open ? t('session.timeline.lastLines', { n: TAIL }) : t('session.timeline.showOutput', { n: check.lines.length })}
              </button>
            )}
            <CopyButton label={t('session.timeline.copy')} what={name} text={() => [`$ ${check.command}`, ...check.lines].join('\n')} />
          </div>
        </div>
      )}
    </li>
  );
}

function MarkRow({ line }: { line: LogLine }) {
  return (
    <li class={`tl-row k-mark${line.tone === 'bad' ? ' s-error' : ''}`}>
      <span class="tl-time mono">{hms(line.at)}</span>
      <span class="tl-ic"><Dot tone={line.tone === 'run' ? 'muted' : line.tone} /></span>
      <div class="tl-main"><span class={`tl-tag t-${line.tone}`}>{line.tag}</span> <span class="tl-text">{markText(line)}</span></div>
    </li>
  );
}

function Row({ row, decisive, ...ctx }: RowContext & { row: TimelineRow; decisive: string | null }) {
  switch (row.type) {
    case 'reads': return <ReadsRow row={row} {...ctx} />;
    case 'call': return <CallRow call={row.call} openFile={ctx.openFile} />;
    case 'check': return <CheckCard check={row.check} auto={row.key === decisive} store={ctx.store} scope={ctx.scope} onTouch={ctx.onTouch} />;
    case 'mark': return <MarkRow line={row.line} />;
  }
}

// ---------------------------------------------------------------------------------------------------------------------
// Group of a subtask

interface GroupProps {
  group: TimelineGroup;
  meta: GroupMeta;
  detail: ActivityDetail;
  filter: Filter;
  store: Toggles;
  openFile: OpenFile | null;
}

const scopeOf = (filter: Filter): string => (filter === 'all' ? '' : `${filter}:`);

function GroupBody({ group, meta, detail, filter, store, openFile }: GroupProps) {
  const scope = scopeOf(filter);
  const auto = filter !== 'all' || detail === 'detailed' || (detail === 'auto' && meta.running);
  const { open, touched, set } = useToggle(store, `${scope}group:${group.key}`, auto);
  const [limit, setLimit] = useState(ROW_STEP);
  const rows = useMemo(() => (filter === 'all' ? group.rows : group.rows.filter((r) => matches(r, filter))), [group, filter]);
  const decisive = useMemo(() => (meta.failed ? decisiveRow(group.rows) : null), [group, meta.failed]);

  // Folded, a failed subtask still shows what decided it, unless the reader closed the group.
  const shown = open ? rows.slice(-limit) : !touched && decisive ? rows.filter((r) => r.key === decisive) : [];
  const hidden = open ? rows.length - shown.length : 0;
  // Opening something inside a group is a choice about the group too: it must not fold by itself when the subtask ends.
  const pin = open && !touched ? () => set(true) : undefined;

  return (
    <li class={`tl-group b-${meta.tone}`}>
      <button type="button" class="tl-group-head" aria-expanded={open} onClick={() => set(!open)}>
        <span class={`chev${open ? ' open' : ''}`}><Icon name="chevron" size={12} /></span>
        <span class="tl-group-name">
          {meta.id && <span class="mono accent">{meta.id}</span>}
          <span class="tl-group-title">{meta.title}</span>
        </span>
        <span class={`state t-${meta.tone}`}><Dot tone={meta.tone} /> {meta.label}</span>
        <span class="tl-group-meta mono">
          {meta.who && <span>{meta.who}</span>}
          {group.calls > 0 && <span>{tn('session.timeline.actions', group.calls)}</span>}
          {meta.files > 0 && <span>{tn('session.timeline.files', meta.files)}</span>}
          {group.failures > 0 && <span class="t-bad">{failuresLabel(group.failures)}</span>}
          {meta.running ? <span><Elapsed since={meta.since} /></span> : meta.durationMs != null ? <span>{secs(meta.durationMs)}</span> : null}
        </span>
      </button>
      {!open && meta.running && group.active && <div class="tl-active"><Dot tone="run" /> <span>{callText(group.active)}</span></div>}
      {hidden > 0 && (
        <button type="button" class="tl-more link-btn" onClick={() => { pin?.(); setLimit((n) => n + ROW_STEP); }}>
          {t('session.timeline.showEarlier', { n: hidden })}
        </button>
      )}
      {shown.length > 0 && (
        <ol class="tl-rows">
          {shown.map((r) => <Row key={r.key} row={r} decisive={decisive} store={store} scope={scope} onTouch={pin} openFile={openFile} />)}
        </ol>
      )}
    </li>
  );
}

/**
 * `memo` for a group: a new action in one group does not draw the others. Written as a class because importing
 * `preact/compat` would change how input events work in the whole app.
 */
class GroupView extends Component<GroupProps> {
  shouldComponentUpdate(next: Readonly<GroupProps>): boolean {
    const p = this.props;
    return p.group !== next.group || p.detail !== next.detail || p.filter !== next.filter || p.store !== next.store
      || p.openFile !== next.openFile || !sameFields(p.meta, next.meta);
  }

  render() {
    const { group, meta, detail, filter, store, openFile } = this.props;
    return <GroupBody group={group} meta={meta} detail={detail} filter={filter} store={store} openFile={openFile} />;
  }
}

// ---------------------------------------------------------------------------------------------------------------------
// Text to copy

type Entry =
  | { type: 'group'; key: string; time: number; group: TimelineGroup; meta: GroupMeta }
  | { type: 'row'; key: string; time: number; row: TimelineRow };

const joined = (parts: string[]): string => parts.filter(Boolean).join(' · ');

function rowText(r: TimelineRow): string[] {
  switch (r.type) {
    case 'reads': return r.calls.map((c) => `${hms(c.at)} ${callText(c)}`);
    case 'call': {
      const c = r.call;
      const extra = joined([c.state === 'error' ? t('session.timeline.failedWith', { why: noJson(c.error, t('session.timeline.noDetail')) }) : '', c.exitCode ? exitText(c.exitCode) : '',
        c.durationMs != null ? secs(c.durationMs) : '']);
      return [`${hms(c.at)} ${callText(c)}${extra ? ` (${extra})` : ''}`];
    }
    case 'check': {
      const c = r.check;
      const head = joined([checkState(c)[0], exitText(c.exitCode), c.durationMs !== undefined ? secs(c.durationMs) : '']);
      const tail = c.state === 'error' ? c.lines.slice(-TAIL).map((l) => `    ${l}`) : [];
      return [`${hms(c.at)} ${CHECK_NAMES[c.kind]}: ${c.command} (${head})`, ...tail];
    }
    case 'mark': return [`${hms(r.line.at)} ${r.line.tag}: ${markText(r.line)}`];
  }
}

function entriesText(entries: Entry[], filter: Filter): string {
  return entries.flatMap((e) => {
    if (e.type === 'row') return rowText(e.row);
    const name = [e.meta.id, e.meta.title].filter(Boolean).join(' ');
    const head = joined([e.meta.label, e.meta.who, tn('session.timeline.actions', e.group.calls), failuresLabel(e.group.failures)]);
    return [`${name}: ${head}`, ...e.group.rows.filter((r) => matches(r, filter)).flatMap(rowText).map((l) => `  ${l}`)];
  }).join('\n');
}

// ---------------------------------------------------------------------------------------------------------------------
// Hooks of the timeline

/** Text for the hidden status region: only a start, a failure or an end, never each action. */
function useStatusText(job: JobState | null, ended: boolean, checks: CheckRun[]): string {
  const [text, setText] = useState('');
  const prev = useRef<{ ended: boolean; subs: Map<string, string>; failed: Set<string> } | null>(null);
  const failed = checks.filter((c) => c.state === 'error' && c.kind !== 'dependencies');
  const sig = `${job?.status}|${ended}|${job?.subtasks.map((s) => s.id + s.status).join()}|${failed.map((c) => c.key).join()}`;
  useEffect(() => {
    if (!job) return;
    const before = prev.current;
    prev.current = { ended, subs: new Map(job.subtasks.map((s) => [s.id, s.status])), failed: new Set(failed.map((c) => c.key)) };
    if (!before || (before.ended && ended)) return; // the past is not news
    const news: string[] = [];
    if (before.ended) news.push(t('session.timeline.newsRunning'));
    for (const c of failed) if (!before.failed.has(c.key)) news.push(c.subtaskId ? t('session.timeline.newsTestFailed', { id: c.subtaskId }) : t('session.timeline.newsRequestTestsFailed'));
    for (const s of job.subtasks) {
      const was = before.subs.get(s.id);
      if (was === s.status) continue;
      if (s.status === 'running' && was !== 'verifying') news.push(t('session.timeline.newsStarted', { id: s.id }));
      else if (s.status === 'failed') news.push(t('session.timeline.newsFailed', { id: s.id }));
      else if (s.status === 'succeeded') news.push(t('session.timeline.newsPassed', { id: s.id }));
    }
    if (ended) {
      news.push(job.status === 'failed' ? t('session.timeline.newsRequestFailed')
        : job.status === 'cancelled' ? t(job.paused ? 'session.timeline.newsRequestPaused' : 'session.timeline.newsRequestCancelled')
          : job.status === 'planned' ? t('session.timeline.newsPlanReady') : t('session.timeline.newsRequestDone'));
    }
    if (news.length) setText(news.join(' '));
  }, [sig]);
  return text;
}

/** Follows the end of a scroll box only while the reader is there. `view` names what the box shows. */
function useFollow(running: boolean, view: string) {
  const box = useRef<HTMLDivElement>(null);
  const near = useRef(running);
  const [away, setAway] = useState(false);
  const toEnd = () => { const n = box.current; if (n) n.scrollTop = n.scrollHeight; };
  const measure = () => {
    const n = box.current;
    if (!n) return;
    near.current = n.scrollHeight - n.scrollTop - n.clientHeight < NEAR_PX;
    setAway(!near.current);
  };
  // Another view, or the request started: go to the end. When it ends the reader stays where they are.
  useLayoutEffect(() => { near.current = running; setAway(false); }, [view]);
  useLayoutEffect(() => { if (running) { near.current = true; setAway(false); } }, [running]);
  useLayoutEffect(() => { if (near.current) toEnd(); }); // after every redraw of the owner
  return {
    box, away, measure,
    /** A click may open or close something: the place of the reader is read again once it is drawn. */
    settle: () => { requestAnimationFrame(measure); },
    resume: () => { near.current = true; setAway(false); toEnd(); box.current?.focus({ preventScroll: true }); },
  };
}

// ---------------------------------------------------------------------------------------------------------------------
// Console

function ConsoleLines({ lines, running, subtask }: { lines: LogLine[]; running: boolean; subtask: string | null }) {
  const [limit, setLimit] = useState(ROW_STEP);
  if (!lines.length) {
    return (
      <p class="tl-empty">
        {!running ? t('session.timeline.rawOnlyLive')
          : subtask ? t('session.timeline.noOutputOf', { subtask }) : t('session.timeline.noOutputYet')}
      </p>
    );
  }
  const shown = lines.slice(-limit);
  return (
    <>
      {lines.length > shown.length && (
        <button type="button" class="tl-more link-btn" onClick={() => setLimit((n) => n + ROW_STEP)}>
          {t('session.timeline.showEarlier', { n: lines.length - shown.length })}
        </button>
      )}
      {shown.map((l) => (
        <div class="tl-raw mono" key={l.key}>
          <span class="tl-time">{hms(l.at)}</span>
          {l.subtaskId && !subtask && <span class="accent">{l.subtaskId}</span>}
          <span class="tl-text">{l.text}</span>
        </div>
      ))}
    </>
  );
}

// ---------------------------------------------------------------------------------------------------------------------
// Timeline

export interface TimelineProps {
  job: JobState | null;
  sum: JobSummary;
  /** Shows only this subtask. */
  subtaskFilter: string | null;
  onClearFilter: () => void;
  /** Opens the diff at a file. Leave it out while there is no diff to open: edits are then plain text. */
  onOpenFile?: (file: string) => void;
  /** In the chat view the code filters (`Edições` and `Testes`) are hidden, keeping `Tudo` and `Falhas`. */
  chatMode?: boolean;
}

/** `GET /jobs/{id}/activity` says these two; they show once the store keeps them in `JobData`. */
interface PageFlags { approximate?: boolean; truncated?: boolean }

export function Timeline({ job, sum, subtaskFilter, onClearFilter, onOpenFile, chatMode }: TimelineProps) {
  const id = sum.id;
  const d = jobData.value[id] as (JobData & PageFlags) | undefined;
  const detail = activityDetail.value;
  const view = activityView.value;
  const [filter, setFilter] = useState<Filter>('all');
  const [epoch, setEpoch] = useState(0);
  const cache = useRef(new Map<string, Cached>());
  const store = togglesFor(id);

  const terminal = job?.isTerminal ?? sum.isTerminal;
  const ended = terminal || job?.status === 'planned';
  const events = d?.events ?? NO_EVENTS;
  const calls = d?.calls ?? NO_CALLS;
  const live = d?.live ?? NO_LIVE;
  const marks = d?.marks ?? NO_LINES;
  const history = d?.history ?? 'none';

  // Choosing a subtask (its card) is a choice to see it: its group opens, whatever the detail level says.
  useEffect(() => {
    if (!subtaskFilter) return;
    store.set(`group:${subtaskFilter}`, true);
    setEpoch((n) => n + 1);
  }, [subtaskFilter]);

  // A request that was followed until its end already has everything.
  const complete = !!job && events.length > 0 && events[events.length - 1].id >= job.lastEventId;
  const needsHistory = terminal && history === 'none' && !complete;
  useEffect(() => { if (needsHistory) void loadHistory(id); }, [id, needsHistory]);

  // The callback of the parent may be new on every redraw; the groups get one that never changes.
  const latestOpen = useRef(onOpenFile);
  latestOpen.current = onOpenFile;
  const openFile = useMemo<OpenFile | null>(() => (onOpenFile ? (f) => latestOpen.current?.(f) : null), [!onOpenFile]);

  const checks = useMemo(() => checkRuns(events, live), [events, live]);
  const status = useStatusText(job, ended, checks);

  const all = useMemo((): Entry[] => {
    const checksBy = bySubtask(checks);
    const marksBy = bySubtask(marks);
    const list: Entry[] = [];
    const addGroup = (key: string, c: CheckRun[], m: LogLine[]) => {
      const group = cachedGroup(cache.current, key, key, calls[key] ?? NO_LIST, c, m, groupEnded(key, job, ended));
      if (group.rows.length) list.push({ type: 'group', key: `group:${key}`, time: timeOf(group.startedAt), group, meta: metaOf(key, group, job, ended) });
    };
    for (const key of new Set([...Object.keys(calls), ...checksBy.keys(), ...marksBy.keys()])) {
      if (key !== 'job') addGroup(key, checksBy.get(key) ?? [], marksBy.get(key) ?? []);
    }
    // Actions of the request itself (an integration repair, for one) are a group; its tests and milestones stand on their own.
    addGroup('job', [], []);
    const own = cachedGroup(cache.current, '#marks', 'job', NO_LIST, checksBy.get('job') ?? [], marksBy.get('job') ?? [], ended);
    for (const row of own.rows) {
      list.push({ type: 'row', key: row.key, time: timeOf(row.type === 'check' ? row.check.at : row.type === 'mark' ? row.line.at : ''), row });
    }
    return list.sort((a, b) => a.time - b.time);
  }, [calls, checks, marks, job, ended]);

  const entries = all.filter((e) => (e.type === 'row'
    ? !subtaskFilter && matches(e.row, filter)
    : (!subtaskFilter || e.group.key === subtaskFilter) && (filter === 'all' || e.group.rows.some((r) => matches(r, filter)))));
  const jobDecisive = job?.status === 'failed' ? decisiveRow(all.flatMap((e) => (e.type === 'row' ? [e.row] : []))) : null;
  const rawAll = d?.raw ?? NO_LINES;
  const raw = subtaskFilter ? rawAll.filter((l) => l.subtaskId === subtaskFilter) : rawAll;

  const follow = useFollow(!ended, `${id}:${view}:${subtaskFilter ?? ''}`);

  const chooseDetail = (v: ActivityDetail) => {
    setActivityDetail(detail === v ? 'auto' : v);
    // An explicit choice for all the groups replaces the ones made group by group.
    for (const k of [...store.keys()]) if (k.startsWith('group:')) store.delete(k);
    setEpoch((n) => n + 1);
  };

  const scope = scopeOf(filter);
  const loading = history === 'loading' || needsHistory;
  const emptyText = filter !== 'all' ? FILTERS.find(([f]) => f === filter)![2]
    : subtaskFilter ? t('session.timeline.noActivityOf', { subtask: subtaskFilter })
      : ended ? t('session.timeline.noActivityRequest') : t('session.timeline.waiting');

  return (
    <div class="timeline" role="group" aria-label={t('session.timeline.label')}>
      <div class="sr-only" role="status">{status}</div>
      <div class="tl-bar">
        <div class="tl-seg" role="group" aria-label={t('session.timeline.view')}>
          <button type="button" aria-pressed={view === 'activity'} onClick={() => setActivityView('activity')}>{t('session.timeline.activity')}</button>
          <button type="button" aria-pressed={view === 'console'} onClick={() => setActivityView('console')}>{t('session.timeline.console')}</button>
        </div>
        {view === 'activity' && (
          <div class="tl-seg" role="group" aria-label={t('session.timeline.detailLevel')}>
            {([['summary', t('session.timeline.summary')], ['detailed', t('session.timeline.detailed')]] as const).map(([v, label]) => (
              <button key={v} type="button" aria-pressed={detail === v}
                title={detail === v ? t('session.timeline.backToAuto') : detail === 'auto' ? t('session.timeline.autoNow') : undefined}
                onClick={() => chooseDetail(v)}>{label}</button>
            ))}
          </div>
        )}
        {subtaskFilter && (
          <button type="button" class="filter-pill" title={t('session.timeline.clearSubtask')} onClick={onClearFilter}>
            <span class="sr-only">{t('session.timeline.removeFilter')} </span><span>{subtaskFilter}</span><Icon name="close" size={11} />
          </button>
        )}
        <span class="grow" />
        {view === 'activity'
          ? entries.length > 0 && <CopyButton key="activity" label={t('session.timeline.copy')} what={t('session.timeline.activity')} text={() => entriesText(entries, filter)} />
          : raw.length > 0 && <CopyButton key="console" label={t('session.timeline.copy')} what={t('session.timeline.console')} text={() => raw.map((l) => l.text).join('\n')} />}
      </div>
      {view === 'activity' && (
        <div class="tl-filters" role="group" aria-label={t('session.timeline.filterActivity')}>
          {FILTERS.filter(([f]) => !chatMode || f === 'all' || f === 'failures').map(([f, label]) => (
            <button key={f} type="button" aria-pressed={filter === f} onClick={() => setFilter(f)}>{label}</button>
          ))}
          {d?.approximate && <span class="tl-flag" title={t('session.timeline.approximateTitle')}>{t('session.timeline.approximate')}</span>}
          {d?.truncated && <span class="tl-flag">{t('session.timeline.truncated')}</span>}
        </div>
      )}
      {view === 'activity' && history === 'error' && (
        <div class="tl-load-error" role="alert">
          <span>{t('session.timeline.loadFailed')}</span>
          <button type="button" class="btn btn-sm" onClick={() => void loadHistory(id)}>{t('session.timeline.retry')}</button>
        </div>
      )}
      <div class="tl-wrap">
        <div class="tl-scroll" ref={follow.box} tabIndex={0} role="region" aria-label={view === 'activity' ? t('session.timeline.timeline') : t('session.timeline.console')}
          onScroll={follow.measure} onClick={follow.settle}>
          {view === 'console'
            ? <ConsoleLines key={subtaskFilter ?? ''} lines={raw} running={!ended} subtask={subtaskFilter} />
            : entries.length > 0 ? (
              <ol class="tl-list">
                {entries.map((e) => (e.type === 'group'
                  ? <GroupView key={`${epoch}:${scope}${e.key}`} group={e.group} meta={e.meta} detail={detail} filter={filter} store={store} openFile={openFile} />
                  : <Row key={scope + e.key} row={e.row} decisive={jobDecisive} store={store} scope={scope} openFile={openFile} />))}
              </ol>
            ) : loading ? <p class="tl-empty">{t('session.timeline.loading')}</p>
              : history !== 'error' && <p class="tl-empty">{emptyText}</p>}
        </div>
        {!ended && follow.away && (
          <button type="button" class="tl-live" onClick={follow.resume}><Icon name="arrowDown" size={12} /> {t('session.timeline.live')}</button>
        )}
      </div>
    </div>
  );
}
