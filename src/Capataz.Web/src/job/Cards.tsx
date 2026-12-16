import { clip, dur, modelEffortLabel, plural, providerModelLabel, routeFor, routeReasonLabel, secs, tokensLabel, workerFull, workerShort } from '../fmt';
import { jobData } from '../store';
import type { JobState, RouteResolution, SubtaskState, Tone } from '../types';
import { Dot } from '../ui';

const SUB_STATE: Record<string, [string, Tone]> = {
  succeeded: ['aprovada', 'ok'], running: ['rodando', 'run'], verifying: ['verificando', 'run'], failed: ['falhou', 'bad'],
  skipped: ['ignorada', 'muted'], cancelled: ['cancelada', 'muted'], pending: ['aguardando', 'muted'], queued: ['na fila', 'muted'],
};

export function subtaskMeta(s: SubtaskState, hasRouteModel: boolean): string {
  const parts: string[] = [];
  if (!hasRouteModel) parts.push(workerFull(s.worker));
  if (s.durationMs != null) parts.push(secs(s.durationMs));
  const tk = s.tokens ? s.tokens.totalTokens || s.tokens.inputTokens + s.tokens.outputTokens : 0;
  if (tk > 0) parts.push(tokensLabel(tk));
  if (s.files.length) parts.push(plural(s.files.length, 'arquivo', 'arquivos'));
  if (s.reason && s.status !== 'succeeded') parts.push(s.reason);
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
    ? `Planejado: ${providerModelLabel(route?.plannedWorker, route?.plannedModel, route?.plannedEffort)}`
    : undefined;
  const meta = subtaskMeta(s, !!modelText);
  return (
    <button type="button" id={`subtask-${s.id}`} class={`card card-btn b-${tone}${selected ? ' selected' : ''}`}
      aria-pressed={selected} aria-label={`Subtarefa ${s.id}: ${label}`} onClick={onSelect}>
      <div class="card-top"><span class="mono accent">{s.id}</span><span class={`state t-${tone}`}><Dot tone={tone} /> {label}</span></div>
      <div class="card-title">{s.title}</div>
      <div class="sub-route" title={plannedLabel}>
        <span class="route-pill provider" title={workerFull(provider)}>{workerShort(provider)}</span>
        {modelText && <span class="route-pill model mono">{modelText}</span>}
        {diverged && <span class="route-pill warn">{routeReasonLabel(route?.reason) || 'troca'}</span>}
      </div>
      {activity && <div class="card-activity" title={activity}>{activity}</div>}
      {meta && <div class="card-meta mono">{meta}</div>}
      {note && <div class="card-meta t-info">{note}</div>}
      {selected && s.files.length > 0 && (
        <ul class="sub-files mono" aria-label="Arquivos da subtarefa">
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
  if (n) parts.push(plural(n, 'reparo', 'reparos') + (last?.worker ? ` · último com ${workerShort(last.worker)}` : ''));
  if (esc) parts.push(`escalonado para ${workerShort(esc.worker)}`);
  return parts.join(' · ');
}

/** The critic did not review (it did not run or failed): the reason, instead of an approval that never happened. */
export function ReviewCards({ j }: { j: JobState }) {
  if (j.reviewSkipped) return <SimpleCard title="Revisão cross-model" text="ignorada" line={j.reviewSkipped} tone="muted" />;
  return j.reviewResult ? <CriticCard review={j.reviewResult} /> : null;
}

const RACE_STATUS: Record<string, string> = {
  passed: 'passou', failed_build: 'não compilou', failed_tests: 'testes falharam', no_changes: 'sem alterações', not_run: 'não rodou',
  race_no_winner: 'sem vencedor',
};

/** The race between model families: who ran, who won and what happened to the others. */
export function RaceCard({ j }: { j: JobState }) {
  if (!j.race && !j.raceSize) return null;
  if (!j.race) {
    return <SimpleCard title="Corrida entre modelos" text="rodando" line={`${j.raceSize} concorrentes`} tone="run" />;
  }
  const r = j.race;
  return (
    <div class={`card slim b-${r.winner ? 'ok' : 'warn'}`} role="group" aria-label="Corrida entre modelos">
      <div class="card-top">
        <span class="card-title">Corrida entre modelos</span>
        <span class={`state t-${r.winner ? 'ok' : 'warn'}`}>{r.winner ? `vencedor: ${workerShort(r.winner)}` : 'sem vencedor'}</span>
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
                {e.worker === r.winner && <span class="decision-tag">escolhido</span>}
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
  reproduced: ['reproduzido', 'ok'], not_reproduced: ['não reproduzido', 'warn'], compile_error: ['não compilou', 'warn'],
  no_tests: ['sem teste', 'warn'], error: ['erro', 'bad'],
};

/** The check that the reproduction test fails before the fix. */
export function ReproCard({ j }: { j: JobState }) {
  if (!j.repro) return null;
  const [text, tone] = REPRO_LABEL[j.repro.outcome] ?? [j.repro.outcome, 'info' as Tone];
  return <SimpleCard title="Teste de reprodução" text={text} line={[j.repro.message, j.repro.testFiles.join(', ')].filter(Boolean).join(' · ')} tone={tone} />;
}

export function CriticCard({ review }: { review: NonNullable<JobState['reviewResult']> }) {
  const tone: Tone = review.approved ? 'ok' : 'warn';
  return (
    <div class={`card slim b-${tone}`} role="group" aria-label="Revisão cross-model">
      <div class="card-top">
        <span class="card-title">Revisão cross-model ({workerShort(review.provider)})</span>
        <span class={`state t-${tone}`}>{review.approved ? 'Aprovado' : `${plural(review.findings.length, 'achado', 'achados')}`} · {dur(review.durationMs)}</span>
      </div>
      {review.summary && <div class="card-meta">{review.summary}</div>}
      <ReviewFindings review={review} />
    </div>
  );
}

const SEVERITY: Record<string, string> = { blocking: 'bloqueia', warning: 'aviso', note: 'nota' };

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

