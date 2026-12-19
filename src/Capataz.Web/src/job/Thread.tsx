// The thread of a request: one line per thing that happened (threadRows), each opening what its old card showed.
import type { ComponentChildren } from 'preact';
import { useState } from 'preact/hooks';
import { workerFull, workerShort } from '../fmt';
import { t } from '../i18n';
import { SUB_STATE_LABEL } from '../labels';
import type { ThreadRow } from '../threadRows';
import type { JobState, PlanChoice, SubtaskState, Tone } from '../types';
import { ReviewFindings } from './Cards';
import { DecisionDetail } from './Decision';
import { PlanDetail } from './Plan';

/** Endings the final box already says in full; the thread does not repeat them. */
const FINAL_NOTICES = new Set([
  'partial', 'stepLimit', 'noChanges', 'unverified', 'merged', 'autoMerge', 'discarded', 'cancelled', 'escalated', 'failure',
]);

export const threadVisible = (r: ThreadRow) => !(r.kind === 'notice' && FINAL_NOTICES.has(r.id));

const TONE_WORD: Record<Tone, string> = {
  ok: SUB_STATE_LABEL.succeeded, bad: SUB_STATE_LABEL.failed, run: SUB_STATE_LABEL.running, warn: t('job.thread.warning'), info: '', muted: '',
};

const GLYPH = {
  check: 'M20 6L9 17l-5-5',
  cross: 'M6 6l12 12M18 6L6 18',
  spin: 'M21 12a9 9 0 1 1-6.2-8.6',
  alert: 'M12 9v4M12 17h.01M10.3 3.8 1.8 18a2 2 0 0 0 1.7 3h17a2 2 0 0 0 1.7-3L13.7 3.8a2 2 0 0 0-3.4 0z',
  ring: 'M12 7a5 5 0 1 0 0 10 5 5 0 0 0 0-10z',
  swap: 'M4 8h15l-4-4M20 16H5l4 4',
  turn: 'M5 20v-7a4 4 0 0 1 4-4h11M16 5l4 4-4 4',
} as const;

function glyphOf(r: ThreadRow): keyof typeof GLYPH {
  if (r.kind === 'decision') return 'turn';
  if (r.kind === 'swap') return 'swap';
  switch (r.tone) {
    case 'ok': return 'check';
    case 'bad': return 'cross';
    case 'run': return 'spin';
    case 'warn': return 'alert';
    default: return 'ring';
  }
}

export function Glyph({ name, tone, spin }: { name: keyof typeof GLYPH; tone: Tone; spin?: boolean }) {
  return (
    <svg class={`th-gl t-${tone}${spin ? ' sp' : ''}`} viewBox="0 0 24 24" width="16" height="16" aria-hidden="true">
      <path d={GLYPH[name]} />
    </svg>
  );
}

interface ThreadProps {
  j: JobState;
  rows: ThreadRow[];
  selectedSub: string | null;
  onSelectSub: (id: string | null) => void;
  /** What a running subtask is doing now, or empty. */
  activityOf: (s: SubtaskState) => string;
  onRetryWithPlan?: (prompt: string, plan?: PlanChoice) => void;
  /** Shown after the rows, on the same line (the activity). */
  children?: ComponentChildren;
  /** The final box, where the line ends. */
  end?: ComponentChildren;
}

export function Thread({ j, rows, selectedSub, onSelectSub, activityOf, onRetryWithPlan, children, end }: ThreadProps) {
  const [opened, setOpened] = useState<Record<string, boolean>>({});
  const subOf = (id?: string) => (id ? j.subtasks.find((s) => s.id === id) : undefined);
  const findings = j.reviewResult?.findings.length ?? 0;
  const isOpen = (r: ThreadRow) => opened[r.id] ?? (r.open || (r.kind === 'review' && findings > 0));
  const testOut = (j.lastTestOutput || []).slice(-12);

  const body = (r: ThreadRow): ComponentChildren => {
    switch (r.kind) {
      case 'decision':
        return <DecisionDetail j={j} onRetryWithPlan={onRetryWithPlan} />;
      case 'plan':
        return j.plan && ((j.plan.subtasks?.length ?? 0) > 0 || j.plan.summary) ? <PlanDetail j={j} /> : null;
      case 'subtask':
      case 'race': {
        const s = subOf(r.subtaskId);
        return s && s.files.length > 0 ? (
          <ul class="sub-files mono" aria-label={t('job.shared.subtaskFiles')}>
            {s.files.map((f) => <li key={f}>{f}</li>)}
          </ul>
        ) : null;
      }
      case 'tests':
        return r.id === 'tests' && r.tone === 'bad' && testOut.length > 0
          ? <pre class="fail-out" tabIndex={0} aria-label={t('job.shared.testOutput')}>{testOut.join('\n')}</pre>
          : null;
      case 'review':
        return j.reviewResult ? <ReviewFindings review={j.reviewResult} /> : null;
      default:
        return null;
    }
  };

  // The first row of each subtask keeps the `subtask-<id>` anchor the plan bar scrolls to.
  const anchored = new Set<string>();
  const anchorOf = (r: ThreadRow) => {
    if (!r.subtaskId || (r.kind !== 'subtask' && r.kind !== 'race') || anchored.has(r.subtaskId)) return undefined;
    anchored.add(r.subtaskId);
    return `subtask-${r.subtaskId}`;
  };

  const toggle = (r: ThreadRow, filters: boolean) => {
    const next = !isOpen(r);
    setOpened((cur) => ({ ...cur, [r.id]: next }));
    if (!filters) return;
    if (next) onSelectSub(r.subtaskId!);
    else if (selectedSub === r.subtaskId) onSelectSub(null);
  };

  return (
    <div class="th" role="group" aria-label={t('job.thread.label')}>
      <div class="th-rows">
        {rows.map((r) => {
          const s = r.kind === 'subtask' || r.kind === 'race' ? subOf(r.subtaskId) : undefined;
          // A subtask row also filters the activity below, as its card did.
          const filters = !!s;
          const content = body(r);
          const expandable = filters || content != null;
          const open = expandable && isOpen(r);
          const live = s ? activityOf(s) : '';
          const sub = [r.worker && workerShort(r.worker), r.detail].filter(Boolean).join(' · ');
          const word = TONE_WORD[r.tone];
          const name = glyphOf(r);
          const head = (
            <>
              <span class="th-main">
                <span class="th-title">{r.title}</span>
                {sub && <span class="th-sub" title={r.worker ? workerFull(r.worker) : undefined}>{sub}</span>}
                {word && <span class="sr-only">({word})</span>}
              </span>
              {r.meta && <span class="th-meta mono">{r.meta}</span>}
              {r.kind === 'decision' && <span class="th-meta">{open ? t('job.thread.hide') : t('job.thread.why')}</span>}
            </>
          );
          return (
            <div key={r.id} id={anchorOf(r)}
              class={`th-row k-${r.kind}${s && selectedSub === s.id ? ' on' : ''}${open ? ' open' : ''}`}>
              <Glyph name={name} tone={r.tone} spin={name === 'spin'} />
              {expandable ? (
                <button type="button" class="th-head" aria-expanded={open} onClick={() => toggle(r, filters)}>{head}</button>
              ) : (
                <div class="th-head">{head}</div>
              )}
              {live && (
                <div class="th-act" title={live}><span class="v">{t('job.thread.now')}</span><span class="mono">{live}</span></div>
              )}
              {open && content != null && <div class="th-body">{content}</div>}
            </div>
          );
        })}
        {children}
      </div>
      {end}
    </div>
  );
}
