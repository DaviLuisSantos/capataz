import { useEffect, useMemo, useRef, useState } from 'preact/hooks';
import { providerModelLabel, routeFor, workerShort } from '../../fmt';
import { t } from '../../i18n';
import type { JobState } from '../../types';
import { blockers, chain, layout, markOf, notesOf, stageOf, statusLabel, swarmLine, type TeamItem } from '../teamGraph';

interface Props {
  job: JobState;
  items: TeamItem[];
  onOpen: (id: string) => void;
}

export function TeamGraph({ job, items, onOpen }: Props) {
  const [hoveredId, setHoveredId] = useState<string | null>(null);
  const [pinnedId, setPinnedId] = useState<string | null>(null);
  const wrapRef = useRef<HTMLElement>(null);

  useEffect(() => {
    if (pinnedId && !items.some((it) => it.id === pinnedId)) setPinnedId(null);
  }, [items, pinnedId]);

  useEffect(() => {
    if (!pinnedId) return;
    const onKey = (e: KeyboardEvent) => {
      if (e.key !== 'Escape' || e.defaultPrevented || e.isComposing) return;
      const root = wrapRef.current;
      if (!root) return;
      const target = e.target as Element | null;
      const pane = target?.closest?.('.pane');
      if (pane && pane !== root.closest('.pane')) return;
      e.preventDefault();
      e.stopPropagation();
      setPinnedId(null);
    };
    document.addEventListener('keydown', onKey, true);
    return () => document.removeEventListener('keydown', onKey, true);
  }, [pinnedId]);

  const g = useMemo(() => layout(items), [items]);
  const byId = useMemo(() => new Map(items.map((it) => [it.id, it])), [items]);

  if (items.length === 0) return null;

  const activeId = pinnedId ?? hoveredId;
  const activeChain = activeId ? chain(items, activeId) : null;
  const inChain = (id: string) =>
    !activeChain || id === activeId || activeChain.up.has(id) || activeChain.down.has(id);

  const edges: { from: string; to: string; d: string; lit: boolean; dim: boolean }[] = [];
  for (const it of items) {
    const toPos = g.nodes[it.id];
    if (!toPos) continue;
    for (const dep of it.dependsOn) {
      const fromPos = g.nodes[dep];
      if (!fromPos) continue;
      const x1 = fromPos.x + g.w;
      const y1 = fromPos.y + g.h / 2;
      const x2 = toPos.x;
      const y2 = toPos.y + g.h / 2;
      const dx = Math.max(24, (x2 - x1) * 0.5);
      const d = `M ${x1} ${y1} C ${x1 + dx} ${y1}, ${x2 - dx} ${y2}, ${x2} ${y2}`;
      const lit = !!activeChain && inChain(dep) && inChain(it.id);
      const dim = !!activeChain && !lit;
      edges.push({ from: dep, to: it.id, d, lit, dim });
    }
  }

  const selectedItem = activeId ? byId.get(activeId) ?? null : null;
  const selectedRoute = selectedItem ? routeFor(job.routes, `subtask:${selectedItem.id}`) : null;
  const selectedWho = selectedItem
    ? selectedRoute
      ? providerModelLabel(selectedRoute.worker, selectedRoute.model, selectedRoute.effort)
      : providerModelLabel(selectedItem.worker)
    : '';
  const selectedBlockers = selectedItem ? blockers(items, selectedItem.id) : [];
  const selectedReleases = selectedItem
    ? items.filter((it) => it.dependsOn.includes(selectedItem.id)).map((it) => it.id)
    : [];

  return (
    <section ref={wrapRef} class="team-sec" aria-label={t('job.teamGraphView.title')}>
      <h3>{t('job.teamGraphView.title')}</h3>
      <p class="team-desc">
        {t('job.teamGraphView.desc')}
      </p>
      {swarmLine(job) && <p class="team-desc">{swarmLine(job)}</p>}

      <div class="team-graph-scroll">
        <div class="team-graph-canvas" style={{ width: `${g.width}px`, height: `${g.height}px` }}>
          <svg class="team-graph-svg" width={g.width} height={g.height} aria-hidden="true">
            <defs>
              <marker id="team-arrow" viewBox="0 0 8 8" refX="7" refY="4" markerWidth="6" markerHeight="6" orient="auto">
                <path d="M 0 1 L 7 4 L 0 7 z" fill="currentColor" />
              </marker>
            </defs>
            {edges.map((e) => (
              <path
                key={`${e.from}->${e.to}`}
                d={e.d}
                class={`team-edge${e.lit ? ' is-lit' : ''}${e.dim ? ' is-dim' : ''}`}
                marker-end="url(#team-arrow)"
              />
            ))}
          </svg>

          {items.map((it) => {
            const pos = g.nodes[it.id];
            if (!pos) return null;
            const st = stageOf(it.status);
            const route = routeFor(job.routes, `subtask:${it.id}`);
            const worker = workerShort(route?.worker ?? it.worker);
            const dim = !!activeChain && !inChain(it.id);
            const pinned = pinnedId === it.id;
            const mark = markOf(it);
            return (
              <button
                key={it.id}
                type="button"
                class={`team-node b-${st}${dim ? ' is-dim' : ''}${pinned ? ' is-pinned' : ''}`}
                style={{ left: `${pos.x}px`, top: `${pos.y}px`, width: `${g.w}px`, height: `${g.h}px` }}
                aria-pressed={pinned}
                onMouseEnter={() => setHoveredId(it.id)}
                onMouseLeave={() => setHoveredId((cur) => (cur === it.id ? null : cur))}
                onFocus={() => setHoveredId(it.id)}
                onBlur={() => setHoveredId((cur) => (cur === it.id ? null : cur))}
                onClick={() => setPinnedId((cur) => (cur === it.id ? null : it.id))}
              >
                <span class="team-node-top">
                  <span class="mono" title={it.id}>{it.id}</span>
                  <span>{statusLabel(it.status)}</span>
                </span>
                <span class="team-node-title">{it.title}</span>
                <span class="team-node-foot">
                  <span>{worker}</span>
                  {mark && <span class={mark === 'blocked' ? 't-bad' : undefined}>{t(`job.teamGraph.mark.${mark}`)}</span>}
                </span>
              </button>
            );
          })}
        </div>
      </div>

      {selectedItem && (
        <div class="team-detail" aria-live="polite">
          <div class="team-detail-head">
            <span class="mono accent">{selectedItem.id}</span>
            <span>{selectedItem.title}</span>
          </div>
          <div class="team-detail-meta">{selectedWho}</div>
          {notesOf(selectedItem).map((note) => <div key={note} class="team-detail-meta">{note}</div>)}
          {stageOf(selectedItem.status) !== 'wait' && (
            <button type="button" class="btn btn-sm" onClick={() => onOpen(selectedItem.id)}>{t('job.teamGraphView.viewActivity')}</button>
          )}
          <div class="team-detail-rel">
            <div>
              <strong>{t('job.teamGraphView.waitsFor')}</strong>{' '}
              {selectedBlockers.length === 0 ? (
                t('job.teamGraphView.nothing')
              ) : (
                selectedBlockers.map((bid, idx) => {
                  const dep = byId.get(bid);
                  const failed = dep && stageOf(dep.status) === 'bad';
                  return (
                    <span key={bid} class={failed ? 't-bad' : undefined}>
                      {idx > 0 ? ', ' : ''}
                      <span class="mono">{bid}</span>
                      {failed ? ` (${t('job.teamGraphView.failed')})` : ''}
                    </span>
                  );
                })
              )}
            </div>
            <div>
              <strong>{t('job.teamGraphView.unblocks')}</strong>{' '}
              {selectedReleases.length === 0 ? (
                t('job.teamGraphView.noTask')
              ) : (
                selectedReleases.map((rid, idx) => (
                  <span key={rid}>
                    {idx > 0 ? ', ' : ''}
                    <span class="mono">{rid}</span>
                  </span>
                ))
              )}
            </div>
          </div>
        </div>
      )}
    </section>
  );
}
