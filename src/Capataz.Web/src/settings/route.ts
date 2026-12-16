// Hash routing of the settings screen: '#/config' and '#/config/<category>'.
import { signal } from '@preact/signals';
import { SETTINGS_CATEGORIES } from './meta';
import type { SettingsCategoryId } from './types';

const ROOT = '#/config';

export const settingsCategory = signal<SettingsCategoryId>('geral');

export const isSettingsHash = (hash: string): boolean => hash === ROOT || hash.startsWith(ROOT + '/');

export const parseSettingsHash = (hash: string): SettingsCategoryId => {
  if (!hash.startsWith(ROOT + '/')) return 'geral';
  const id = hash.slice(ROOT.length + 1);
  return SETTINGS_CATEGORIES.find((c) => c.id === id)?.id ?? 'geral';
};

export const settingsHash = (c: SettingsCategoryId): string => `${ROOT}/${c}`;
