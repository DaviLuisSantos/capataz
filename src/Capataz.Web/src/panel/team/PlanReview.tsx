import { useState } from 'preact/hooks';
import { t, tn } from '../../i18n';
import { announce, dialog, discardJob, executePlan, planDrafts, planWorkers, setPlanWorker, workers } from '../../store';
import type { JobState, PlanSubtask } from '../../types';
import { planEditPayload, removePlanTask } from '../planEditing';

export function PlanReview({ job }: { job: JobState }) {
  if (job.status !== 'planned') return null;
  const plan = planDrafts.value[job.id] ?? job.plan ?? { subtasks: [] };
  const subtasks = plan.subtasks;
  const swaps = planWorkers.value[job.id] ?? {};
  const workerCount = new Set(subtasks.map((s) => swaps[s.id] || s.worker)).size;
  const taskCount = subtasks.length;
  const change = (id: string, patch: Partial<PlanSubtask>) => {
    if ('worker' in patch) setPlanWorker(job.id, id, null);
    planDrafts.value = { ...planDrafts.value, [job.id]: {
      ...plan, subtasks: subtasks.map((task) => task.id === id ? { ...task, ...patch } : task),
    } };
  };
  const add = () => {
    let n = subtasks.length + 1;
    while (subtasks.some((task) => task.id === `task-${n}`)) n++;
    const task: PlanSubtask = {
      id: `task-${n}`, title: t('job.planReview.newTask'), description: '', acceptance: '', files: [], dependsOn: [],
      worker: subtasks[0]?.worker ?? workers.value[0]?.name ?? '',
    };
    planDrafts.value = { ...planDrafts.value, [job.id]: { ...plan, subtasks: [...subtasks, task] } };
  };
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
      <div class="team-plan-editor">
        {subtasks.map((task) => (
          <fieldset key={task.id} class="team-plan-task">
            <legend>{task.id}</legend>
            <label>{t('job.planReview.taskTitle')}
              <input value={task.title} required onInput={(event) => change(task.id, { title: event.currentTarget.value })} />
            </label>
            <label>{t('job.planReview.description')}
              <textarea value={task.description ?? ''} required rows={3} onInput={(event) => change(task.id, { description: event.currentTarget.value })} />
            </label>
            <label>{t('job.planReview.acceptance')}
              <textarea value={task.acceptance ?? ''} required rows={2} onInput={(event) => change(task.id, { acceptance: event.currentTarget.value })} />
            </label>
            <label>{t('job.planReview.files')}
              <textarea value={(task.files ?? []).join('\n')} rows={2} onChange={(event) => change(task.id, { files: event.currentTarget.value.split('\n').map((line) => line.trim()).filter(Boolean) })} />
            </label>
            <div class="team-plan-fields">
              <label>{t('job.planReview.worker')}
                <select value={swaps[task.id] ?? task.worker} onChange={(event) => change(task.id, { worker: event.currentTarget.value })}>
                  {[...new Set([task.worker, ...workers.value.map((worker) => worker.name)])].map((name) => <option key={name} value={name}>{name}</option>)}
                </select>
              </label>
              <label>{t('job.planReview.model')}
                <input value={task.model ?? ''} placeholder={t('job.planReview.inherit')} onInput={(event) => change(task.id, { model: event.currentTarget.value })} />
              </label>
              <label>{t('job.planReview.effort')}
                <input value={task.effort ?? ''} placeholder={t('job.planReview.inherit')} onInput={(event) => change(task.id, { effort: event.currentTarget.value })} />
              </label>
            </div>
            <label>{t('job.planReview.rolePrompt')}
              <textarea value={task.rolePrompt ?? ''} rows={2} onInput={(event) => change(task.id, { rolePrompt: event.currentTarget.value })} />
            </label>
            <fieldset class="team-plan-dependencies">
              <legend>{t('job.planReview.dependencies')}</legend>
              {subtasks.filter((candidate) => candidate.id !== task.id).map((candidate) => (
                <label key={candidate.id}>
                  <input type="checkbox" checked={task.dependsOn?.includes(candidate.id) ?? false}
                    onChange={(event) => change(task.id, { dependsOn: event.currentTarget.checked
                      ? [...(task.dependsOn ?? []), candidate.id]
                      : (task.dependsOn ?? []).filter((id) => id !== candidate.id) })} />
                  {candidate.id} — {candidate.title}
                </label>
              ))}
              {subtasks.length < 2 && <span class="muted">{t('job.planReview.noDependencies')}</span>}
            </fieldset>
            <button type="button" class="btn btn-danger btn-sm" onClick={() => {
              setPlanWorker(job.id, task.id, null);
              planDrafts.value = { ...planDrafts.value, [job.id]: removePlanTask(plan, task.id) };
            }}>{t('job.planReview.removeTask')}</button>
          </fieldset>
        ))}
        <button type="button" class="btn btn-sm" onClick={add}>{t('job.planReview.addTask')}</button>
      </div>
    </section>
  );
}

/** Last child of the panel so `position: sticky` keeps it at the bottom while the long panel scrolls. */
export function PlanActions({ job, k }: { job: JobState; k: string }) {
  const [busy, setBusy] = useState(false);

  if (job.status !== 'planned') return null;
  const plan = planDrafts.value[job.id] ?? job.plan;
  const incomplete = !plan?.subtasks.length || plan.subtasks.some((task) =>
    !task.title.trim() || !task.description?.trim() || !task.acceptance?.trim() || !task.worker.trim());

  const approve = async () => {
    if (busy) return;
    setBusy(true);
    try {
      if (!plan) return;
      planDrafts.value = { ...planDrafts.value, [job.id]: planEditPayload(plan, planWorkers.value[job.id]) };
      await executePlan(job.id, {});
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
        <button type="button" class="btn btn-primary btn-sm" disabled={busy || incomplete} onClick={() => void approve()}>
          {t('job.planReview.approve')}
        </button>
        <button type="button" class="btn btn-sm" disabled={busy} onClick={backToChat}>
          {t('job.planReview.back')}
        </button>
        <button type="button" class="btn btn-danger btn-sm" disabled={busy} onClick={discard}>
          {t('job.planReview.discardPlan')}
        </button>
        {incomplete && <p class="team-desc">{t('job.planReview.required')}</p>}
    </div>
  );
}
