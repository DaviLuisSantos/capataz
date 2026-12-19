// Language of the interface. It is chosen once, when this module loads, and changing it reloads the page:
// module constants may call t(). Adding a language: a folder i18n/<id>/ with the same areas, a line in LANGS,
// its tag in LOCALES and its catalog in CATALOGS (a Partial one falls back to English).
import enBoards from './en/boards';
import enCommon from './en/common';
import enJob from './en/job';
import enSession from './en/session';
import enSettings from './en/settings';
import enShell from './en/shell';
import ptBoards from './pt/boards';
import ptCommon from './pt/common';
import ptJob from './pt/job';
import ptSession from './pt/session';
import ptSettings from './pt/settings';
import ptShell from './pt/shell';

export type Lang = 'pt' | 'en';
export type LangChoice = Lang | 'auto';

export const LANGS: readonly { id: Lang; label: string }[] = [
  { id: 'pt', label: 'Português' },
  { id: 'en', label: 'English' },
];

const LOCALES: Record<Lang, string> = { pt: 'pt-BR', en: 'en-US' };

const ptAll = { ...ptCommon, ...ptShell, ...ptSession, ...ptJob, ...ptBoards, ...ptSettings };
const enAll = { ...enCommon, ...enShell, ...enSession, ...enJob, ...enBoards, ...enSettings };

export type Key = keyof typeof ptAll;

const CATALOGS: Record<Lang, Partial<Record<string, string>>> = { pt: ptAll, en: enAll };

const STORAGE_KEY = 'capataz.lang';

export function resolveLang(choice: LangChoice, navigatorLanguage: string): Lang {
  if (choice !== 'auto') return choice;
  return navigatorLanguage.toLowerCase().startsWith('pt') ? 'pt' : 'en';
}

export function langChoice(): LangChoice {
  try {
    const stored = localStorage.getItem(STORAGE_KEY);
    return LANGS.find((l) => l.id === stored)?.id ?? 'auto';
  } catch {
    return 'auto';
  }
}

export function setLang(choice: LangChoice): void {
  try { localStorage.setItem(STORAGE_KEY, choice); } catch { /* private mode */ }
  location.reload();
}

// Tests run in Portuguese whatever the machine that runs them speaks.
const navigatorLanguage = import.meta.env.MODE === 'test'
  ? 'pt-BR'
  : typeof navigator === 'undefined' ? '' : navigator.language ?? '';

export const lang: Lang = resolveLang(langChoice(), navigatorLanguage);

export function locale(): string {
  return LOCALES[lang];
}

if (typeof document !== 'undefined' && document.documentElement) document.documentElement.lang = locale();

function translate(key: string, vars?: Record<string, string | number>): string {
  const text = CATALOGS[lang][key] ?? CATALOGS.en[key] ?? CATALOGS.pt[key] ?? key;
  if (!vars) return text;
  return text.replace(/\{(\w+)\}/g, (whole, name: string) => (Object.hasOwn(vars, name) ? String(vars[name]) : whole));
}

export function t(key: Key, vars?: Record<string, string | number>): string {
  return translate(key, vars);
}

// pt-BR counts 0 as "one"; the screen has always said "0 sessões", which is the rule of pt-PT.
const plurals = new Intl.PluralRules(lang === 'pt' ? 'pt-PT' : locale());

export function tn(key: string, n: number, vars?: Record<string, string | number>): string {
  const form = plurals.select(n) === 'one' ? 'one' : 'other';
  return translate(`${key}.${form}`, { n, ...vars });
}
