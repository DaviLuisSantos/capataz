import { useState } from 'preact/hooks';
import { t, tn } from '../../i18n';
import { announce, dialog, discardJob, executePlan, planWorkers } from '../../store';
import type { JobState } from '../../types';

export function PlanReview({ job }: { job: JobState }) {
  if (job.status !== 'planned') return null;
  const subtasks = job.plan?.subtasks ?? [];
  const swaps = planWorkers.value[job.id] ?? {};
  const workerCount = new Set(subtasks.map((s) => swaps[s.id] || s.worker)).size;
  const taskCount = subtasks.length;
  return (
    <section class="team-sec" aria-label={t('job.planReview.title')}>
      <h3>{t('job.planReview.title')}</h3>
      <p class="team-desc">{t('job.planReview.desc')}</p>
      <div class="team-plan">
        <div class="team-plan-steps">{t('job.planReview.steps')}</div>
        <p class="team-desc">
          {t('job.planReview.notice', { executors: tn('job.planReview.executors', workerCount), tasks: tn('job.planReview.tasks', taskCount) })}
        </p>
      </div>
    </section>
  );
}

/** Last child of the panel so `position: sticky` keeps it at the bottom while the long panel scrolls. */
export function PlanActions({ job, k }: { job: JobState; k: string }) {
  const [busy, setBusy] = useState(false);

  if (job.status !== 'planned') return null;

  const approve = async () => {
    if (busy) return;
    setBusy(true);
    try {
      await executePlan(job.id);
    } catch (err) {
      announce(err instanceof Error ? err.message : String(err));
    } finally {
      setBusy(false);
    }
  };

  const backToChat = () => {
    document.getElementById(`ta-${k}`)?.focus();
  };

  const discard = () => {
    dialog.value = {
      text: t('job.planReview.discardAsk'),
      okLabel: t('job.planReview.discardOk'),
      danger: true,
      onOk: () => {
        dialog.value = {
          text: t('job.planReview.discardConfirm'),
          okLabel: t('job.planReview.confirm'),
          danger: true,
          onOk: () => {
            void discardJob(job.id).catch((err) => announce(err instanceof Error ? err.message : String(err)));
          },
        };
      },
    };
  };

  return (
    <div class="team-plan-foot">
        <button type="button" class="btn btn-primary btn-sm" disabled={busy} onClick={() => void approve()}>
          {t('job.planReview.approve')}
        </button>
        <button type="button" class="btn btn-sm" disabled={busy} onClick={backToChat}>
          {t('job.planReview.back')}
        </button>
        <button type="button" class="btn btn-danger btn-sm" disabled={busy} onClick={discard}>
          {t('job.planReview.discardPlan')}
        </button>
    </div>
  );
}
