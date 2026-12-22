import { beforeEach, describe, expect, it } from 'vitest';
import { WARMUP_EVERY_MS, resetWarmups, warmChat } from './warmup';

describe('warmChat', () => {
  beforeEach(resetWarmups);

  it('asks once per combination within 60 s and again after', async () => {
    const sent: Record<string, unknown>[] = [];
    const send = async (body: Record<string, unknown>) => { sent.push(body); };
    const target = { workspaceId: 'w1', mcpServers: ['b', 'a'], model: 'sonnet' };

    expect(warmChat(target, 1000, send)).toBe(true);
    // Typing or focusing again, even with the servers in another order: nothing is sent.
    expect(warmChat({ ...target, mcpServers: ['a', 'b'] }, 1000 + WARMUP_EVERY_MS - 1, send)).toBe(false);
    // Another model is another combination.
    expect(warmChat({ ...target, model: 'opus' }, 2000, send)).toBe(true);
    expect(warmChat(target, 1000 + WARMUP_EVERY_MS, send)).toBe(true);

    expect(sent).toHaveLength(3);
    expect(sent[0]).toEqual({ workspaceId: 'w1', mcpServers: ['b', 'a'], model: 'sonnet' });
  });

  it('ignores a failed request', async () => {
    const send = () => Promise.reject(new Error('down'));
    expect(warmChat({ workspaceId: 'w2' }, 0, send)).toBe(true);
    await Promise.resolve();
  });
});
