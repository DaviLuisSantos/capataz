import { t } from '../../i18n';
import { byWorker, counts, stageOf, type TeamItem } from '../teamGraph';

const RING_R = 14;
const RING_C = 2 * Math.PI * RING_R;

export function TeamSummary({ items }: { items: TeamItem[] }) {
  const c = counts(items);
  const workers = byWorker(items);
  const activeWorkers = workers.filter((w) => w.items.some((it) => stageOf(it.status) === 'run')).length;
  const pct = c.total > 0 ? c.done / c.total : 0;
  const dash = `${(pct * RING_C).toFixed(2)} ${RING_C.toFixed(2)}`;

  return (
    <section class="team-sec" aria-label={t('job.teamSummary.title')}>
      <h3>{t('job.teamSummary.title')}</h3>
      <p class="team-desc">{t('job.teamSummary.desc')}</p>

      <div class="team-grid">
        <div class="team-stat">
          <div class="team-stat-body">
            <span class="team-stat-label">{t('job.teamSummary.progress')}</span>
            <span class="team-stat-val mono">{c.done}/{c.total}</span>
          </div>
          <svg class="team-ring" viewBox="0 0 36 36" aria-hidden="true">
            <circle class="team-ring-bg" cx="18" cy="18" r={RING_R} />
            <circle class="team-ring-fg" cx="18" cy="18" r={RING_R} stroke-dasharray={dash} />
          </svg>
        </div>

        <div class="team-stat">
          <div class="team-stat-body">
            <span class="team-stat-label">{t('job.teamSummary.executors')}</span>
            <span class="team-stat-val mono">{activeWorkers}/{workers.length}</span>
            <span class="team-stat-sub">{t('job.teamSummary.running', { n: activeWorkers })}</span>
          </div>
        </div>

        <div class="team-stat">
          <div class="team-stat-body">
            <span class="team-stat-label">{t('job.teamSummary.runningWaiting')}</span>
            <span class="team-stat-val mono">{c.running} · {c.waiting}</span>
          </div>
        </div>

        <div class="team-stat">
          <div class="team-stat-body">
            <span class="team-stat-label">{t('job.teamSummary.delivered')}</span>
            <span class="team-stat-val mono">{c.done}</span>
            {c.bad > 0 && <span class="team-stat-sub t-bad">{t('job.teamSummary.bad', { n: c.bad })}</span>}
          </div>
        </div>

        <div class="team-stat">
          <div class="team-stat-body">
            <span class="team-stat-label">{t('job.teamSummary.coverage')}</span>
            <span class="team-stat-val mono">{t('job.teamSummary.coveragePct', { n: (pct * 100).toFixed(0) })}</span>
          </div>
        </div>
      </div>

      <div class="team-seg" role="img" aria-label={t('job.teamSummary.distribution', { n: c.total })}>
        {items.map((it) => {
          const st = stageOf(it.status);
          return <span key={it.id} class={`s-${st}`} title={`${it.id}: ${it.title}`} />;
        })}
      </div>
    </section>
  );
}
