#!/usr/bin/env node
// Launcher for the Capataz MCP server of the plugin (and of the .mcpb bundle, which copies this file): finds the installed `capataz` command and runs `capataz mcp`, relaying its stdio.
// Neither carries a Capataz binary, so `capataz update` keeps working and both stay a few kilobytes.
'use strict';

const { spawn } = require('node:child_process');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');

const isWindows = process.platform === 'win32';
const exe = isWindows ? 'capataz.exe' : 'capataz';

/** Where the installers put the command, then every folder of the PATH. */
function candidates() {
  const list = [];
  if (process.env.CAPATAZ_EXE) list.push(process.env.CAPATAZ_EXE);
  if (isWindows) {
    const local = process.env.LOCALAPPDATA || path.join(os.homedir(), 'AppData', 'Local');
    list.push(path.join(local, 'Programs', 'Capataz', exe));
  } else {
    list.push(path.join(os.homedir(), '.local', 'bin', exe));
    list.push(path.join(os.homedir(), '.local', 'opt', 'capataz', exe));
  }
  for (const dir of (process.env.PATH || '').split(path.delimiter)) {
    if (dir) list.push(path.join(dir.replace(/^"|"$/g, ''), exe));
  }
  return list;
}

function findCapataz() {
  for (const file of candidates()) {
    try {
      if (fs.statSync(file).isFile()) return file;
    } catch {
      // not there: try the next one
    }
  }
  return null;
}

/** An unset user_config value may arrive empty or as the literal placeholder: drop it so Capataz uses its default. */
function cleanEnv(env) {
  const out = { ...env };
  for (const key of ['CAPATAZ_URL', 'CAPATAZ_TOKEN', 'CAPATAZ_EXE']) {
    const value = out[key];
    if (value === undefined) continue;
    if (value.trim() === '' || value.includes('${')) delete out[key];
  }
  return out;
}

const capataz = findCapataz();
if (!capataz) {
  process.stderr.write(
    'Capataz is not installed: the "capataz" command was not found. Install it from ' +
      'https://github.com/DaviLuisSantos/capataz#install and restart Claude.\n',
  );
  process.exit(1);
}

// Pipes, not 'inherit': Claude Desktop runs this script inside its own Electron process, whose stdin and stdout are
// not real file descriptors. An inherited stdin reaches capataz empty and it exits at once.
const child = spawn(capataz, ['mcp'], { stdio: ['pipe', 'pipe', 'pipe'], env: cleanEnv(process.env), windowsHide: true });
process.stdin.pipe(child.stdin);
child.stdout.pipe(process.stdout);
child.stderr.pipe(process.stderr);
child.stdin.on('error', () => {}); // capataz gone: the exit handler below ends this process
child.on('error', (err) => {
  process.stderr.write(`Could not start ${capataz}: ${err.message}\n`);
  process.exit(1);
});
child.on('exit', (code, signal) => {
  if (code !== 0) process.stderr.write(`capataz mcp exited (code ${code}, signal ${signal})\n`);
  process.exitCode = signal ? 1 : (code ?? 0);
});
// Exit only after the last answer is flushed to stdout.
child.on('close', () => process.exit(process.exitCode ?? 0));
for (const sig of ['SIGINT', 'SIGTERM']) process.on(sig, () => child.kill(sig));
