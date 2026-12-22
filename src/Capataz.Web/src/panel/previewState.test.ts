import { describe, expect, it } from 'vitest';
import { panelTabs } from '../panel';
import { groupArtifacts, kindBody, type Artifact } from './previewState';

const art = (name: string, role: string, version = 1, seconds?: string): Artifact => ({
  id: `${name}-${version}`, name, role, mime: 'image/png', size: 1, version, meta: seconds ? { seconds } : null,
});

describe('preview', () => {
  it('shows the tab only when there is an artifact', () => {
    const none = { hasDiff: false, hasJob: false, hasWorkspace: false, subtasks: 0, hasDoc: false };
    expect(panelTabs({ ...none, hasArtifacts: false })).toEqual([]);
    expect(panelTabs({ ...none, hasArtifacts: true })).toEqual(['preview']);
  });

  it('splits by role, newest version first, previews by time', () => {
    const g = groupArtifacts([
      art('out.mp4', 'final'), art('b.png', 'preview', 1, '10'), art('a.png', 'preview', 1, '2'),
      art('out.mp4', 'final', 2), art('log.txt', 'intermediate'),
    ]);
    expect(g.finals.map((x) => [x.name, x.versions.map((v) => v.version)])).toEqual([['out.mp4', [2, 1]]]);
    expect(g.previews.map((x) => x.name)).toEqual(['a.png', 'b.png']);
    expect(g.intermediates.map((x) => x.name)).toEqual(['log.txt']);
  });

  it('leaves the kind out of the request body when it is code', () => {
    expect(kindBody('code')).toEqual({});
    expect(kindBody(undefined)).toEqual({});
    expect(kindBody('motion')).toEqual({ kind: 'motion' });
  });
});
