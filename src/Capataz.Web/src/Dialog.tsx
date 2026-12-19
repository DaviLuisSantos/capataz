import { useEffect, useRef } from 'preact/hooks';
import { t } from './i18n';
import { dialog } from './store';

/** One confirmation at a time (merge, discard). Esc or the backdrop cancels. */
export function DialogHost() {
  const d = dialog.value;
  const ok = useRef<HTMLButtonElement>(null);
  const prev = useRef<Element | null>(null);

  useEffect(() => {
    if (!d) return;
    prev.current = document.activeElement;
    ok.current?.focus();
    const onKey = (e: KeyboardEvent) => {
      if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); dialog.value = null; }
    };
    document.addEventListener('keydown', onKey, true);
    return () => {
      document.removeEventListener('keydown', onKey, true);
      (prev.current as HTMLElement | null)?.focus?.();
    };
  }, [d]);

  if (!d) return null;
  const close = () => (dialog.value = null);
  return (
    <div class="modal-back" onMouseDown={(e) => { if (e.target === e.currentTarget) close(); }}>
      <div class="modal" role="dialog" aria-modal="true" aria-label={t('shell.dialog.confirm')}>
        <p>{d.text}</p>
        <div class="modal-btns">
          <button type="button" class="btn" onClick={close}>{t('shell.shared.cancel')}</button>
          <button type="button" ref={ok} class={`btn ${d.danger ? 'btn-danger-solid' : 'btn-primary'}`}
            onClick={() => { close(); d.onOk(); }}>{d.okLabel}</button>
        </div>
      </div>
    </div>
  );
}
