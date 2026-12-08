import { statusOf } from './derive';
import { baseName, clip, dec2, norm, plural, unique, usd2 } from './fmt';
import {
  MAX_PANES, addToGrid, boardOpen, budget, closeTab, drafts, escalatedFrom, focused, isDraft, layoutMode, liveSummary, newSession,
  openSession, panes, setLayoutMode, sidebarCollapsed, statsOpen, tabs, threadOfKey, toggleSidebar, unread,
} from './store';
import { sideOpen } from './Sidebar';
import type { LayoutMode } from './types';
import { Chip, Dot, Icon } from './ui';

function Tab({ k, showProj }: { k: string; showProj: boolean }) {
  const draft = isDraft(k) ? drafts.value[k] : null;
  const thread = threadOfKey(k);
  const screenOpen = statsOpen.value || boardOpen.value;
  const visible = !screenOpen && panes.value.includes(k);
  const on = !screenOpen && focused.value === k;
  const unreadTone = unread.value[k];

  let label = 'Nova sessão';
  let tone = 'muted' as ReturnType<typeof statusOf>['tone'];
  let repoPath: string | null | undefined = draft?.projectPath;
  if (thread) {
    const last = liveSummary(thread.last);
    label = clip(thread.jobs[0].prompt, 28);
    tone = statusOf(last, !!escalatedFrom.value[last.id]).tone;
    repoPath = thread.last.repoPath;
  } else if (draft?.projectPath) label = `Nova · ${baseName(draft.projectPath)}`;
  else if (!draft) label = 'Carregando…';

  const proj = showProj && repoPath ? baseName(repoPath) : null;

  return (
    <div class={`tab${on ? ' on' : ''}${visible ? ' vis' : ''}${unreadTone && !on ? ' unread' : ''}`} role="presentation"
      onAuxClick={(e) => { if (e.button === 1) { e.preventDefault(); closeTab(k); } }}>
      <button type="button" class="tab-main" title={thread?.jobs[0].prompt ?? label} aria-current={on ? 'true' : undefined}
        onClick={(e) => openSession(k, e.shiftKey || e.ctrlKey || e.metaKey)}>
        <Dot tone={unreadTone && !on ? unreadTone : tone} />
        {proj && <span class="tab-proj">{proj}</span>}
        <span class="tab-label">{label}</span>
      </button>
      {!visible && panes.value.length < MAX_PANES && (
        <button type="button" class="tab-act" title="Adicionar ao grid" aria-label={`Adicionar ${label} ao grid`}
          onClick={() => addToGrid(k)}><Icon name="split" size={13} /></button>
      )}
      <button type="button" class="tab-act" title="Fechar a aba" aria-label={`Fechar ${label}`}
        onClick={() => closeTab(k)}><Icon name="close" size={13} /></button>
    </div>
  );
}

const LAYOUTS: { mode: LayoutMode; label: string; icon: 'layoutSingle' | 'layoutSplit' | 'layoutSpotlight' | 'layoutGrid'; title: string }[] = [
  { mode: 'single', label: 'Foco', icon: 'layoutSingle', title: 'Um painel em foco' },
  { mode: 'split', label: 'Split', icon: 'layoutSplit', title: 'Dois painéis lado a lado' },
  { mode: 'spotlight', label: 'Spotlight', icon: 'layoutSpotlight', title: 'Painel principal em destaque + secundários' },
  { mode: 'grid', label: 'Grid', icon: 'layoutGrid', title: 'Grade de sessões (até 6 painéis)' },
];

/** Money spent this month against its limit, with a bar when there is one. */
function MonthBudget({ spent, limit }: { spent: number; limit: number }) {
  const frac = limit > 0 ? Math.min(1, spent / limit) : 0;
  return (
    <div class="month-budget" title="Orçamento do mês">
      <span>mês</span>
      <span class="mono">{limit > 0 ? `${usd2(spent)} / ${dec2(limit)}` : `${usd2(spent)} · sem limite`}</span>
      {limit > 0 && (
        <div class="bar" aria-hidden="true">
          <div class={`bar-fill${frac >= 1 ? ' full' : frac >= 0.8 ? ' warn' : ''}`} style={{ width: `${Math.max(frac > 0 ? 3 : 0, frac * 100)}%` }} />
        </div>
      )}
    </div>
  );
}

export function TabBar() {
  const b = budget.value;
  const repos = unique(tabs.value.map((k) => {
    const p = threadOfKey(k)?.last.repoPath ?? (isDraft(k) ? drafts.value[k]?.projectPath : null);
    return p ? norm(p) : '';
  }).filter(Boolean));
  const showProj = repos.length > 1;
  const curMode = layoutMode.value;

  return (
    <div class="tabbar">
      <button type="button" class="menu-btn" aria-label="Abrir os projetos" onClick={() => (sideOpen.value = !sideOpen.value)}>
        <Icon name="menu" size={18} />
      </button>
      <button type="button" class="side-toggle" title={sidebarCollapsed.value ? 'Mostrar barra lateral (Ctrl+B)' : 'Recolher barra lateral (Ctrl+B)'}
        aria-label={sidebarCollapsed.value ? 'Mostrar barra lateral' : 'Recolher barra lateral'} aria-pressed={!sidebarCollapsed.value}
        onClick={toggleSidebar}>
        <Icon name="panelLeft" size={16} />
      </button>
      <div class="tabs" role="tablist" aria-label="Sessões abertas">
        {tabs.value.map((k) => <Tab key={k} k={k} showProj={showProj} />)}
        <button type="button" class="tab-new" title="Nova sessão (Alt+N)" aria-label="Nova sessão" onClick={() => newSession()}>
          <Icon name="plus" size={14} />
        </button>
      </div>
      <div class="layout-switch" role="group" aria-label="Layout dos painéis">
        {LAYOUTS.map((l) => (
          <button key={l.mode} type="button" class={`layout-btn${curMode === l.mode ? ' on' : ''}`}
            title={l.title} aria-label={l.label} aria-pressed={curMode === l.mode}
            onClick={() => setLayoutMode(l.mode)}>
            <Icon name={l.icon} size={14} />
          </button>
        ))}
      </div>
      <div class="meters">
        {b && (
          <>
            <Chip tone={b.moneyBlocked ? 'bad' : undefined} title="Planos do Claude hoje">{`claude hoje · ${plural(b.claudeCallsToday, 'plano', 'planos')}`}</Chip>
            <Chip title="Equivalente em cota de assinatura">{`${usd2(b.subscriptionEquivalentUsd)} em cota`}</Chip>
            <MonthBudget spent={b.moneySpentUsd} limit={b.moneyLimitUsd ?? 0} />
          </>
        )}
      </div>
    </div>
  );
}
