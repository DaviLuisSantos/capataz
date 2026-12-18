// Hash routing of the settings screen: '#/config', '#/config/<category>' (advanced) and '#/config/basico/<page>' (basic).
import { signal } from '@preact/signals';
import { SETTINGS_CATEGORIES } from './meta';
import type { BasicPageId, SettingsCategoryId, SettingsMode } from './types';

const ROOT = '#/config';
const BASIC_ROOT = ROOT + '/basico/';
const MODE_KEY = 'capataz.settingsMode';
const BASIC_PAGES: readonly BasicPageId[] = ['equipe', 'provedores', 'geral'];

export function savedMode(): SettingsMode {
  try {
    return localStorage.getItem(MODE_KEY) === 'advanced' ? 'advanced' : 'basic';
  } catch {
    return 'basic';
  }
}

export const settingsCategory = signal<SettingsCategoryId>('geral');
export const settingsMode = signal<SettingsMode>(savedMode());
export const basicPage = signal<BasicPageId>('equipe');

export const isSettingsHash = (hash: string): boolean => hash === ROOT || hash.startsWith(ROOT + '/');

export const parseSettingsHash = (hash: string): SettingsCategoryId => {
  if (!hash.startsWith(ROOT + '/')) return 'geral';
  const id = hash.slice(ROOT.length + 1);
  return SETTINGS_CATEGORIES.find((c) => c.id === id)?.id ?? 'geral';
};

export const settingsHash = (c: SettingsCategoryId): string => `${ROOT}/${c}`;

export const basicHash = (p: BasicPageId): string => BASIC_ROOT + p;

export const currentSettingsHash = (): string =>
  settingsMode.value === 'basic' ? basicHash(basicPage.value) : settingsHash(settingsCategory.value);

const parseBasicHash = (hash: string): BasicPageId | null => {
  if (!hash.startsWith(BASIC_ROOT)) return null;
  const id = hash.slice(BASIC_ROOT.length);
  return BASIC_PAGES.find((p) => p === id) ?? null;
};

export function applySettingsHash(hash: string): void {
  const page = parseBasicHash(hash);
  if (page) {
    basicPage.value = page;
    settingsMode.value = 'basic';
  } else if (hash.startsWith(ROOT + '/') && SETTINGS_CATEGORIES.some((c) => c.id === hash.slice(ROOT.length + 1))) {
    settingsCategory.value = parseSettingsHash(hash);
    settingsMode.value = 'advanced';
  } else {
    settingsMode.value = savedMode();
  }
}

/** Opens a category in the advanced mode without changing the saved preference. */
export function openAdvanced(c: SettingsCategoryId): void {
  settingsCategory.value = c;
  settingsMode.value = 'advanced';
}

const PAIRS: ReadonlyArray<[BasicPageId, SettingsCategoryId]> = [
  ['equipe', 'orquestracao'], ['provedores', 'provedores'], ['geral', 'geral'],
];

export function switchMode(m: SettingsMode): void {
  try {
    localStorage.setItem(MODE_KEY, m);
  } catch { /* the preference just is not kept */ }
  if (m === 'basic') {
    const pair = PAIRS.find(([, c]) => c === settingsCategory.value);
    if (pair) basicPage.value = pair[0];
  } else {
    const pair = PAIRS.find(([p]) => p === basicPage.value);
    if (pair) settingsCategory.value = pair[1];
  }
  settingsMode.value = m;
}
