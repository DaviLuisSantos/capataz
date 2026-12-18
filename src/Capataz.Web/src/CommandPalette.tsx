import { useEffect, useRef, useState } from 'preact/hooks';
import { statusOf } from './derive';
import { baseName, norm } from './fmt';
import {
  addToGrid, appearance, attentionMap, cancelJob, dialog, discardJob, escalatedFrom, focused, isDiscarded, isMerged,
  layoutMode, liveSummary, mergeJob, newSession, notifyEnabled, openBoard, openDiff, openPicker, openProjects, openSession, openSettings, openStats,
  paletteOpen, projectList, resumeJob, setAppearance, setLayoutMode, sidebarCollapsed, threads, threadOfKey, toggleNotify, toggleSidebar,
  announce,
} from './store';
import { mergeText } from './derive';
import { toggleZen, zen } from './shell';
import { PRESETS } from './theme';
import type { ThemeId } from './theme';
import { SETTINGS_CATEGORIES } from './settings/meta';
import { basicHash, basicPage, settingsHash, settingsMode } from './settings/route';
import type { BasicPageId } from './settings/types';

const BASIC_PAGES: { id: BasicPageId; title: string; words: string }[] = [
  { id: 'equipe', title: 'Equipe', words: 'planejar executar revisar reparar modelo esforço orçamento' },
  { id: 'provedores', title: 'Provedores', words: 'claude codex gemini cota conta' },
  { id: 'geral', title: 'Geral', words: 'aparência tema idioma' },
];

function openBasic(id: BasicPageId) {
  openSettings();
  basicPage.value = id;
  settingsMode.value = 'basic';
}
import type { Tone } from './types';
import { exportConversation } from './sidebar/SessionRow';
import { Dot, Icon } from './ui';
import { workspaces, openWorkspaceHub, splitThread, openCreateWorkspaceModal, threadDisplayTitle } from './workspaces';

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

  const actions: PaletteItem[] = [
    {
      id: 'act:new', group: 'Ações', label: 'Nova sessão', meta: 'Alt+N',
      search: 'nova sessao new session criar',
      run: () => { close(); newSession(); },
    },
    {
      id: 'act:add-proj', group: 'Ações', label: 'Adicionar projeto…',
      search: 'adicionar projeto pasta repositorio folder',
      run: () => { close(); openPicker(newSession); },
    },
    {
      id: 'act:projects', group: 'Ações', label: 'Abrir Projetos', meta: '#/projetos',
      search: 'projetos todos pastas arquivados workspaces',
      run: () => { close(); openProjects(); },
    },
    {
      id: 'act:board', group: 'Ações', label: 'Abrir Quadro de sessões', meta: '#/quadro',
      search: 'quadro board kanban sessoes',
      run: () => { close(); openBoard(); },
    },
    {
      id: 'act:stats', group: 'Ações', label: 'Abrir Estatísticas', meta: '#/estatisticas',
      search: 'estatisticas stats custos cotas',
      run: () => { close(); openStats(); },
    },
    {
      id: 'act:settings', group: 'Ações', label: 'Configurações', meta: '#/config',
      search: 'configuracoes config settings provedores orcamento maquina base',
      run: () => { close(); openSettings(); },
    },
    ...BASIC_PAGES.map((b): PaletteItem => ({
      id: 'act:settings:basico:' + b.id, group: 'Ações', label: `Configurações: ${b.title}`, meta: basicHash(b.id),
      search: `configuracoes config settings basico ${b.id} ${b.title} ${b.words}`,
      run: () => { close(); openBasic(b.id); },
    })),
    ...SETTINGS_CATEGORIES.map((c): PaletteItem => ({
      id: 'act:settings:' + c.id, group: 'Ações', label: `Configurações: ${c.title} (avançado)`, meta: settingsHash(c.id),
      search: `configuracoes config settings avancado ${c.id} ${c.title} ${c.subtitle}`,
      run: () => { close(); openSettings(c.id); },
    })),
    {
      id: 'act:sidebar', group: 'Ações',
      label: sidebarCollapsed.value ? 'Mostrar barra lateral' : 'Recolher barra lateral', meta: 'Ctrl+B',
      search: 'sidebar barra lateral recolher mostrar',
      run: () => { close(); toggleSidebar(); },
    },
    {
      id: 'act:zen', group: 'Ações',
      label: zen.value ? 'Mostrar tudo' : 'Só a conversa', meta: 'Ctrl+.',
      search: 'so a conversa zen foco esconder lista abas mostrar tudo',
      run: () => { close(); toggleZen(); },
    },
    {
      id: 'act:notify', group: 'Ações',
      label: notifyEnabled.value ? 'Desativar notificações do navegador' : 'Ativar notificações do navegador',
      search: 'notificacoes alertas sino desktop',
      run: () => { close(); toggleNotify(); },
    },
    {
      id: 'lay:single', group: 'Layout', label: 'Layout: Foco (1 painel)',
      meta: layoutMode.value === 'single' ? 'ativo' : undefined,
      search: 'layout foco single um painel',
      run: () => { close(); setLayoutMode('single'); },
    },
    {
      id: 'lay:split', group: 'Layout', label: 'Layout: Split (2 painéis)',
      meta: layoutMode.value === 'split' ? 'ativo' : undefined,
      search: 'layout split dois paineis lado a lado',
      run: () => { close(); setLayoutMode('split'); },
    },
    {
      id: 'lay:spotlight', group: 'Layout', label: 'Layout: Spotlight',
      meta: layoutMode.value === 'spotlight' ? 'ativo' : undefined,
      search: 'layout spotlight destaque principal',
      run: () => { close(); setLayoutMode('spotlight'); },
    },
    {
      id: 'lay:grid', group: 'Layout', label: 'Layout: Grid (até 6 painéis)',
      meta: layoutMode.value === 'grid' ? 'ativo' : undefined,
      search: 'layout grid grade multiplos chats',
      run: () => { close(); setLayoutMode('grid'); },
    },
    ...[
      ...PRESETS.map((p): { id: ThemeId; label: string } => ({ id: p.id, label: p.label })),
      ...(appearance.value.custom ? [{ id: 'meu' as ThemeId, label: appearance.value.custom.nome }] : []),
    ].map((t): PaletteItem => ({
      id: 'thm:' + t.id,
      group: 'Tema',
      label: `Tema: ${t.label}`,
      meta: appearance.value.theme === t.id ? 'ativo' : undefined,
      search: `tema theme aparencia ${t.label} ${t.id}`,
      run: () => { close(); setAppearance({ theme: t.id }); },
    })),
    // Workspace (Project) actions
    {
      id: 'ws:new', group: 'Projetos', label: 'Novo projeto…',
      search: 'novo projeto workspace criar',
      run: () => { close(); openCreateWorkspaceModal(); },
    },
    ...workspaces.value.map((ws): PaletteItem => ({
      id: 'ws:open:' + ws.workspace.id,
      group: 'Projetos',
      label: `Abrir projeto: ${ws.workspace.name}`,
      meta: ws.workspace.repoPath ?? 'sem repositório',
      search: `projeto abrir projeto ${ws.workspace.name} ${ws.workspace.repoPath ?? ''}`,
      run: () => { close(); openWorkspaceHub(ws.workspace.id); },
    })),
  ];

  if (curThread && curLast) {
    if (curLive) {
      actions.unshift({
        id: 'cur:cancel', group: 'Sessão focada', label: 'Cancelar pedido em andamento', tone: 'bad',
        search: 'cancelar parar interromper sessao',
        run: () => { close(); cancelJob(curLast.id).catch(() => {}); },
      });
    }
    if (curInterrupted) {
      actions.unshift({
        id: 'cur:resume', group: 'Sessão focada', label: 'Retomar pedido interrompido', tone: 'warn',
        search: 'retomar continuar interrompido',
        run: () => { close(); resumeJob(curLast.id).catch(() => {}); },
      });
    }
    if (curDelivered) {
      actions.unshift({
        id: 'cur:diff', group: 'Sessão focada', label: 'Ver alterações (diff) da sessão focada', tone: 'info',
        search: 'diff alteracoes mudancas codigo',
        run: () => {
          close();
          openDiff(curThread.rootId, curLast.id);
        },
      });
      if (!isMerged(curLast.id)) {
        actions.unshift({
          id: 'cur:merge', group: 'Sessão focada', label: 'Fazer merge da sessão focada', tone: 'ok',
          search: 'merge juntar branch',
          run: () => {
            const id = curLast.id;
            close();
            dialog.value = {
              text: `Juntar ${curLast.integrationBranch ?? 'a branch de integração'} na branch atual do seu repositório com git merge --no-ff?`,
              okLabel: 'Fazer merge',
              onOk: async () => { const res = await mergeJob(id); announce(mergeText(res).text); },
            };
          },
        });
      }
      // Move session to project
      actions.unshift({
        id: 'cur:move', group: 'Sessão focada', label: 'Mover sessão para projeto…',
        search: 'mover sessao projeto workspace',
        run: () => { close(); openWorkspaceHub(null); paletteOpen.value = true; },
      });
      // Split session
      actions.unshift({
        id: 'cur:split', group: 'Sessão focada', label: 'Separar sessão (nova sessão com contexto)', tone: 'info',
        search: 'separar bifurcar sessao contexto',
        run: async () => {
          close();
          const seed = await splitThread(curThread.rootId);
          if (seed) {
            newSession(seed.repoPath ?? undefined, {
              workspaceId: seed.workspaceId ?? undefined,
              baseRef: seed.suggestedBaseRef ?? undefined,
              initialPrompt: seed.summaryCheckpoint || undefined,
            });
          }
        },
      });
      actions.unshift({
        id: 'cur:discard', group: 'Sessão focada', label: 'Descartar branches da sessão focada', tone: 'bad',
        search: 'descartar apagar branches',
        run: () => {
          const id = curLast.id;
          close();
          dialog.value = {
            text: 'Apagar as branches deste pedido? Isso não mexe na sua branch.',
            okLabel: 'Apagar', danger: true,
            onOk: () => discardJob(id).catch(() => {}),
          };
        },
      });
    }
  }

  if (curThread) {
    // Kept next to the other actions of the focused session, ahead of the general ones.
    const at = actions.findIndex((a) => a.group !== 'Sessão focada');
    actions.splice(at < 0 ? actions.length : at, 0, {
      id: 'cur:export', group: 'Sessão focada', label: 'Exportar conversa (.md)',
      search: 'exportar conversa baixar markdown md',
      run: () => { close(); void exportConversation(curThread); },
    });
  }

  const att = attentionMap.value;
  const sessionItems: PaletteItem[] = threads.value.slice(0, 60).map((t) => {
    const last = liveSummary(t.last);
    const st = statusOf(last, !!escalatedFrom.value[last.id]);
    const proj = baseName(t.last.repoPath);
    const kind = att[t.rootId];
    const badge = kind === 'ready_merge' ? 'merge' : kind === 'needs_attention' ? 'atenção' : kind === 'running' ? 'rodando' : undefined;
    const title = threadDisplayTitle(t);
    return {
      id: 'thr:' + t.rootId,
      group: 'Sessões',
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
    group: 'Projetos (nova sessão)',
    label: p.name,
    meta: p.path,
    search: `${p.name} ${p.path}`,
    run: () => { close(); newSession(p.path); },
  }));

  const words = query.toLowerCase().split(/\s+/).filter(Boolean);
  const all = [...actions, ...sessionItems, ...projectItems];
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
      <div class="modal palette" role="dialog" aria-modal="true" aria-label="Busca e comandos">
        <div class="palette-input-row">
          <Icon name="search" size={16} />
          <input ref={input} class="palette-input" value={query} spellcheck={false} autocomplete="off"
            placeholder="Buscar sessão, projeto, ação ou layout…" aria-label="Buscar sessão, projeto, ação ou layout"
            role="combobox" aria-expanded="true" aria-controls="palette-list"
            aria-activedescendant={items.length ? `pal-${cur}` : undefined}
            onInput={(e) => { setQuery(e.currentTarget.value); setIdx(0); }} onKeyDown={onKey} />
        </div>
        <div class="picker-list" id="palette-list" role="listbox" aria-label="Resultados" ref={listRef}>
          {items.length === 0 && <p class="picker-empty">Nenhum resultado para "{query}".</p>}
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
          <span>↑↓ navega · Enter abre · Shift+Enter abre no grid · Esc fecha</span>
        </div>
      </div>
    </div>
  );
}
