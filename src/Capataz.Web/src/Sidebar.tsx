import { signal, useSignalEffect } from '@preact/signals';
import { useEffect, useRef, useState } from 'preact/hooks';
import { BrandIcon } from './BrandIcon';
import { t } from './i18n';
import { listDetails, listMode, setListMode } from './shell';
import { AnswerHits } from './sidebar/AnswerHits';
import { ProjectTree } from './sidebar/ProjectTree';
import { SessionList } from './sidebar/SessionList';
import { SidebarFooter, SidebarNav } from './sidebar/SidebarFooter';
import { newSession, paletteOpen, projectPanel, sidebarCollapsed, toggleSidebar } from './store';
import { Icon } from './ui';

export const sideOpen = signal(false);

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
  const hits = words.length ? <AnswerHits query={query} /> : null;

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
    <aside class={`side${sideOpen.value ? ' open' : ''}${listDetails.value ? ' details' : ''}`} aria-label={t('shell.sidebar.label')}>
      <div class="brand">
        <BrandIcon class="brand-logo" />
        <span class="brand-name">Capataz</span>
        <button type="button" class="icon-btn" title={t('shell.sidebar.search')} aria-label={t('shell.sidebar.search')}
          onClick={() => { sideOpen.value = false; paletteOpen.value = true; }}>
          <Icon name="search" />
        </button>
        <button type="button" class="icon-btn" title={t('shell.sidebar.collapse')} aria-label={t('shell.sidebar.collapse')} onClick={collapse}>
          <Icon name="panelLeft" />
        </button>
      </div>

      <button type="button" class="new-btn" title={t('shell.shared.newSessionKey')} onClick={() => { newSession(); sideOpen.value = false; }}>
        <Icon name="plus" /> <span>{t('shell.shared.newSession')}</span> <kbd aria-hidden="true">Alt+N</kbd>
      </button>

      <SidebarNav />

      <div class="side-modes">
        <div class="side-modes-switch" role="group" aria-label={t('shell.sidebar.organize')}>
          <button type="button" aria-pressed={mode === 'state'} onClick={() => setListMode('state')}>{t('shell.sidebar.byState')}</button>
          <button type="button" aria-pressed={mode === 'project'} onClick={() => setListMode('project')}>{t('shell.sidebar.byProject')}</button>
        </div>
        <button type="button" ref={filterBtn} class={`icon-btn${filtering ? ' on' : ''}`}
          title={t('shell.sidebar.filter')} aria-label={t('shell.sidebar.filter')} aria-expanded={filtering}
          onClick={() => (filtering ? closeFilter() : setFiltering(true))}>
          <FilterIcon />
        </button>
      </div>

      {filtering && (
        <div class="side-filter">
          <Icon name="search" size={13} />
          <input ref={input} class="field" value={query} placeholder={t('shell.sidebar.filterPlaceholder')} aria-label={t('shell.sidebar.filter')}
            onInput={(e) => setQuery(e.currentTarget.value)}
            onKeyDown={(e) => { if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); closeFilter(); } }} />
          <button type="button" class="icon-btn" title={t('shell.sidebar.closeFilter')} aria-label={t('shell.sidebar.closeFilter')} onClick={closeFilter}>
            <Icon name="close" size={13} />
          </button>
        </div>
      )}

      {mode === 'project' ? <ProjectTree words={words}>{hits}</ProjectTree> : <SessionList words={words}>{hits}</SessionList>}

      <SidebarFooter />
    </aside>
  );
}
