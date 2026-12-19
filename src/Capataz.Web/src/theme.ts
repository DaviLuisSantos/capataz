export interface ThemeColors { fundo: string; texto: string; vez: string; rodando: string; passou: string; falhou: string } // #rrggbb
export type ThemeId = 'prumo' | 'cal' | 'planta' | 'slate' | 'dracula' | 'meu';
export interface Appearance {
  theme: ThemeId; custom: (ThemeColors & { nome: string }) | null;
  title: 'barlow' | 'interface'; ui: 'plex' | 'inter' | 'system'; mono: 'plex-mono' | 'jetbrains' | 'consolas';
  size: number;
  compact: boolean;
  iconFollowsTheme: boolean;
}

const colors = (fundo: string, texto: string, vez: string, rodando: string, passou: string, falhou: string): ThemeColors =>
  ({ fundo, texto, vez, rodando, passou, falhou });

export const PRESETS: readonly { id: Exclude<ThemeId, 'meu'>; label: string; colors: ThemeColors }[] = [
  { id: 'prumo', label: 'Prumo', colors: colors('#15181b', '#eceef0', '#f5b83d', '#78b6ff', '#63cc91', '#ff8677') },
  { id: 'cal', label: 'Cal', colors: colors('#ffffff', '#14181b', '#f5b83d', '#1a5fbe', '#17713f', '#b93127') },
  { id: 'planta', label: 'Planta', colors: colors('#10263d', '#e8f1fa', '#ffc94d', '#8cc8ff', '#74d6a4', '#ff9a8c') },
  { id: 'slate', label: 'Slate', colors: colors('#16181d', '#eceff4', '#9b87f5', '#67d4ef', '#4ade80', '#f87171') },
  { id: 'dracula', label: 'Dracula', colors: colors('#282a36', '#f8f8f2', '#ffb86c', '#8be9fd', '#50fa7b', '#ff7b7b') },
];

export const DEFAULT_APPEARANCE: Appearance = {
  theme: 'prumo', custom: null, title: 'barlow', ui: 'plex', mono: 'plex-mono', size: 14, compact: false, iconFollowsTheme: true,
};

type Rgb = [number, number, number];
const BLACK = '#000000';
const WHITE = '#ffffff';

function rgb(hex: string): Rgb {
  const n = parseInt(hex.slice(1), 16);
  return [n >> 16, (n >> 8) & 255, n & 255];
}

function mix(a: string, b: string, p: number): string {
  const x = rgb(a), y = rgb(b);
  return '#' + x.map((v, i) => Math.round(v + (y[i] - v) * p).toString(16).padStart(2, '0')).join('');
}

function luminance(hex: string): number {
  const [r, g, b] = rgb(hex).map((v) => {
    const s = v / 255;
    return s <= 0.03928 ? s / 12.92 : ((s + 0.055) / 1.055) ** 2.4;
  });
  return 0.2126 * r + 0.7152 * g + 0.0722 * b;
}

export function contrast(a: string, b: string): number {
  const x = luminance(a), y = luminance(b);
  return (Math.max(x, y) + 0.05) / (Math.min(x, y) + 0.05);
}

const best = (on: string, a: string, b: string) => (contrast(a, on) >= contrast(b, on) ? a : b);

function legible(color: string, bg: string, target: number): string {
  const end = best(bg, BLACK, WHITE);
  for (let i = 0; i <= 20; i++) {
    const c = mix(color, end, i / 20);
    if (contrast(c, bg) >= target) return c;
  }
  return end;
}

export function deriveTheme(c: ThemeColors): { light: boolean; vars: Record<string, string> } {
  const f = c.fundo, x = c.texto;
  const light = luminance(f) > 0.4;
  const g1 = f;
  const g0 = light ? mix(f, x, 0.075) : mix(f, BLACK, 0.28);
  let g2 = mix(f, x, 0.04);
  let g3 = mix(f, x, light ? 0.11 : 0.1);
  // A mid-tone background can leave no single color readable on all three surfaces;
  // pull the raised surfaces away from the text end until one is.
  const end = best(g3, BLACK, WHITE);
  const away = end === BLACK ? WHITE : BLACK;
  const readable = () => [g1, g2, g3].every((g) => contrast(end, g) >= 4.5);
  for (let i = 1; i <= 20 && !readable(); i++) {
    g2 = mix(mix(f, x, 0.04), away, i / 20);
    g3 = mix(mix(f, x, light ? 0.11 : 0.1), away, i / 20);
  }
  // Text must hold on every surface, so measure against the worst one.
  const surfaces = [g1, g2, g3];
  const read = (color: string, target: number) => {
    for (let i = 0; i <= 20; i++) {
      const out = mix(color, end, i / 20);
      if (contrast(out, g3) >= target && surfaces.every((g) => contrast(out, g) >= 4.5)) return out;
    }
    return legible(color, g3, target);
  };

  const ln = mix(f, x, 0.15), fio = mix(f, x, 0.32);
  const ink = read(x, 7), i2 = read(mix(x, f, 0.2), 4.5), i3 = read(mix(x, f, 0.42), 4.5);
  const vezt = read(c.vez, 4.5);
  const run = read(c.rodando, 4.5), ok = read(c.passou, 4.5), bad = read(c.falhou, 4.5);

  return {
    light,
    vars: {
      '--g0': g0, '--g1': g1, '--g2': g2, '--g3': g3, '--ln': ln, '--fio': fio,
      '--ink': ink, '--i2': i2, '--i3': i3,
      '--vez': c.vez, '--vezt': vezt, '--onvez': best(c.vez, '#14110a', WHITE),
      '--run': run, '--ok': ok, '--bad': bad,
      '--addbg': mix(f, c.passou, 0.13), '--delbg': mix(f, c.falhou, 0.13),
      '--sh': light ? '0 8px 28px rgba(0, 0, 0, .16)' : '0 10px 32px rgba(0, 0, 0, .5)',
      '--on-accent': best(run, BLACK, WHITE),
      '--hl-kw': run, '--hl-str': ok, '--hl-cmt': i3, '--hl-num': vezt,
    },
  };
}

const UI_FONTS: Record<Appearance['ui'], string> = {
  plex: "'IBM Plex Sans', 'Segoe UI', system-ui, sans-serif",
  inter: "Inter, 'Segoe UI', system-ui, sans-serif",
  system: "system-ui, -apple-system, 'Segoe UI', sans-serif",
};
const MONO_FONTS: Record<Appearance['mono'], string> = {
  'plex-mono': "'IBM Plex Mono', Consolas, ui-monospace, monospace",
  jetbrains: "'JetBrains Mono', Consolas, ui-monospace, monospace",
  consolas: "Consolas, 'Cascadia Mono', ui-monospace, monospace",
};

export function appearanceVars(a: Appearance): { light: boolean; vars: Record<string, string> } {
  const preset = PRESETS.find((p) => p.id === a.theme);
  const base = a.theme === 'meu' && a.custom ? a.custom : (preset ?? PRESETS[0]).colors;
  const { light, vars } = deriveTheme(base);
  const ui = UI_FONTS[a.ui], mono = MONO_FONTS[a.mono];
  return {
    light,
    vars: {
      ...vars,
      '--k': String(a.size / 14),
      '--py': a.compact ? '3px' : '7px',
      '--ft': a.title === 'barlow' ? `'Barlow Condensed', ${ui}` : ui,
      '--fi': ui, '--fm': mono, '--sans': ui, '--mono': mono,
    },
  };
}

/** Colors of the brand icon: the theme's own, or the fixed amber and graphite when it does not follow the theme. */
export function iconColors(a: Appearance): { ground: string; figure: string } {
  const fixed = { ground: '#15181b', figure: '#f5b83d' };
  if (!a.iconFollowsTheme) return fixed;
  const preset = PRESETS.find((p) => p.id === a.theme);
  const c = a.theme === 'meu' && a.custom ? a.custom : (preset ?? PRESETS[0]).colors;
  if (contrast(c.vez, c.fundo) >= 3) return { ground: c.fundo, figure: c.vez };
  if (contrast(c.vez, c.texto) >= 3) return { ground: c.texto, figure: c.vez };
  return fixed;
}

const COLOR_KEYS = ['fundo', 'texto', 'vez', 'rodando', 'passou', 'falhou'] as const;

function toCustom(value: unknown): (ThemeColors & { nome: string }) | null {
  if (typeof value !== 'object' || value === null || Array.isArray(value)) return null;
  const o = value as Record<string, unknown>;
  const keys = Object.keys(o);
  if (keys.length !== COLOR_KEYS.length + 1) return null;
  if (typeof o.nome !== 'string' || !o.nome.trim()) return null;
  const out = { nome: o.nome.trim().slice(0, 40) } as ThemeColors & { nome: string };
  for (const k of COLOR_KEYS) {
    const v = o[k];
    if (typeof v !== 'string' || !/^#[0-9a-f]{6}$/i.test(v)) return null;
    out[k] = v.toLowerCase();
  }
  return out;
}

export function parseThemeJson(text: string): (ThemeColors & { nome: string }) | null {
  try { return toCustom(JSON.parse(text)); } catch { return null; }
}

const oneOf = <T extends string>(value: unknown, options: readonly T[], fallback: T): T =>
  options.includes(value as T) ? (value as T) : fallback;

export function readAppearance(saved: string | null, legacyTheme: string | null): Appearance {
  if (saved) {
    try {
      const o = JSON.parse(saved) as Record<string, unknown> | null;
      const ids = [...PRESETS.map((p) => p.id), 'meu'] as ThemeId[];
      if (o && typeof o === 'object' && ids.includes(o.theme as ThemeId)) {
        const custom = toCustom(o.custom);
        const theme = o.theme as ThemeId;
        const d = DEFAULT_APPEARANCE;
        return {
          theme: theme === 'meu' && !custom ? d.theme : theme,
          custom,
          title: oneOf(o.title, ['barlow', 'interface'], d.title),
          ui: oneOf(o.ui, ['plex', 'inter', 'system'], d.ui),
          mono: oneOf(o.mono, ['plex-mono', 'jetbrains', 'consolas'], d.mono),
          size: typeof o.size === 'number' && Number.isFinite(o.size) ? Math.min(18, Math.max(12, o.size)) : d.size,
          compact: o.compact === true,
          iconFollowsTheme: o.iconFollowsTheme !== false,
        };
      }
    } catch { /* fall through to the legacy value */ }
  }
  const theme: ThemeId = legacyTheme === 'dracula' ? 'dracula' : legacyTheme === 'light' ? 'cal' : 'prumo';
  return { ...DEFAULT_APPEARANCE, theme };
}
