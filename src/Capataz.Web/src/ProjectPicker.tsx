import { useEffect, useRef, useState } from 'preact/hooks';
import { ApiError, getJson } from './api';
import { baseName } from './fmt';
import { t } from './i18n';
import { serverLine } from './serverText';
import { acceptFolder, addFolder, folderAccepted, folders, picker, pickFolder, refreshProject } from './store';
import type { FolderEntry, FolderListing, ProjectInfo } from './types';
import { Icon } from './ui';

interface Item extends FolderEntry { group?: string; up?: boolean; adopt?: boolean }

/** Text that starts like a path browses folders; anything else searches the known repositories. */
const isPath = (q: string) => /^([a-z]:|[\\/~])/i.test(q);

/** Splits "D:\dev\cap" into the folder to list ("D:\dev\") and the name filter ("cap"). */
function splitPath(q: string): [string, string] {
  if (/^[a-z]:$/i.test(q)) return [q + '\\', ''];
  const cut = Math.max(q.lastIndexOf('\\'), q.lastIndexOf('/')) + 1;
  return [q.slice(0, cut), q.slice(cut)];
}

const withSeparator = (path: string) => (/[\\/]$/.test(path) ? path : path + (path.includes('\\') ? '\\' : '/'));
const same = (a: string, b: string) => a.replace(/[\\/]+$/, '').toLowerCase() === b.replace(/[\\/]+$/, '').toLowerCase();

export function ProjectPicker() {
  return picker.value ? <PickerModal onPick={picker.value.onPick} /> : null;
}

function PickerModal({ onPick }: { onPick: (path: string) => void }) {
  const [query, setQuery] = useState('');
  const [index, setIndex] = useState(0);
  const [repos, setRepos] = useState<FolderEntry[] | null>(null);
  const [listing, setListing] = useState<{ dir: string; data: FolderListing | null; error: string } | null>(null);
  const [error, setError] = useState('');
  /** A folder without git that was just chosen: it can still be used, unless the server says why not. */
  const [plain, setPlain] = useState<ProjectInfo | null>(null);
  /** What the server says about the folder being browsed, when it has no `.git` of its own. */
  const [browsed, setBrowsed] = useState<{ dir: string; info: ProjectInfo } | null>(null);
  const input = useRef<HTMLInputElement>(null);
  const list = useRef<HTMLDivElement>(null);
  const close = () => (picker.value = null);

  const browsing = isPath(query);
  // "~" alone stands for the top level (user folder and drives).
  const [dir, filter] = !browsing ? ['', ''] : query.startsWith('~') ? ['', query.slice(1)] : splitPath(query);

  useEffect(() => {
    const prev = document.activeElement as HTMLElement | null;
    input.current?.focus();
    const onKey = (e: KeyboardEvent) => {
      if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); close(); }
    };
    document.addEventListener('keydown', onKey, true);
    getJson<FolderEntry[]>('/ui/repos').then(setRepos).catch((e) => { setRepos([]); setError((e as Error).message); });
    return () => { document.removeEventListener('keydown', onKey, true); prev?.focus?.(); };
  }, []);

  useEffect(() => {
    if (!browsing) return;
    let stale = false;
    getJson<FolderListing>('/ui/browse?path=' + encodeURIComponent(dir))
      .then((data) => { if (!stale) setListing({ dir, data, error: '' }); })
      .catch((e) => { if (!stale) setListing({ dir, data: null, error: (e as Error).message }); });
    return () => { stale = true; };
  }, [browsing, dir]);

  const current = browsing && listing?.dir === dir ? listing : null;
  const repository = current?.data?.isRepo ? current.data.path ?? '' : '';
  useEffect(() => { if (repository) refreshProject(repository).catch(() => { /* keeps what was known */ }); }, [repository]);
  const unversioned = current?.data && !current.data.isRepo ? current.data.path ?? '' : '';

  useEffect(() => {
    if (!unversioned) return;
    let stale = false;
    refreshProject(unversioned)
      .then((info) => {
        if (stale) return;
        setBrowsed({ dir: unversioned, info });
        // The row of the action goes first: a selection the user already moved stays on its folder.
        if (!info.isRepo && !info.refusal) setIndex((i) => (i > 0 ? i + 1 : 0));
      })
      .catch(() => { /* no offer */ });
    return () => { stale = true; };
  }, [unversioned]);
  // A folder inside a repository has no `.git` either, but the server answers with the repository.
  const here = !filter && unversioned && browsed?.dir === unversioned && !browsed.info.isRepo ? browsed.info : null;
  const offered = plain ?? here;
  const words = query.toLowerCase().split(/\s+/).filter(Boolean);
  const matches = (e: FolderEntry) => words.every((w) => e.path.toLowerCase().includes(w));

  let items: Item[] = [];
  if (!browsing) {
    const recent = folders.value.recent.map((path) => ({ name: baseName(path), path, isRepo: true }));
    const found = (repos ?? []).filter((r) => !recent.some((x) => same(x.path, r.path)));
    items = [
      ...recent.filter(matches).map((e) => ({ ...e, group: t('shell.picker.recent') })),
      ...found.filter(matches).map((e) => ({ ...e, group: t('shell.picker.found') })),
    ];
  } else if (current?.data) {
    const { data } = current;
    const f = filter.toLowerCase();
    items = data.entries.filter((e) => e.name.toLowerCase().includes(f))
      .sort((a, b) => Number(b.name.toLowerCase().startsWith(f)) - Number(a.name.toLowerCase().startsWith(f)));
    if (!f && data.path && data.isRepo) items.unshift({ name: t('shell.picker.use', { name: baseName(data.path) }), path: data.path, isRepo: true });
    if (here && !here.refusal) items.unshift({ name: t('shell.shared.useAnyway'), path: here.path, isRepo: false, adopt: true });
    if (!f && data.parent != null) items.push({ name: '..', path: data.parent!, isRepo: false, up: true });
  }
  const cur = Math.min(index, Math.max(0, items.length - 1));

  useEffect(() => { list.current?.querySelector('.sel')?.scrollIntoView({ block: 'nearest' }); }, [cur, items.length]);

  const type = (q: string) => { setQuery(q); setIndex(0); setError(''); setPlain(null); };
  const enter = (item: Item) => { type(item.path ? withSeparator(item.path) : '~'); input.current?.focus(); };

  const use = (path: string) => {
    // Closed (Escape) while the server was answering: nothing was picked.
    if (picker.value?.onPick !== onPick) return;
    close();
    onPick(path);
  };
  const take = (info: ProjectInfo) => {
    if (info.isRepo || (!info.refusal && folderAccepted(info.path))) { use(info.path); return; }
    setError(info.refusal ? '' : t('shell.shared.notRepo'));
    setPlain(info);
  };

  const choose = async (path: string) => {
    setPlain(null);
    try {
      take(await addFolder(path));
    } catch (e) { setError((e as Error).message); }
  };

  /** A repository is chosen; any other folder is opened. The "Usar" row is the one for the folder itself. */
  const activate = (item: Item) => {
    if (item.adopt) acceptFolder(item.path);
    return item.adopt || (item.isRepo && !item.up) ? choose(item.path) : enter(item);
  };

  const native = async () => {
    setError('');
    setPlain(null);
    try {
      const info = await pickFolder();
      if (info) take(info);
    } catch (e) { setError(e instanceof ApiError ? e.message : (e as Error).message); }
  };

  const onKey = (e: KeyboardEvent) => {
    const item = items[cur];
    if (e.key === 'ArrowDown') { e.preventDefault(); if (items.length) setIndex((cur + 1) % items.length); }
    else if (e.key === 'ArrowUp') { e.preventDefault(); if (items.length) setIndex((cur + items.length - 1) % items.length); }
    else if (e.key === 'Tab' && !e.shiftKey && browsing && item) { e.preventDefault(); enter(item); }
    else if (e.key === 'Enter' && !e.isComposing) {
      e.preventDefault();
      if (item) activate(item);
      // A server that cannot list folders (remote access) still accepts a typed path.
      else if (browsing) choose(query);
    }
  };

  const loading = browsing ? !current : repos === null;
  const empty = loading ? t('shell.picker.searching')
    : browsing ? current?.error || t('shell.picker.noFolderNamed')
      : query ? t('shell.picker.notFound') : t('shell.picker.noRepos');

  return (
    <div class="modal-back" onMouseDown={(e) => { if (e.target === e.currentTarget) close(); }}>
      <div class="modal picker" role="dialog" aria-modal="true" aria-label={t('shell.picker.label')}>
        <input ref={input} class="field mono" value={query} spellcheck={false} autocomplete="off"
          placeholder={t('shell.picker.placeholder')} aria-label={t('shell.picker.placeholder')}
          role="combobox" aria-expanded="true" aria-controls="picker-list" aria-activedescendant={items.length ? `picker-${cur}` : undefined}
          onInput={(e) => type(e.currentTarget.value.replace(/^\s*"|"\s*$/g, ''))} onKeyDown={onKey} />
        <div class="picker-where">
          <span class="mono">{browsing ? current?.data?.path ?? dir : ''}</span>
          {!browsing && <button type="button" class="link-btn" onClick={() => enter({ name: '', path: '', isRepo: false })}>{t('shell.picker.browse')}</button>}
          {browsing && <button type="button" class="link-btn" onClick={() => { type(''); input.current?.focus(); }}>{t('shell.picker.back')}</button>}
        </div>
        <div class="picker-list" id="picker-list" role="listbox" aria-label={t('shell.picker.folders')} ref={list}>
          {items.length === 0 && <p class="picker-empty">{empty}</p>}
          {items.map((item, i) => (
            <div key={`${item.group ?? ''}:${item.name}:${item.path}`}>
              {item.group && item.group !== items[i - 1]?.group && <div class="picker-group">{item.group}</div>}
              <div id={`picker-${i}`} role="option" aria-selected={i === cur} class={`picker-item${i === cur ? ' sel' : ''}`}
                title={item.path} onMouseMove={() => setIndex(i)} onMouseDown={(e) => e.preventDefault()} onClick={() => activate(item)}>
                <Icon name="folder" size={14} />
                <span class="picker-name">{item.name}</span>
                <span class="picker-path">{browsing ? '' : item.path}</span>
                {item.isRepo && <span class="chip t-ok">git</span>}
              </div>
            </div>
          ))}
        </div>
        {error && <p class="field-err" role="alert">{error}</p>}
        {offered?.refusal && <p class="field-err" role="alert">{serverLine(offered.refusal)}</p>}
        {offered && !offered.refusal && (
          <div>
            {/* While browsing the folder, the action is the first row of the list. */}
            {plain && <button type="button" class="btn btn-sm" onClick={() => { acceptFolder(plain.path); choose(plain.path); }}>{t('shell.shared.useAnyway')}</button>}
            <p class="muted">{t('shell.shared.historyOutside')}</p>
          </div>
        )}
        <div class="picker-foot">
          <span>{browsing ? t('shell.picker.footBrowsing') : t('shell.picker.foot')}</span>
          <button type="button" class="btn btn-sm" onClick={native}>{t('shell.picker.systemDialog')}</button>
        </div>
      </div>
    </div>
  );
}
