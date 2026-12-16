import { describe, expect, it } from 'vitest';
import { newAcpWorker, newMcpServer } from './newEntries';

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
});
