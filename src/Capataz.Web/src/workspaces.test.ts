// Vitest unit tests for workspace helpers
import { describe, expect, it, vi, beforeEach, afterEach } from 'vitest';
import { attachmentView, filterWorkspacesAndSessions, isPaused, uploadWorkspaceFile, threadDisplayTitle, threadMetaMap } from './workspaces';
import { buildQuickComposerArgs } from './WorkspaceHub';
import type { WorkspaceSummary, Workspace, Thread, ThreadMetadata, JobSummary } from './types';

// Mock markdown to avoid DOMPurify dependency
vi.mock('./markdown', () => ({
  markdownHtml: (text: string) => text,
  enhanceMarkdown: vi.fn(),
}));

// Helper to create a minimal WorkspaceSummary
const mkWorkspace = (id: string, name: string, description?: string): WorkspaceSummary => ({
  workspace: { id, name, description, archivedAt: null, memoryMode: 'inherit', defaultMode: 'code' } as Workspace,
  activeThreads: 0,
  contextItemCount: 0,
});

// Helper to create a minimal JobSummary
const mkJob = (id: string, prompt: string, _workspaceId?: string, chat = false): JobSummary => ({
  id,
  status: 'completed',
  repoPath: '',
  prompt,
  estimatedCostUsd: 0,
  durationMs: 0,
  createdAt: new Date().toISOString(),
  isTerminal: true,
  chat,
});

// Helper to create a minimal Thread
const mkThread = (rootId: string, jobs: JobSummary[], chat = false): Thread => {
  const last = jobs[0] ? { ...jobs[0], chat } : mkJob('', '', undefined, chat);
  return {
    rootId,
    jobs,
    last,
  };
};

// Helper to create ThreadMetadata
const mkMeta = (rootId: string, overrides: Partial<ThreadMetadata> = {}): ThreadMetadata => ({
  rootJobId: rootId,
  workspaceId: null,
  title: null,
  pinned: false,
  archived: false,
  movedFromWorkspaceId: null,
  summaryCheckpoint: null,
  createdAt: new Date().toISOString(),
  updatedAt: new Date().toISOString(),
  ...overrides,
});

describe('filterWorkspacesAndSessions', () => {
  const ws1 = mkWorkspace('ws-1', 'Projeto Alpha', 'Descrição do alpha');
  const ws2 = mkWorkspace('ws-2', 'Projeto Beta', 'Descrição do beta');
  const ws3 = mkWorkspace('ws-3', 'Projeto Gamma', 'Outra descrição');

  const threads: Thread[] = [
    mkThread('t-1', [mkJob('j-1', 'implementar login', 'ws-1')]),
    mkThread('t-2', [mkJob('j-2', 'corrigir bug no beta', 'ws-2')]),
    mkThread('t-3', [mkJob('j-3', 'refatorar api', 'ws-3')]),
  ];

  const metaMap: Record<string, ThreadMetadata> = {
    't-1': mkMeta('t-1', { workspaceId: 'ws-1', title: 'Sessão de login' }),
    't-2': mkMeta('t-2', { workspaceId: 'ws-2' }),
    't-3': mkMeta('t-3', { workspaceId: 'ws-3', title: 'Refatoração completa' }),
  };

  it('returns all workspaces when no filter words', () => {
    const result = filterWorkspacesAndSessions([ws1, ws2, ws3], threads, metaMap, []);
    expect(result).toHaveLength(3);
  });

  it('matches workspace by name', () => {
    const result = filterWorkspacesAndSessions([ws1, ws2, ws3], threads, metaMap, ['alpha']);
    expect(result).toHaveLength(1);
    expect(result[0].workspace.id).toBe('ws-1');
  });

  it('matches workspace by description', () => {
    const result = filterWorkspacesAndSessions([ws1, ws2, ws3], threads, metaMap, ['beta']);
    expect(result).toHaveLength(1);
    expect(result[0].workspace.id).toBe('ws-2');
  });

  it('matches session by threadDisplayTitle (meta.title)', () => {
    const result = filterWorkspacesAndSessions([ws1, ws2, ws3], threads, metaMap, ['login']);
    expect(result).toHaveLength(1);
    expect(result[0].workspace.id).toBe('ws-1');
  });

  it('matches session by job prompt', () => {
    const result = filterWorkspacesAndSessions([ws1, ws2, ws3], threads, metaMap, ['refatorar']);
    expect(result).toHaveLength(1);
    expect(result[0].workspace.id).toBe('ws-3');
  });

  it('hides workspaces with no matching sessions or name/description', () => {
    const result = filterWorkspacesAndSessions([ws1, ws2, ws3], threads, metaMap, ['inexistente']);
    expect(result).toHaveLength(0);
  });

  it('matches multiple words (OR logic)', () => {
    const result = filterWorkspacesAndSessions([ws1, ws2, ws3], threads, metaMap, ['alpha', 'gamma']);
    expect(result).toHaveLength(2);
    expect(result.map(w => w.workspace.id).sort()).toEqual(['ws-1', 'ws-3']);
  });

  it('case-insensitive matching', () => {
    const result = filterWorkspacesAndSessions([ws1, ws2, ws3], threads, metaMap, ['ALPHA', 'BUG']);
    expect(result).toHaveLength(2);
    expect(result.map(w => w.workspace.id).sort()).toEqual(['ws-1', 'ws-2']);
  });

  it('filters by workspaceId in metadata - thread belongs to different workspace', () => {
    // ws-4 has a session but the session's metadata says it belongs to ws-1
    const ws4 = mkWorkspace('ws-4', 'Projeto Delta', 'Descrição delta');
    const t4 = mkThread('t-4', [mkJob('j-4', 'tarefa qualquer', 'ws-4')]);
    const meta4 = mkMeta('t-4', { workspaceId: 'ws-1' }); // thread belongs to ws-1 despite ws-4 existing
    const result = filterWorkspacesAndSessions([ws1, ws4], [t4], { 't-4': meta4 }, ['xyz']);
    // ws-4 name/desc don't match 'xyz', and its session has meta.workspaceId='ws-1' != 'ws-4', so it should be hidden
    expect(result).toHaveLength(0);
  });
});

describe('threadDisplayTitle (via threadMetaMap signal)', () => {
  const originalMetaMap = threadMetaMap.value;

  beforeEach(() => {
    threadMetaMap.value = {};
  });

  afterEach(() => {
    threadMetaMap.value = originalMetaMap;
  });

  it('returns meta.title when present', () => {
    const thread = mkThread('t-1', [mkJob('j-1', 'prompt original')]);
    threadMetaMap.value = { 't-1': mkMeta('t-1', { title: 'Título personalizado' }) };
    expect(threadDisplayTitle(thread)).toBe('Título personalizado');
  });

  it('falls back to first job prompt when no meta.title', () => {
    const thread = mkThread('t-2', [mkJob('j-2', 'implementar feature X')]);
    threadMetaMap.value = { 't-2': mkMeta('t-2') };
    expect(threadDisplayTitle(thread)).toBe('implementar feature X');
  });

  it('returns "(sem título)" when no meta.title and no jobs', () => {
    const thread = mkThread('t-3', []);
    threadMetaMap.value = { 't-3': mkMeta('t-3') };
    expect(threadDisplayTitle(thread)).toBe('(sem título)');
  });

  it('returns empty string when jobs exist but first job has no prompt', () => {
    const thread = mkThread('t-4', [{ ...mkJob('j-4', ''), prompt: '' }]);
    threadMetaMap.value = { 't-4': mkMeta('t-4') };
    // Note: the function uses ?? which only falls back on null/undefined, not empty string
    expect(threadDisplayTitle(thread)).toBe('');
  });

  it('uses first job even when multiple jobs exist', () => {
    const thread = mkThread('t-5', [
      mkJob('j-5a', 'primeiro prompt'),
      mkJob('j-5b', 'segundo prompt'),
    ]);
    threadMetaMap.value = { 't-5': mkMeta('t-5') };
    expect(threadDisplayTitle(thread)).toBe('primeiro prompt');
  });
});

describe('buildQuickComposerArgs', () => {
  it('opens a chat when the project has no folder', () => {
    expect(buildQuickComposerArgs('change', 'dsh', false, true)).toEqual({ defaultMode: 'chat', mode: 'auto', planOverride: 'auto' });
  });

  it('opens an empty "talk" draft as a chat', () => {
    expect(buildQuickComposerArgs('talk', 'auto', true, false).defaultMode).toBe('chat');
  });

  it.each([
    ['auto', 'auto', 'auto'],
    ['talk', 'read', 'auto'],
    ['change', 'change', 'auto'],
    ['plan-only', 'auto', 'plan-only'],
    ['plan', 'auto', 'plan'],
    ['direct', 'auto', 'direct'],
  ] as const)('maps %s with a folder', (turn, mode, planOverride) => {
    expect(buildQuickComposerArgs(turn, 'auto', true, true)).toEqual({ defaultMode: 'code', mode, planOverride });
  });

  it('includes workerOverride when not auto', () => {
    expect(buildQuickComposerArgs('auto', 'codex', true, true).workerOverride).toBe('codex');
  });
});

describe('isPaused', () => {
  it('stops counting a pause whose time came', () => {
    const now = Date.parse('2027-01-10T12:00:00Z');
    const ws = (pause: Workspace['pause']) => ({ pause }) as Workspace;
    const at = '2027-01-01T00:00:00Z';
    expect(isPaused(ws(null), now)).toBe(false);
    expect(isPaused(ws({ at }), now)).toBe(true);
    expect(isPaused(ws({ at, until: '2027-01-11T00:00:00Z' }), now)).toBe(true);
    expect(isPaused(ws({ at, until: '2027-01-10T12:00:00Z' }), now)).toBe(false);
  });
});

describe('project attachments', () => {
  afterEach(() => vi.unstubAllGlobals());

  it('sends the bytes of a file as multipart and a text as JSON', async () => {
    const calls: RequestInit[] = [];
    vi.stubGlobal('fetch', vi.fn(async (_path: string, init: RequestInit) => {
      calls.push(init);
      return new Response('null', { status: 201 });
    }));

    await uploadWorkspaceFile('w', 'logo.png', new Blob([new Uint8Array([137, 80])]));
    await uploadWorkspaceFile('w', 'nota.md', 'oi');

    expect((calls[0].body as FormData).get('file')).toBeInstanceOf(Blob);
    expect(JSON.parse(calls[1].body as string)).toEqual({ fileName: 'nota.md', content: 'oi' });
  });

  it('shows a picture, links another binary and reads the rest as text', () => {
    expect(['1_a.PNG', '1_a.pdf', '1_a.svg', '1_a.md'].map(attachmentView)).toEqual(['image', 'download', 'text', 'text']);
  });
});
