import { describe, expect, it } from 'vitest';
import { newAcpWorker, newMcpServer, newUsageMeter, newUsageMeterName } from './newEntries';

// The editors read a pending entry by the exact property name (`prop in obj`), in the casing of the schema.
describe('entries created by the structured editors', () => {
  it('creates an MCP server with the keys the editor reads', () => {
    expect(newMcpServer()).toEqual({ Type: 'http', Url: 'https://' });
  });

  it('creates an ACP worker with the keys the editor reads', () => {
    expect(newAcpWorker('goose')).toEqual({
      Enabled: true, Executable: 'goose', Arguments: [], Pooled: false, CostRank: 20,
    });
  });

  it('creates a usage meter with the keys the editor reads, and no key value', () => {
    expect(newUsageMeter()).toEqual({ Enabled: true, Source: 'http', Url: 'https://' });
  });

  it('cleans the name of a new usage meter', () => {
    expect(newUsageMeterName('  Créditos da API_2 ', [])).toBe('creditos-da-api-2');
    expect(newUsageMeterName('groq', [])).toBe('groq');
  });

  it('refuses a usage meter name that is empty after cleaning', () => {
    expect(newUsageMeterName('', [])).toBeNull();
    expect(newUsageMeterName(' _.- ', [])).toBeNull();
  });

  it('refuses a usage meter name that already exists', () => {
    expect(newUsageMeterName('Groq', ['groq'])).toBeNull();
    expect(newUsageMeterName('groq', ['GROQ'])).toBeNull();
  });
});
