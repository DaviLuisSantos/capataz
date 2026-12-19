import { yourTurn } from './attention';
import { t, tn } from './i18n';
import { yourTurnText } from './labels';
import { QuotaRings } from './Quotas';
import { groupSessions } from './sessionList';
import { setListMode } from './shell';
import {
  BOARD_HASH, PROJECTS_HASH, SETTINGS_HASH, STATS_HASH, attentionMap, boardOpen, health, liveSummary, newSession, openSettings,
  paletteOpen, projectsOpen, settingsOpen, sidebarCollapsed, statsOpen, threads, toggleSidebar,
} from './store';
import { Icon } from './ui';
import { threadMetaMap } from './workspaces';

/** Spinning arc: the "running" glyph, shared by the rail and the tabs. */
export function SpinIcon({ size = 16 }: { size?: number }) {
  return (
    <svg class="spin-icon" aria-hidden="true" width={size} height={size} viewBox="0 0 24 24" fill="none" stroke="currentColor"
      stroke-width="2" stroke-linecap="round"><path d="M21 12a9 9 0 1 1-6.2-8.6" /></svg>
  );
}

function Logo() {
  return (
    <svg aria-hidden="true" width={26} height={32} viewBox="0 0 26 32" fill="currentColor">
      <rect x="12" y="1" width="2" height="10" rx="1" />
      <path d="M6 11h14v8l-7 12-7-12z" />
    </svg>
  );
}

const openStateList = () => {
  setListMode('state');
  if (sidebarCollapsed.value) toggleSidebar();
};

/** The 56px strip that stands in for the session list while it is collapsed. Hidden on narrow screens. */
export function Rail() {
  const groups = groupSessions(threads.value, threadMetaMap.value, attentionMap.value, { live: liveSummary });
  const turn = yourTurn(threads.value, threadMetaMap.value, attentionMap.value).total;
  const running = groups.find((g) => g.id === 'running')?.items.length ?? 0;
  const h = health.value;
  const healthText = h === 'down' ? t('shell.rail.serverDown') : h ? t('shell.rail.serverUp') : t('shell.rail.checking');
  const link = (on: boolean) => `rail-btn${on ? ' on' : ''}`;

  return (
    <nav class="rail" aria-label={t('shell.rail.label')}>
      <button type="button" class="rail-btn rail-logo" title={t('shell.rail.showListKey')} aria-label={t('shell.rail.showList')}
        onClick={toggleSidebar}><Logo /></button>
      <button type="button" class="rail-btn" title={t('shell.shared.newSessionKey')} aria-label={t('shell.shared.newSession')} onClick={() => newSession()}>
        <Icon name="plus" size={18} />
      </button>
      <button type="button" class="rail-btn" title={t('shell.shared.searchCommands')} aria-label={t('shell.rail.search')}
        onClick={() => { paletteOpen.value = true; }}>
        <Icon name="search" size={17} />
      </button>
      {(turn > 0 || running > 0) && <hr />}
      {turn > 0 && (
        <button type="button" class="rail-btn rail-count turn" title={yourTurnText(turn)}
          aria-label={t('shell.rail.openList', { text: yourTurnText(turn) })} onClick={openStateList}>
          <Icon name="move" size={14} /><span aria-hidden="true">{turn}</span>
        </button>
      )}
      {running > 0 && (
        <button type="button" class="rail-btn rail-count run" title={tn('shell.rail.running', running)}
          aria-label={t('shell.rail.openList', { text: tn('shell.rail.running', running) })} onClick={openStateList}>
          <SpinIcon size={14} /><span aria-hidden="true">{running}</span>
        </button>
      )}
      <span class="rail-gap" />
      <QuotaRings compact />
      <hr />
      <a class={link(projectsOpen.value)} href={PROJECTS_HASH} title={t('shell.shared.projects')} aria-label={t('shell.shared.projects')} aria-current={projectsOpen.value ? 'page' : undefined}>
        <Icon name="folder" size={17} />
      </a>
      <a class={link(boardOpen.value)} href={BOARD_HASH} title={t('shell.shared.board')} aria-label={t('shell.shared.board')} aria-current={boardOpen.value ? 'page' : undefined}>
        <Icon name="board" size={17} />
      </a>
      <a class={link(statsOpen.value)} href={STATS_HASH} title={t('shell.shared.stats')} aria-label={t('shell.shared.stats')} aria-current={statsOpen.value ? 'page' : undefined}>
        <Icon name="chart" size={17} />
      </a>
      <a class={link(settingsOpen.value)} href={SETTINGS_HASH} title={t('shell.shared.settings')} aria-label={t('shell.shared.settings')} aria-current={settingsOpen.value ? 'page' : undefined}>
        <Icon name="gear" size={17} />
      </a>
      <button type="button" class={`rail-btn rail-health${h === 'down' ? ' down' : ''}`}
        title={t('shell.rail.openSystem', { state: healthText })} aria-label={t('shell.rail.openSystem', { state: healthText })}
        onClick={() => openSettings('sistema')}>
        {h === 'down' ? <Icon name="alert" size={16} /> : <span class={`dot ${h ? 't-ok' : 't-muted'}`} aria-hidden="true" />}
      </button>
    </nav>
  );
}
