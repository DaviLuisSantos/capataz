import { providerModelLabel, modelEffortLabel, routeFor, unique, usd4, whenAhead, workerShort } from '../fmt';
import { jobData, planWorkers, setPlanWorker, workers } from '../store';
import { t, tn } from '../i18n';
import type { JobState } from '../types';
import { Dot } from '../ui';
import { SimpleCard } from './Cards';

export function PlanCard({ j, open, onToggle }: { j: JobState; open: boolean; onToggle: () => void }) {
  if (j.skipPlan) return <SimpleCard title={t('job.plan.title')} text={t('job.plan.noPlan')} line={t('job.plan.direct')} tone="muted" />;
  if (!j.plan) {
    if (j.status === 'failed') return <SimpleCard title={t('job.plan.title')} text={t('job.plan.failed')} line={j.reason} tone="bad" />;
    if (j.status === 'cancelled') return <SimpleCard title={t('job.plan.title')} text={j.paused ? t('job.plan.paused') : t('job.plan.cancelled')} tone="muted" />;
    if (j.waiting) {
      const { lead, until } = j.waiting;
      return <SimpleCard title={t('job.plan.title')} text={t('job.plan.waiting')} tone="warn"
        line={until ? t('job.plan.waitingUntil', { worker: workerShort(lead), when: whenAhead(until) })
          : t('job.plan.waitingFor', { worker: workerShort(lead) })} />;
    }
    const rejected = (jobData.value[j.id]?.events ?? []).some((e) => e.type === 'plan.rejected');
    return <SimpleCard title={t('job.plan.title')} text={t('job.plan.planning')} tone="run"
      line={rejected ? t('job.plan.rejected') : t('job.plan.reading')} />;
  }
  const subs = j.plan.subtasks || [];
  const n = subs.length || j.subtasks.length;
  const att = j.planAttempts.slice(-1)[0];
  const leadRoute = routeFor(j.routes, 'lead');
  const leadProvider = att?.provider || leadRoute?.worker;
  const leadModel = att?.model || leadRoute?.model;
  const leadLabel = providerModelLabel(leadProvider, leadModel, leadRoute?.effort);
  const meta = [tn('job.shared.subtasks', n)];
  if (j.plan.atomic) meta.push(t('job.plan.atomic'));
  if (leadLabel) meta.push(t('job.shared.lead', { name: leadLabel }));
  if (j.costByRole.lead > 0) meta.push(usd4(j.costByRole.lead));
  return (
    <div class="card slim b-ok" role="group" aria-label={t('job.plan.groupLabel', { subtasks: tn('job.shared.subtasks', n) })}>
      <div class="card-top"><span class="card-title">{t('job.plan.title')}</span><span class="state t-ok"><Dot tone="ok" /> {t('job.plan.ready')}</span></div>
      <div class="card-meta">{meta.join(' · ')}</div>
      {subs.length > 0 && j.status !== 'planned' && (
        <button type="button" class="link-btn" aria-expanded={open} onClick={onToggle}>{open ? t('job.plan.hideSubtasks') : t('job.plan.showSubtasks')}</button>
      )}
      {open && <PlanDetail j={j} />}
    </div>
  );
}

/** The plan as the lead wrote it: summary and subtasks. While it waits for approval, each subtask's executor can be swapped. */
export function PlanDetail({ j }: { j: JobState }) {
  if (!j.plan) return null;
  const subs = j.plan.subtasks || [];
  const swaps = planWorkers.value[j.id] ?? {};
  const canSwap = j.status === 'planned' && workers.value.length > 1;
  return (
    <>
      {j.plan.summary && <div class="card-sum">{j.plan.summary}</div>}
      <ul class="plan-list">
        {subs.map((s) => (
          <li key={s.id} class="plan-item">
            <div class="plan-item-head">
              <span class="mono accent">{s.id}</span>
              <strong>{s.title}</strong>
              {canSwap ? (
                <select class={`pill select${swaps[s.id] ? ' on' : ''}`} aria-label={t('job.plan.executorOf', { id: s.id })}
                  title={t('job.plan.swapTitle')} value={swaps[s.id] ?? s.worker}
                  onChange={(e) => setPlanWorker(j.id, s.id, e.currentTarget.value === s.worker ? null : e.currentTarget.value)}>
                  {unique([s.worker, ...workers.value.map((w) => w.name)]).map((name) => (
                    <option key={name} value={name}>{workerShort(name)}{name === s.worker ? ` (${t('job.plan.planned')})` : ''}</option>
                  ))}
                </select>
              ) : (
                <>
                  <span class="decision-tag">{workerShort(s.worker)}</span>
                  {(() => {
                    const sr = routeFor(j.routes, `subtask:${s.id}`);
                    const sm = modelEffortLabel(sr?.model, sr?.effort);
                    return sm ? <span class="route-pill model mono">{sm}</span> : null;
                  })()}
                </>
              )}
              {s.dependsOn && s.dependsOn.length > 0 && (
                <span class="plan-item-meta mono">{t('job.plan.dependsOn', { list: s.dependsOn.join(', ') })}</span>
              )}
            </div>
            {s.files && s.files.length > 0 && (
              <div class="plan-item-files mono">{s.files.join(' · ')}</div>
            )}
            {s.description && <div class="plan-item-desc">{s.description}</div>}
            {s.acceptance && <div class="plan-item-meta"><b>{t('job.plan.acceptance')}</b> {s.acceptance}</div>}
          </li>
        ))}
      </ul>
    </>
  );
}
