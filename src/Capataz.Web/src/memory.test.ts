import { afterEach, describe, expect, it, vi } from 'vitest';
import { injectedMemories, loadMemories } from './memory';

afterEach(() => vi.unstubAllGlobals());

const item = (id: number, status: string) => ({ id, status, createdAt: '2026-12-20T12:00:00Z' });

describe('loadMemories', () => {
  it('asks nothing without a repository or a project', async () => {
    const fetch = vi.fn();
    vi.stubGlobal('fetch', fetch);
    expect(await loadMemories(null, undefined)).toEqual([]);
    expect(fetch).not.toHaveBeenCalled();
  });

  it('joins both scopes without repeating and puts candidates first', async () => {
    vi.stubGlobal('fetch', vi.fn(async (path: string) => new Response(JSON.stringify(
      path.includes('repoPath') ? [item(1, 'active'), item(2, 'candidate')] : [item(1, 'active')]))));
    expect((await loadMemories('D:/repo', 'w1')).map((m) => m.id)).toEqual([2, 1]);
  });
});

describe('injectedMemories', () => {
  it('lists what each prompt received', () => {
    const got = injectedMemories([
      { id: 1, type: 'memory.injected', at: '', subtaskId: null, payload: { target: 'repair', items: [{ id: 'm1', why: 'file' }] } },
    ]);
    expect(got).toEqual({ items: [{ id: 'm1', why: 'file', repair: true }], heldOut: false });
  });
});
