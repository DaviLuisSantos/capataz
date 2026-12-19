// Side menu of the settings screen: back, search, sections and the two cross-category filters.
import type { JSX } from 'preact';
import { useEffect, useRef } from 'preact/hooks';
import { t, tn } from '../i18n';
import { SegmentedControl } from '../SettingsControls';
import { Icon } from '../ui';
import { isModified } from './logic';
import { SETTINGS_CATEGORIES, metaFor } from './meta';
import { basicHash, basicPage, settingsCategory, settingsHash, settingsMode, switchMode } from './route';
import { fieldAt, filterMode, items, pending, pendingCount, query, view } from './state';
import type { BasicPageId, FilterMode, SettingsCategoryId, SettingsMode } from './types';
import './SettingsNav.css';

type IconName = Parameters<typeof Icon>[0]['name'];

const BASIC_ITEMS: { id: BasicPageId; title: string; icon: IconName }[] = [
  { id: 'equipe', title: t('settings.common.team'), icon: 'board' },
  { id: 'provedores', title: t('settings.common.providers'), icon: 'box' },
  { id: 'geral', title: t('settings.common.general'), icon: 'gear' },
];
const MODE_LABELS: Record<SettingsMode, string> = { basic: t('settings.nav.basic'), advanced: t('settings.nav.advanced') };

function pendingByCategory(): Partial<Record<SettingsCategoryId, number>> {
  const out: Partial<Record<SettingsCategoryId, number>> = {};
  for (const path of Object.keys(pending.value)) {
    // A new entry of a map or catalog has no field yet; its category comes from the path alone.
    const { category } = metaFor(fieldAt(path) ?? { path, type: 'string', origin: 'machine' });
    out[category] = (out[category] ?? 0) + 1;
  }
  return out;
}

export function SettingsNav(p: { onBack: () => void }): JSX.Element {
  const list = useRef<HTMLElement>(null);
  const category = settingsCategory.value;
  const appMode = settingsMode.value;
  const basic = appMode === 'basic';
  const page = basicPage.value;
  const mode = filterMode.value;
  const browsing = query.value.trim() === '' && mode === 'all';
  const counts = pendingByCategory();
  // The same set the filter lists: modified fields plus pending ones, including entries that have no field yet.
  const modifiedCount = items.value.filter((i) => isModified(i.f) || i.f.path in pending.value).length
    + Object.keys(pending.value).filter((path) => !fieldAt(path)).length;

  // On narrow screens the sections scroll sideways; keep the current one in sight.
  useEffect(() => {
    list.current?.querySelector('[aria-current]')?.scrollIntoView?.({ block: 'nearest', inline: 'nearest' });
  }, [category, page, appMode, browsing]);

  const select = (e: MouseEvent, id: SettingsCategoryId) => {
    if (e.ctrlKey || e.metaKey || e.shiftKey || e.altKey) return;
    query.value = '';
    filterMode.value = 'all';
    // Also set here: the category can change without the hash (a validation error), and then no hashchange fires.
    settingsCategory.value = id;
  };

  const selectBasic = (e: MouseEvent, id: BasicPageId) => {
    if (e.ctrlKey || e.metaKey || e.shiftKey || e.altKey) return;
    query.value = '';
    filterMode.value = 'all';
    basicPage.value = id;
  };

  const changeMode = (v: unknown) => {
    if (v !== 'basic' && v !== 'advanced') return;
    query.value = '';
    filterMode.value = 'all';
    switchMode(v);
  };

  const toggle = (next: FilterMode) => {
    query.value = '';
    filterMode.value = mode === next ? 'all' : next;
  };

  return (
    <aside class="set-nav">
      <div class="set-nav-top">
        <button type="button" class="set-nav-back" onClick={p.onBack}>← {t('settings.nav.back')}</button>
        <div class="set-nav-mode">
          <SegmentedControl id="settings-mode" label={t('settings.nav.mode')} choices={['basic', 'advanced']}
            choiceLabels={MODE_LABELS} value={appMode} disabled={false} onChange={changeMode} />
        </div>
        <search class="set-nav-search">
          <Icon name="search" size={14} />
          <input type="search" placeholder={t('settings.nav.search')} aria-label={t('settings.nav.searchLabel')}
            value={query.value}
            onInput={(e) => { query.value = e.currentTarget.value; }}
            onKeyDown={(e) => {
              if (e.key !== 'Escape' || e.isComposing || query.value === '') return;
              e.preventDefault();
              e.stopPropagation();
              query.value = '';
            }} />
        </search>
      </div>

      <div class="set-nav-scroll">
        <nav ref={list} class="set-nav-list" aria-label={t('settings.nav.sections')}>
          {basic && BASIC_ITEMS.map((b) => (
            <a key={b.id} class="set-nav-item" href={basicHash(b.id)}
              aria-current={page === b.id ? 'page' : undefined}
              onClick={(e) => selectBasic(e, b.id)}>
              <Icon name={b.icon} />
              <span class="set-nav-label">{b.title}</span>
            </a>
          ))}
          {!basic && SETTINGS_CATEGORIES.map((c) => {
            const count = counts[c.id] ?? 0;
            return (
              <a key={c.id} class="set-nav-item" href={settingsHash(c.id)}
                aria-current={browsing && category === c.id ? 'page' : undefined}
                onClick={(e) => select(e, c.id)}>
                <Icon name={c.icon as IconName} />
                <span class="set-nav-label">{c.title}</span>
                {count > 0 && (
                  <span class="set-nav-count">
                    <span aria-hidden="true">{count}</span>
                    <span class="set-nav-sr">{tn('settings.common.pendingChanges', count)}</span>
                  </span>
                )}
              </a>
            );
          })}
        </nav>

        {!basic && <div class="set-nav-filters" role="group" aria-label={t('settings.nav.filters')}>
          <button type="button" class="set-nav-item" aria-pressed={mode === 'modified'}
            onClick={() => toggle('modified')}>
            <Icon name="pencil" />
            <span class="set-nav-label">{t('settings.nav.modified')}{view.value ? ` (${modifiedCount})` : ''}</span>
          </button>
          <button type="button" class="set-nav-item" aria-pressed={mode === 'pending'}
            onClick={() => toggle('pending')}>
            <Icon name="clock" />
            <span class="set-nav-label">{t('settings.nav.pending')}{view.value ? ` (${pendingCount.value})` : ''}</span>
          </button>
        </div>}
      </div>
    </aside>
  );
}
