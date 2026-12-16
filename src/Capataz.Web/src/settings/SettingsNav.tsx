// Side menu of the settings screen: back, search, sections and the two cross-category filters.
import type { JSX } from 'preact';
import { useEffect, useRef } from 'preact/hooks';
import { Icon } from '../ui';
import { isModified } from './logic';
import { SETTINGS_CATEGORIES, metaFor } from './meta';
import { settingsCategory, settingsHash } from './route';
import { fieldAt, filterMode, items, pending, pendingCount, query } from './state';
import type { FilterMode, SettingsCategoryId } from './types';
import './SettingsNav.css';

type IconName = Parameters<typeof Icon>[0]['name'];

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
  const mode = filterMode.value;
  const browsing = query.value.trim() === '' && mode === 'all';
  const counts = pendingByCategory();
  // The same set the filter lists: modified fields plus pending ones, including entries that have no field yet.
  const modifiedCount = items.value.filter((i) => isModified(i.f) || i.f.path in pending.value).length
    + Object.keys(pending.value).filter((path) => !fieldAt(path)).length;

  // On narrow screens the sections scroll sideways; keep the current one in sight.
  useEffect(() => {
    list.current?.querySelector('[aria-current]')?.scrollIntoView?.({ block: 'nearest', inline: 'nearest' });
  }, [category, browsing]);

  const select = (e: MouseEvent, id: SettingsCategoryId) => {
    if (e.ctrlKey || e.metaKey || e.shiftKey || e.altKey) return;
    query.value = '';
    filterMode.value = 'all';
    // Also set here: the category can change without the hash (a validation error), and then no hashchange fires.
    settingsCategory.value = id;
  };

  const toggle = (next: FilterMode) => {
    query.value = '';
    filterMode.value = mode === next ? 'all' : next;
  };

  return (
    <aside class="set-nav">
      <div class="set-nav-top">
        <button type="button" class="set-nav-back" onClick={p.onBack}>← Voltar</button>
        <search class="set-nav-search">
          <Icon name="search" size={14} />
          <input type="search" placeholder="Buscar" aria-label="Buscar configuração"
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
        <nav ref={list} class="set-nav-list" aria-label="Seções das configurações">
          {SETTINGS_CATEGORIES.map((c) => {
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
                    <span class="set-nav-sr">{count === 1 ? '1 alteração pendente' : `${count} alterações pendentes`}</span>
                  </span>
                )}
              </a>
            );
          })}
        </nav>

        <div class="set-nav-filters" role="group" aria-label="Filtrar configurações">
          <button type="button" class="set-nav-item" aria-pressed={mode === 'modified'}
            onClick={() => toggle('modified')}>
            <Icon name="pencil" />
            <span class="set-nav-label">Alteradas ({modifiedCount})</span>
          </button>
          <button type="button" class="set-nav-item" aria-pressed={mode === 'pending'}
            onClick={() => toggle('pending')}>
            <Icon name="clock" />
            <span class="set-nav-label">Pendentes ({pendingCount.value})</span>
          </button>
        </div>
      </div>
    </aside>
  );
}
