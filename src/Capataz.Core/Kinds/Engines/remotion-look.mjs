#!/usr/bin/env node
// One picture with nine frames of a scene, for the worker that wrote it to see its own work.
// node .capataz/look/look.mjs <scene file>     one scene, alone, with the length it has in timeline.json
// node .capataz/look/look.mjs --film           sixteen frames of the whole film
import { createRequire } from 'node:module';
import { spawnSync } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';

const GL = null; // set by Capataz to the renderer of the project
const cwd = process.cwd();
const folder = path.join('.capataz', 'look');
const SHEET = 'CapatazLookSheet';
const SCENE = 'CapatazLookScene';

function readJson(file) {
  try { return JSON.parse(fs.readFileSync(path.join(cwd, file), 'utf8')); } catch { return {}; }
}

// Same bundle as the CLI makes, so remotion.config counts here too.
function bundle(entry, outDir) {
  const cli = path.dirname(createRequire(path.join(cwd, 'package.json')).resolve('@remotion/cli/package.json'));
  const args = [path.join(cli, 'remotion-cli.js'), 'bundle', ...(entry ? [entry] : []), `--out-dir=${outDir}`];
  const run = spawnSync(process.execPath, args, { cwd, encoding: 'utf8', maxBuffer: 64 * 1024 * 1024 });
  if (run.error) throw run.error;
  if (run.status !== 0) {
    throw new Error(`the scene does not compile:\n${`${run.stdout}${run.stderr}`.replace(/\u001b\[[0-9;]*m/g, '').trim().slice(-2500)}`);
  }
  return outDir;
}

// The id of the scene in timeline.json: the one of the file name, or the longest that is part of it.
export function sceneOf(timeline, file) {
  const name = path.basename(file).replace(/\.[jt]sx?$/, '').toLowerCase();
  const plain = (text) => String(text).toLowerCase().replace(/[^a-z0-9]/g, '');
  const scenes = Array.isArray(timeline.scenes) ? timeline.scenes : [];
  return scenes.find((s) => plain(s.id) === plain(name))
    ?? scenes.filter((s) => plain(s.id) && plain(name).includes(plain(s.id))).sort((a, b) => b.id.length - a.id.length)[0]
    ?? null;
}

export function framesOf(length, count) {
  return [...new Set(Array.from({ length: count }, (_, i) => Math.round((i * (length - 1)) / (count - 1))))];
}

function entryFor(sceneFile, size) {
  const scene = sceneFile
    ? `import * as Scene from ${JSON.stringify(path.relative(path.join(cwd, folder), path.resolve(cwd, sceneFile)).replaceAll('\\', '/').replace(/\.[jt]sx?$/, ''))};
const exported = Scene as Record<string, unknown>;
const Component = (exported.default ?? Object.entries(exported).find(([name, value]) => /^[A-Z]/.test(name) && typeof value === 'function')?.[1]) as React.FC;`
    : 'const Component = null as unknown as React.FC;';
  return `// @ts-nocheck
import React from 'react';
import { AbsoluteFill, Composition, Img, registerRoot } from 'remotion';
${scene}
const Sheet: React.FC<any> = ({ shots, columns }) => (
  <AbsoluteFill style={{ background: '#ff00ff', display: 'grid', gridTemplateColumns: 'repeat(' + columns + ', 1fr)', gap: 4 }}>
    {shots.map((s) => (
      <div key={s.label} style={{ position: 'relative' }}>
        <Img src={s.src} style={{ width: '100%', display: 'block' }} />
        <span style={{ position: 'absolute', left: 0, bottom: 0, background: '#000', color: '#fff', font: '18px monospace', padding: '1px 6px' }}>{s.label}</span>
      </div>
    ))}
  </AbsoluteFill>
);
registerRoot(() => (
  <>
    ${sceneFile ? `<Composition id="${SCENE}" component={Component} durationInFrames={${size.frames}} fps={${size.fps}} width={${size.width}} height={${size.height}} />` : ''}
    <Composition id="${SHEET}" component={Sheet} defaultProps={{ shots: [], columns: 3 }} durationInFrames={1} fps={30} width={1920} height={1080}
      calculateMetadata={({ props }) => ({ height: Math.max(2, 2 * Math.round(((1920 / props.columns) * ${size.height / size.width} + 4) * Math.ceil(props.shots.length / props.columns) / 2)) })} />
  </>
));
`;
}

async function main() {
  const target = process.argv[2];
  if (!target) throw new Error('usage: node .capataz/look/look.mjs <scene file> | --film');
  const film = target === '--film';
  if (!film && !fs.existsSync(path.resolve(cwd, target))) throw new Error(`${target} does not exist`);

  const timeline = readJson('timeline.json');
  const fps = timeline.fps || 30;
  const scene = film ? null : sceneOf(timeline, target);
  const size = { fps, width: timeline.width || 1920, height: timeline.height || 1080, frames: Math.max(2, Math.round((scene?.duration || 6) * fps)) };

  const entry = path.join(folder, 'entry.tsx');
  fs.writeFileSync(path.join(cwd, entry), entryFor(film ? null : target, size));
  const temp = fs.mkdtempSync(path.join(os.tmpdir(), 'capataz-look-'));
  let browser = null;
  try {
    const { selectComposition, openBrowser, renderStill } = createRequire(path.join(cwd, 'package.json'))('@remotion/renderer');
    const own = bundle(entry, path.join(temp, 'own'));
    const serveUrl = film ? bundle(null, path.join(temp, 'film')) : own;
    const chromiumOptions = GL ? { gl: GL } : {};
    browser = await openBrowser('chrome', { chromiumOptions });
    const common = { chromiumOptions, puppeteerInstance: browser };
    const composition = await selectComposition({ serveUrl, id: film ? timeline.composition || 'Main' : SCENE, ...common });

    const errors = new Set();
    const shots = [];
    const columns = film ? 4 : 3;
    for (const frame of framesOf(composition.durationInFrames, film ? 16 : 9)) {
      const { buffer } = await renderStill({
        composition, serveUrl, frame, output: null, imageFormat: 'jpeg', scale: 1920 / columns / composition.width, ...common,
        onBrowserLog: (log) => { if (log.type === 'error') errors.add(log.text.slice(0, 300)); },
      });
      shots.push({ src: `data:image/jpeg;base64,${buffer.toString('base64')}`, label: `${(frame / composition.fps).toFixed(1)} s` });
    }

    const inputProps = { shots, columns };
    const sheet = await selectComposition({ serveUrl: own, id: SHEET, inputProps, ...common });
    const output = path.join(folder, `${film ? 'film' : path.basename(target).replace(/\.[jt]sx?$/, '')}.jpg`);
    await renderStill({ composition: sheet, serveUrl: own, output, imageFormat: 'jpeg', inputProps, overwrite: true, ...common });
    console.log(`Open this picture: ${output.replaceAll('\\', '/')} (${shots.length} frames, in order, ${(composition.durationInFrames / composition.fps).toFixed(1)} s)`);
    if (!film && !scene) console.log(`No scene of timeline.json matches ${target}: shown with 6 s.`);
    for (const error of [...errors].slice(0, 5)) console.log(`Error in the page: ${error}`);
  } finally {
    await browser?.close({ silent: true }).catch(() => {});
    fs.rmSync(temp, { recursive: true, force: true });
  }
}

main().then(() => process.exit(0), (error) => { console.log(`Could not draw it: ${error?.message || error}`); process.exit(1); });
