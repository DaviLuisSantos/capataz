import { describe, expect, it } from 'vitest';
import { DEFAULT_APPEARANCE, PRESETS, appearanceVars, contrast, deriveTheme, parseThemeJson, readAppearance } from './theme';

const bad = { fundo: '#777777', texto: '#7a7a7a', vez: '#8a8a8a', rodando: '#767676', passou: '#797979', falhou: '#757575' };
const themes = [...PRESETS.map((p) => [p.id, p.colors] as const), ['ruim', bad] as const];

describe('deriveTheme', () => {
  for (const [name, c] of themes) {
    it(`${name}: text colors reach 4.5 on every surface`, () => {
      const { vars } = deriveTheme(c);
      for (const fg of ['--ink', '--i2', '--i3', '--vezt', '--run', '--ok', '--bad']) {
        for (const bg of ['--g1', '--g2', '--g3']) {
          expect(contrast(vars[fg], vars[bg]), `${fg} on ${bg}`).toBeGreaterThanOrEqual(4.5);
        }
      }
      expect(contrast(vars['--onvez'], vars['--vez'])).toBeGreaterThanOrEqual(4.5);
    });
  }

  it('no longer emits the dropped color aliases', () => {
    const { vars } = deriveTheme(PRESETS[0].colors);
    for (const old of ['--bg', '--bg-2', '--bg-3', '--fg', '--muted', '--purple', '--line', '--fg-2', '--cyan', '--green', '--orange', '--red']) expect(vars).not.toHaveProperty(old);
  });

  it('detects light themes', () => {
    expect(deriveTheme(PRESETS[1].colors).light).toBe(true);
    expect(deriveTheme(PRESETS[0].colors).light).toBe(false);
  });
});

describe('appearanceVars', () => {
  it('sets scale, density and fonts', () => {
    const { vars } = appearanceVars({ ...DEFAULT_APPEARANCE, size: 16, compact: true });
    expect(vars['--k']).toBe(String(16 / 14));
    expect(vars['--py']).toBe('3px');
    expect(vars['--sans']).toBe(vars['--fi']);
    expect(vars['--mono']).toBe(vars['--fm']);
  });
});

describe('parseThemeJson', () => {
  const valid = { nome: 'Meu', ...PRESETS[0].colors };
  const parse = (v: unknown) => parseThemeJson(JSON.stringify(v));

  it('accepts a complete theme', () => expect(parse(valid)).toEqual(valid));
  it('rejects a missing color', () => expect(parse({ ...valid, vez: undefined })).toBeNull());
  it('rejects a wrong format', () => {
    expect(parse({ ...valid, fundo: 'red' })).toBeNull();
    expect(parse({ ...valid, fundo: '#fff' })).toBeNull();
    expect(parseThemeJson('not json')).toBeNull();
    expect(parse([])).toBeNull();
  });
  it('rejects an extra field', () => expect(parse({ ...valid, extra: '#000000' })).toBeNull());
  it('limits nome to 40 characters', () => expect(parse({ ...valid, nome: 'a'.repeat(60) })?.nome).toHaveLength(40));
});

describe('readAppearance', () => {
  it('migrates dracula', () => expect(readAppearance(null, 'dracula').theme).toBe('dracula'));
  it('migrates light to cal', () => expect(readAppearance(null, 'light').theme).toBe('cal'));
  it('migrates slate or nothing to prumo', () => {
    expect(readAppearance(null, 'slate').theme).toBe('prumo');
    expect(readAppearance(null, null).theme).toBe('prumo');
  });
  it('prefers valid saved JSON', () => {
    const saved = { ...DEFAULT_APPEARANCE, theme: 'slate' as const, size: 16 };
    expect(readAppearance(JSON.stringify(saved), 'light')).toEqual(saved);
    expect(readAppearance('{broken', 'light').theme).toBe('cal');
  });
});
