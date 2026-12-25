import { clip, dur, modelEffortLabel, providerModelLabel, routeFor, routeReasonLabel, secs, tokensLabel, workerFull, workerShort } from '../fmt';
import { browserProblems } from '../derive';
import { artifactUrl } from '../panel/previewState';
import { jobData } from '../store';
import { t, tn } from '../i18n';
import { serverLine } from '../serverText';
import type { JobState, RouteResolution, SubtaskState, Tone } from '../types';
import { Dot } from '../ui';

const SUB_STATE: Record<string, [string, Tone]> = {
  succeeded: [t('job.cards.subSucceeded'), 'ok'], running: [t('job.cards.subRunning'), 'run'], verifying: [t('job.cards.subVerifying'), 'run'], failed: [t('job.cards.subFailed'), 'bad'],
  skipped: [t('job.cards.subSkipped'), 'muted'], cancelled: [t('job.cards.subCancelled'), 'muted'], pending: [t('job.cards.subPending'), 'muted'], queued: [t('job.cards.subQueued'), 'muted'],
};

export function subtaskMeta(s: SubtaskState, hasRouteModel: boolean): string {
  const parts: string[] = [];
  if (!hasRouteModel) parts.push(workerFull(s.worker));
  if (s.durationMs != null) parts.push(secs(s.durationMs));
  const tk = s.tokens ? s.tokens.totalTokens || s.tokens.inputTokens + s.tokens.outputTokens : 0;
  if (tk > 0) parts.push(tokensLabel(tk));
  if (s.files.length) parts.push(tn('job.shared.files', s.files.length));
  if (s.reason && s.status !== 'succeeded') parts.push(serverLine(s.reason));
  return parts.join(' · ');
}

export function SubtaskCard({
  s, route, note, activity, selected, onSelect,
}: {
  s: SubtaskState; route?: RouteResolution | null; note: string; activity: string; selected: boolean; onSelect: () => void;
}) {
  const [label, tone] = SUB_STATE[s.status] ?? [s.status, 'muted' as Tone];
  const provider = route?.worker || s.worker;
  const modelText = modelEffortLabel(route?.model, route?.effort);
  const diverged = !!route?.diverged;
  const plannedLabel = diverged
    ? t('job.cards.planned', { route: providerModelLabel(route?.plannedWorker, route?.plannedModel, route?.plannedEffort) })
    : undefined;
  const meta = subtaskMeta(s, !!modelText);
  return (
    <button type="button" id={`subtask-${s.id}`} class={`card card-btn b-${tone}${selected ? ' selected' : ''}`}
      aria-pressed={selected} aria-label={t('job.cards.subtaskLabel', { id: s.id, state: label })} onClick={onSelect}>
      <div class="card-top"><span class="mono accent">{s.id}</span><span class={`state t-${tone}`}><Dot tone={tone} /> {label}</span></div>
      <div class="card-title">{s.title}</div>
      <div class="sub-route" title={plannedLabel}>
        <span class="route-pill provider" title={workerFull(provider)}>{workerShort(provider)}</span>
        {modelText && <span class="route-pill model mono">{modelText}</span>}
        {diverged && <span class="route-pill warn">{routeReasonLabel(route?.reason) || t('job.cards.swap')}</span>}
      </div>
      {activity && <div class="card-activity" title={activity}>{activity}</div>}
      {meta && <div class="card-meta mono">{meta}</div>}
      {note && <div class="card-meta t-info">{note}</div>}
      {selected && s.files.length > 0 && (
        <ul class="sub-files mono" aria-label={t('job.shared.subtaskFiles')}>
          {s.files.map((f) => <li key={f}>{f}</li>)}
        </ul>
      )}
    </button>
  );
}

export function SimpleCard({ title, text, line, tone, mono }: { title: string; text: string; line?: string | null; tone: Tone; mono?: boolean }) {
  return (
    <div class={`card slim b-${tone}`} role="group" aria-label={`${title}: ${text}`}>
      <div class="card-top"><span class="card-title">{title}</span><span class={`state t-${tone}`}><Dot tone={tone} /> {text}</span></div>
      {line && <div class={`card-meta${mono ? ' mono' : ''}`}>{line}</div>}
    </div>
  );
}

export function repairNote(j: JobState, id: string): string {
  const evs = jobData.value[j.id]?.events ?? [];
  let n = 0, last: any = null, esc: any = null;
  const tgt = (p: any) => String(p?.target || '').replace('subtask:', '');
  evs.forEach((e) => {
    if (e.type === 'repair.started' && tgt(e.payload) === id) { n++; last = e.payload; }
    if (e.type === 'escalation.started' && tgt(e.payload) === id) esc = e.payload;
  });
  const parts: string[] = [];
  if (n) parts.push(tn('job.cards.repairs', n) + (last?.worker ? ` · ${t('job.cards.lastWith', { worker: workerShort(last.worker) })}` : ''));
  if (esc) parts.push(t('job.cards.escalatedTo', { worker: workerShort(esc.worker) }));
  return parts.join(' · ');
}

/** The critic did not review (it did not run or failed): the reason, instead of an approval that never happened. */
export function ReviewCards({ j }: { j: JobState }) {
  if (j.reviewSkipped) return <SimpleCard title={t('job.cards.crossReview')} text={t('job.cards.reviewSkipped')} line={serverLine(j.reviewSkipped)} tone="muted" />;
  return j.reviewResult ? <CriticCard review={j.reviewResult} /> : null;
}

/** What the browser check found, with its screenshots. It never blocks: the check itself always passes. */
export function BrowserWarning({ j }: { j: JobState }) {
  const check = browserProblems(j);
  if (!check) return null;
  const lines = check.findings.map((f) => f.message);
  const shots = check.artifacts ?? [];
  return (
    <>
      <div class="warn-band">{t('job.cards.browserFailed')}</div>
      {lines.slice(0, 8).map((line, i) => <p key={i} class="fbox-text">{line}</p>)}
      {shots.length > 0 && (
        <div class="row-btns">
          {shots.map((id, i) => (
            <a key={id} href={artifactUrl(id)} target="_blank" rel="noreferrer">
              <img src={artifactUrl(id)} alt={t('job.cards.browserShot', { n: i + 1 })} width={220} loading="lazy" />
            </a>
          ))}
        </div>
      )}
    </>
  );
}

const RACE_STATUS: Record<string, string> = {
  passed: t('job.cards.racePassed'), failed_build: t('job.cards.buildFailed'), failed_tests: t('job.cards.raceTestsFailed'), no_changes: t('job.cards.raceNoChanges'), not_run: t('job.cards.raceNotRun'),
  race_no_winner: t('job.cards.noWinner'),
};

/** The race between model families: who ran, who won and what happened to the others. */
export function RaceCard({ j }: { j: JobState }) {
  if (!j.race && !j.raceSize) return null;
  if (!j.race) {
    return <SimpleCard title={t('job.cards.race')} text={t('job.cards.raceRunning')} line={tn('job.cards.competitors', j.raceSize!)} tone="run" />;
  }
  const r = j.race;
  return (
    <div class={`card slim b-${r.winner ? 'ok' : 'warn'}`} role="group" aria-label={t('job.cards.race')}>
      <div class="card-top">
        <span class="card-title">{t('job.cards.race')}</span>
        <span class={`state t-${r.winner ? 'ok' : 'warn'}`}>{r.winner ? t('job.cards.winner', { worker: workerShort(r.winner) }) : t('job.cards.noWinner')}</span>
      </div>
      {r.reason && <div class="card-meta">{r.reason}</div>}
      <ul class="plan-list">
        {r.entries.map((e) => {
          const er = routeFor(j.routes, `subtask:${e.subtaskId}`);
          const em = modelEffortLabel(er?.model, er?.effort);
          return (
            <li key={e.subtaskId} class="plan-item">
              <div class="plan-item-head">
                <span class="mono accent">{e.subtaskId}</span>
                <strong>{workerShort(e.worker)}</strong>
                {em && <span class="route-pill model mono">{em}</span>}
                <span class="decision-tag">{RACE_STATUS[e.status] ?? e.status}</span>
                {e.worker === r.winner && <span class="decision-tag">{t('job.cards.chosen')}</span>}
              </div>
              {e.detail && <div class="plan-item-meta">{clip(e.detail, 160)}</div>}
            </li>
          );
        })}
      </ul>
    </div>
  );
}

const REPRO_LABEL: Record<string, [string, Tone]> = {
  reproduced: [t('job.cards.reproduced'), 'ok'], not_reproduced: [t('job.cards.notReproduced'), 'warn'], compile_error: [t('job.cards.buildFailed'), 'warn'],
  no_tests: [t('job.cards.noTests'), 'warn'], error: [t('job.cards.error'), 'bad'],
};

/** The check that the reproduction test fails before the fix. */
export function ReproCard({ j }: { j: JobState }) {
  if (!j.repro) return null;
  const [text, tone] = REPRO_LABEL[j.repro.outcome] ?? [j.repro.outcome, 'info' as Tone];
  return <SimpleCard title={t('job.cards.reproTitle')} text={text} line={[j.repro.message, j.repro.testFiles.join(', ')].filter(Boolean).join(' · ')} tone={tone} />;
}

export function CriticCard({ review }: { review: NonNullable<JobState['reviewResult']> }) {
  const tone: Tone = review.approved ? 'ok' : 'warn';
  return (
    <div class={`card slim b-${tone}`} role="group" aria-label={t('job.cards.crossReview')}>
      <div class="card-top">
        <span class="card-title">{t('job.cards.crossReviewBy', { worker: workerShort(review.provider) })}</span>
        <span class={`state t-${tone}`}>{review.approved ? t('job.cards.approved') : tn('job.cards.findings', review.findings.length)} · {dur(review.durationMs)}</span>
      </div>
      {review.summary && <div class="card-meta">{review.summary}</div>}
      <ReviewFindings review={review} />
    </div>
  );
}

const SEVERITY: Record<string, string> = { blocking: t('job.cards.blocking'), warning: t('job.cards.warning'), note: t('job.cards.note') };

/** What the critic found, one line per finding, with its severity in words. */
export function ReviewFindings({ review }: { review: NonNullable<JobState['reviewResult']> }) {
  if (review.findings.length === 0) return null;
  return (
    <ul class="critic-list">
      {review.findings.map((f, i) => (
        <li key={i} class="critic-item">
          <span class={`critic-badge ${f.severity}`} title={SEVERITY[f.severity] ?? f.severity}>{f.severity}</span>
          <span>{f.file ? <code class="mono">{f.file}</code> : null}{f.file ? ': ' : ''}{f.message}</span>
        </li>
      ))}
    </ul>
  );
}

