// The versions of a request (redone or edited) and the notice of a message that is to branch from an earlier one.
import { clip } from '../fmt';
import { t } from '../i18n';
import { setThreadPoint, threadOfKey, threadPoints } from '../store';
import { Icon } from '../ui';

/** Above a request with other versions: which one is shown, and the way to the others. They go round, so no button ever turns off. */
export function VersionSwitch({ k, id, versions, onSwitch }: { k: string; id: string; versions: string[]; onSwitch: () => void }) {
  const at = versions.indexOf(id);
  const go = (step: number) => {
    onSwitch();
    setThreadPoint(k, { id: versions[(at + step + versions.length) % versions.length] });
  };
  return (
    <div class="versions" role="group" aria-label={t('job.versions.label')}>
      <button type="button" class="icon-btn versions-prev" title={t('job.versions.previous')} aria-label={t('job.versions.previous')}
        onClick={() => go(-1)}><Icon name="chevron" size={14} /></button>
      <span aria-live="polite">{t('job.versions.position', { n: at + 1, total: versions.length })}</span>
      <button type="button" class="icon-btn" title={t('job.versions.next')} aria-label={t('job.versions.next')}
        onClick={() => go(1)}><Icon name="chevron" size={14} /></button>
    </div>
  );
}

/** Between the conversation and the composer, while the next message is to branch from an earlier request. */
export function BranchNotice({ k }: { k: string }) {
  const point = threadPoints.value[k];
  const from = point?.cut ? threadOfKey(k)?.jobs.find((j) => j.id === point.id) : undefined;
  if (!point || !from) return null;
  return (
    <p class="pane-msg branch-notice" role="status">
      {t('job.versions.branching', { prompt: clip(from.prompt, 60) })}
      {from.repoPath ? ` ${t('job.versions.filesStay')}` : ''}{' '}
      <button type="button" class="link-btn" onClick={() => setThreadPoint(k, point.back ? { id: point.back } : null)}>{t('job.shared.cancel')}</button>
    </p>
  );
}
