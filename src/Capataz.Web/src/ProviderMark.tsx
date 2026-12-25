// The mark of each provider, drawn inline in the text colour. The one place that knows how they look.
import { locale } from './i18n';
import type { UsageEntry } from './types';

export type MarkKind = UsageEntry['mark'] | 'opencode' | 'copilot' | 'unknown';

/** The mark of a worker or lead by its name; a profile name holds its provider's ("agy-claude"). */
export function markOf(worker: string | null | undefined): MarkKind {
  const n = (worker ?? '').toLowerCase();
  if (n.includes('claude') || n === 'anthropic') return 'claude';
  if (n.includes('codex')) return 'codex';
  if (n.includes('gemini') || n.includes('agy') || n.includes('antigravity')) return 'gemini';
  if (n.includes('dsh') || n.includes('deepseek')) return 'deepseek';
  if (n.includes('openrouter')) return 'openrouter';
  if (n.includes('opencode')) return 'opencode';
  if (n.includes('copilot')) return 'copilot';
  return 'unknown';
}

const RAYS = 'M12 2v20M2 12h20M5 5l14 14M19 5 5 19';

const LINES: Record<Exclude<MarkKind, 'gemini' | 'letter'>, string> = {
  claude: RAYS,
  // The Claude/GPT group of Antigravity: the same rays, in the colour of where it is drawn.
  thirdparty: RAYS,
  codex: 'M12 2l8.7 5v10L12 22l-8.7-5V7Z M12 7.5l4 2.25v4.5l-4 2.25-4-2.25v-4.5Z',
  // A whale's fluke.
  deepseek: 'M12 22v-9M12 13C6 14 2.5 10 2.5 4c6 0 9.5 3 9.5 9ZM12 13c6 1 9.5-3 9.5-9-6 0-9.5 3-9.5 9Z',
  openrouter: 'M2 12h4c4 0 5-6 10-6h5M6 12c4 0 5 6 10 6h5M18 3l3 3-3 3M18 15l3 3-3 3',
  // A block cursor inside its frame.
  opencode: 'M4 3h16v18H4ZM9 9h6v7H9Z',
  // Flying goggles.
  copilot: 'M12 9c-1-3-3-4-5-4-3 0-4 2-4 5v5c0 2 4 5 9 5s9-3 9-5v-5c0-3-1-5-4-5-2 0-4 1-5 4ZM9 13v3M15 13v3',
  money: 'M12 2v20M17 6.5c-1-1.5-2.7-2-5-2-3 0-5 1.3-5 3.5 0 5 10 2.5 10 7.5 0 2.2-2 3.5-5 3.5-2.3 0-4.2-.7-5.5-2.2',
  unknown: 'M12 5a7 7 0 1 0 0 14 7 7 0 0 0 0-14Z',
};

/** Give the `mark` when it is known, or the `worker` whose mark it is. `x` and `y` place it inside another drawing. */
export function ProviderMark({ mark, worker, letter = '', size = 14, x, y }: {
  mark?: MarkKind;
  worker?: string | null;
  /** The name whose first letter stands for a provider without a mark of its own (`mark` is `letter`). */
  letter?: string;
  size?: number;
  x?: number;
  y?: number;
}) {
  const kind = mark ?? markOf(worker);
  const box = { x, y, width: size, height: size, viewBox: '0 0 24 24', 'aria-hidden': true } as const;
  if (kind === 'gemini')
    return <svg {...box}><path fill="currentColor" d="M12 1c.8 6 5 10.2 11 11-6 .8-10.2 5-11 11-.8-6-5-10.2-11-11C7 11.2 11.2 7 12 1Z" /></svg>;
  if (kind === 'letter') {
    return (
      <svg {...box}>
        <text x="12" y="12.5" text-anchor="middle" dominant-baseline="central" font-size="21" font-weight="700" fill="currentColor">
          {(Array.from(letter.trim())[0] ?? '?').toLocaleUpperCase(locale())}
        </text>
      </svg>
    );
  }
  return (
    <svg {...box} fill="none" stroke="currentColor" stroke-width="2.2" stroke-linecap="round" stroke-linejoin="round">
      <path d={LINES[kind]} />
    </svg>
  );
}
