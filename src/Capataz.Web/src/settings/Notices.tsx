// Notices above the settings content: access, state of the base, edits waiting for a restart and the last result.
import type { JSX } from 'preact';
import { useState } from 'preact/hooks';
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
            Somente leitura: as configurações só podem ser alteradas no computador onde o servidor roda.
          </span>
        </div>
      )}

      {readError && (
        <div class="set-notice error" role="alert">
          <span class="set-notice-text">{msg.text}</span>
          <button type="button" class="btn btn-sm" onClick={() => {
            message.value = null;
            void load();
          }}>Tentar de novo</button>
        </div>
      )}

      {v?.baseError && (
        <div class="set-notice error" role="alert">
          <span class="set-notice-text">Base com problema: {v.baseError}</span>
        </div>
      )}

      {v?.baseDirty && (
        <div class="set-notice warn" role="status">
          <span class="set-notice-text">
            A base tem alteração não commitada{v.basePath ? '. Para guardar no repositório, rode:' : '.'}
          </span>
          {v.basePath && <code>git -C "{repoOf(v.basePath)}" commit config/base.json</code>}
          {baseDiff.value && (
            <details open={diffOpen} onToggle={(e) => setDiffOpen(e.currentTarget.open)}>
              <summary aria-expanded={diffOpen}>Ver o que mudou</summary>
              <pre>{baseDiff.value}</pre>
            </details>
          )}
        </div>
      )}

      {v?.pendingRestart && phase === 'idle' && (
        <div class="set-notice warn" role="status">
          <span class="set-notice-text">
            Há alterações salvas que ainda não valem. Elas entram em vigor quando o servidor reiniciar.
          </span>
          <button type="button" class="btn btn-sm btn-primary" disabled={readOnly.value}
            onClick={() => { void applyNow(false); }}>Aplicar</button>
        </div>
      )}

      {newUrl && (
        <div class="set-notice" role="status">
          <span class="set-notice-text">
            A porta mudou. Depois do reinício, abra o Capataz em <a href={newUrl}>{newUrl}</a>
          </span>
        </div>
      )}

      {msg && !readError && !saveBarShowsMessage() && (
        <div class={`set-notice ${msg.tone}`} role={msg.tone === 'error' ? 'alert' : 'status'}>
          <span class="set-notice-text">{msg.text}</span>
          <button type="button" class="btn btn-sm" onClick={() => { message.value = null; }}>Fechar</button>
        </div>
      )}
    </div>
  );
}
