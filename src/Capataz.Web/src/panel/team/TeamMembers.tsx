import { modelEffortLabel, routeFor, secs, usd4, workerShort } from '../../fmt';
import { t } from '../../i18n';
import type { JobState } from '../../types';
import { Dot } from '../../ui';
import { byWorker, stageOf, stageTone, statusLabel, type TeamItem } from '../teamGraph';

export function mailboxCountForWorker(worker: string, items: TeamItem[], pendingQuestions: JobState['pendingQuestions']): number {
  let count = 0;
  for (const q of pendingQuestions ?? []) {
    const subtask = items.find((it) => it.id === q.subtaskId);
    if (subtask && subtask.worker === worker) count++;
  }
  return count;
}

export function TeamMembers({ job, items, onOpen, selectedTaskId, highlightedMemberId, onSelectMember, onSelectTask }: { job: JobState; items: TeamItem[]; onOpen: (id: string) => void; selectedTaskId?: string; highlightedMemberId?: string; onSelectMember?: (memberId: string) => void; onSelectTask?: (taskId: string) => void }) {
  const groups = byWorker(items);
  const mailboxCounts = new Map<string, number>();
  if (job.pendingQuestions) {
    for (const g of groups) {
      mailboxCounts.set(g.worker, mailboxCountForWorker(g.worker, items, job.pendingQuestions));
    }
  }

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
          const unread = mailboxCounts.get(g.worker) ?? 0;

          return (
            <details key={g.worker} class="team-worker" open>
              <summary>
                <span class="team-worker-who">
                  <Dot tone={running ? 'run' : 'muted'} />
                  <span>{workerShort(g.worker)}</span>
                  {model && <span class="team-worker-model">{model}</span>}
                  {unread > 0 && (
                    <span class="team-worker-unread">
                      {t('job.teamMembers.mailboxCount', { n: unread })}
                    </span>
                  )}
                </span>
                <span class="team-worker-meta mono">
                  <span>{running ? t('job.teamMembers.running') : t('job.teamMembers.stopped')}</span>
                  <span>{g.done}/{g.items.length}</span>
                </span>
              </summary>
              <div class="team-chips">
                {g.items.map((it) => {
                  const st = stageOf(it.status);
                  const isSelectedTask = selectedTaskId === it.id;
                  return (
                    <button
                      key={it.id}
                      type="button"
                      class={`team-chip s-${st} ${isSelectedTask ? ' selected' : ''}`}
                      title={`${it.title} — ${statusLabel(it.status)}`}
                      onClick={() => onSelectTask(it.id)}
                    >
                      {it.id}
                    </button>
                  );
                })}
              </div>
              {highlightedMemberId === g.worker && (
                <div class="team-member-highlight">
                  {t('job.teamMembers.selected', { worker: workerShort(g.worker) })}
                </div>
              )}
            </details>
          );
        })}
      </div>
    </section>
  );
}

export function TeamProgress({ items, onOpen, selectedTaskId, highlightedMemberId, onSelectMember, onSelectTask }: { items: TeamItem[]; onOpen: (id: string) => void; selectedTaskId?: string; highlightedMemberId?: string; onSelectMember?: (memberId: string) => void; onSelectTask?: (taskId: string) => void }) {
  return (
    <section class="team-sec" aria-label={t('job.teamMembers.progress')}>
      <h3>{t('job.teamMembers.progress')}</h3>
      <p class="team-desc">{t('job.teamMembers.progressDesc')}</p>

      <ul class="team-progress-list">
        {items.map((it) => {
          const tone = stageTone(stageOf(it.status));
          const isSelectedTask = selectedTaskId === it.id;
          return (
            <li key={it.id}>
              <button type="button" class="team-progress-row{isSelectedTask ? ' selected' : ''}" onClick={() => onSelectTask(it.id)}>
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
