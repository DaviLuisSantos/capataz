import { useEffect } from 'preact/hooks';
import { t } from './i18n';
import { notice } from './notice';
import { Icon } from './ui';

const OK_MS = 5000;

/** No live role here: `notify` already speaks through the page announcer. */
export function NoticeHost() {
  const n = notice.value;
  useEffect(() => {
    if (!n || n.tone !== 'ok') return;
    const timer = setTimeout(() => { if (notice.value?.id === n.id) notice.value = null; }, OK_MS);
    return () => clearTimeout(timer);
  }, [n]);
  if (!n) return null;
  return (
    <div class={`notice ${n.tone}`}>
      <Icon name={n.tone === 'ok' ? 'check' : 'alert'} size={16} />
      <span class="notice-text">{n.text}</span>
      <button type="button" class="icon-btn" aria-label={t('shell.notice.close')} title={t('shell.notice.close')} onClick={() => { notice.value = null; }}>
        <Icon name="close" size={14} />
      </button>
    </div>
  );
}
