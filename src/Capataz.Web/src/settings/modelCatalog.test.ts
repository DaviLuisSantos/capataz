import { describe, it } from 'node:test';
import assert from 'node:assert';
import { filterModels, modelCatalogUrl, type DiscoveredModel } from './modelCatalog';

describe('modelCatalog', () => {
  const models: DiscoveredModel[] = [
    {
      provider: 'openrouter',
      model: 'anthropic/claude-3.5-sonnet',
      name: 'Claude 3.5 Sonnet',
      contextTokens: 200000,
      acceptsImages: true,
      inputPerMillion: 3,
      outputPerMillion: 15,
      isFree: false,
      supportsTools: true,
      supportsReasoning: false,
    },
    {
      provider: 'openrouter',
      model: 'google/gemini-2.0-flash-thinking-exp:free',
      name: 'Gemini 2.0 Flash Thinking Exp (Free)',
      contextTokens: 1048576,
      acceptsImages: true,
      inputPerMillion: 0,
      outputPerMillion: 0,
      isFree: true,
      supportsTools: true,
      supportsReasoning: true,
    },
    {
      provider: 'openrouter',
      model: 'deepseek/deepseek-chat',
      name: null,
      contextTokens: 64000,
      acceptsImages: false,
      inputPerMillion: 0.14,
      outputPerMillion: 0.28,
      isFree: false,
      supportsTools: true,
      supportsReasoning: false,
    },
  ];

  it('filters case-insensitively on ID and name (handling null name safely)', () => {
    const res = filterModels(models, 'SONNET', { free: false, tools: false, noReasoning: false });
    assert.strictEqual(res.length, 1);
    assert.strictEqual(res[0].model, 'anthropic/claude-3.5-sonnet');

    const resId = filterModels(models, 'deepseek-chat', { free: false, tools: false, noReasoning: false });
    assert.strictEqual(resId.length, 1);
    assert.strictEqual(resId[0].model, 'deepseek/deepseek-chat');
  });

  it('filters by Free, Tools and No reasoning combining with AND', () => {
    // Free only
    const freeRes = filterModels(models, '', { free: true, tools: false, noReasoning: false });
    assert.strictEqual(freeRes.length, 1);
    assert.strictEqual(freeRes[0].model, 'google/gemini-2.0-flash-thinking-exp:free');

    // Tools only (all have supportsTools: true in this set)
    const toolsRes = filterModels(models, '', { free: false, tools: true, noReasoning: false });
    assert.strictEqual(toolsRes.length, 3);

    // No reasoning (excludes thinking model which has supportsReasoning: true)
    const noReasonRes = filterModels(models, '', { free: false, tools: false, noReasoning: true });
    assert.strictEqual(noReasonRes.length, 2);
    assert.deepStrictEqual(noReasonRes.map(m => m.model), [
      'anthropic/claude-3.5-sonnet',
      'deepseek/deepseek-chat',
    ]);

    // Combined: tools && noReasoning
    const comb = filterModels(models, '', { free: false, tools: true, noReasoning: true });
    assert.strictEqual(comb.length, 2);
  });

  it('builds URL with refresh=true only on refresh', () => {
    assert.strictEqual(modelCatalogUrl('openrouter', false), '/api/models/openrouter');
    assert.strictEqual(modelCatalogUrl('gemini', true), '/api/models/gemini?refresh=true');
  });
});
