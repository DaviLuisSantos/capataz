// The screens by name, above the session list, and its bottom: quotas, settings and the "Sistema" dot.
import { useEffect, useRef, useState } from 'preact/hooks';
import { ApiError, sendJson } from '../api';
import { yourTurn } from '../attention';
import { lang, t } from '../i18n';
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
  if (bytes >= GB) {
    const gb = (bytes / GB).toFixed(1);
    return `${lang === 'pt' ? gb.replace('.', ',') : gb} GB`;
  }
  return `${Math.round(bytes / MB)} MB`;
}

function healthText(h: HealthInfo | 'down' | null): string {
  if (h === 'down') return t('shell.sidebarFooter.serverDown');
  if (!h) return t('shell.sidebarFooter.checking');
  return t('shell.sidebarFooter.serverUp');
}

function memoryRows(h: HealthInfo | 'down' | null): { label: string; value: string }[] {
  if (!h || h === 'down') return [];
  const rows = [{ label: t('shell.sidebarFooter.server'), value: fmtRam(h.workingSetBytes) }];
  const count = h.workers?.length ?? 0;
  if (h.workersBytes != null || count > 0) rows.push({ label: t('shell.sidebarFooter.workers', { count }), value: fmtRam(h.workersBytes ?? 0) });
  if (h.totalBytes != null) rows.push({ label: t('shell.sidebarFooter.processTotal'), value: fmtRam(h.totalBytes) });
  if (h.systemTotalBytes && h.systemAvailableBytes != null) {
    const used = fmtRam(h.systemTotalBytes - h.systemAvailableBytes);
    rows.push({ label: t('shell.shared.system'), value: t('shell.sidebarFooter.usedOfTotal', { used, total: fmtRam(h.systemTotalBytes) }) });
    rows.push({ label: t('shell.sidebarFooter.free'), value: fmtRam(h.systemAvailableBytes) });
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
      <span class="sys-switch-state">{on ? t('shell.sidebarFooter.on') : t('shell.sidebarFooter.off')}</span>
    </button>
  );
}

/** Message for a failed POST /admin/update; the server only accepts it from the machine it runs on. */
export function updateErrorText(e: unknown): string {
  if (e instanceof ApiError && e.status === 403) return t('shell.sidebarFooter.updateLocalOnly');
  return e instanceof Error ? e.message : t('shell.sidebarFooter.updateFailed');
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
      setMsg(t('shell.sidebarFooter.updateStarted'));
    } catch (e) {
      setMsg(updateErrorText(e));
      setBusy(false);
    }
  };
  return (
    <div class="side-update" role="status">
      <span>{t('shell.sidebarFooter.versionAvailable', { version: u.latest })}</span>
      <button type="button" class="side-update-btn" disabled={busy} onClick={update}>{t('shell.sidebarFooter.update')}</button>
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
  const themeLabel = themeIsLight.value ? t('shell.sidebarFooter.darkTheme') : t('shell.sidebarFooter.lightTheme');
  return (
    <div class="sys" ref={wrap}
      onBlur={(e) => { if (e.relatedTarget && !wrap.current?.contains(e.relatedTarget as Node)) setOpen(false); }}>
      <button type="button" ref={trigger} class={`sys-btn ${h === 'down' ? 'bad' : h ? 'ok' : 'idle'}`}
        title={t('shell.sidebarFooter.systemState', { state: text })} aria-label={t('shell.sidebarFooter.systemState', { state: text })} aria-haspopup="dialog" aria-expanded={open}
        onClick={() => setOpen(!open)}>
        <HealthMark h={h} />
      </button>
      {open && (
        <div class="sys-pop" role="dialog" aria-label={t('shell.shared.system')}>
          <h3>{t('shell.shared.system')}</h3>
          <p class={`sys-health ${h === 'down' ? 'bad' : h ? 'ok' : 'idle'}`}><HealthMark h={h} /> {text}</p>
          {rows.length > 0 && (
            <>
              <h4>{t('shell.sidebarFooter.memory')}</h4>
              <dl class="sys-mem">
                {rows.map((r) => (
                  <div key={r.label}><dt>{r.label}</dt><dd>{r.value}</dd></div>
                ))}
              </dl>
            </>
          )}
          <h4>{t('shell.shared.theme')}</h4>
          <button type="button" class="sys-row" onClick={toggleLightDark}>
            <Icon name={themeIsLight.value ? 'sun' : 'moon'} size={14} /> {themeLabel}
          </button>
          <a class="sys-row" href={SETTINGS_HASH} onClick={() => { setOpen(false); sideOpen.value = false; }}>
            <Icon name="gear" size={14} /> {t('shell.sidebarFooter.moreThemes')}
          </a>
          <h4>{t('shell.sidebarFooter.preferences')}</h4>
          <Switch label={t('shell.sidebarFooter.notifications')} on={notifyEnabled.value} onClick={toggleNotify} />
          <Switch label={t('shell.sidebarFooter.details')} on={listDetails.value} onClick={() => setListDetails(!listDetails.value)} />
        </div>
      )}
    </div>
  );
}

export function SidebarNav() {
  const badge = yourTurn(threads.value, threadMetaMap.value, attentionMap.value).total;
  const links = [
    { href: PROJECTS_HASH, icon: 'folder', label: t('shell.shared.projects'), on: projectsOpen.value, badge: 0 },
    { href: BOARD_HASH, icon: 'board', label: t('shell.shared.board'), on: boardOpen.value, badge },
    { href: STATS_HASH, icon: 'chart', label: t('shell.shared.stats'), on: statsOpen.value, badge: 0 },
  ] as const;
  return (
    <nav class="side-nav" aria-label={t('shell.sidebarFooter.screens')}>
      {links.map((l) => (
        <a key={l.label} class={`side-nav-item${l.on ? ' sel' : ''}`} href={l.href}
          aria-label={l.badge > 0 ? `${l.label} (${yourTurnText(l.badge)})` : undefined} title={l.badge > 0 ? yourTurnText(l.badge) : undefined}
          aria-current={l.on ? 'page' : undefined} onClick={() => (sideOpen.value = false)}>
          <Icon name={l.icon} />
          <span>{l.label}</span>
          {l.badge > 0 && <span class="side-nav-badge" aria-hidden="true">{l.badge}</span>}
        </a>
      ))}
    </nav>
  );
}

export function SidebarFooter() {
  return (
    <div class="side-foot">
      <UpdateNotice />
      <QuotaRings />
      <div class="side-screens">
        <a class={`side-screen${settingsOpen.value ? ' sel' : ''}`} href={SETTINGS_HASH}
          aria-current={settingsOpen.value ? 'page' : undefined} onClick={() => (sideOpen.value = false)}>
          <Icon name="gear" /> <span>{t('shell.shared.settings')}</span>
        </a>
        <SystemButton />
      </div>
    </div>
  );
}
