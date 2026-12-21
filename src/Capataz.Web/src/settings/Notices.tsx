// Notices above the settings content: access, state of the base, edits waiting for a restart and the last result.
import type { JSX } from 'preact';
import { useState } from 'preact/hooks';
import { t } from '../i18n';
import { saveBarShowsMessage } from './SaveBar';
import { apply, applyNow, baseDiff, forbidden, load, message, readOnly, view } from './state';
import './SaveBar.css';

const repoOf = (basePath: string) => basePath.replace(/[\\/]config[\\/]base\.json$/i, '');

export function Notices(): JSX.Element {
  const [diffOpen, setDiffOpen] = useState(false);
  const v = view.value;
  const msg = message.value;
  const { phase, newUrl } = apply.value;
  const readError = !v && msg?.tone === 'error';

  return (
    <div class="set-notices">
      {forbidden.value && (
        <div class="set-notice warn" role="status">
          <span class="set-notice-text">
            {t('settings.notices.readOnly')}
          </span>
        </div>
      )}

      {readError && (
        <div class="set-notice error" role="alert">
          <span class="set-notice-text">{msg.text}</span>
          <button type="button" class="btn btn-sm" onClick={() => {
            message.value = null;
            void load();
          }}>{t('settings.common.retry')}</button>
        </div>
      )}

      {v?.baseError && (
        <div class="set-notice error" role="alert">
          <span class="set-notice-text">{t('settings.notices.baseError', { error: v.baseError })}</span>
        </div>
      )}

      {v?.baseDirty && (
        <div class="set-notice warn" role="status">
          <span class="set-notice-text">
            {v.basePath ? t('settings.notices.baseDirtyRun') : t('settings.notices.baseDirty')}
          </span>
          {v.basePath && <code>git -C "{repoOf(v.basePath)}" commit config/base.json</code>}
          {baseDiff.value && (
            <details open={diffOpen} onToggle={(e) => setDiffOpen(e.currentTarget.open)}>
              <summary aria-expanded={diffOpen}>{t('settings.notices.seeDiff')}</summary>
              <pre>{baseDiff.value}</pre>
            </details>
          )}
        </div>
      )}

      {v?.pendingRestart && phase === 'idle' && (
        <div class="set-notice warn" role="status">
          <span class="set-notice-text">
            {t('settings.notices.pendingRestart')}
          </span>
          <button type="button" class="btn btn-sm btn-primary" disabled={readOnly.value}
            onClick={() => { void applyNow(false); }}>{t('settings.notices.apply')}</button>
        </div>
      )}

      {newUrl && (
        <div class="set-notice" role="status">
          <span class="set-notice-text">
            {t('settings.notices.portChanged')} <a href={newUrl}>{newUrl}</a>
          </span>
        </div>
      )}

      {msg && !readError && !saveBarShowsMessage() && (
        <div class={`set-notice ${msg.tone}`} role={msg.tone === 'error' ? 'alert' : 'status'}>
          <span class="set-notice-text">{msg.text}</span>
          <button type="button" class="btn btn-sm" onClick={() => { message.value = null; }}>{t('settings.common.close')}</button>
        </div>
      )}
    </div>
  );
}
