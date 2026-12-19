import { useState } from 'preact/hooks';
import { t } from '../i18n';
import { announce, decideApproval } from '../store';
import type { ApprovalRequested } from '../types';

/** One MCP action that waits for the user: what it is, with the whole input, and the two answers. */
function ApprovalCard({ jobId, ask }: { jobId: string; ask: ApprovalRequested }) {
  const [busy, setBusy] = useState(false);
  const [err, setErr] = useState('');

  const answer = async (allow: boolean) => {
    setBusy(true);
    setErr('');
    try {
      await decideApproval(jobId, ask.approvalId, allow);
      announce(allow ? t('job.approvals.approved') : t('job.approvals.denied'));
    } catch (e) {
      setErr((e as Error).message);
      setBusy(false);
    }
  };

  return (
    <div class="approval-card" role="group" aria-label={t('job.approvals.label', { tool: ask.tool, server: ask.server })}>
      <div class="approval-title">
        {t('job.approvals.wants')} <b class="mono">{ask.tool}</b>{ask.server && <> {t('job.approvals.on')} <b class="mono">{ask.server}</b></>}
      </div>
      <pre class="approval-input mono" tabIndex={0}>{ask.input}</pre>
      {err && <div class="warn-band" role="alert">{err}</div>}
      <div class="approval-actions">
        <button type="button" class="btn btn-green btn-sm" disabled={busy} onClick={() => answer(true)}>{t('job.approvals.approve')}</button>
        <button type="button" class="btn btn-danger btn-sm" disabled={busy} onClick={() => answer(false)}>{t('job.approvals.deny')}</button>
        <span class="muted">{t('job.approvals.hint')}</span>
      </div>
    </div>
  );
}

export function Approvals({ jobId, pending }: { jobId: string; pending?: ApprovalRequested[] }) {
  if (!pending?.length) return null;
  return <>{pending.map((ask) => <ApprovalCard key={ask.approvalId} jobId={jobId} ask={ask} />)}</>;
}
