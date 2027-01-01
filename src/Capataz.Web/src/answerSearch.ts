// The search in the text of the answers: the request to the server and the place of a word on the screen.
import { getJson } from './api';

export interface AnswerHit { jobId: string; snippet: string; at: string }

/** Like the server: fewer letters than this match almost every answer. */
export const MIN_SEARCH = 3;

/** Lower case and without accents, one character for each of the text. */
export const fold = (text: string) => Array.from(text.normalize('NFC'), (c) => c.normalize('NFD')[0]).join('').toLowerCase();

export const searchWords = (query: string) => fold(query).split(/\s+/).filter(Boolean);

export const searchAnswers = (query: string, signal: AbortSignal) =>
  getJson<AnswerHit[]>(`/jobs/search?q=${encodeURIComponent(query)}`, { signal });

/** Where the first of the words found is in the answer of a request; null when it is not on the screen. */
export function wordRange(block: HTMLElement, words: string[]): Range | null {
  if (!words.length) return null;
  const walker = document.createTreeWalker(block, NodeFilter.SHOW_TEXT);
  for (let n = walker.nextNode(); n; n = walker.nextNode()) {
    // The question is not what was searched.
    if (n.parentElement?.closest('.bubble-row, button')) continue;
    const text = fold(n.textContent ?? '');
    const word = words.find((w) => text.includes(w));
    if (!word) continue;
    const at = text.indexOf(word);
    const range = document.createRange();
    range.setStart(n, at);
    range.setEnd(n, Math.min(at + word.length, n.textContent!.length));
    return range;
  }
  return null;
}
