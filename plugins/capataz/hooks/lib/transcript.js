// Spend of a session read from its transcript, a few bytes at a time. The format is not documented as stable: a line or a
// field that is not where it is expected is skipped, never an error.
'use strict';

const fs = require('node:fs');
const path = require('node:path');
const prices = require('./prices.json');

/** Rates of a model id without its date or [1m] suffix; null for a model that is not in the table. */
function priceFor(model) {
  const id = String(model || '').replace(/\[1m\]$/i, '').replace(/-\d{8}$/, '').replace(/^claude-/, '');
  return Object.hasOwn(prices.models, id) ? prices.models[id] : null;
}

const count = (value) => (Number.isFinite(value) && value > 0 ? value : 0);

/** [US$, tokens, 1 when the model has no listed price] of one message. */
function costOf(model, usage) {
  const input = count(usage.input_tokens);
  const output = count(usage.output_tokens);
  const read = count(usage.cache_read_input_tokens);
  const write1h = count(usage.cache_creation?.ephemeral_1h_input_tokens);
  const split5m = count(usage.cache_creation?.ephemeral_5m_input_tokens);
  // Without the breakdown, the whole write is the API's default, 5 minutes.
  const write5m = Math.max(split5m, count(usage.cache_creation_input_tokens) - write1h);
  const prompt = input + read + write5m + write1h;
  const tokens = prompt + output;

  const price = priceFor(model);
  if (!price) return [0, tokens, tokens > 0 ? 1 : 0];
  const rate = price.above && prompt > price.above.promptTokens ? price.above : price;
  const usd = (input * rate.input + write5m * rate.cacheWrite5m + write1h * rate.cacheWrite1h
    + read * rate.cacheRead + output * rate.output) / 1e6;
  return [usd, tokens, 0];
}

/** The complete lines written after `offset`, and where the next read starts. A smaller file is read from the start. */
function newLines(file, offset) {
  const fd = fs.openSync(file, 'r');
  try {
    const size = fs.fstatSync(fd).size;
    const start = size < offset ? 0 : offset;
    const buffer = Buffer.alloc(size - start);
    const length = fs.readSync(fd, buffer, 0, buffer.length, start);
    const end = buffer.subarray(0, length).lastIndexOf(0x0a) + 1;
    return { lines: buffer.toString('utf8', 0, end).split('\n'), offset: start + end };
  } finally {
    fs.closeSync(fd);
  }
}

/** A message takes several lines with the same id: the last one is the one that counts. */
function addLines(lines, messages) {
  for (const line of lines) {
    if (!line.includes('"usage"')) continue;
    let entry;
    try {
      entry = JSON.parse(line);
    } catch {
      continue;
    }
    const message = entry?.message;
    if (entry?.type !== 'assistant' || typeof message?.id !== 'string' || !message.usage) continue;
    messages[message.id] = costOf(message.model, message.usage);
  }
}

/** The transcript and the ones of its subagents, in `<transcript without extension>/subagents/`. */
function files(transcript) {
  const folder = path.join(transcript.slice(0, transcript.length - path.extname(transcript).length), 'subagents');
  let names = [];
  try {
    names = fs.readdirSync(folder).filter((name) => name.endsWith('.jsonl'));
  } catch {
    // no subagents in this session
  }
  return [transcript, ...names.map((name) => path.join(folder, name))];
}

/**
 * Reads what is new into `state.offsets` and `state.messages` and returns the totals of the session.
 * `incomplete`: some tokens belong to a model without a listed price, so `usd` is only part of the spend.
 */
function readSpend(transcript, state) {
  if (transcript) {
    for (const file of files(transcript)) {
      try {
        const { lines, offset } = newLines(file, state.offsets[file] || 0);
        addLines(lines, state.messages);
        state.offsets[file] = offset;
      } catch {
        // not written yet or unreadable now: the next check reads it
      }
    }
  }
  const total = { usd: 0, tokens: 0, incomplete: false };
  for (const [usd, tokens, unpriced] of Object.values(state.messages)) {
    total.usd += usd;
    total.tokens += tokens;
    if (unpriced) total.incomplete = true;
  }
  return total;
}

module.exports = { priceFor, costOf, readSpend };
