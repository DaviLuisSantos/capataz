import { describe, expect, it } from 'vitest';
import {
  catalogProviderOf, filterModels, isPicked, modelCatalogUrl, pickModel, type DiscoveredModel, type ModelFilters,
} from './modelCatalog';

const model = (id: string, over: Partial<DiscoveredModel> = {}): DiscoveredModel => ({
  provider: 'openrouter', model: id, name: null, acceptsImages: false,
  isFree: false, supportsTools: false, supportsReasoning: false, ...over,
});

const models: DiscoveredModel[] = [
  model('anthropic/claude-3.5-sonnet', { name: 'Claude 3.5 Sonnet', supportsTools: true }),
  model('google/gemini-thinking:free', { name: 'Gemini Flash (Experimental)', isFree: true, supportsTools: true, supportsReasoning: true }),
  model('deepseek/deepseek-chat', { supportsTools: true }),
  model('google/gemma:free', { name: undefined, isFree: true }),
  model('meta/llama:free', { name: 'Llama', isFree: true, supportsTools: true }),
];

const ids = (query: string, filters: Partial<ModelFilters> = {}) =>
  filterModels(models, query, { free: false, tools: false, noReasoning: false, ...filters }).map((m) => m.model);

describe('filterModels', () => {
  it('keeps everything without a query or toggles', () => {
    expect(ids('  ')).toEqual(models.map((m) => m.model));
  });

  it('searches ID and name ignoring case, with or without a name', () => {
    expect(ids('DeepSeek-CHAT')).toEqual(['deepseek/deepseek-chat']);
    expect(ids('GEMMA')).toEqual(['google/gemma:free']);
    expect(ids('experimental')).toEqual(['google/gemini-thinking:free']);
    expect(ids('SONNET')).toEqual(['anthropic/claude-3.5-sonnet']);
    expect(ids('null')).toEqual([]);
  });

  it('applies each toggle on its own', () => {
    expect(ids('', { free: true })).toEqual(['google/gemini-thinking:free', 'google/gemma:free', 'meta/llama:free']);
    expect(ids('', { tools: true })).toEqual([
      'anthropic/claude-3.5-sonnet', 'google/gemini-thinking:free', 'deepseek/deepseek-chat', 'meta/llama:free',
    ]);
    expect(ids('', { noReasoning: true })).toEqual([
      'anthropic/claude-3.5-sonnet', 'deepseek/deepseek-chat', 'google/gemma:free', 'meta/llama:free',
    ]);
  });

  it('combines the toggles and the query with AND', () => {
    expect(ids('', { tools: true, noReasoning: true })).toEqual([
      'anthropic/claude-3.5-sonnet', 'deepseek/deepseek-chat', 'meta/llama:free',
    ]);
    expect(ids('', { free: true, tools: true, noReasoning: true })).toEqual(['meta/llama:free']);
    expect(ids('google', { free: true, tools: true })).toEqual(['google/gemini-thinking:free']);
  });
});

describe('modelCatalogUrl', () => {
  it('carries refresh=true only on refresh', () => {
    expect(modelCatalogUrl('openrouter', false)).toBe('/api/models/openrouter');
    expect(modelCatalogUrl('gemini', true)).toBe('/api/models/gemini?refresh=true');
  });
});

describe('catalogProviderOf', () => {
  it('finds the settings that hold model IDs of a provider with a catalog', () => {
    expect(catalogProviderOf('OpenRouter.Models')).toBe('openrouter');
    expect(catalogProviderOf('Gemini.RouterModel')).toBe('gemini');
    expect(catalogProviderOf('Ollama.Model')).toBe('ollama');
    expect(catalogProviderOf('OpenCode.Models')).toBe('opencode');
  });

  it('leaves the other settings and providers out', () => {
    for (const path of ['Gemini.ModelRotation', 'Gemini.BaseUrl', 'Router.Model', 'Anthropic.Model', 'OpenAiCompatible.groq.Models']) {
      expect(catalogProviderOf(path)).toBeNull();
    }
  });
});

describe('pickModel', () => {
  it('replaces a single value', () => {
    expect(pickModel('a', 'b', false)).toBe('b');
    expect(pickModel(null, 'b', false)).toBe('b');
  });

  it('adds to the end of a list, once', () => {
    expect(pickModel(['a'], 'b', true)).toEqual(['a', 'b']);
    expect(pickModel(null, 'b', true)).toEqual(['b']);
    expect(pickModel(['A', 'b'], 'a', true)).toEqual(['A', 'b']);
  });

  it('tells what is already picked', () => {
    expect(isPicked(['A'], 'a')).toBe(true);
    expect(isPicked('a', 'a')).toBe(true);
    expect(isPicked(null, 'a')).toBe(false);
  });
});
