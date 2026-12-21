// Usage against the user's normal (`normalPercent` of GET /usage). Pure logic: without the field, everything is null.
import { locale, t, tn } from './i18n';
import type { UsageWindow } from './types';

const clamp = (n: number) => Math.min(100, Math.max(0, n));

/** Points of usage above (positive) or below (negative) the normal; null without history. */
export function normalDelta(w: Pick<UsageWindow, 'usedPercent' | 'normalPercent'>): number | null {
  if (w.normalPercent == null || !Number.isFinite(w.normalPercent)) return null;
  return Math.round(clamp(w.usedPercent) - clamp(w.normalPercent));
}

/** Where the normal mark sits: rings and bars draw what is left, so this is the normal free share (0 to 100). */
export function normalMark(w: Pick<UsageWindow, 'normalPercent'>): number | null {
  if (w.normalPercent == null || !Number.isFinite(w.normalPercent)) return null;
  return 100 - clamp(w.normalPercent);
}

/** E.g. "12 pontos acima do normal". */
export function deltaText(delta: number): string {
  if (delta === 0) return t('boards.history.normal');
  return tn(delta > 0 ? 'boards.history.above' : 'boards.history.below', Math.abs(delta));
}

/** Under a ring, which shows the free share: using above the normal points down. */
export function deltaShort(delta: number): string {
  return delta === 0 ? '= 0' : `${delta > 0 ? '▼' : '▲'} ${Math.abs(delta)}`;
}

/** Tab title of a `YYYY-MM` month: "Dezembro", with the year when it is not the current one. */
export function monthTitle(month: string, current: string): string {
  const [y, m] = month.split('-').map(Number);
  const name = new Intl.DateTimeFormat(locale(), { month: 'long', timeZone: 'UTC' }).format(Date.UTC(y, m - 1, 1));
  const title = name.charAt(0).toLocaleUpperCase(locale()) + name.slice(1);
  return month.slice(0, 4) === current.slice(0, 4) ? title : t('boards.history.monthYear', { month: title, year: y });
}
