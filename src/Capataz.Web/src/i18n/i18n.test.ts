import { describe, expect, it, vi } from 'vitest';
import { lang, locale, resolveLang, t, tn, type Key } from './index';

// A key that only English has, to see the fallback.
vi.mock('./en/common', async (original) => {
  const real = await original<typeof import('./en/common')>();
  return { default: { ...real.default, 'common.test.onlyEnglish': 'Only {what}' } };
});

describe('i18n', () => {
  it('follows the browser when the choice is automatic', () => {
    expect(['pt-BR', 'en-US', 'es-ES'].map((n) => resolveLang('auto', n))).toEqual(['pt', 'en', 'en']);
    expect(resolveLang('en', 'pt-BR')).toBe('en');
  });

  it('runs the tests in Portuguese', () => {
    expect([lang, locale()]).toEqual(['pt', 'pt-BR']);
  });

  it('fills the variables', () => {
    expect(t('common.fmt.target.subtask', { id: 's1' })).toBe('Subtarefa s1');
  });

  it('picks the plural form', () => {
    expect([0, 1, 2].map((n) => tn('common.labels.yourTurn', n)))
      .toEqual(['0 sessões na sua vez', '1 sessão na sua vez', '2 sessões na sua vez']);
  });

  it('falls back to English, then to the key', () => {
    expect(t('common.test.onlyEnglish' as Key, { what: 'here' })).toBe('Only here');
    expect(t('common.test.nowhere' as Key)).toBe('common.test.nowhere');
  });
});
