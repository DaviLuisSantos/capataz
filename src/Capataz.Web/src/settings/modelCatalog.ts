// The model catalogs of `GET /api/models/{provider}`: types, client-side filter, URL and the texts of the picker.
import { lang, type Lang } from '../i18n';

export interface DiscoveredModel {
  provider: string;
  model: string;
  name?: string | null;
  contextTokens?: number | null;
  acceptsImages: boolean;
  inputPerMillion?: number | null;
  outputPerMillion?: number | null;
  isFree: boolean;
  supportsTools: boolean;
  supportsReasoning: boolean;
}

export interface ModelCatalogResponse {
  provider: string;
  fetchedAt: string | null;
  fromCache: boolean;
  stale: boolean;
  models: DiscoveredModel[];
}

export interface ModelFilters {
  free: boolean;
  tools: boolean;
  noReasoning: boolean;
}

/** The query matches part of the ID or of the name, ignoring case; the active toggles combine with AND. */
export function filterModels(models: DiscoveredModel[], query: string, filters: ModelFilters): DiscoveredModel[] {
  const q = query.trim().toLowerCase();
  return models.filter((m) => {
    if (q && !m.model.toLowerCase().includes(q) && !(m.name ?? '').toLowerCase().includes(q)) return false;
    if (filters.free && !m.isFree) return false;
    if (filters.tools && !m.supportsTools) return false;
    if (filters.noReasoning && m.supportsReasoning !== false) return false;
    return true;
  });
}

export function modelCatalogUrl(provider: string, refresh: boolean): string {
  return `/api/models/${encodeURIComponent(provider)}${refresh ? '?refresh=true' : ''}`;
}

/** The catalog that lists the models of a setting, or null when the setting holds no model ID of a provider with a catalog. */
export function catalogProviderOf(path: string): string | null {
  return /^(OpenRouter|Gemini|Ollama|OpenCode)\.\w*Models?$/i.exec(path)?.[1].toLowerCase() ?? null;
}

const sameId = (a: unknown, b: string) => String(a).toLowerCase() === b.toLowerCase();

/** Whether the setting already holds this model. Lists ignore case, like the control that edits them. */
export function isPicked(value: unknown, id: string): boolean {
  return Array.isArray(value) ? value.some((v) => sameId(v, id)) : value === id;
}

/** The setting's value after picking a model: the ID itself, or the list with the ID at the end (once). */
export function pickModel(value: unknown, id: string, list: boolean): unknown {
  if (!list) return id;
  const current: unknown[] = Array.isArray(value) ? value : [];
  return isPicked(current, id) ? current : [...current, id];
}

const pt = {
  open: 'Escolher do catálogo',
  close: 'Fechar catálogo',
  catalogOf: (label: string) => `Catálogo de modelos: ${label}`,
  search: 'Buscar por ID ou nome',
  filters: 'Filtros',
  free: 'Grátis',
  tools: 'Ferramentas',
  noReasoning: 'Sem raciocínio',
  refresh: 'Atualizar',
  loading: 'Carregando modelos…',
  error: (detail: string) => `Não foi possível carregar o catálogo: ${detail}`,
  manual: 'Você ainda pode digitar o ID do modelo no campo.',
  empty: 'O provedor não listou nenhum modelo.',
  noMatch: 'Nenhum modelo corresponde à busca e aos filtros.',
  stale: 'Esta lista pode estar desatualizada.',
  staleSince: (date: string) => `Esta lista pode estar desatualizada; foi obtida em ${date}.`,
};

const en: typeof pt = {
  open: 'Choose from catalog',
  close: 'Close catalog',
  catalogOf: (label) => `Model catalog: ${label}`,
  search: 'Search by ID or name',
  filters: 'Filters',
  free: 'Free',
  tools: 'Tools',
  noReasoning: 'No reasoning',
  refresh: 'Refresh',
  loading: 'Loading models…',
  error: (detail) => `Could not load the catalog: ${detail}`,
  manual: 'You can still type the model ID in the field.',
  empty: 'The provider listed no models.',
  noMatch: 'No model matches the search and the filters.',
  stale: 'This list may be out of date.',
  staleSince: (date) => `This list may be out of date; it was fetched on ${date}.`,
};

const TEXTS: Record<Lang, typeof pt> = { pt, en };

export const pickerText = TEXTS[lang];
