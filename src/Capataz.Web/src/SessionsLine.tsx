// The line of a turn that says which jobs of other sessions its prompt listed, each one a link to its session.
import { t } from './i18n';
import { loadExtra, openJobSession, threadOfJob } from './store';
import type { JobEvent } from './types';
import { useEffect } from 'preact/hooks';

/** The jobs of the last `sessions.injected` of a request. */
export const seenJobs = (events: JobEvent[]): string[] =>
  (events.filter((e) => e.type === 'sessions.injected').at(-1)?.payload.jobIds ?? []) as string[];

export function SessionsLine({ events }: { events: JobEvent[] }) {
  const ids = seenJobs(events);
  // An old job is not in the list the page loaded: without this the link would have only its id.
  useEffect(() => { ids.filter((id) => !threadOfJob.value.has(id)).forEach((id) => void loadExtra(id)); }, [ids.join()]);

  if (!ids.length) return null;
  return (
    <div class="mem-line">
      <span>{t('job.sessions.line')}</span>
      <ul>
        {ids.map((id) => (
          <li key={id}>
            <button type="button" class="link-btn" onClick={() => void openJobSession(id)}>
              {threadOfJob.value.get(id)?.jobs.find((j) => j.id === id)?.prompt.split('\n')[0].slice(0, 80) || id}
            </button>
          </li>
        ))}
      </ul>
    </div>
  );
}
