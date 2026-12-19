// Bottom of the session list: quotas, the screens as icons and the "Sistema" dot.
import { useEffect, useRef, useState } from 'preact/hooks';
import { ApiError, sendJson } from '../api';
import { yourTurn } from '../attention';
import { yourTurnText } from '../labels';
import { QuotaRings } from '../Quotas';
import { listDetails, setListDetails } from '../shell';
import { sideOpen } from '../Sidebar';
import {
  BOARD_HASH, PROJECTS_HASH, SETTINGS_HASH, STATS_HASH, attentionMap, boardOpen, health, notifyEnabled, projectsOpen,
  settingsOpen, statsOpen, threads,
  themeIsLight, toggleLightDark, toggleNotify, updateAvailable,
} from '../store';
import type { HealthInfo } from '../types';
import { Icon } from '../ui';
import { threadMetaMap } from '../workspaces';

const GB = 1073741824;
const MB = 1048576;

function fmtRam(bytes: number): string {
  if (bytes >= GB) return `${(bytes / GB).toFixed(1).replace('.', ',')} GB`;
  return `${Math.round(bytes / MB)} MB`;
}

function healthText(h: HealthInfo | 'down' | null): string {
  if (h === 'down') return 'servidor fora do ar';
  if (!h) return 'verificando';
  return 'servidor no ar';
}

function memoryRows(h: HealthInfo | 'down' | null): { label: string; value: string }[] {
  if (!h || h === 'down') return [];
  const rows = [{ label: 'Servidor', value: fmtRam(h.workingSetBytes) }];
  const count = h.workers?.length ?? 0;
  if (h.workersBytes != null || count > 0) rows.push({ label: `Workers (${count})`, value: fmtRam(h.workersBytes ?? 0) });
  if (h.totalBytes != null) rows.push({ label: 'Total dos processos', value: fmtRam(h.totalBytes) });
  if (h.systemTotalBytes && h.systemAvailableBytes != null) {
    rows.push({ label: 'Sistema', value: `${fmtRam(h.systemTotalBytes - h.systemAvailableBytes)} de ${fmtRam(h.systemTotalBytes)}` });
    rows.push({ label: 'Livre', value: fmtRam(h.systemAvailableBytes) });
  }
  for (const w of h.workers ?? []) rows.push({ label: `${w.name} (pid ${w.pid})`, value: fmtRam(w.bytes) });
  return rows;
}

/** The shape changes with the state, so the colour is not the only signal. */
function HealthMark({ h }: { h: HealthInfo | 'down' | null }) {
  return (
    <svg aria-hidden="true" width="12" height="12" viewBox="0 0 12 12" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round">
      {h === 'down'
        ? <path d="M2.500 2.500l7 7M9.500 2.500l-7 7" />
        : h ? <circle cx="6" cy="6" r="4" fill="currentColor" stroke="none" /> : <circle cx="6" cy="6" r="3.500" />}
    </svg>
  );
}

function Switch({ label, on, onClick }: { label: string; on: boolean; onClick: () => void }) {
  return (
    <button type="button" class={`sys-switch${on ? ' on' : ''}`} role="switch" aria-checked={on} onClick={onClick}>
      <span class="sys-switch-label">{label}</span>
      <span class="sys-switch-state">{on ? 'ligado' : 'desligado'}</span>
    </button>
  );
}

/** Message for a failed POST /admin/update; the server only accepts it from the machine it runs on. */
export function updateErrorText(e: unknown): string {
  if (e instanceof ApiError && e.status === 403) return 'Só dá para atualizar a partir da própria máquina do servidor.';
  return e instanceof Error ? e.message : 'Não foi possível atualizar.';
}

function UpdateNotice() {
  const u = updateAvailable.value;
  const [busy, setBusy] = useState(false);
  const [msg, setMsg] = useState<string | null>(null);
  if (!u?.available || !u.latest) return null;
  const update = async () => {
    setBusy(true);
    setMsg(null);
    try {
      await sendJson('POST', '/admin/update');
      setMsg('Atualização iniciada; o servidor reinicia quando ficar ocioso.');
    } catch (e) {
      setMsg(updateErrorText(e));
      setBusy(false);
    }
  };
  return (
    <div class="side-update" role="status">
      <span>Versão {u.latest} disponível</span>
      <button type="button" class="side-update-btn" disabled={busy} onClick={update}>Atualizar</button>
      {msg && <p class="side-update-msg">{msg}</p>}
    </div>
  );
}

function SystemButton() {
  const [open, setOpen] = useState(false);
  const wrap = useRef<HTMLDivElement>(null);
  const trigger = useRef<HTMLButtonElement>(null);

  useEffect(() => {
    if (!open) return;
    const onPointer = (e: Event) => {
      if (!wrap.current?.contains(e.target as Node)) setOpen(false);
    };
    const onKey = (e: KeyboardEvent) => {
      if (e.key !== 'Escape') return;
      e.preventDefault();
      e.stopPropagation();
      setOpen(false);
      trigger.current?.focus();
    };
    document.addEventListener('pointerdown', onPointer, true);
    document.addEventListener('keydown', onKey, true);
    return () => {
      document.removeEventListener('pointerdown', onPointer, true);
      document.removeEventListener('keydown', onKey, true);
    };
  }, [open]);

  const h = health.value;
  const text = healthText(h);
  const rows = memoryRows(h);
  const themeLabel = themeIsLight.value ? 'Usar o tema escuro (Prumo)' : 'Usar o tema claro (Cal)';
  return (
    <div class="sys" ref={wrap}
      onBlur={(e) => { if (e.relatedTarget && !wrap.current?.contains(e.relatedTarget as Node)) setOpen(false); }}>
      <button type="button" ref={trigger} class={`sys-btn ${h === 'down' ? 'bad' : h ? 'ok' : 'idle'}`}
        title={`Sistema: ${text}`} aria-label={`Sistema: ${text}`} aria-haspopup="dialog" aria-expanded={open}
        onClick={() => setOpen(!open)}>
        <HealthMark h={h} />
      </button>
      {open && (
        <div class="sys-pop" role="dialog" aria-label="Sistema">
          <h3>Sistema</h3>
          <p class={`sys-health ${h === 'down' ? 'bad' : h ? 'ok' : 'idle'}`}><HealthMark h={h} /> {text}</p>
          {rows.length > 0 && (
            <>
              <h4>Memória</h4>
              <dl class="sys-mem">
                {rows.map((r) => (
                  <div key={r.label}><dt>{r.label}</dt><dd>{r.value}</dd></div>
                ))}
              </dl>
            </>
          )}
          <h4>Tema</h4>
          <button type="button" class="sys-row" onClick={toggleLightDark}>
            <Icon name={themeIsLight.value ? 'sun' : 'moon'} size={14} /> {themeLabel}
          </button>
          <a class="sys-row" href={SETTINGS_HASH} onClick={() => { setOpen(false); sideOpen.value = false; }}>
            <Icon name="gear" size={14} /> Mais temas e fontes
          </a>
          <h4>Preferências</h4>
          <Switch label="Notificações do navegador" on={notifyEnabled.value} onClick={toggleNotify} />
          <Switch label="Detalhes na lista" on={listDetails.value} onClick={() => setListDetails(!listDetails.value)} />
        </div>
      )}
    </div>
  );
}

export function SidebarFooter() {
  const badge = yourTurn(threads.value, threadMetaMap.value, attentionMap.value).total;
  const links = [
    { href: PROJECTS_HASH, icon: 'folder', label: 'Projetos', on: projectsOpen.value, badge: 0 },
    { href: BOARD_HASH, icon: 'board', label: 'Quadro', on: boardOpen.value, badge },
    { href: STATS_HASH, icon: 'chart', label: 'Estatísticas', on: statsOpen.value, badge: 0 },
    { href: SETTINGS_HASH, icon: 'gear', label: 'Configurações', on: settingsOpen.value, badge: 0 },
  ] as const;
  return (
    <div class="side-foot">
      <UpdateNotice />
      <QuotaRings />
      <div class="side-screens">
        {links.map((l) => {
          const label = l.badge > 0 ? `${l.label} (${yourTurnText(l.badge)})` : l.label;
          return (
            <a key={l.label} class={`side-screen${l.on ? ' sel' : ''}`} href={l.href} title={label} aria-label={label}
              aria-current={l.on ? 'page' : undefined} onClick={() => (sideOpen.value = false)}>
              <Icon name={l.icon} />
              {l.badge > 0 && <span class="side-screen-badge" aria-hidden="true">{l.badge}</span>}
            </a>
          );
        })}
        <SystemButton />
      </div>
    </div>
  );
}
