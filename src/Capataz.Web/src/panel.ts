import { signal, type Signal } from '@preact/signals';
import { moveDoc } from './docState';

// State of the right side panel, one per pane (keyed by the pane key).

export type PanelTab = 'diff' | 'activity' | 'decisions' | 'context' | 'team' | 'doc' | 'preview';
export interface PanelState { tab: PanelTab; jobId?: string; file?: string }

export const panels: Signal<Record<string, PanelState | undefined>> = signal<Record<string, PanelState | undefined>>({});

export function openPanel(k: string, s: PanelState): void {
  panels.value = { ...panels.value, [k]: s };
}

export function closePanel(k: string): void {
  if (!panels.value[k]) return;
  const { [k]: _, ...rest } = panels.value;
  panels.value = rest;
}

/** A draft becomes a session: its open panel follows the new key. */
export function movePanel(from: string, to: string): void {
  moveDoc(from, to);
  const state = panels.value[from];
  if (from === to || !state) return;
  const { [from]: _, ...rest } = panels.value;
  panels.value = { ...rest, [to]: state };
}

/** Only the tabs that have something to show, in a fixed order. */
export function panelTabs(i: { hasDiff: boolean; hasJob: boolean; hasWorkspace: boolean; subtasks: number; hasDoc: boolean; hasArtifacts?: boolean }): PanelTab[] {
  const tabs: PanelTab[] = [];
  if (i.hasDiff) tabs.push('diff');
  if (i.hasJob) tabs.push('activity', 'decisions');
  if (i.hasWorkspace) tabs.push('context');
  // A single subtask is not a team.
  if (i.subtasks > 1) tabs.push('team');
  if (i.hasDoc) tabs.push('doc');
  if (i.hasArtifacts) tabs.push('preview');
  return tabs;
}
