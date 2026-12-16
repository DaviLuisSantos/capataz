import { describe, expect, it } from 'vitest';
import { SETTINGS_CATEGORIES } from './meta';
import { isSettingsHash, parseSettingsHash, settingsCategory, settingsHash } from './route';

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
