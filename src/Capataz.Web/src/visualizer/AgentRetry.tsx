// Redoing a part that is running: the button and the form that picks who tries next.
import { useLayoutEffect, useRef, useState } from 'preact/hooks';
import { agentName, type AgentRow } from '../agents';
import { unique, workerShort } from '../fmt';
import { t } from '../i18n';
import { announce, retrySubtask, workers } from '../store';

/** Stops the attempt of a running subtask and starts it again with the chosen worker. */
export function AgentRetry({ jobId, row }: { jobId: string; row: AgentRow }) {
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
      <button ref={trigger} type="button" class="btn btn-sm" aria-label={t('shell.agentMap.retry.label', { id: row.id })}
        onClick={() => setOpen(true)}>{t('shell.agentMap.retry.open')}</button>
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
