import { modelEffortLabel, routeFor, secs, usd4, workerShort } from '../../fmt';
import { t } from '../../i18n';
import type { JobState } from '../../types';
import { Dot } from '../../ui';
import { byWorker, stageOf, stageTone, statusLabel, type TeamItem } from '../teamGraph';

export function TeamMembers({ job, items, onOpen, highlightedMemberId }: { job: JobState; items: TeamItem[]; onOpen: (id: string) => void; highlightedMemberId?: string | null }) {
  const groups = byWorker(items);

  return (
    <section class="team-sec" aria-label={t('job.teamMembers.title')}>
      <h3>{t('job.teamMembers.title')}</h3>
      <p class="team-desc">{t('job.teamMembers.desc')}</p>

      <div class="team-workers">
        {groups.map((g) => {
          const running = g.items.some((it) => stageOf(it.status) === 'run');
          const firstRoute = g.items
            .map((it) => routeFor(job.routes, `subtask:${it.id}`))
            .find((r) => !!r?.model || !!r?.effort);
          const model = firstRoute ? modelEffortLabel(firstRoute.model, firstRoute.effort) : '';

          return (
            <details key={g.worker} class={`team-worker ${job.plan?.subtasks.some(task => task.worker === g.worker && task.assignee === highlightedMemberId) ? 'selected' : ''}`} open>
              <summary>
                <span class="team-worker-who">
                  <Dot tone={running ? 'run' : 'muted'} />
                  <span>{workerShort(g.worker)}</span>
                  {model && <span class="team-worker-model">{model}</span>}
                </span>
                <span class="team-worker-meta mono">
                  <span>{running ? t('job.teamMembers.running') : t('job.teamMembers.stopped')}</span>
                  <span>{g.done}/{g.items.length}</span>
                </span>
              </summary>
              <div class="team-chips">
                {g.items.map((it) => {
                  const st = stageOf(it.status);
                  return (
                    <button
                      key={it.id}
                      type="button"
                      class={`team-chip s-${st}`}
                      title={`${it.title} — ${statusLabel(it.status)}`}
                      onClick={() => onOpen(it.id)}
                    >
                      {it.id}
                    </button>
                  );
                })}
              </div>
            </details>
          );
        })}
      </div>
    </section>
  );
}

export function TeamProgress({ items, onOpen }: { items: TeamItem[]; onOpen: (id: string) => void }) {
  return (
    <section class="team-sec" aria-label={t('job.teamMembers.progress')}>
      <h3>{t('job.teamMembers.progress')}</h3>
      <p class="team-desc">{t('job.teamMembers.progressDesc')}</p>

      <ul class="team-progress-list">
        {items.map((it) => {
          const tone = stageTone(stageOf(it.status));
          return (
            <li key={it.id}>
              <button type="button" class="team-progress-row" onClick={() => onOpen(it.id)}>
                <Dot tone={tone} />
                <span class="mono accent">{it.id}</span>
                <span class="team-progress-title" title={it.title}>{it.title}</span>
                <span class="team-progress-meta mono">
                  <span>{statusLabel(it.status)}</span>
                  {it.durationMs != null && <span>{secs(it.durationMs)}</span>}
                  {it.costUsd != null && <span>{usd4(it.costUsd)}</span>}
                </span>
              </button>
            </li>
          );
        })}
      </ul>
    </section>
  );
}
