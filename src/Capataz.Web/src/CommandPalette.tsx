import { useEffect, useRef, useState } from 'preact/hooks';
import { statusOf } from './derive';
import { ATTENTION_LABEL } from './labels';
import { baseName, norm } from './fmt';
import { t as tr } from './i18n';
import {
  addToGrid, appearance, attentionMap, cancelJob, dialog, discardJob, escalatedFrom, focused, isDiscarded, isMerged,
  layoutMode, liveSummary, mergeJob, newSession, notifyEnabled, openBoard, openDiff, openPicker, openProjects, openSession, openSettings, openStats,
  paletteOpen, projectList, resumeJob, setAppearance, setLayoutMode, sidebarCollapsed, threads, threadOfKey, toggleNotify, toggleSidebar,
} from './store';
import { notify, notifyError } from './notice';
import { mergeText } from './derive';
import { toggleZen, zen } from './shell';
import { PRESETS } from './theme';
import type { ThemeId } from './theme';
import { SETTINGS_CATEGORIES } from './settings/meta';
import { basicPage, settingsMode } from './settings/route';
import type { BasicPageId } from './settings/types';

const BASIC_PAGES: { id: BasicPageId; title: string; words: string }[] = [
  { id: 'equipe', title: tr('shell.palette.basic.team'), words: tr('shell.palette.basic.teamWords') },
  { id: 'provedores', title: tr('shell.palette.basic.providers'), words: tr('shell.palette.basic.providersWords') },
  { id: 'geral', title: tr('shell.palette.basic.general'), words: tr('shell.palette.basic.generalWords') },
];

function openBasic(id: BasicPageId) {
  openSettings();
  basicPage.value = id;
  settingsMode.value = 'basic';
}
import type { Tone } from './types';
import { exportConversation } from './sidebar/SessionRow';
import { Dot, Icon } from './ui';
import { workspaces, openWorkspaceHub, patchThreadMeta, splitThread, openCreateWorkspaceModal, threadDisplayTitle, threadMetaMap } from './workspaces';

interface PaletteItem {
  id: string;
  group: string;
  label: string;
  meta?: string;
  search: string;
  tone?: Tone;
  badge?: string;
  run: (inGrid: boolean) => void;
}

export function CommandPalette() {
  return paletteOpen.value ? <PaletteModal /> : null;
}

function PaletteModal() {
  const [query, setQuery] = useState('');
  const [idx, setIdx] = useState(0);
  // Second step of "move session": the list shows only where the session can go.
  const [moving, setMoving] = useState(false);
  const input = useRef<HTMLInputElement>(null);
  const listRef = useRef<HTMLDivElement>(null);
  const close = () => { paletteOpen.value = false; };

  useEffect(() => {
    const prev = document.activeElement as HTMLElement | null;
    input.current?.focus();
    const onKey = (e: KeyboardEvent) => {
      if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); close(); }
    };
    document.addEventListener('keydown', onKey, true);
    return () => { document.removeEventListener('keydown', onKey, true); prev?.focus?.(); };
  }, []);

  const curKey = focused.value;
  const curThread = curKey ? threadOfKey(curKey) : null;
  const curLast = curThread ? liveSummary(curThread.last) : null;
  const curDelivered = !!curLast && curLast.status === 'completed' && !!curLast.integrationBranch && !isDiscarded(curLast.id);
  const curLive = !!curLast && !curLast.isTerminal;
  const curInterrupted = !!curLast && curLast.status === 'failed' && /^interrupted/.test(curLast.reason || '');

  const actionsGroup = tr('shell.palette.actions');
  const projectsGroup = tr('shell.shared.projects');
  const focusedGroup = tr('shell.palette.focused');
  const themeGroup = tr('shell.shared.theme');
  const layoutGroup = tr('shell.palette.layout');
  const active = tr('shell.palette.active');

  const actions: PaletteItem[] = [
    {
      id: 'act:new', group: actionsGroup, label: tr('shell.shared.newSession'), meta: 'Alt+N',
      search: tr('shell.palette.newWords'),
      run: () => { close(); newSession(); },
    },
    {
      id: 'act:add-proj', group: actionsGroup, label: tr('shell.palette.addProject'),
      search: tr('shell.palette.addProjectWords'),
      run: () => { close(); openPicker(newSession); },
    },
    {
      id: 'act:projects', group: actionsGroup, label: tr('shell.palette.openProjects'),
      search: tr('shell.palette.projectsWords'),
      run: () => { close(); openProjects(); },
    },
    {
      id: 'act:board', group: actionsGroup, label: tr('shell.palette.openBoard'),
      search: tr('shell.palette.boardWords'),
      run: () => { close(); openBoard(); },
    },
    {
      id: 'act:stats', group: actionsGroup, label: tr('shell.palette.openStats'),
      search: tr('shell.palette.statsWords'),
      run: () => { close(); openStats(); },
    },
    {
      id: 'act:settings', group: actionsGroup, label: tr('shell.shared.settings'),
      search: tr('shell.palette.settingsWords'),
      run: () => { close(); openSettings(); },
    },
    ...BASIC_PAGES.map((b): PaletteItem => ({
      id: 'act:settings:basico:' + b.id, group: actionsGroup, label: tr('shell.palette.settingsPage', { title: b.title }),
      search: `${tr('shell.palette.basicWords')} ${b.id} ${b.title} ${b.words}`,
      run: () => { close(); openBasic(b.id); },
    })),
    ...SETTINGS_CATEGORIES.map((c): PaletteItem => ({
      id: 'act:settings:' + c.id, group: actionsGroup, label: tr('shell.palette.settingsAdvanced', { title: c.title }),
      search: `${tr('shell.palette.advancedWords')} ${c.id} ${c.title} ${c.subtitle}`,
      run: () => { close(); openSettings(c.id); },
    })),
    {
      id: 'act:sidebar', group: actionsGroup,
      label: sidebarCollapsed.value ? tr('shell.shared.showSidebar') : tr('shell.shared.collapseSidebar'), meta: 'Ctrl+B',
      search: tr('shell.palette.sidebarWords'),
      run: () => { close(); toggleSidebar(); },
    },
    {
      id: 'act:zen', group: actionsGroup,
      label: zen.value ? tr('shell.shared.showAll') : tr('shell.palette.onlySession'), meta: 'Ctrl+.',
      search: tr('shell.palette.zenWords'),
      run: () => { close(); toggleZen(); },
    },
    {
      id: 'act:notify', group: actionsGroup,
      label: notifyEnabled.value ? tr('shell.palette.notifyOff') : tr('shell.palette.notifyOn'),
      search: tr('shell.palette.notifyWords'),
      run: () => { close(); toggleNotify(); },
    },
    {
      id: 'lay:single', group: layoutGroup, label: tr('shell.palette.layoutSingle'),
      meta: layoutMode.value === 'single' ? active : undefined,
      search: tr('shell.palette.layoutSingleWords'),
      run: () => { close(); setLayoutMode('single'); },
    },
    {
      id: 'lay:split', group: layoutGroup, label: tr('shell.palette.layoutSplit'),
      meta: layoutMode.value === 'split' ? active : undefined,
      search: tr('shell.palette.layoutSplitWords'),
      run: () => { close(); setLayoutMode('split'); },
    },
    {
      id: 'lay:spotlight', group: layoutGroup, label: tr('shell.palette.layoutSpotlight'),
      meta: layoutMode.value === 'spotlight' ? active : undefined,
      search: tr('shell.palette.layoutSpotlightWords'),
      run: () => { close(); setLayoutMode('spotlight'); },
    },
    {
      id: 'lay:grid', group: layoutGroup, label: tr('shell.palette.layoutGrid'),
      meta: layoutMode.value === 'grid' ? active : undefined,
      search: tr('shell.palette.layoutGridWords'),
      run: () => { close(); setLayoutMode('grid'); },
    },
    ...[
      ...PRESETS.map((p): { id: ThemeId; label: string } => ({ id: p.id, label: p.label })),
      ...(appearance.value.custom ? [{ id: 'meu' as ThemeId, label: appearance.value.custom.nome }] : []),
    ].map((t): PaletteItem => ({
      id: 'thm:' + t.id,
      group: themeGroup,
      label: tr('shell.palette.themeItem', { label: t.label }),
      meta: appearance.value.theme === t.id ? active : undefined,
      search: `${tr('shell.palette.themeWords')} ${t.label} ${t.id}`,
      run: () => { close(); setAppearance({ theme: t.id }); },
    })),
    // Workspace (Project) actions
    {
      id: 'ws:new', group: projectsGroup, label: tr('shell.palette.newProject'),
      search: tr('shell.palette.newProjectWords'),
      run: () => { close(); openCreateWorkspaceModal(); },
    },
    ...workspaces.value.map((ws): PaletteItem => ({
      id: 'ws:open:' + ws.workspace.id,
      group: projectsGroup,
      label: tr('shell.palette.openProject', { name: ws.workspace.name }),
      meta: ws.workspace.repoPath ?? tr('shell.palette.noRepo'),
      search: `${tr('shell.palette.openProjectWords')} ${ws.workspace.name} ${ws.workspace.repoPath ?? ''}`,
      run: () => { close(); openWorkspaceHub(ws.workspace.id); },
    })),
  ];

  if (curThread && curLast) {
    if (curLive) {
      actions.unshift({
        id: 'cur:cancel', group: focusedGroup, label: tr('shell.palette.cancelRequest'), tone: 'bad',
        search: tr('shell.palette.cancelWords'),
        run: () => { close(); cancelJob(curLast.id).catch(notifyError); },
      });
    }
    if (curInterrupted) {
      actions.unshift({
        id: 'cur:resume', group: focusedGroup, label: tr('shell.palette.resume'), tone: 'warn',
        search: tr('shell.palette.resumeWords'),
        run: () => { close(); resumeJob(curLast.id).catch(notifyError); },
      });
    }
    if (curDelivered) {
      actions.unshift({
        id: 'cur:diff', group: focusedGroup, label: tr('shell.palette.diff'), tone: 'info',
        search: tr('shell.palette.diffWords'),
        run: () => {
          close();
          openDiff(curThread.rootId, curLast.id);
        },
      });
      if (!isMerged(curLast.id)) {
        actions.unshift({
          id: 'cur:merge', group: focusedGroup, label: tr('shell.palette.merge'), tone: 'ok',
          search: tr('shell.palette.mergeWords'),
          run: () => {
            const id = curLast.id;
            close();
            dialog.value = {
              text: tr('shell.palette.mergeConfirm', { branch: curLast.integrationBranch ?? tr('shell.palette.integrationBranch') }),
              okLabel: tr('shell.palette.mergeOk'),
              onOk: async () => {
                try { const out = mergeText(await mergeJob(id)); notify(out.text, out.ok ? 'ok' : 'bad'); } catch (e) { notifyError(e); }
              },
            };
          },
        });
      }
      // Split session
      actions.unshift({
        id: 'cur:split', group: focusedGroup, label: tr('shell.palette.split'), tone: 'info',
        search: tr('shell.palette.splitWords'),
        run: async () => {
          close();
          const seed = await splitThread(curThread.rootId);
          if (seed) {
            newSession(seed.repoPath ?? undefined, {
              workspaceId: seed.workspaceId ?? undefined,
              baseRef: seed.suggestedBaseRef ?? undefined,
              initialPrompt: seed.summaryCheckpoint || undefined,
            });
          } else notify(tr('session.pane.splitFailed'));
        },
      });
      actions.unshift({
        id: 'cur:discard', group: focusedGroup, label: tr('shell.palette.discard'), tone: 'bad',
        search: tr('shell.palette.discardWords'),
        run: () => {
          const id = curLast.id;
          close();
          dialog.value = {
            text: tr('shell.palette.discardConfirm'),
            okLabel: tr('shell.palette.discardOk'), danger: true,
            onOk: () => discardJob(id).catch(notifyError),
          };
        },
      });
    }
  }

  const moveItems: PaletteItem[] = [];
  if (curThread) {
    const { rootId } = curThread;
    const from = threadMetaMap.value[rootId]?.workspaceId;
    const group = tr('shell.palette.moveGroup', { title: threadDisplayTitle(curThread) });
    const move = async (patch: { workspaceId: string } | { clearWorkspace: true }, done: string) => {
      close();
      if (await patchThreadMeta(rootId, patch)) notify(done, 'ok');
    };
    moveItems.push(...workspaces.value
      .filter(({ workspace }) => !workspace.archivedAt && workspace.id !== from)
      .map(({ workspace }): PaletteItem => ({
        id: 'move:' + workspace.id, group, label: workspace.name, meta: workspace.repoPath ?? tr('shell.palette.noRepo'),
        search: `${workspace.name} ${workspace.repoPath ?? ''}`,
        run: () => { void move({ workspaceId: workspace.id }, tr('shell.palette.moved', { name: workspace.name })); },
      })));
    if (from) moveItems.push({
      id: 'move:loose', group, label: tr('shell.sessionRow.moveLoose'), search: '',
      run: () => { void move({ clearWorkspace: true }, tr('shell.palette.movedLoose')); },
    });
    if (moveItems.length) actions.unshift({
      id: 'cur:move', group: focusedGroup, label: tr('shell.palette.move'),
      search: tr('shell.palette.moveWords'),
      run: () => { setMoving(true); setQuery(''); setIdx(0); },
    });
    // Kept next to the other actions of the focused session, ahead of the general ones.
    const at = actions.findIndex((a) => a.group !== focusedGroup);
    actions.splice(at < 0 ? actions.length : at, 0, {
      id: 'cur:export', group: focusedGroup, label: tr('shell.shared.exportSession'),
      search: tr('shell.palette.exportWords'),
      run: () => { close(); void exportConversation(curThread); },
    });
    // The first row opens already selected, so what cancels or discards goes last: Ctrl+K and Enter must be harmless.
    const order = ['resume', 'merge', 'diff', 'split', 'move', 'export', 'discard', 'cancel'];
    const count = actions.filter((a) => a.group === focusedGroup).length;
    const own = actions.splice(0, count);
    actions.unshift(...own.sort((a, b) => order.indexOf(a.id.slice(4)) - order.indexOf(b.id.slice(4))));
  }

  const att = attentionMap.value;
  const sessionItems: PaletteItem[] = threads.value.slice(0, 60).map((t) => {
    const last = liveSummary(t.last);
    const st = statusOf(last, !!escalatedFrom.value[last.id]);
    const proj = baseName(t.last.repoPath);
    const kind = att[t.rootId];
    const badge = kind && kind !== 'idle' ? ATTENTION_LABEL[kind] : undefined;
    const title = threadDisplayTitle(t);
    return {
      id: 'thr:' + t.rootId,
      group: tr('shell.palette.sessions'),
      label: title,
      meta: `${proj} · ${st.text}`,
      search: `${t.jobs.map((j) => j.prompt).join(' ')} ${proj} ${st.text} ${badge ?? ''}`,
      tone: st.tone,
      badge,
      run: (inGrid) => {
        close();
        if (inGrid) addToGrid(t.rootId);
        else openSession(t.rootId);
      },
    };
  });

  const projectItems: PaletteItem[] = projectList.value.map((p) => ({
    id: 'proj:' + norm(p.path),
    group: tr('shell.palette.projectsNewSession'),
    label: p.name,
    meta: p.path,
    search: `${p.name} ${p.path}`,
    run: () => { close(); newSession(p.path); },
  }));

  const words = query.toLowerCase().split(/\s+/).filter(Boolean);
  const all = moving ? moveItems : [...actions, ...sessionItems, ...projectItems];
  const items = words.length ? all.filter((it) => words.every((w) => it.search.toLowerCase().includes(w) || it.label.toLowerCase().includes(w))) : all;
  const cur = Math.min(idx, Math.max(0, items.length - 1));

  useEffect(() => { listRef.current?.querySelector('.sel')?.scrollIntoView({ block: 'nearest' }); }, [cur, items.length]);

  const onKey = (e: KeyboardEvent) => {
    if (e.key === 'ArrowDown') { e.preventDefault(); if (items.length) setIdx((cur + 1) % items.length); }
    else if (e.key === 'ArrowUp') { e.preventDefault(); if (items.length) setIdx((cur + items.length - 1) % items.length); }
    else if (e.key === 'Enter' && !e.isComposing && items[cur]) {
      e.preventDefault();
      items[cur].run(e.shiftKey || e.ctrlKey || e.metaKey);
    }
  };

  return (
    <div class="modal-back" onMouseDown={(e) => { if (e.target === e.currentTarget) close(); }}>
      <div class="modal palette" role="dialog" aria-modal="true" aria-label={tr('shell.palette.dialog')}>
        <div class="palette-input-row">
          <Icon name="search" size={16} />
          <input ref={input} class="palette-input" value={query} spellcheck={false} autocomplete="off"
            placeholder={tr(moving ? 'shell.palette.movePlaceholder' : 'shell.palette.placeholder')} aria-label={tr(moving ? 'shell.palette.movePlaceholder' : 'shell.palette.inputLabel')}
            role="combobox" aria-expanded="true" aria-controls="palette-list"
            aria-activedescendant={items.length ? `pal-${cur}` : undefined}
            onInput={(e) => { setQuery(e.currentTarget.value); setIdx(0); }} onKeyDown={onKey} />
        </div>
        <div class="picker-list" id="palette-list" role="listbox" aria-label={tr('shell.palette.results')} ref={listRef}>
          {items.length === 0 && <p class="picker-empty">{tr('shell.palette.noResults', { query })}</p>}
          {items.map((item, i) => (
            <div key={item.id}>
              {item.group !== items[i - 1]?.group && <div class="picker-group">{item.group}</div>}
              <div id={`pal-${i}`} role="option" aria-selected={i === cur}
                class={`picker-item${i === cur ? ' sel' : ''}`}
                onMouseMove={() => setIdx(i)}
                onMouseDown={(e) => e.preventDefault()}
                onClick={(e) => item.run(e.shiftKey || e.ctrlKey || e.metaKey)}>
                {item.tone ? <Dot tone={item.tone} /> : <Icon name="chevron" size={13} />}
                <span class="palette-label">{item.label}</span>
                {item.badge && <span class={`chip t-${item.tone ?? 'muted'}`}>{item.badge}</span>}
                {item.meta && <span class="picker-path">{item.meta}</span>}
              </div>
            </div>
          ))}
        </div>
        <div class="picker-foot">
          <span>{tr('shell.palette.foot')}</span>
        </div>
      </div>
    </div>
  );
}
