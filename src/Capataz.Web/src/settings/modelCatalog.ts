export interface DiscoveredModel {
  provider: string;
  model: string;
  name: string | null;
  contextTokens: number | null;
  acceptsImages: boolean;
  inputPerMillion: number | null;
  outputPerMillion: number | null;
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

export function filterModels(models: DiscoveredModel[], query: string, filters: ModelFilters): DiscoveredModel[] {
  const q = query.trim().toLowerCase();
  return models.filter((m) => {
    if (q) {
      const matchId = m.model.toLowerCase().includes(q);
      const matchName = m.name ? m.name.toLowerCase().includes(q) : false;
      if (!matchId && !matchName) return false;
    }
    if (filters.free && !m.isFree) return false;
    if (filters.tools && !m.supportsTools) return false;
    if (filters.noReasoning && m.supportsReasoning) return false;
    return true;
  });
}

export function modelCatalogUrl(provider: string, refresh: boolean): string {
  return `/api/models/${encodeURIComponent(provider)}${refresh ? '?refresh=true' : ''}`;
}
