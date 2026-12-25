// When to suggest delegating, and what to say. Pure: everything comes in as arguments.
'use strict';

const SLACK_PERCENT = 80;
const MIN_NEW_USD = 1;
const SAME_WINDOW_MS = 15 * 60 * 1000;
const MAX_TEXT = 500;
const RULE = 'Delegate with capataz_create_job only self-contained work you can specify precisely, with a testCommand; '
  + 'keep small, ambiguous or coupled edits in this session.';

const list = (value) => (Array.isArray(value) ? value.filter(Boolean) : []);

const highest = (entry) => {
  const used = list(entry.windows).map((w) => w.usedPercent).filter(Number.isFinite);
  return used.length ? Math.max(...used) : null;
};

/** A reset time moves a little between readings: only a larger jump is a new window. */
function sameWindow(warnedReset, resetsAt) {
  const before = Date.parse(warnedReset);
  const now = Date.parse(resetsAt);
  return Number.isNaN(before) || Number.isNaN(now) || Math.abs(now - before) <= SAME_WINDOW_MS;
}

/**
 * Workers other than Claude that can take a job: listed in an active entry with a reading, and in no active entry that is
 * blocked or has a window above 80%. Returns [name, used percent or null].
 */
function withHeadroom(entries) {
  const claude = entries.find((e) => e.id === 'claude');
  const own = new Set(['claude', ...list(claude?.workers)].map((name) => String(name).toLowerCase()));
  const free = new Map();
  const busy = new Set();
  for (const entry of entries) {
    if (entry.id === 'claude' || !entry.active) continue;
    const used = highest(entry);
    const full = entry.blocked || used > SLACK_PERCENT;
    const unknown = entry.checking || (entry.error && used === null);
    for (const name of list(entry.workers)) {
      if (own.has(String(name).toLowerCase())) continue;
      if (full) busy.add(name);
      else if (!unknown) free.set(name, used === null ? free.get(name) ?? null : Math.max(used, free.get(name) ?? 0));
    }
  }
  return [...free].filter(([name]) => !busy.has(name));
}

/** The server labels windows in Portuguese; the suggestion is in English. */
const english = (label) => String(label).replace('5 horas', '5-hour').replace('Semana', 'weekly').replace('Hoje', 'today');

function compose(spentUsd, incomplete, claudeWindows, workers) {
  const spend = `Capataz passive mode: this session has used ${incomplete ? 'at least' : 'about'} US$ ${spentUsd.toFixed(2)} `
    + `at list prices (an estimate, not a bill${incomplete ? '; some models have no listed price' : ''}).`;
  const quota = claudeWindows.length
    ? `Claude quota used: ${claudeWindows.slice(0, 3).map((w) => `${english(w.label)} ${Math.round(w.usedPercent)}%`).join(', ')}.`
    : 'Claude quota: no reading.';
  const names = workers.map(([name, used]) => (used === null ? name : `${name} (${Math.round(used)}% used)`));
  const write = (shown) => {
    const more = names.length - shown;
    const who = names.slice(0, shown).join(', ') + (more > 0 ? ` +${more} more` : '');
    return `${spend} ${quota} With headroom: ${who}. ${RULE}`;
  };
  let shown = names.length;
  while (shown > 1 && write(shown).length > MAX_TEXT) shown--;
  return write(shown).slice(0, MAX_TEXT);
}

/**
 * Suggests when the spend grew `usdStep` since the last suggestion, or `minutes` passed with at least US$ 1 of new spend,
 * or a Claude window crossed `quotaLowPercent` (once per window until it renews); and only with someone to delegate to.
 * Returns the text (or null) and the `lastAt`, `lastUsd` and `warned` to keep.
 */
function advise({ now, spentUsd, incomplete = false, entries, config, lastAt, lastUsd, warned = {} }) {
  const all = list(entries);
  const windows = list(all.find((e) => e.id === 'claude')?.windows).filter((w) => Number.isFinite(w.usedPercent));
  const kept = { ...warned };
  let crossed = false;
  for (const window of windows) {
    if (window.usedPercent < config.quotaLowPercent) delete kept[window.label];
    else if (!Object.hasOwn(kept, window.label) || !sameWindow(kept[window.label], window.resetsAt)) crossed = true;
  }

  const added = spentUsd - lastUsd;
  const due = crossed || added >= config.usdStep || (now - lastAt >= config.minutes * 60000 && added >= MIN_NEW_USD);
  const workers = due ? withHeadroom(all) : [];
  if (!workers.length) return { text: null, lastAt, lastUsd, warned: kept };

  for (const window of windows) {
    if (window.usedPercent >= config.quotaLowPercent) kept[window.label] = window.resetsAt || '';
  }
  return { text: compose(spentUsd, incomplete, windows, workers), lastAt: now, lastUsd: spentUsd, warned: kept };
}

module.exports = { advise, withHeadroom };
