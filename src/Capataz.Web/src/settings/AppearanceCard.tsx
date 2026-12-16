// Appearance and browser notifications. Both live in this browser only and apply immediately.
import { useState } from 'preact/hooks';
import { THEMES, THEME_LABELS, notifyEnabled, setTheme, theme, toggleNotify } from '../store';
import './base.css';

const permissionDenied = () => typeof Notification !== 'undefined' && Notification.permission === 'denied';

export function AppearanceCard() {
  const [denied, setDenied] = useState(permissionDenied);
  const supported = typeof Notification !== 'undefined';
  const onToggle = async () => {
    await toggleNotify();
    setDenied(permissionDenied());
  };

  return (
    <section class="set-card" aria-label="Aparência">
      <h3 class="set-card-title">Aparência</h3>
      <div>
        <div class="set-row">
          <div class="set-row-text">
            <span>Tema</span>
            <p>Vale na hora, só neste navegador</p>
          </div>
          <div class="set-row-control" role="group" aria-label="Tema">
            {THEMES.map((t) => (
              <button key={t} type="button" class={`btn btn-sm${theme.value === t ? ' btn-primary' : ''}`}
                aria-pressed={theme.value === t} onClick={() => setTheme(t)}>
                {THEME_LABELS[t]}
              </button>
            ))}
          </div>
        </div>
        <div class="set-row">
          <div class="set-row-text">
            <span>Notificações</span>
            <p>Avisa quando um pedido termina com a aba em segundo plano. Vale na hora, só neste navegador</p>
            {!supported && <p role="status">Este navegador não oferece notificações.</p>}
            {supported && denied && (
              <p role="status">O navegador negou a permissão de notificação. Libere nas permissões do site para receber os avisos.</p>
            )}
          </div>
          <div class="set-row-control">
            <button type="button" class={`btn btn-sm${notifyEnabled.value ? ' btn-primary' : ''}`}
              role="switch" aria-checked={notifyEnabled.value}
              disabled={!supported || (denied && !notifyEnabled.value)} onClick={onToggle}>
              {notifyEnabled.value ? 'Ligadas' : 'Desligadas'}
            </button>
          </div>
        </div>
      </div>
    </section>
  );
}
