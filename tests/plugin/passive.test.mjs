import { test } from 'node:test';
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import fs from 'node:fs';
import http from 'node:http';
import os from 'node:os';
import path from 'node:path';
import { createRequire } from 'node:module';
import { fileURLToPath } from 'node:url';

const require = createRequire(import.meta.url);
const hooks = fileURLToPath(new URL('../../plugins/capataz/hooks/', import.meta.url));
const { readSpend, costOf, priceFor } = require(path.join(hooks, 'lib', 'transcript.js'));
const { advise } = require(path.join(hooks, 'lib', 'advice.js'));

const temp = (t) => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'capataz-passive-'));
  t.after(() => fs.rmSync(dir, { recursive: true, force: true }));
  return dir;
};

const line = (id, usage, model = 'claude-opus-5') =>
  `${JSON.stringify({ type: 'assistant', message: { id, model, usage } })}\n`;

const close = (actual, expected) => assert.ok(Math.abs(actual - expected) < 1e-9, `${actual} != ${expected}`);

test('counts each message once, reading only whole new lines', (t) => {
  const transcript = path.join(temp(t), 's.jsonl');
  const state = { offsets: {}, messages: {} };
  const second = line('b', { output_tokens: 1_000_000 });
  fs.writeFileSync(transcript, line('a', { output_tokens: 10 }) + line('a', { output_tokens: 1_000_000 })
    + second.slice(0, 20));

  close(readSpend(transcript, state).usd, 25);

  fs.appendFileSync(transcript, second.slice(20) + line('a', { output_tokens: 1_000_000 }));
  close(readSpend(transcript, state).usd, 50);

  // A smaller file is read again from the start; subagent transcripts add to the session.
  fs.writeFileSync(transcript, line('c', { input_tokens: 1_000_000 }));
  const subagents = path.join(path.dirname(transcript), 's', 'subagents');
  fs.mkdirSync(subagents, { recursive: true });
  fs.writeFileSync(path.join(subagents, 'agent-1.jsonl'), line('d', { input_tokens: 1_000_000 }));
  const total = readSpend(transcript, state);
  close(total.usd, 60);
  assert.equal(total.incomplete, false);
});

test('prices cache writes by duration and Haiku by prompt size; never estimates an unknown model', () => {
  const [usd] = costOf('claude-opus-4-8-20260101[1m]', {
    cache_creation_input_tokens: 2_000_000,
    cache_creation: { ephemeral_5m_input_tokens: 1_000_000, ephemeral_1h_input_tokens: 1_000_000 },
  });
  close(usd, 16.25);
  close(costOf('claude-haiku-5-5', { input_tokens: 100_000 })[0], 0.01);
  close(costOf('claude-haiku-5-5', { input_tokens: 100_001 })[0], 0.0500005);
  assert.equal(priceFor('claude-opus-9'), null);
  assert.deepEqual(costOf('claude-opus-9', { input_tokens: 5, output_tokens: 5 }), [0, 10, 1]);
});

const config = { minutes: 15, usdStep: 5, quotaLowPercent: 80 };
const entry = (id, workers, used, extra = {}) => ({
  id,
  active: true,
  blocked: false,
  checking: false,
  workers,
  windows: used === null ? [] : [{ label: '5 horas', usedPercent: used, resetsAt: '2030-01-01T05:00:00Z' }],
  ...extra,
});
const usage = (claudeUsed = 10, codex = entry('codex', ['codex'], 30)) => [entry('claude', ['claude'], claudeUsed), codex];
const input = (over) => ({ now: 0, spentUsd: 0, entries: usage(), config, lastAt: 0, lastUsd: 0, warned: {}, ...over });

test('suggests on new spend, on time with a dollar and once per quota window', () => {
  assert.equal(advise(input({ spentUsd: 4.9 })).text, null);
  const step = advise(input({ spentUsd: 5 }));
  assert.match(step.text, /about US\$ 5\.00 .*estimate, not a bill.*codex \(30% used\).*capataz_create_job.*testCommand/);
  assert.ok(step.text.length <= 500);
  assert.equal(step.lastUsd, 5);

  assert.equal(advise(input({ spentUsd: 0.9, now: 15 * 60000 })).text, null);
  assert.ok(advise(input({ spentUsd: 1, now: 15 * 60000 })).text);

  const crossed = advise(input({ entries: usage(81) }));
  assert.match(crossed.text, /5-hour 81%/);
  assert.equal(advise(input({ entries: usage(90), warned: crossed.warned })).text, null);
  const renewed = usage(90);
  renewed[0].windows[0].resetsAt = '2030-01-01T10:00:00Z';
  assert.ok(advise(input({ entries: renewed, warned: crossed.warned })).text);
});

test('stays quiet without a worker other than Claude that has headroom', () => {
  for (const codex of [
    entry('codex', ['codex'], 81),
    entry('codex', ['codex'], 10, { blocked: true }),
    entry('codex', ['codex'], 10, { active: false }),
    entry('codex', ['codex'], null, { checking: true }),
    entry('money', ['claude'], null),
  ]) {
    assert.equal(advise(input({ spentUsd: 100, entries: usage(10, codex) })).text, null, JSON.stringify(codex));
  }
});

async function server(t) {
  const fake = http.createServer((request, response) => {
    response.writeHead(request.url === '/usage' ? 200 : 404, { 'Content-Type': 'application/json' });
    response.end(JSON.stringify(usage()));
  });
  await new Promise((resolve) => fake.listen(0, '127.0.0.1', resolve));
  t.after(() => fake.close());
  return `http://127.0.0.1:${fake.address().port}`;
}

/** A session with US$ 25 already spent and a state folder of its own: nothing here touches ~/.claude. */
function session(t, url) {
  const dir = temp(t);
  const transcript = path.join(dir, 's.jsonl');
  fs.writeFileSync(transcript, line('a', { output_tokens: 1_000_000 }));
  const env = { ...process.env, CAPATAZ_PASSIVE_DIR: path.join(dir, 'state'), CAPATAZ_URL: url, HOME: dir, USERPROFILE: dir };
  for (const key of ['CAPATAZ_PASSIVE', 'CAPATAZ_WORKER', 'CAPATAZ_TOKEN', 'CLAUDE_PROJECT_DIR']) delete env[key];
  const event = { hook_event_name: 'UserPromptSubmit', session_id: 'abc', transcript_path: transcript, cwd: dir };
  return { dir, env, event };
}

function run(env, stdin, args = [], cwd = undefined) {
  return new Promise((resolve, reject) => {
    const child = spawn(process.execPath, [path.join(hooks, 'passive.js'), ...args], { env, cwd });
    let stdout = '';
    let stderr = '';
    child.stdout.on('data', (chunk) => (stdout += chunk));
    child.stderr.on('data', (chunk) => (stderr += chunk));
    child.stdin.on('error', () => {});
    child.on('error', reject);
    child.on('close', (code) => resolve({ code, stdout, stderr }));
    child.stdin.end(stdin);
  });
}

const silent = { code: 0, stdout: '', stderr: '' };

test('the hook answers with the suggestion, then waits before checking again', async (t) => {
  const { env, event } = session(t, await server(t));

  assert.deepEqual(await run(env, JSON.stringify({ ...event, hook_event_name: 'SessionStart' })), silent);
  const answer = await run(env, `\uFEFF${JSON.stringify(event)}`);
  const output = JSON.parse(answer.stdout).hookSpecificOutput;
  assert.equal(output.hookEventName, 'UserPromptSubmit');
  assert.match(output.additionalContext, /US\$ 25\.00/);
  assert.deepEqual(await run(env, JSON.stringify({ ...event, hook_event_name: 'PostToolUse' })), silent);
});

test('the hook is silent for workers, subagents, bad input, when turned off and without a server', async (t) => {
  const { env, event } = session(t, await server(t));
  const stdin = JSON.stringify(event);

  assert.deepEqual(await run({ ...env, CAPATAZ_WORKER: '1' }, stdin), silent);
  assert.deepEqual(await run({ ...env, CAPATAZ_PASSIVE: '0' }, stdin), silent);
  assert.deepEqual(await run(env, JSON.stringify({ ...event, agent_id: 'a1' })), silent);
  assert.deepEqual(await run(env, 'not json'), silent);
  assert.deepEqual(await run({ ...env, CAPATAZ_URL: 'http://127.0.0.1:1' }, stdin), silent);
  assert.deepEqual(await run({ ...env, CAPATAZ_URL: 'http://example.invalid' }, stdin), silent);
});

test('the command turns a project off and on again', async (t) => {
  const { dir, env, event } = session(t, await server(t));
  const inside = path.join(dir, 'src');
  fs.mkdirSync(inside);
  fs.mkdirSync(path.join(dir, '.git'));

  assert.match((await run(env, '', ['--mode', 'off'], inside)).stdout, /passive mode: off/);
  assert.deepEqual(await run(env, JSON.stringify(event)), silent);
  assert.match((await run(env, '', ['--mode', 'status'], dir)).stdout, /passive mode: off/);

  assert.match((await run(env, '', ['--mode', 'on'], dir)).stdout, /passive mode: on/);
  assert.match((await run(env, JSON.stringify(event))).stdout, /additionalContext/);
});
