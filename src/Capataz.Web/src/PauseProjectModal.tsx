// Dialog that pauses a project: why, until when and what becomes of the jobs already running.
import { useState } from 'preact/hooks';
import { t } from './i18n';
import type { WorkspaceDetail } from './types';
import { setWorkspacePause } from './workspaces';

export function PauseProjectModal({ id, onClose, onPaused }: {
  id: string; onClose: () => void; onPaused: (detail: WorkspaceDetail) => void;
}) {
  const [reason, setReason] = useState('');
  const [until, setUntil] = useState('');
  const [running, setRunning] = useState<'finish' | 'pause'>('finish');
  const [busy, setBusy] = useState(false);
  const [problem, setProblem] = useState('');

  const save = async () => {
    // The field gives the time of this machine, without an offset.
    const date = until ? new Date(until) : null;
    if (date && !(date.getTime() > Date.now())) { setProblem(t('boards.hub.pausePast')); return; }
    setBusy(true);
    setProblem('');
    try {
      onPaused(await setWorkspacePause(id, { reason: reason.trim() || undefined, until: date?.toISOString(), running }));
    } catch {
      setProblem(t('boards.hub.pauseFailed'));
      setBusy(false);
    }
  };

  return (
    <div class="modal-back" onClick={onClose}>
      <div class="modal" role="dialog" aria-modal="true" aria-label={t('boards.hub.pauseTitle')} onClick={(e) => e.stopPropagation()}>
        <h3>{t('boards.hub.pauseTitle')}</h3>
        <p class="muted">{t('boards.hub.pauseHelp')}</p>
        <div class="hub-settings-grid">
          <div>
            <label class="field-label" for="pause-reason">{t('boards.hub.pauseReason')}</label>
            <input id="pause-reason" class="field" value={reason} maxLength={200} onInput={(e) => setReason(e.currentTarget.value)} />
          </div>
          <div>
            <label class="field-label" for="pause-until">{t('boards.hub.pauseUntil')}</label>
            <input id="pause-until" class="field" type="datetime-local" value={until} onInput={(e) => setUntil(e.currentTarget.value)} />
          </div>
          <div role="radiogroup" aria-label={t('boards.hub.pauseRunning')}>
            <span class="field-label">{t('boards.hub.pauseRunning')}</span>
            <label class="hub-radio"><input type="radio" name="pauseRunning" checked={running === 'finish'} onChange={() => setRunning('finish')} /> {t('boards.hub.pauseRunningFinish')}</label>
            <label class="hub-radio"><input type="radio" name="pauseRunning" checked={running === 'pause'} onChange={() => setRunning('pause')} /> {t('boards.hub.pauseRunningPause')}</label>
          </div>
        </div>
        {problem && <p class="msg-res t-bad" role="alert">{problem}</p>}
        <div class="modal-btns">
          <button type="button" class="btn" onClick={onClose}>{t('boards.hub.cancel')}</button>
          <button type="button" class="btn btn-primary" disabled={busy} onClick={save}>{t('boards.hub.pause')}</button>
        </div>
      </div>
    </div>
  );
}
