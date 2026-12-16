import { useState } from 'preact/hooks';
import { decisionLine, dur, excludedLine, modelEffortLabel, routeReasonLabel, routeSourceLabel, routeTargetLabel, usd4, workerChain, workerShort } from '../fmt';
import type { JobState, PlanChoice } from '../types';

type Retry = (prompt: string, plan?: PlanChoice) => void;

export function DecisionSection({ j, onRetryWithPlan }: { j: JobState; onRetryWithPlan?: Retry }) {
  const [open, setOpen] = useState(false);
  if (!j.decision && (!j.routes || j.routes.length === 0) && !j.advice) return null;

  const { workers, hadSwap } = workerChain(j);
  const summary = j.decision
    ? decisionLine(j.decision, j.routes)
    : workers.map(workerShort).join(' → ');
  const srcLabel = j.decision ? routeSourceLabel(j.decision.source) : 'Pipeline';
  const swapRoutes = (j.routes ?? []).filter((r) =>
    r.route.diverged || ['worker_fallback', 'budget_swap', 'cross_model_repair', 'lead_fallback', 'escalation_model'].includes(r.route.reason));

  return (
    <div class="decision-wrap">
      <button type="button" class={`decision-pill${open ? ' open' : ''}`} aria-expanded={open}
        onClick={() => setOpen(!open)} title="Ver o porquê da escolha de modelo e modo">
        <span class="mono">{summary}</span>
        <span class="decision-tag">{srcLabel}</span>
        {(hadSwap || swapRoutes.length > 0) && <span class="decision-tag warn">troca/failover</span>}
        <span class="grow" />
        <span class="decision-toggle">{open ? 'Ocultar ▴' : 'Por que? ▾'}</span>
      </button>
      {open && <DecisionDetail j={j} onRetryWithPlan={onRetryWithPlan} />}
    </div>
  );
}

/** Why this request went the way it did: reason, who decided, who was left out, the executed route and the advisor. */
export function DecisionDetail({ j, onRetryWithPlan }: { j: JobState; onRetryWithPlan?: Retry }) {
  const srcLabel = j.decision ? routeSourceLabel(j.decision.source) : 'Pipeline';
  return (
    <div class="decision-card" role="region" aria-label="Tomada de decisão deste pedido">
      {j.decision && (
        <div class="decision-block">
          <div class="decision-lbl">Por que essa decisão</div>
          <div class="decision-reason">{j.decision.reason || 'Sem justificativa registrada.'}</div>
          <div class="decision-meta mono">
            {[
              `decisor: ${srcLabel}`,
              j.decision.usage?.model ? `modelo: ${j.decision.usage.model}` : null,
              j.decision.usage?.durationMs != null ? dur(j.decision.usage.durationMs) : null,
              j.decision.usage?.costUsd ? usd4(j.decision.usage.costUsd) : null,
              j.decision.autoWorkers === true ? 'seleção automática' : j.decision.autoWorkers === false ? 'workers definidos no pedido' : null,
            ].filter(Boolean).join(' · ')}
          </div>
        </div>
      )}
      {j.decision?.excluded && j.decision.excluded.length > 0 && (
        <div class="decision-block">
          <div class="decision-lbl">Workers deixados de fora</div>
          <ul class="decision-excluded">
            {j.decision.excluded.map((e) => (
              <li key={e.worker} class="decision-meta mono">{excludedLine(e)}</li>
            ))}
          </ul>
        </div>
      )}
      {j.routes && j.routes.length > 0 && (
        <div class="decision-block">
          <div class="decision-lbl">Trilha de modelos executados</div>
          <ul class="decision-trace">
            {j.routes.map((item, idx) => {
              const r = item.route;
              const workerChanged = r.plannedWorker.toLowerCase() !== r.worker.toLowerCase();
              const modelChanged = (r.plannedModel || '').toLowerCase() !== (r.model || '').toLowerCase()
                || (r.plannedEffort || '').toLowerCase() !== (r.effort || '').toLowerCase();
              const changed = workerChanged || modelChanged;
              const plannedBits = modelEffortLabel(r.plannedModel, r.plannedEffort);
              const modelBits = modelEffortLabel(r.model, r.effort);
              const isFallback = ['worker_fallback', 'budget_swap', 'cross_model_repair', 'lead_fallback', 'escalation_model'].includes(r.reason);
              return (
                <li key={`${item.target}-${idx}`} class="decision-step">
                  <span class="decision-step-target mono">{routeTargetLabel(item.target)}</span>
                  <span class="decision-step-route">
                    {changed ? (
                      <>
                        <span class="muted">{workerShort(r.plannedWorker)}{plannedBits ? ` (${plannedBits})` : ''}</span>
                        <span> → </span>
                        <b>{workerShort(r.worker)}</b>
                      </>
                    ) : (
                      <b>{workerShort(r.worker)}</b>
                    )}
                    {modelBits && <span class="route-pill model mono">{modelBits}</span>}
                  </span>
                  <span class={`decision-tag${isFallback ? ' warn' : ''}`}>{routeReasonLabel(r.reason)}</span>
                </li>
              );
            })}
          </ul>
        </div>
      )}
      {j.advice && (
        <div class="decision-meta mono">
          assessor de regras: {j.advice.exit} · {workerShort(j.advice.worker)} ({j.advice.rule}{j.advice.confidence ? `, confiança ${j.advice.confidence}` : ''})
        </div>
      )}
      {j.decision && (j.question || !j.decision.plan) && onRetryWithPlan && (
        <div class="decision-actions">
          <button type="button" class="btn btn-sm" onClick={() => onRetryWithPlan(j.prompt, 'plan-only')}>
            Reenviar com plano (Lead)
          </button>
        </div>
      )}
    </div>
  );
}
