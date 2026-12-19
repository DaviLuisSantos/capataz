import { useEffect, useLayoutEffect, useRef, useState } from 'preact/hooks';
import { statusOf } from './derive';
import { baseName, clip, dec2, norm, unique, usd2 } from './fmt';
import { t, tn } from './i18n';
import { ATTENTION_LABEL } from './labels';
import { SpinIcon } from './Rail';
import { toggleZen } from './shell';
import {
  MAX_PANES, addToGrid, attentionMap, boardOpen, budget, closeTab, drafts, escalatedFrom, focused, isDraft, layoutMode, liveSummary, newSession,
  openSession, panes, projectsOpen, setLayoutMode, sidebarCollapsed, statsOpen, tabs, threadOfKey, toggleSidebar, unread,
} from './store';
import {
  workspaces,
  threadMetaMap,
  threadDisplayTitle,
} from './workspaces';
import { sideOpen } from './Sidebar';
import type { BudgetStatus, LayoutMode, Tone } from './types';
import { Dot, Icon } from './ui';

/** State of a tab as a shape plus a color; the text goes to screen readers. */
function TabState({ tone, turn, text }: { tone: Tone; turn: boolean; text: string }) {
  const icon = turn ? <Icon name="move" size={14} />
    : tone === 'run' ? <SpinIcon size={14} />
    : tone === 'bad' ? <Icon name="close" size={14} />
    : tone === 'ok' ? <Icon name="check" size={14} />
    : tone === 'warn' ? <Icon name="alert" size={14} />
    : <Dot tone={tone} />;
  const label = turn ? `${ATTENTION_LABEL.needs_attention}${text ? `: ${text}` : ''}` : text;
  return (
    <span class={`tab-state ${turn ? 'turn' : `s-${tone}`}`} title={label || undefined}>
      {icon}
      {label && <span class="sr-only">{label}</span>}
    </span>
  );
}

function Tab({ k, showProj, tabStop, onTabFocus }: { k: string; showProj: boolean; tabStop: boolean; onTabFocus: () => void }) {
  const draft = isDraft(k) ? drafts.value[k] : null;
  const thread = threadOfKey(k);
  const screenOpen = statsOpen.value || boardOpen.value || projectsOpen.value;
  const visible = !screenOpen && panes.value.includes(k);
  const on = !screenOpen && focused.value === k;
  const unreadTone = unread.value[k];

  let label: string = t('shell.shared.newSession');
  let tone = 'muted' as ReturnType<typeof statusOf>['tone'];
  let stateText = '';
  let turn = false;
  let repoPath: string | null | undefined = draft?.projectPath;
  let workspaceName: string | null = null;

  if (thread) {
    const last = liveSummary(thread.last);
    label = clip(threadDisplayTitle(thread), 28);
    const st = statusOf(last, !!escalatedFrom.value[last.id]);
    tone = st.tone;
    stateText = st.text;
    const att = attentionMap.value[thread.rootId];
    turn = att === 'needs_attention' || att === 'ready_merge';
    repoPath = thread.last.repoPath;
    const threadMeta = threadMetaMap.value[thread.rootId];
    if (threadMeta?.workspaceId) {
      workspaceName = workspaces.value.find(w => w.workspace.id === threadMeta.workspaceId)?.workspace.name ?? null;
    }
  } else if (draft?.projectPath) {
    label = t('shell.tabBar.newIn', { name: baseName(draft.projectPath) });
  } else if (draft?.workspaceId) {
    const ws = workspaces.value.find(w => w.workspace.id === draft.workspaceId);
    workspaceName = ws?.workspace.name ?? null;
    label = workspaceName ? t('shell.tabBar.newIn', { name: workspaceName }) : t('shell.shared.newSession');
  } else if (!draft) {
    label = t('shell.tabBar.loading');
  }

  const proj = showProj ? (repoPath ? baseName(repoPath) : workspaceName) : null;

  return (
    <div class={`tab${on ? ' on' : ''}${visible ? ' vis' : ''}${unreadTone && !on ? ' unread' : ''}`} role="presentation"
      onAuxClick={(e) => { if (e.button === 1) { e.preventDefault(); closeTab(k); } }}>
      <button type="button" class="tab-main" role="tab" aria-selected={on} tabIndex={tabStop ? 0 : -1} aria-keyshortcuts="Delete"
        title={thread?.jobs[0].prompt ?? label} onFocus={onTabFocus}
        onClick={(e) => openSession(k, e.shiftKey || e.ctrlKey || e.metaKey)}>
        <TabState tone={unreadTone && !on ? unreadTone : tone} turn={turn} text={stateText} />
        {proj && <span class="tab-proj">{proj}</span>}
        <span class="tab-label">{label}</span>
      </button>
      {/* Pointer shortcuts, out of the tablist for assistive tech; on the keyboard: Shift+Enter and Delete on the tab. */}
      {!visible && panes.value.length < MAX_PANES && (
        <button type="button" class="tab-act" title={t('shell.tabBar.addToGrid')} tabIndex={-1} aria-hidden="true"
          onClick={() => addToGrid(k)}><Icon name="split" size={13} /></button>
      )}
      <button type="button" class="tab-act" title={t('shell.tabBar.closeTab')} tabIndex={-1} aria-hidden="true"
        onClick={() => closeTab(k)}><Icon name="close" size={13} /></button>
    </div>
  );
}

const LAYOUTS: { mode: LayoutMode; label: string; icon: 'layoutSingle' | 'layoutSplit' | 'layoutSpotlight' | 'layoutGrid'; title: string }[] = [
  { mode: 'single', label: t('shell.tabBar.layout.single'), icon: 'layoutSingle', title: t('shell.tabBar.layout.singleTitle') },
  { mode: 'split', label: t('shell.tabBar.layout.split'), icon: 'layoutSplit', title: t('shell.tabBar.layout.splitTitle') },
  { mode: 'spotlight', label: t('shell.tabBar.layout.spotlight'), icon: 'layoutSpotlight', title: t('shell.tabBar.layout.spotlightTitle') },
  { mode: 'grid', label: t('shell.tabBar.layout.grid'), icon: 'layoutGrid', title: t('shell.tabBar.layout.gridTitle') },
];

/** Money spent this month against its limit, with a bar when there is one. */
function MonthBudget({ spent, limit }: { spent: number; limit: number }) {
  const frac = limit > 0 ? Math.min(1, spent / limit) : 0;
  return (
    <div class="month-budget" title={t('shell.tabBar.monthBudget')}>
      <span>{t('shell.tabBar.month')}</span>
      <span class="mono">{limit > 0 ? `${usd2(spent)} / ${dec2(limit)}` : t('shell.tabBar.noLimit', { spent: usd2(spent) })}</span>
      {limit > 0 && (
        <div class="bar" aria-hidden="true">
          <div class={`bar-fill${frac >= 1 ? ' full' : frac >= 0.8 ? ' warn' : ''}`} style={{ width: `${Math.max(frac > 0 ? 3 : 0, frac * 100)}%` }} />
        </div>
      )}
    </div>
  );
}

const POP_MARGIN = 8;
const POP_GAP = 6;

/** Consolidated budget and quota pill that opens a viewport-clamped fixed popover. */
function QuotaSummary({ b }: { b: BudgetStatus }) {
  const [open, setOpen] = useState(false);
  const [pos, setPos] = useState<{ top: number; left: number } | null>(null);
  const btnRef = useRef<HTMLButtonElement>(null);
  const popRef = useRef<HTMLDivElement>(null);

  const limit = b.moneyLimitUsd ?? 0;
  const frac = limit > 0 ? Math.min(1, b.moneySpentUsd / limit) : 0;
  const blocked = b.moneyBlocked || b.claudeBlocked;
  const warn = !blocked && limit > 0 && frac >= 0.8;
  const summaryText = limit > 0
    ? `${usd2(b.moneySpentUsd)} / ${dec2(limit)}`
    : b.moneySpentUsd > 0
      ? `${usd2(b.moneySpentUsd)} · ${tn('shell.tabBar.plans', b.claudeCallsToday)}`
      : `${tn('shell.tabBar.plans', b.claudeCallsToday)} · ${usd2(b.subscriptionEquivalentUsd)}`;

  useLayoutEffect(() => {
    if (!open) {
      setPos(null);
      return;
    }
    const update = () => {
      const btn = btnRef.current;
      const pop = popRef.current;
      if (!btn || !pop) return;
      const br = btn.getBoundingClientRect();
      const pr = pop.getBoundingClientRect();
      const vw = window.innerWidth;
      const vh = window.innerHeight;
      const popW = pr.width || 240;
      const popH = pr.height || 120;

      const maxLeft = Math.max(POP_MARGIN, vw - popW - POP_MARGIN);
      const left = Math.min(Math.max(POP_MARGIN, br.right - popW), maxLeft);

      let top = br.bottom + POP_GAP;
      if (top + popH > vh - POP_MARGIN && br.top - POP_GAP - popH >= POP_MARGIN) {
        top = br.top - POP_GAP - popH;
      }
      const maxTop = Math.max(POP_MARGIN, vh - popH - POP_MARGIN);
      top = Math.min(Math.max(POP_MARGIN, top), maxTop);

      const nextTop = Math.round(top);
      const nextLeft = Math.round(left);
      setPos((prev) => (prev && prev.top === nextTop && prev.left === nextLeft ? prev : { top: nextTop, left: nextLeft }));
    };

    update();
    window.addEventListener('resize', update);
    window.addEventListener('scroll', update, true);
    return () => {
      window.removeEventListener('resize', update);
      window.removeEventListener('scroll', update, true);
    };
  }, [open, b.claudeCallsToday, b.subscriptionEquivalentUsd, b.moneySpentUsd, limit]);

  useEffect(() => {
    if (!open) return;
    const onPointerDown = (e: PointerEvent) => {
      const target = e.target as Node | null;
      if (!target) return;
      if (btnRef.current?.contains(target) || popRef.current?.contains(target)) return;
      setOpen(false);
    };
    const onKey = (e: KeyboardEvent) => {
      if (e.key === 'Escape') {
        e.preventDefault();
        e.stopPropagation();
        setOpen(false);
        btnRef.current?.focus();
      }
    };
    document.addEventListener('pointerdown', onPointerDown);
    document.addEventListener('keydown', onKey, true);
    return () => {
      document.removeEventListener('pointerdown', onPointerDown);
      document.removeEventListener('keydown', onKey, true);
    };
  }, [open]);

  return (
    <>
      <button
        ref={btnRef}
        type="button"
        class={`pill quota-summary-pill${blocked ? ' bad' : warn ? ' warn' : ''}${open ? ' open' : ''}`}
        title={t('shell.tabBar.quotaTitle', { summary: summaryText })}
        aria-label={t(blocked ? 'shell.tabBar.quotaBlocked' : warn ? 'shell.tabBar.quotaNearLimit' : 'shell.tabBar.quotaTitle', { summary: summaryText })}
        aria-haspopup="dialog"
        aria-expanded={open}
        onClick={() => setOpen((v) => !v)}
      >
        {(blocked || warn) && <Icon name="alert" size={14} />}
        <span class="month-value">{usd2(b.moneySpentUsd)}</span>
        <span class="month-label">{blocked ? t('shell.tabBar.blocked') : t('shell.tabBar.inMonth')}</span>
      </button>
      {open && (
        <div
          ref={popRef}
          class="card topbar-pop"
          role="dialog"
          aria-label={t('shell.tabBar.quotaDetail')}
          style={{
            position: 'fixed',
            top: `${pos?.top ?? 0}px`,
            left: `${pos?.left ?? 0}px`,
            maxWidth: `calc(100vw - ${POP_MARGIN * 2}px)`,
            maxHeight: `calc(100vh - ${POP_MARGIN * 2}px)`,
            overflowY: 'auto',
            zIndex: 45,
            visibility: pos ? 'visible' : 'hidden',
          }}
        >
          <div class="foot-line" title={t('shell.tabBar.claudePlans')}>
            <span>{t('shell.tabBar.claudeToday')}</span>
            <span class={`mono${blocked ? ' left-bad' : ''}`}>
              {tn('shell.tabBar.plans', b.claudeCallsToday)}
            </span>
          </div>
          <div class="foot-line" title={t('shell.tabBar.subscriptionTitle')}>
            <span>{t('shell.tabBar.inQuota')}</span>
            <span class="mono">{usd2(b.subscriptionEquivalentUsd)}</span>
          </div>
          <MonthBudget spent={b.moneySpentUsd} limit={limit} />
        </div>
      )}
    </>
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

  // Roving tabindex: the tab holding the focus, else the selected one, is the single Tab stop.
  const [cursor, setCursor] = useState<string | null>(null);
  const tabStop = [cursor, focused.value].find((k) => !!k && tabs.value.includes(k)) ?? tabs.value[0];

  const onTabKey = (e: KeyboardEvent) => {
    if (e.altKey || e.ctrlKey || e.metaKey) return;
    const els = Array.from((e.currentTarget as HTMLElement).querySelectorAll<HTMLElement>('[role="tab"]'));
    const i = els.indexOf(e.target as HTMLElement);
    if (i < 0) return;
    const n = els.length;
    if (e.key === 'ArrowRight') els[(i + 1) % n].focus();
    else if (e.key === 'ArrowLeft') els[(i + n - 1) % n].focus();
    else if (e.key === 'Home') els[0].focus();
    else if (e.key === 'End') els[n - 1].focus();
    else if (e.key === 'Delete') {
      (els[i + 1] ?? els[i - 1])?.focus();
      closeTab(tabs.value[i]);
    } else return;
    e.preventDefault();
  };

  return (
    <div class="tabbar">
      <button type="button" class="menu-btn" aria-label={t('shell.tabBar.openProjects')} onClick={() => (sideOpen.value = !sideOpen.value)}>
        <Icon name="menu" size={18} />
      </button>
      <button type="button" class="side-toggle" title={sidebarCollapsed.value ? t('shell.tabBar.showSidebarKey') : t('shell.tabBar.collapseSidebarKey')}
        aria-label={sidebarCollapsed.value ? t('shell.shared.showSidebar') : t('shell.shared.collapseSidebar')} aria-pressed={!sidebarCollapsed.value}
        onClick={toggleSidebar}>
        <Icon name="panelLeft" size={16} />
      </button>
      <div class="tabs" role="tablist" aria-label={t('shell.tabBar.openSessions')} onKeyDown={onTabKey}
        onFocusOut={(e) => { if (!e.currentTarget.contains(e.relatedTarget as Node | null)) setCursor(null); }}>
        {tabs.value.map((k) => <Tab key={k} k={k} showProj={showProj} tabStop={k === tabStop} onTabFocus={() => setCursor(k)} />)}
      </div>
      <button type="button" class="tab-new" title={t('shell.shared.newSessionKey')} aria-label={t('shell.shared.newSession')} onClick={() => newSession()}>
        <Icon name="plus" size={14} />
      </button>
      <span class="tabbar-gap" />
      <button type="button" class="zen-toggle" title={t('shell.tabBar.zenTitle')} aria-label={t('shell.tabBar.zen')} onClick={toggleZen}>
        <Icon name="messageSquare" size={16} />
      </button>
      {tabs.value.length > 1 && (
        <div class="layout-switch" role="group" aria-label={t('shell.tabBar.panesLayout')}>
          {LAYOUTS.map((l) => (
            <button key={l.mode} type="button" class={`layout-btn${curMode === l.mode ? ' on' : ''}`}
              title={l.title} aria-label={l.label} aria-pressed={curMode === l.mode}
              onClick={() => setLayoutMode(l.mode)}>
              <Icon name={l.icon} size={14} />
            </button>
          ))}
        </div>
      )}
      <div class="meters">
        {b && <QuotaSummary b={b} />}
      </div>
    </div>
  );
}
