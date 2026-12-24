// The agents of a request on one line, joined by the thread of the work: solid where it has passed, dashed ahead.
// Opened, the same agents as a map of what waits for what.
import { useId, useLayoutEffect, useRef, useState } from 'preact/hooks';
import { STATE_LABEL, agentName, agentRows, agentWho, fitLayout, graphItems, speaks, swapText, type AgentRow, type AgentState } from './agents';
import { dur, unique, workerShort } from './fmt';
import { t } from './i18n';
import { levels } from './panel/teamGraph';
import { ProviderMark } from './ProviderMark';
import { announce, jobData, retrySubtask, workers } from './store';
import type { JobState } from './types';
import { Elapsed, Icon } from './ui';

/** The sign on the corner of a mark, so the state does not depend on its colour. Waiting and running are told by the ring. */
const SIGN: Partial<Record<AgentState, string>> = {
  done: 'M5 13l5 5L19 7',
  failed: 'M6 6l12 12M18 6 6 18',
  skipped: 'M5 12h14',
  verifying: 'M10 4a6 6 0 1 0 0 12 6 6 0 0 0 0-12ZM15 15l5 5',
};

/** Nothing else is expected from it, so the work goes on to who waits for it. */
const passed = (r: AgentRow | undefined) => r?.state === 'done' || r?.state === 'skipped';

function describe(r: AgentRow): string[] {
  return [
    `${agentName(r)}: ${r.title}`,
    agentWho(r),
    [STATE_LABEL[r.state], r.durationMs != null && !r.active ? dur(r.durationMs) : ''].filter(Boolean).join(' '),
    r.action,
    r.detail ?? '',
    r.swap ? swapText(r.swap) : '',
  ].filter(Boolean);
}

function AgentMark({ row }: { row: AgentRow }) {
  const sign = SIGN[row.state];
  return (
    <span class={`agent-mark s-${row.state}${row.active ? ' is-active' : ''}`} aria-hidden="true">
      {row.swap && <span class="agent-old"><ProviderMark worker={row.swap.from.provider} size={12} /></span>}
      <span class="agent-ring">
        {row.provider ? <ProviderMark worker={row.provider} size={13} />
          : <Icon name={row.role === 'tests' ? 'flask' : row.role === 'critic' ? 'eye' : 'spark'} size={13} />}
        {sign && (
          <svg class="agent-sign" viewBox="0 0 24 24"><path d={sign} /></svg>
        )}
      </span>
    </span>
  );
}

export function AgentMap({ job, onSelect }: { job: JobState; onSelect?: (id: string) => void }) {
  const [open, setOpen] = useState(false);
  const mapId = useId();
  const data = jobData.value[job.id];
  const rows = agentRows(job, data?.events ?? [], data?.calls ?? {}, Date.now());
  if (rows.length === 0) return null;
  if (job.question || job.chat) return <Author row={rows[0]} onSelect={onSelect} />;
  // Only a subtask with an attempt going on can be redone, and never in a race.
  const retryable = job.isTerminal || job.raceSize ? [] : rows.filter((r) => r.role === 'worker' && r.active);

  return (
    <section class="plan-bar agents" aria-label={t('shell.agentMap.label')}>
      <div class="agents-head">
        {open
          ? <span class="agents-count">{t('shell.agentMap.count', { done: rows.filter((r) => r.state === 'done').length, total: rows.length })}</span>
          : <Line rows={rows} onSelect={onSelect} />}
        <button type="button" class="agents-toggle" aria-expanded={open} aria-controls={open ? mapId : undefined}
          title={open ? t('shell.agentMap.collapse') : t('shell.agentMap.expand')}
          aria-label={open ? t('shell.agentMap.collapse') : t('shell.agentMap.expand')}
          onClick={() => setOpen(!open)}>
          <Icon name={open ? 'chevronDown' : 'chevron'} size={12} />
        </button>
      </div>
      {open && (
        <div id={mapId} class="agents-open">
          <Graph rows={rows} onSelect={onSelect} />
          {rows.map((r) => r.detail && (
            <p key={r.id} class="agents-note"><b>{agentName(r)}</b> {r.detail}</p>
          ))}
          {rows.map((r) => r.swap && (
            <p key={r.id} class="agents-note"><b>{agentName(r)}</b> {swapText(r.swap)}</p>
          ))}
          {retryable.map((r) => <Retry key={r.id} jobId={job.id} row={r} />)}
        </div>
      )}
    </section>
  );
}

/** Stops the attempt of a running subtask and starts it again with the chosen worker. */
function Retry({ jobId, row }: { jobId: string; row: AgentRow }) {
  const [open, setOpen] = useState(false);
  const [picked, setPicked] = useState('');
  const [fromScratch, setFromScratch] = useState(false);
  const [busy, setBusy] = useState(false);
  const [err, setErr] = useState('');
  const trigger = useRef<HTMLButtonElement>(null);
  const select = useRef<HTMLSelectElement>(null);
  const closed = useRef(false);
  // The focus follows the form: into it when it opens, back to its button when it closes.
  useLayoutEffect(() => {
    if (open) select.current?.focus();
    else if (closed.current) trigger.current?.focus();
    closed.current = open;
  }, [open]);

  const names = unique([...(row.provider ? [row.provider] : []), ...workers.value.map((w) => w.name)]);
  // Redoing is mostly for trying somebody else: the form opens on the first other worker that can run.
  const other = workers.value.find((w) => w.name !== row.provider && w.healthy !== false)?.name;
  const worker = picked || other || names[0] || '';
  const close = () => { setOpen(false); setErr(''); };
  const send = async (e: Event) => {
    e.preventDefault();
    if (busy) return;
    setBusy(true);
    setErr('');
    try {
      await retrySubtask(jobId, row.id, { worker: worker || undefined, fromScratch });
      announce(t('shell.agentMap.retry.sent', { id: row.id }));
      close();
    } catch (x) {
      setErr((x as Error).message);
    }
    setBusy(false);
  };

  if (!open) {
    return (
      <p class="agents-note agents-retry">
        <b>{agentName(row)}</b> <span>{agentWho(row)}</span>
        <button ref={trigger} type="button" class="btn btn-sm" aria-label={t('shell.agentMap.retry.label', { id: row.id })}
          onClick={() => setOpen(true)}>{t('shell.agentMap.retry.open')}</button>
      </p>
    );
  }
  return (
    <form class="agents-note agents-retry is-open" aria-label={t('shell.agentMap.retry.label', { id: row.id })}
      onSubmit={send} onKeyDown={(e) => { if (e.key === 'Escape' && !busy) { e.stopPropagation(); close(); } }}>
      <b>{agentName(row)}</b>
      <label class="msg-field">
        <span>{t('shell.agentMap.retry.worker')}</span>
        <select ref={select} value={worker} disabled={busy} onChange={(e) => setPicked(e.currentTarget.value)}>
          {names.map((name) => (
            <option key={name} value={name}>
              {workerShort(name)}{workers.value.find((w) => w.name === name)?.healthy === false ? ` (${t('shell.agentMap.retry.unavailable')})` : ''}
            </option>
          ))}
        </select>
      </label>
      <label class="agents-scratch">
        <input type="checkbox" checked={fromScratch} disabled={busy} onChange={(e) => setFromScratch(e.currentTarget.checked)} />
        <span>{t('shell.agentMap.retry.fromScratch')}</span>
      </label>
      <span class="agents-retry-actions">
        <button type="submit" class="btn btn-sm btn-primary" disabled={busy}>{t('shell.agentMap.retry.confirm')}</button>
        <button type="button" class="btn btn-sm btn-quiet" disabled={busy} onClick={close}>{t('shell.agentMap.retry.cancel')}</button>
      </span>
      {err && <span class="warn-band" role="alert">{err}</span>}
    </form>
  );
}

/** A question or a chat: no thread and no map, only who is answering and what it is doing. */
function Author({ row, onSelect }: { row: AgentRow; onSelect?: (id: string) => void }) {
  const text = describe(row);
  return (
    <section class="plan-bar agents" aria-label={t('shell.agentMap.label')}>
      <div class="agents-head">
        <ol class="agents-line" style={{ '--marks': '34', '--acting': '1' }}>
          <li class="agents-stage">
            <button type="button" class="agent" title={text.join('\n')} aria-label={text.join(', ')} onClick={() => onSelect?.(row.id)}>
              <AgentMark row={row} />
              <span class="agent-name">{agentWho(row) || agentName(row)} · {STATE_LABEL[row.state]}</span>
              {row.action && <span class={`agent-action mono${row.active && !row.needsYou ? '' : ' is-idle'}`}>{row.action}</span>}
              {row.active && row.startedAt && <span class="agent-time mono"><Elapsed since={row.startedAt} /></span>}
            </button>
          </li>
        </ol>
      </div>
    </section>
  );
}

/** One line, always: only who has something to say carries a name, and what does not fit scrolls sideways. */
function Line({ rows, onSelect }: { rows: AgentRow[]; onSelect?: (id: string) => void }) {
  const line = useRef<HTMLOListElement>(null);
  // Agents that can work at the same time share a stage; the thread runs between stages.
  const level = levels(graphItems(rows));
  const byLevel: AgentRow[][] = [];
  for (const r of rows) (byLevel[level[r.id] ?? 0] ??= []).push(r);
  // A plan that waits for itself can leave a level empty.
  const stages = byLevel.filter(Boolean);
  const acting = rows.filter((r) => r.action).length;

  // The work moved to another agent: bring it into view when the line is longer than the pane.
  const focus = (rows.find((r) => r.needsYou) ?? rows.find((r) => r.active))?.id;
  useLayoutEffect(() => {
    const el = line.current;
    const agent = el?.querySelector<HTMLElement>('.is-focus');
    if (!el || !agent) return;
    const a = agent.getBoundingClientRect(), box = el.getBoundingClientRect();
    if (a.left < box.left || a.right > box.right) el.scrollLeft += a.left - box.left - 24;
  }, [focus]);

  return (
    <ol ref={line} class="agents-line"
      style={{ '--marks': String(rows.length * 34 + stages.length * 20), '--acting': String(Math.max(1, acting)) }}>
      {stages.map((stage, i) => (
        <li key={stage[0].id} class={`agents-stage${i > 0 && stages[i - 1].every(passed) ? ' is-reached' : ''}`}>
          {stage.map((r) => {
            const text = describe(r);
            return (
              <button key={r.id} type="button" class={`agent${r.id === focus ? ' is-focus' : ''}`}
                title={text.join('\n')} aria-label={text.join(', ')} onClick={() => onSelect?.(r.id)}>
                <AgentMark row={r} />
                {speaks(r) && <span class="agent-name">{agentName(r)}</span>}
                {r.action && <span class={`agent-action mono${r.active && !r.needsYou ? '' : ' is-idle'}`}>{r.action}</span>}
                {r.active && r.startedAt && <span class="agent-time mono"><Elapsed since={r.startedAt} /></span>}
              </button>
            );
          })}
        </li>
      ))}
    </ol>
  );
}

function Graph({ rows, onSelect }: { rows: AgentRow[]; onSelect?: (id: string) => void }) {
  const box = useRef<HTMLDivElement>(null);
  const [room, setRoom] = useState({ width: 0, height: 0 });
  // The columns follow the width of the map; its height is a part of the pane's, so the conversation stays in view.
  useLayoutEffect(() => {
    const el = box.current;
    if (!el) return;
    const pane = el.closest('.pane');
    const measure = () => {
      const width = el.clientWidth, height = Math.max(160, Math.round((pane?.clientHeight ?? 0) * 0.4));
      setRoom((cur) => (cur.width === width && cur.height === height ? cur : { width, height }));
    };
    measure();
    const watch = new ResizeObserver(measure);
    watch.observe(el);
    if (pane) watch.observe(pane);
    return () => watch.disconnect();
  }, []);

  const g = fitLayout(graphItems(rows), room.width);
  const byId = new Map(rows.map((r) => [r.id, r]));
  const edges = rows.flatMap((r) => r.dependsOn.map((dep) => {
    const from = g.nodes[dep], to = g.nodes[r.id];
    const x1 = from.x + g.w, y1 = from.y + g.h / 2, y2 = to.y + g.h / 2;
    const dx = (to.x - x1) * 0.5;
    return {
      key: `${dep}->${r.id}`,
      reached: passed(byId.get(dep)),
      d: `M ${x1} ${y1} C ${x1 + dx} ${y1}, ${to.x - dx} ${y2}, ${to.x} ${y2}`,
    };
  }));
  return (
    <>
      <div ref={box} class="agents-scroll" style={room.height ? { maxHeight: `${room.height}px` } : undefined}>
        <div class={`agents-canvas${g.compact ? ' is-compact' : ''}`} style={{ width: `${g.width}px`, height: `${g.height}px` }}>
          <svg width={g.width} height={g.height} aria-hidden="true">
            {edges.map((e) => <path key={e.key} d={e.d} class={`agents-edge${e.reached ? ' is-reached' : ''}`} />)}
          </svg>
          {rows.map((r) => {
            const text = describe(r);
            const at = g.nodes[r.id];
            return (
              <button key={r.id} type="button" class={`agent-node s-${r.state}${r.active ? ' is-active' : ''}`}
                style={{ left: `${at.x}px`, top: `${at.y}px`, width: `${g.w}px`, height: `${g.h}px` }}
                title={text.join('\n')} aria-label={text.join(', ')} onClick={() => onSelect?.(r.id)}>
                <AgentMark row={r} />
                <span class="agent-node-body">
                  <span class="agent-node-top">
                    <span class="agent-node-name">{agentName(r)}</span>
                    <span class="agent-node-state">
                      {r.active && r.startedAt ? <Elapsed since={r.startedAt} />
                        : r.state === 'done' && r.durationMs != null ? dur(r.durationMs)
                          : g.compact ? null : STATE_LABEL[r.state]}
                    </span>
                  </span>
                  <span class="agent-node-title">{r.title}</span>
                  <span class={`agent-node-foot${r.action ? ' mono' : ''}${r.needsYou ? ' is-you' : r.active ? ' is-active' : ''}`}>{r.action || agentWho(r)}</span>
                </span>
              </button>
            );
          })}
        </div>
      </div>
      {/* A compact node has no room for what the agent is doing, so it is said under the map. */}
      {g.compact && rows.map((r) => r.action && (
        <p key={r.id} class="agents-note is-line"><b>{agentName(r)}</b>{' '}
          <span class={`mono ${r.active && !r.needsYou ? 't-run' : 't-warn'}`}>{r.action}</span>
        </p>
      ))}
    </>
  );
}
