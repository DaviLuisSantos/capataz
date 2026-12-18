import { beforeEach, describe, expect, it, vi } from 'vitest';
import { SETTINGS_CATEGORIES } from './meta';
import {
  applySettingsHash, basicHash, basicPage, currentSettingsHash, isSettingsHash, openAdvanced, parseSettingsHash,
  savedMode, settingsCategory, settingsHash, settingsMode, switchMode,
} from './route';

describe('isSettingsHash', () => {
  it('accepts the root and any section', () => {
    expect(isSettingsHash('#/config')).toBe(true);
    expect(isSettingsHash('#/config/')).toBe(true);
    expect(isSettingsHash('#/config/roteamento')).toBe(true);
    expect(isSettingsHash('#/config/inexistente')).toBe(true);
  });

  it('rejects other hashes', () => {
    expect(isSettingsHash('')).toBe(false);
    expect(isSettingsHash('#/stats')).toBe(false);
    expect(isSettingsHash('#/configuracao')).toBe(false);
  });
});

describe('parseSettingsHash', () => {
  it('reads every valid section', () => {
    for (const c of SETTINGS_CATEGORIES) expect(parseSettingsHash(`#/config/${c.id}`)).toBe(c.id);
  });

  it('falls back to geral on an invalid section', () => {
    expect(parseSettingsHash('#/config/inexistente')).toBe('geral');
    expect(parseSettingsHash('#/config/roteamento/extra')).toBe('geral');
    expect(parseSettingsHash('#/stats')).toBe('geral');
  });

  it('falls back to geral without a section', () => {
    expect(parseSettingsHash('#/config')).toBe('geral');
    expect(parseSettingsHash('#/config/')).toBe('geral');
    expect(parseSettingsHash('')).toBe('geral');
  });
});

describe('settingsHash', () => {
  it('round-trips with parseSettingsHash', () => {
    for (const c of SETTINGS_CATEGORIES) expect(parseSettingsHash(settingsHash(c.id))).toBe(c.id);
    expect(settingsHash('execucao')).toBe('#/config/execucao');
  });
});

describe('settingsCategory', () => {
  it('starts at geral', () => {
    expect(settingsCategory.value).toBe('geral');
  });
});

describe('basic mode routes', () => {
  beforeEach(() => {
    const store = new Map<string, string>();
    vi.stubGlobal('localStorage', {
      getItem: (k: string) => store.get(k) ?? null,
      setItem: (k: string, v: string) => void store.set(k, v),
    });
    settingsMode.value = 'basic';
    basicPage.value = 'equipe';
    settingsCategory.value = 'geral';
  });

  it('round-trips the basic pages', () => {
    for (const page of ['equipe', 'provedores', 'geral'] as const) {
      applySettingsHash(basicHash(page));
      expect(basicPage.value).toBe(page);
      expect(settingsMode.value).toBe('basic');
      expect(currentSettingsHash()).toBe(`#/config/basico/${page}`);
    }
  });

  it('opens a category in the advanced mode without changing the saved preference', () => {
    applySettingsHash('#/config/roteamento');
    expect(settingsMode.value).toBe('advanced');
    expect(settingsCategory.value).toBe('roteamento');
    expect(savedMode()).toBe('basic');
    openAdvanced('reparo');
    expect(currentSettingsHash()).toBe('#/config/reparo');
    expect(savedMode()).toBe('basic');
  });

  it('uses the saved mode for a bare or unknown hash and leaves the pages alone', () => {
    basicPage.value = 'geral';
    switchMode('advanced');
    applySettingsHash('#/config');
    expect(settingsMode.value).toBe('advanced');
    expect(basicPage.value).toBe('geral');
  });

  it('keeps the pair when switching mode', () => {
    openAdvanced('orquestracao');
    switchMode('basic');
    expect(basicPage.value).toBe('equipe');
    basicPage.value = 'provedores';
    switchMode('advanced');
    expect(settingsCategory.value).toBe('provedores');
    expect(savedMode()).toBe('advanced');
    openAdvanced('reparo');
    basicPage.value = 'geral';
    switchMode('basic');
    expect(basicPage.value).toBe('geral');
  });
});
