// Which usage icons the sidebar shows, and in which order. Lives in this browser only and applies immediately.
import type { JSX } from 'preact';
import { useLayoutEffect, useRef } from 'preact/hooks';
import { t } from '../i18n';
import { announce, usage, workers } from '../store';
import {
  hasReading, iconPrefs, iconStates, moveIcon, resetIcons, setIconMode,
  type IconMode, type IconState,
} from '../usageIcons';
import './base.css';
import './UsageIconsCard.css';

const MODES: readonly { id: IconMode; label: string }[] = [
  { id: 'auto', label: t('settings.icons.auto') },
  { id: 'always', label: t('settings.icons.always') },
  { id: 'never', label: t('settings.icons.never') },
];

function situation({ entry, mode, visible, forced }: IconState): string {
  if (forced) return t('settings.icons.forced');
  if (visible) return t('settings.icons.visible');
  if (mode === 'auto' && !entry.active) return t('settings.icons.providerOff');
  if (mode === 'auto' && !hasReading(entry)) return t('settings.icons.noReading');
  return t('settings.icons.hidden');
}

export function UsageIconsCard(): JSX.Element {
  const list = useRef<HTMLUListElement>(null);
  const moved = useRef<{ id: string; delta: -1 | 1 } | null>(null);
  const prefs = iconPrefs.value;
  const entries = usage.value;
  const states = entries ? iconStates(entries, prefs, workers.value, Date.now()) : null;
  const ids = states?.map((s) => s.entry.id) ?? [];
  const saved = prefs.order.length > 0 || Object.keys(prefs.modes).length > 0;

  // Reordering moves the row in the DOM, which drops focus; at either end the pressed button is also disabled.
  useLayoutEffect(() => {
    const target = moved.current;
    if (!target || !list.current) return;
    moved.current = null;
    const row = Array.from(list.current.children)
      .find((el): el is HTMLElement => (el as HTMLElement).dataset.id === target.id);
    const button = (delta: -1 | 1) => row?.querySelector<HTMLButtonElement>(`[data-move="${delta}"]:not(:disabled)`);
    (button(target.delta) ?? button(target.delta === 1 ? -1 : 1))?.focus();
  }, [prefs.order]);

  const move = (s: IconState, delta: -1 | 1) => {
    moved.current = { id: s.entry.id, delta };
    moveIcon(s.entry.id, delta, ids);
    announce(t('settings.icons.moved', { name: s.entry.name, position: ids.indexOf(s.entry.id) + delta + 1, total: ids.length }));
  };

  return (
    <section class="set-card" data-card="usage-icons" aria-labelledby="ui-icons-title">
      <h3 class="set-card-title" id="ui-icons-title">{t('settings.icons.title')}</h3>
      <p class="ui-icons-intro">{t('settings.icons.intro')}</p>
      {!states && <p class="ui-icons-empty" role="status">{t('settings.common.loading')}</p>}
      {states?.length === 0 && <p class="ui-icons-empty" role="status">{t('settings.icons.empty')}</p>}
      {states && states.length > 0 && (
        <ul ref={list} class="ui-icons-list">
          {states.map((s, i) => (
            <li key={s.entry.id} class="set-row" data-id={s.entry.id}>
              <div class="set-row-text">
                <span class="ui-icons-name">{s.entry.name}</span>
                <small>{situation(s)}</small>
              </div>
              <div class="set-row-control">
                <div class="ui-icons-mode" role="group" aria-label={t('settings.icons.displayOf', { name: s.entry.name })}>
                  {MODES.map((m) => (
                    <button key={m.id} type="button" class={`btn btn-sm${s.mode === m.id ? ' btn-primary' : ''}`}
                      aria-pressed={s.mode === m.id} onClick={() => setIconMode(s.entry.id, m.id)}>
                      {m.label}
                    </button>
                  ))}
                </div>
                <div class="ui-icons-move">
                  <button type="button" class="btn btn-sm" data-move="-1" disabled={i === 0}
                    aria-label={t('settings.common.upItem', { item: s.entry.name })} title={t('settings.common.up')} onClick={() => move(s, -1)}>
                    <span aria-hidden="true">↑</span>
                  </button>
                  <button type="button" class="btn btn-sm" data-move="1" disabled={i === states.length - 1}
                    aria-label={t('settings.common.downItem', { item: s.entry.name })} title={t('settings.common.down')} onClick={() => move(s, 1)}>
                    <span aria-hidden="true">↓</span>
                  </button>
                </div>
              </div>
            </li>
          ))}
        </ul>
      )}
      {saved && (
        <div class="ui-icons-foot">
          <button type="button" class="btn btn-sm" onClick={resetIcons}>{t('settings.common.restoreDefault')}</button>
        </div>
      )}
    </section>
  );
}
