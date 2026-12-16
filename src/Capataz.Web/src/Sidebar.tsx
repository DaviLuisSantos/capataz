import { signal, useSignalEffect } from '@preact/signals';
import { useEffect, useRef, useState } from 'preact/hooks';
import { listDetails, listMode, setListMode } from './shell';
import { ProjectTree } from './sidebar/ProjectTree';
import { SessionList } from './sidebar/SessionList';
import { SidebarFooter } from './sidebar/SidebarFooter';
import { newSession, paletteOpen, projectPanel, sidebarCollapsed, toggleSidebar } from './store';
import { Icon } from './ui';

export const sideOpen = signal(false);

function Logo() {
  return (
    <svg class="brand-logo" aria-hidden="true" width="18" height="28" viewBox="0 0 18 28" fill="currentColor">
      <path d="M8 0h2v8H8zM2 8h14v5H2zM2 15h14l-7 13z" />
    </svg>
  );
}

function FilterIcon() {
  return (
    <svg aria-hidden="true" width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor"
      stroke-width="1.6" stroke-linecap="round"><path d="M4 7h16M7 12h10M10 17h4" /></svg>
  );
}

/** On a narrow screen the list is a drawer: collapsing it closes the drawer. */
function collapse() {
  sideOpen.value = false;
  if (window.matchMedia('(max-width: 960px)').matches) return;
  if (!sidebarCollapsed.value) toggleSidebar();
}

export function Sidebar() {
  const [filtering, setFiltering] = useState(false);
  const [query, setQuery] = useState('');
  const input = useRef<HTMLInputElement>(null);
  const filterBtn = useRef<HTMLButtonElement>(null);
  const words = query.toLowerCase().split(/\s+/).filter(Boolean);
  const mode = listMode.value;

  useEffect(() => {
    if (filtering) input.current?.focus();
  }, [filtering]);

  // The commands editor lives in the project list, and other screens can open it.
  useSignalEffect(() => {
    if (projectPanel.value && listMode.peek() !== 'project') setListMode('project');
  });

  const closeFilter = () => {
    setFiltering(false);
    setQuery('');
    filterBtn.current?.focus();
  };

  return (
    <aside class={`side${sideOpen.value ? ' open' : ''}${listDetails.value ? ' details' : ''}`} aria-label="Projetos e sessões">
      <div class="brand">
        <Logo />
        <span class="brand-name">Capataz</span>
        <button type="button" class="icon-btn" title="Buscar e comandos (Ctrl K)" aria-label="Buscar e comandos (Ctrl K)"
          onClick={() => { sideOpen.value = false; paletteOpen.value = true; }}>
          <Icon name="search" />
        </button>
        <button type="button" class="icon-btn" title="Recolher a lista" aria-label="Recolher a lista" onClick={collapse}>
          <Icon name="panelLeft" />
        </button>
      </div>

      <button type="button" class="new-btn" title="Nova sessão (Alt+N)" onClick={() => { newSession(); sideOpen.value = false; }}>
        <Icon name="plus" /> <span>Nova sessão</span> <kbd aria-hidden="true">Alt+N</kbd>
      </button>

      <div class="side-modes">
        <div class="side-modes-switch" role="group" aria-label="Organizar a lista">
          <button type="button" aria-pressed={mode === 'state'} onClick={() => setListMode('state')}>Por estado</button>
          <button type="button" aria-pressed={mode === 'project'} onClick={() => setListMode('project')}>Por projeto</button>
        </div>
        <button type="button" ref={filterBtn} class={`icon-btn${filtering ? ' on' : ''}`}
          title="Filtrar projetos e sessões" aria-label="Filtrar projetos e sessões" aria-expanded={filtering}
          onClick={() => (filtering ? closeFilter() : setFiltering(true))}>
          <FilterIcon />
        </button>
      </div>

      {filtering && (
        <div class="side-filter">
          <Icon name="search" size={13} />
          <input ref={input} class="field" value={query} placeholder="Filtrar projetos e sessões…" aria-label="Filtrar projetos e sessões"
            onInput={(e) => setQuery(e.currentTarget.value)}
            onKeyDown={(e) => { if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); closeFilter(); } }} />
          <button type="button" class="icon-btn" title="Fechar o filtro" aria-label="Fechar o filtro" onClick={closeFilter}>
            <Icon name="close" size={13} />
          </button>
        </div>
      )}

      {mode === 'project' ? <ProjectTree words={words} /> : <SessionList words={words} />}

      <SidebarFooter />
    </aside>
  );
}
