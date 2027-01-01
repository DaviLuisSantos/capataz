import { signal } from '@preact/signals';

export interface Notice { id: number; text: string; tone: 'ok' | 'bad' }

/** The message shown over any screen; one at a time, the newest replaces the one before. */
export const notice = signal<Notice | null>(null);
let lastId = 0;

/** Text for screen readers only: for what the screen already shows by itself. */
export function announce(text: string) {
  const n = document.getElementById('announce');
  if (!n) return;
  n.textContent = '';
  setTimeout(() => (n.textContent = text), 30);
}

/** Shows a message on screen and reads it aloud. A failure stays until it is closed or replaced. */
export function notify(text: string, tone: Notice['tone'] = 'bad') {
  notice.value = { id: ++lastId, text, tone };
  announce(text);
}

/** For a `.catch`: shows what went wrong. */
export function notifyError(e: unknown) {
  notify(e instanceof Error ? e.message : String(e));
}
