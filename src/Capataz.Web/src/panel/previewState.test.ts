import { describe, expect, it } from 'vitest';
import { panelTabs } from '../panel';
import { boxOf, continuedKind, countBySeverity, findingsFor, groupArtifacts, kindBody, needsTestCommand, type Artifact } from './previewState';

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

  const check = (findings: object[]) => [{ stage: 's', passed: false, exitCode: 1, timedOut: false, elapsedMs: 1, outputTail: [],
    findings: findings.map((f) => ({ severity: 'warning', rule: 'r', message: 'm', ...f })) }];
  const critic = (findings: object[]) => ({ review: { approved: false, summary: '', provider: 'p', durationMs: 1,
    findings: findings.map((f) => ({ severity: 'blocking', file: 'contrast', message: 'm', ...f })) } });

  it('findings of the same time and scene are joined with their origin', () => {
    const found = findingsFor({ seconds: '1.4', scene: 'intro' }, check([{ timeSeconds: 1.5 }]),
      critic([{ timeSeconds: 1.4, scene: 'intro' }, { timeSeconds: 1.4, scene: 'outro' }]));
    expect(found.map((f) => [f.origin, f.label])).toEqual([['check', 'r'], ['critic', 'contrast']]);
    expect(countBySeverity(found)).toEqual({ blocking: 1, warning: 1, note: 0 });
  });

  it('a finding outside the time window is left out', () => {
    expect(findingsFor({ seconds: '1.4' }, check([{ timeSeconds: 1.6 }, {}]), critic([{ timeSeconds: 1.2 }]))).toEqual([]);
    expect(findingsFor(null, check([{ timeSeconds: 0 }]), null)).toEqual([]);
  });

  it('a box is a fraction of the composition size', () => {
    const f = { x: 192, y: 540, width: 960, height: 270 };
    expect(boxOf(f, { width: '1920', height: '1080' })).toEqual({ left: 0.1, top: 0.5, width: 0.5, height: 0.25 });
    expect(boxOf(f, {})).toBeNull();
    expect(boxOf({}, { width: '1920', height: '1080' })).toBeNull();
  });

  it('leaves the kind out of the request body when it is code', () => {
    expect(kindBody('code')).toEqual({});
    expect(kindBody(undefined)).toEqual({});
    expect(kindBody('motion')).toEqual({ kind: 'motion' });
  });

  it('asks for a test command only when a test is what verifies the delivery', () => {
    expect(needsTestCommand('code', undefined, undefined)).toBe(true);
    expect(needsTestCommand('general', undefined, undefined)).toBe(false);
    // Left as code, the request takes the kind of the one it continues, then the one of the folder.
    expect(needsTestCommand('code', 'general', undefined)).toBe(false);
    expect(needsTestCommand('code', 'code', 'general')).toBe(true);
    expect(needsTestCommand('code', undefined, 'general')).toBe(false);
  });

  it('continues the kind of the last job that is not a question', () => {
    const question = { question: true, kind: 'code' };
    expect(continuedKind([{ kind: 'general' }, question, question])).toBe('general');
    expect(continuedKind([{ kind: 'general' }, { kind: 'code' }])).toBe('code');
    // Only questions: the server takes them as code, whatever the folder asks for.
    expect(continuedKind([question])).toBe('code');
    expect(continuedKind([])).toBeUndefined();
    // Not loaded yet: not known.
    expect(continuedKind([{ kind: 'general' }, {}])).toBeUndefined();
  });
});
