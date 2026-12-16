import { beforeEach, describe, expect, it } from 'vitest';
import { closePanel, movePanel, openPanel, panels, panelTabs } from './panel';

const none = { hasDiff: false, hasJob: false, hasWorkspace: false, subtasks: 0, hasDoc: false };

describe('panels', () => {
  beforeEach(() => { panels.value = {}; });

  it('keeps one state per pane and replaces it on open', () => {
    openPanel('a', { tab: 'decisions' });
    openPanel('b', { tab: 'context' });
    openPanel('a', { tab: 'diff', jobId: 'j1', file: 'x.cs' });
    expect(panels.value).toEqual({ a: { tab: 'diff', jobId: 'j1', file: 'x.cs' }, b: { tab: 'context' } });
  });

  it('closes only the given pane', () => {
    openPanel('a', { tab: 'decisions' });
    openPanel('b', { tab: 'context' });
    closePanel('a');
    closePanel('missing');
    expect(panels.value).toEqual({ b: { tab: 'context' } });
  });

  it('holds six panes at once', () => {
    for (const k of ['1', '2', '3', '4', '5', '6']) openPanel(k, { tab: 'activity' });
    expect(Object.keys(panels.value)).toHaveLength(6);
  });

  it('moves the panel when a draft becomes a session', () => {
    openPanel('draft:1', { tab: 'context' });
    movePanel('draft:1', 'job-1');
    expect(panels.value).toEqual({ 'job-1': { tab: 'context' } });
  });

  it('leaves the target alone when there is nothing to move', () => {
    openPanel('job-1', { tab: 'decisions' });
    movePanel('draft:1', 'job-1');
    movePanel('job-1', 'job-1');
    expect(panels.value).toEqual({ 'job-1': { tab: 'decisions' } });
  });
});

describe('panelTabs', () => {
  it('shows nothing without content', () => {
    expect(panelTabs(none)).toEqual([]);
  });

  it('shows only the context for a draft in a project', () => {
    expect(panelTabs({ ...none, hasWorkspace: true })).toEqual(['context']);
  });

  it('keeps a fixed order', () => {
    expect(panelTabs({ hasDiff: true, hasJob: true, hasWorkspace: true, subtasks: 3, hasDoc: true }))
      .toEqual(['diff', 'activity', 'decisions', 'context', 'team', 'doc']);
  });

  it('shows the team only with more than one subtask', () => {
    expect(panelTabs({ ...none, hasJob: true, subtasks: 1 })).toEqual(['activity', 'decisions']);
    expect(panelTabs({ ...none, hasJob: true, subtasks: 2 })).toContain('team');
  });
});
