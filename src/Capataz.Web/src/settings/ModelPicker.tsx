// Searchable list of a provider's models, shown under the control that edits a model ID.
// It only fills that control's value: typing an ID by hand never depends on the list.
import { useEffect, useId, useRef, useState } from 'preact/hooks';
import { getJson } from '../api';
import { locale } from '../i18n';
import { Icon } from '../ui';
import {
  filterModels, isPicked, modelCatalogUrl, pickModel, pickerText as text, type ModelCatalogResponse, type ModelFilters,
} from './modelCatalog';
import './ModelPicker.css';

const TOGGLES: readonly (keyof ModelFilters)[] = ['free', 'tools', 'noReasoning'];

function staleText(fetchedAt: string | null): string {
  const date = fetchedAt ? new Date(fetchedAt) : null;
  return date && !Number.isNaN(date.getTime()) ? text.staleSince(date.toLocaleString(locale())) : text.stale;
}

export function ModelPicker({ provider, label, value, list, onChange }: {
  provider: string;
  /** Label of the setting being edited. */
  label: string;
  value: unknown;
  /** The setting is an ordered list: a pick is added to it instead of replacing the value. */
  list: boolean;
  onChange: (v: unknown) => void;
}) {
  const [open, setOpen] = useState(false);
  const [loaded, setLoaded] = useState<{ provider: string; data: ModelCatalogResponse } | null>(null);
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [query, setQuery] = useState('');
  const [filters, setFilters] = useState<ModelFilters>({ free: false, tools: false, noReasoning: false });
  const request = useRef(0);
  const trigger = useRef<HTMLButtonElement>(null);
  const search = useRef<HTMLInputElement>(null);
  const results = useRef<HTMLUListElement>(null);
  const id = useId();

  const data = loaded?.provider === provider ? loaded.data : null;

  // Only the newest request may change the state; a failed refresh keeps the list that was there.
  const load = async (refresh: boolean) => {
    const mine = ++request.current;
    setLoading(true);
    setError(null);
    try {
      const answer = await getJson<ModelCatalogResponse>(modelCatalogUrl(provider, refresh));
      if (mine !== request.current) return;
      setLoaded({ provider, data: { ...answer, models: answer.models ?? [] } });
    } catch (e) {
      if (mine !== request.current) return;
      setError(e instanceof Error ? e.message : String(e));
    }
    setLoading(false);
  };

  // Leaving a provider (or the page) discards the answer still on its way.
  useEffect(() => () => {
    request.current++;
    setLoading(false);
    setError(null);
  }, [provider]);

  useEffect(() => {
    if (open && !data) void load(false);
  }, [open, provider]);

  useEffect(() => {
    if (open) search.current?.focus();
  }, [open]);

  const close = () => {
    setOpen(false);
    trigger.current?.focus();
  };

  const pick = (model: string) => {
    if (!isPicked(value, model)) onChange(pickModel(value, model, list));
    if (!list) close();
  };

  const onKeyDown = (e: KeyboardEvent) => {
    if (e.isComposing) return;
    if (e.key === 'Escape') {
      e.preventDefault();
      e.stopPropagation();
      close();
      return;
    }
    if (e.key !== 'ArrowDown' && e.key !== 'ArrowUp') return;
    const options = Array.from(results.current?.querySelectorAll<HTMLElement>('button') ?? []);
    const at = options.indexOf(document.activeElement as HTMLElement);
    if (at < 0 && (e.key === 'ArrowUp' || document.activeElement !== search.current)) return;
    e.preventDefault();
    if (at === 0 && e.key === 'ArrowUp') search.current?.focus();
    else options[at + (e.key === 'ArrowDown' ? 1 : -1)]?.focus();
  };

  const shown = data ? filterModels(data.models, query, filters) : [];
  const status = loading ? text.loading
    : !data ? ''
      : data.models.length === 0 ? `${text.empty} ${text.manual}`
        : shown.length === 0 ? text.noMatch : '';

  return (
    <div class="set-mpick">
      <button ref={trigger} type="button" class="btn btn-sm set-mpick-open" aria-expanded={open}
        aria-controls={open ? id : undefined} aria-label={`${open ? text.close : text.open}: ${label}`}
        onClick={() => setOpen(!open)}>
        <Icon name={open ? 'chevronDown' : 'search'} size={13} /> {open ? text.close : text.open}
      </button>
      {open && (
        <div id={id} class="set-mpick-panel" role="group" aria-label={text.catalogOf(label)} onKeyDown={onKeyDown}>
          <div class="set-mpick-bar">
            <input ref={search} class="field" type="search" aria-label={text.search} placeholder={text.search}
              spellcheck={false} autocorrect="off" autocapitalize="none" value={query}
              onInput={(e) => setQuery(e.currentTarget.value)} />
            <button type="button" class="btn btn-sm" onClick={() => void load(true)}>{text.refresh}</button>
          </div>
          <div class="set-mpick-filters" role="group" aria-label={text.filters}>
            {TOGGLES.map((k) => (
              <button key={k} type="button" class="btn btn-sm" aria-pressed={filters[k]}
                onClick={() => setFilters({ ...filters, [k]: !filters[k] })}>{text[k]}</button>
            ))}
          </div>
          {error && <p class="field-err" role="alert">{text.error(error)} {text.manual}</p>}
          {data?.stale && <p class="set-mpick-stale">{staleText(data.fetchedAt)}</p>}
          <p class="set-mpick-status" role="status">{status}</p>
          {shown.length > 0 && (
            <ul ref={results} class="set-mpick-list" aria-label={text.catalogOf(label)}>
              {shown.map((m, i) => {
                const picked = isPicked(value, m.model);
                return (
                  <li key={m.model}>
                    {/* One tab stop for the whole list; the arrows move inside it. */}
                    <button type="button" class="set-mpick-item" aria-pressed={picked} tabIndex={i === 0 ? 0 : -1}
                      onClick={() => pick(m.model)}>
                      <span class="set-mpick-text">
                        <span class="mono">{m.model}</span>
                        {m.name && m.name !== m.model && <span class="set-mpick-name">{m.name}</span>}
                      </span>
                      {picked && <Icon name="check" size={13} />}
                    </button>
                  </li>
                );
              })}
            </ul>
          )}
        </div>
      )}
    </div>
  );
}
