#!/usr/bin/env node
// Capataz passive mode. As a hook (SessionStart, UserPromptSubmit, PostToolUse) it reads the event from stdin and, at
// most, answers with a suggestion to delegate; any error or a turned off mode ends in silence with exit code 0.
// `passive.js --mode on|off|status [--everywhere]` is the /capataz:passive command, the only writer of the configuration.
'use strict';

const fs = require('node:fs');
const path = require('node:path');

const disabledByEnv = () => process.env.CAPATAZ_PASSIVE === '0';

async function readStdin() {
  const chunks = [];
  for await (const chunk of process.stdin) chunks.push(chunk);
  return Buffer.concat(chunks).toString('utf8').replace(/^\uFEFF/, '');
}

async function hook() {
  // A Capataz worker is already the delegated side.
  if (disabledByEnv() || process.env.CAPATAZ_WORKER === '1') return;
  const input = JSON.parse(await readStdin());
  if (input.agent_id) return;
  const event = input.hook_event_name;
  if (!['SessionStart', 'UserPromptSubmit', 'PostToolUse'].includes(event)) return;

  const store = require('./lib/state.js');
  const file = store.sessionFile(input.session_id);
  if (!file) return;
  const now = Date.now();
  let state = store.loadSession(file);
  // Runs after every tool call: leave before loading anything else.
  if (event === 'PostToolUse' && state && now < state.nextCheckAt) return;

  const config = store.loadConfig();
  if (store.isOff(config, input.cwd || process.env.CLAUDE_PROJECT_DIR)) return;

  if (event === 'SessionStart') {
    if (!state) store.saveSession(file, store.newSession(now));
    store.pruneSessions(now, file);
    return;
  }

  state ??= store.newSession(now);
  // Claimed before the slow part, so tool calls that end together do not check (and suggest) twice.
  state.nextCheckAt = now + store.CHECK_EVERY_MS;
  store.saveSession(file, state);

  const spend = require('./lib/transcript.js').readSpend(input.transcript_path, state);
  const entries = await require('./lib/quota.js').fetchUsage();
  let text = null;
  if (entries) {
    const advice = require('./lib/advice.js').advise({
      now,
      spentUsd: spend.usd,
      incomplete: spend.incomplete,
      entries,
      config,
      lastAt: state.lastAt,
      lastUsd: state.lastUsd,
      warned: state.warned,
    });
    ({ text } = advice);
    Object.assign(state, { lastAt: advice.lastAt, lastUsd: advice.lastUsd, warned: advice.warned });
  }
  store.saveSession(file, state);
  if (text) {
    process.stdout.write(JSON.stringify({ hookSpecificOutput: { hookEventName: event, additionalContext: text } }));
  }
}

/** The repository that holds `dir`, else `dir`: the command may run from a subfolder of the project. */
function projectRoot(dir) {
  for (let current = dir; ; current = path.dirname(current)) {
    if (fs.existsSync(path.join(current, '.git'))) return current;
    if (current === path.dirname(current)) return dir;
  }
}

function mode(args) {
  const store = require('./lib/state.js');
  const everywhere = args.includes('--everywhere');
  const action = args.find((arg) => arg !== '--everywhere') || 'status';
  if (!['on', 'off', 'status'].includes(action)) {
    process.stdout.write('Usage: /capataz:passive [on|off|status] [--everywhere]\n');
    process.exitCode = 1;
    return;
  }

  const project = process.env.CLAUDE_PROJECT_DIR || projectRoot(process.cwd());
  if (action !== 'status') {
    const config = store.readConfig();
    const off = action === 'off';
    if (everywhere) {
      // Applies to every project: the choices made for single ones go away.
      config.off = off;
      config.projects = {};
    } else {
      const projects = { ...config.projects };
      const key = store.normalizeProject(project);
      delete projects[key];
      // An entry is only needed when the global switch or a parent folder says otherwise.
      if (store.isOff({ off: config.off, projects }, project) !== off) projects[key] = { off };
      config.projects = projects;
    }
    store.saveConfig(config);
  }

  const config = store.loadConfig();
  const word = (off) => (off ? 'off' : 'on');
  const here = disabledByEnv() ? 'off (CAPATAZ_PASSIVE=0)' : word(store.isOff(config, project));
  process.stdout.write(
    `Capataz passive mode: ${here} in ${project}\n`
    + `Everywhere else by default: ${word(config.off)}\n`
    + `Suggests delegating every US$ ${config.usdStep} of new spend, after ${config.minutes} minutes with at least US$ 1 new, `
    + `or when a Claude quota window passes ${config.quotaLowPercent}%.\n`
    + `Settings: ${store.configFile()}\n`,
  );
}

const at = process.argv.indexOf('--mode');
if (at < 0) {
  hook().catch(() => {});
} else {
  try {
    mode(process.argv.slice(at + 1));
  } catch (err) {
    process.stderr.write(`Capataz passive mode: ${err.message}\n`);
    process.exitCode = 1;
  }
}
