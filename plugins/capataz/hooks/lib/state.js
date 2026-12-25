// Where passive mode keeps its files: the configuration (written only by the user's command) and one state per session.
'use strict';

const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');

const CHECK_EVERY_MS = 60 * 1000;
const KEEP_SESSIONS_MS = 14 * 24 * 60 * 60 * 1000;
const DEFAULTS = { minutes: 15, usdStep: 5, quotaLowPercent: 80 };

/** ~/.claude/capataz-passive; CAPATAZ_PASSIVE_DIR replaces it (tests). */
function home() {
  return process.env.CAPATAZ_PASSIVE_DIR || path.join(os.homedir(), '.claude', 'capataz-passive');
}

const configFile = () => path.join(home(), 'config.json');
const sessionsDir = () => path.join(home(), 'sessions');

/** The parsed JSON file, or null when it does not exist. An unreadable or broken file throws. */
function readJson(file) {
  let text;
  try {
    text = fs.readFileSync(file, 'utf8');
  } catch (err) {
    if (err.code === 'ENOENT') return null;
    throw err;
  }
  return JSON.parse(text.replace(/^\uFEFF/, ''));
}

function writeJson(file, value) {
  fs.mkdirSync(path.dirname(file), { recursive: true });
  const temp = `${file}.${process.pid}.tmp`;
  fs.writeFileSync(temp, JSON.stringify(value, null, 2));
  try {
    fs.renameSync(temp, file);
  } catch (err) {
    fs.rmSync(temp, { force: true });
    throw err;
  }
}

const isObject = (value) => value !== null && typeof value === 'object' && !Array.isArray(value);

/** The configuration as written, without the defaults: what the command changes and saves back. */
function readConfig() {
  const config = readJson(configFile());
  return isObject(config) ? config : {};
}

function loadConfig() {
  const config = readConfig();
  const result = { off: config.off === true, projects: isObject(config.projects) ? config.projects : {} };
  for (const [key, fallback] of Object.entries(DEFAULTS)) {
    const value = config[key];
    result[key] = Number.isFinite(value) && value > 0 ? value : fallback;
  }
  return result;
}

const saveConfig = (config) => writeJson(configFile(), config);

/** Absolute path with '/', no trailing one; lower case on Windows, where the file system ignores it. */
function normalizeProject(dir) {
  const full = path.resolve(dir).replace(/\\/g, '/').replace(/(.)\/+$/, '$1');
  return process.platform === 'win32' ? full.toLowerCase() : full;
}

/** The nearest folder of `dir` (itself or a parent) with its own entry decides; without one, the global switch does. */
function isOff(config, dir) {
  const projects = config.projects || {};
  let current = dir ? path.resolve(dir) : null;
  while (current) {
    const entry = projects[normalizeProject(current)];
    if (entry && typeof entry.off === 'boolean') return entry.off;
    const parent = path.dirname(current);
    current = parent === current ? null : parent;
  }
  return config.off === true;
}

/** The session id becomes a file name: anything else is refused. */
const sessionFile = (id) => (/^[A-Za-z0-9_-]{1,128}$/.test(id || '') ? path.join(sessionsDir(), `${id}.json`) : null);

function newSession(now) {
  return { createdAt: now, nextCheckAt: 0, lastAt: now, lastUsd: 0, warned: {}, offsets: {}, messages: {} };
}

/** The state of the session, or null when there is none yet. A broken one starts over. */
function loadSession(file) {
  try {
    const state = readJson(file);
    return isObject(state) && isObject(state.offsets) && isObject(state.messages) ? state : null;
  } catch {
    return null;
  }
}

const saveSession = (file, state) => writeJson(file, state);

/** Deletes the states not touched for 14 days, except `keep`. */
function pruneSessions(now, keep) {
  let names;
  try {
    names = fs.readdirSync(sessionsDir());
  } catch {
    return;
  }
  for (const name of names) {
    const file = path.join(sessionsDir(), name);
    if (file === keep) continue;
    try {
      if (now - fs.statSync(file).mtimeMs > KEEP_SESSIONS_MS) fs.unlinkSync(file);
    } catch {
      // in use or already gone: the next session tries again
    }
  }
}

module.exports = {
  CHECK_EVERY_MS,
  configFile,
  readConfig,
  loadConfig,
  saveConfig,
  normalizeProject,
  isOff,
  sessionFile,
  newSession,
  loadSession,
  saveSession,
  pruneSessions,
};
