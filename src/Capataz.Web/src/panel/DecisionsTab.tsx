import { useEffect } from 'preact/hooks';
import { t, tn } from '../i18n';
import { clip, providerModelLabel, routeReasonLabel, routeSourceLabel, routeTargetLabel, usd4, workerChain, workerShort } from '../fmt';
import { closePanel, type PanelState } from '../panel';
import { jobData, liveSummary, refreshJob } from '../store';
import type { JobState, Thread } from '../types';

/** O custo somado dos turnos, por papel; vazio quando nada custou. */
export function costText(costs: (JobState['costByRole'] | undefined)[]): string {
  const sum = (of: (c: JobState['costByRole']) => number) => costs.reduce((total, c) => total + (c ? of(c) : 0), 0);
  const lead = sum((c) => c.lead);
  const workers = sum((c) => c.workers);
  const repair = sum((c) => c.repair + c.escalation);
  // Um servidor de versão anterior não manda o custo das revisões.
  const review = sum((c) => c.review ?? 0);
  if (lead + workers + repair + review <= 0) return '';
  return [
    t('job.decisionsTab.cost', { lead: usd4(lead), workers: usd4(workers) }),
    repair > 0 && t('job.decisionsTab.repairCost', { cost: usd4(repair) }),
    review > 0 && t('job.decisionsTab.reviewCost', { cost: usd4(review) }),
  ].filter(Boolean).join(' · ');
}

export function DecisionsTab({ k, thread }: { k: string; thread: Thread | null; workspaceId: string | null; state: PanelState }) {
  useEffect(() => {
    for (const sum of thread?.jobs ?? []) {
      if (!jobData.value[sum.id]?.j) void refreshJob(sum.id);
    }
  }, [thread?.jobs.map((s) => s.id).join(',')]);

  if (!thread) return null;

  const turns = thread.jobs.map((sum) => ({ sum, full: jobData.value[sum.id]?.j ?? null }));
  const cost = costText(turns.map((turn) => turn.full?.costByRole));
  const swaps = turns.filter((turn) => {
    if (turn.full) return workerChain(turn.full).hadSwap;
    return false;
  }).length;

  const jump = (id: string) => {
    closePanel(k);
    document.getElementById(`job-${id}`)?.scrollIntoView({ behavior: 'smooth', block: 'start' });
  };

  return (
    <>
      <div class="decisions-head">
        <strong>{t('job.decisionsTab.title')}</strong>
        <span class="card-meta mono">
          {tn('job.decisionsTab.turns', turns.length)}
          {swaps > 0 ? ` · ${tn('job.decisionsTab.swaps', swaps)}` : ''}
          {cost ? ` · ${cost}` : ''}
        </span>
      </div>
      <div class="decisions-list">
        {turns.map(({ sum, full }, idx) => {
          const liveSum = liveSummary(sum);
          const chain = full ? workerChain(full) : { workers: liveSum.decision ? [liveSum.decision.worker] : [], hadSwap: false };
          const d = full?.decision ?? liveSum.decision;
          return (
            <div key={sum.id} class="decisions-turn">
              <div class="decisions-turn-head">
                <button type="button" class="link-btn mono" onClick={() => jump(sum.id)}>
                  {t('job.decisionsTab.turn', { n: idx + 1 })}
                </button>
                <span class="decisions-prompt" title={liveSum.prompt}>{clip(liveSum.prompt, 72)}</span>
                <span class="grow" />
                {chain.workers.length > 0 && (
                  <span class={`decision-tag${chain.hadSwap ? ' warn' : ''}`}>
                    {chain.workers.map(workerShort).join(' → ')}
                  </span>
                )}
                {d && <span class="decision-tag">{routeSourceLabel(d.source)}</span>}
              </div>
              {d?.reason && <div class="decision-reason">{d.reason}</div>}
              {full?.routes && full.routes.length > 0 && (
                <div class="decisions-routes">
                  {full.routes.map((r, rIdx) => {
                    const rt = r.route;
                    const changed = rt.plannedWorker.toLowerCase() !== rt.worker.toLowerCase()
                      || (rt.plannedModel || '').toLowerCase() !== (rt.model || '').toLowerCase()
                      || (rt.plannedEffort || '').toLowerCase() !== (rt.effort || '').toLowerCase();
                    const actual = providerModelLabel(rt.worker, rt.model, rt.effort);
                    const planned = providerModelLabel(rt.plannedWorker, rt.plannedModel, rt.plannedEffort);
                    return (
                      <span key={rIdx} class="decisions-route-chip mono">
                        {routeTargetLabel(r.target)}: {changed ? `${planned} → ${actual}` : actual} ({routeReasonLabel(rt.reason)})
                      </span>
                    );
                  })}
                </div>
              )}
              {full?.advice && (
                <div class="card-meta mono">
                  {t('job.decisionsTab.advisor', {
                    exit: full.advice.exit, worker: workerShort(full.advice.worker), rule: full.advice.rule,
                    confidence: full.advice.confidence ? `, ${full.advice.confidence}` : '',
                  })}
                </div>
              )}
            </div>
          );
        })}
      </div>
    </>
  );
}
