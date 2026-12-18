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
    <section class="team-sec" aria-label="Resumo">
      <h3>Resumo</h3>
      <p class="team-desc">Quantas tarefas o plano tem e como estão andando</p>

      <div class="team-grid">
        <div class="team-stat">
          <div class="team-stat-body">
            <span class="team-stat-label">Progresso</span>
            <span class="team-stat-val mono">{c.done}/{c.total}</span>
          </div>
          <svg class="team-ring" viewBox="0 0 36 36" aria-hidden="true">
            <circle class="team-ring-bg" cx="18" cy="18" r={RING_R} />
            <circle class="team-ring-fg" cx="18" cy="18" r={RING_R} stroke-dasharray={dash} />
          </svg>
        </div>

        <div class="team-stat">
          <div class="team-stat-body">
            <span class="team-stat-label">Executores</span>
            <span class="team-stat-val mono">{activeWorkers}/{workers.length}</span>
            <span class="team-stat-sub">{activeWorkers} rodando</span>
          </div>
        </div>

        <div class="team-stat">
          <div class="team-stat-body">
            <span class="team-stat-label">Em andamento · aguardando</span>
            <span class="team-stat-val mono">{c.running} · {c.waiting}</span>
          </div>
        </div>

        <div class="team-stat">
          <div class="team-stat-body">
            <span class="team-stat-label">Entregues</span>
            <span class="team-stat-val mono">{c.done}</span>
            {c.bad > 0 && <span class="team-stat-sub t-bad">{c.bad} falhou</span>}
          </div>
        </div>
      </div>

      <div class="team-seg" role="img" aria-label={`Distribuição das ${c.total} tarefas`}>
        {items.map((it) => {
          const st = stageOf(it.status);
          return <span key={it.id} class={`s-${st}`} title={`${it.id}: ${it.title}`} />;
        })}
      </div>
    </section>
  );
}
