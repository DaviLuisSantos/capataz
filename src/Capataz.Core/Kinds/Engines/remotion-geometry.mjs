import { AsyncLocalStorage } from 'node:async_hooks';
import { spawnSync } from 'node:child_process';
import fs from 'node:fs';
import { createRequire } from 'node:module';
import os from 'node:os';
import path from 'node:path';

const originalConsoleLog = console.log;

function emit(findings, exitCode = 0) {
  process.stdout.write(JSON.stringify({ findings }) + '\n');
  process.exitCode = exitCode;
}

// Which scene broke and when: without it, whoever repairs gets only "Cannot read properties of undefined". The names come
// from the page, up to where React's own functions begin.
function whereItBroke(err, frame) {
  const names = (err?.stackFrame ?? []).map((f) => f?.functionName || '');
  const react = names.indexOf('renderWithHooks');
  const own = names.slice(0, react < 0 ? 3 : react).filter(Boolean).slice(0, 4);
  return (own.length > 0 ? `, in ${own.join(' < ')}` : '')
    + (frame === null ? '' : `, drawing frame ${frame} of the film`);
}

function setupFinding(message) {
  return { severity: 'blocking', rule: 'setup', message };
}

function parseFramesFile(filePath) {
  const raw = fs.readFileSync(filePath, 'utf8');
  const parsed = JSON.parse(raw);
  const rawList = Array.isArray(parsed)
    ? parsed
    : Array.isArray(parsed?.samples)
      ? parsed.samples
      : Array.isArray(parsed?.frames)
        ? parsed.frames
        : [];

  const samples = rawList
    .map((entry) => {
      if (typeof entry === 'number' && Number.isFinite(entry)) {
        return { frame: Math.max(0, Math.round(entry)), seconds: null, sceneId: null, reason: null };
      }
      if (entry && typeof entry === 'object' && typeof entry.frame === 'number' && Number.isFinite(entry.frame)) {
        return {
          frame: Math.max(0, Math.round(entry.frame)),
          seconds: typeof entry.seconds === 'number' && Number.isFinite(entry.seconds) ? entry.seconds : null,
          sceneId: typeof entry.sceneId === 'string' ? entry.sceneId : null,
          reason: typeof entry.reason === 'string' ? entry.reason : null,
        };
      }
      return null;
    })
    .filter(Boolean);

  return {
    propsFile: parsed?.propsFile,
    fps: parsed?.fps,
    durationInFrames: parsed?.durationInFrames,
    width: typeof parsed?.width === 'number' && parsed.width > 0 ? parsed.width : null,
    height: typeof parsed?.height === 'number' && parsed.height > 0 ? parsed.height : null,
    samples,
  };
}

function findEntryPoint(cwd) {
  const candidates = [
    'src/index.ts',
    'src/index.tsx',
    'src/index.js',
    'src/index.jsx',
    'src/remotion/index.ts',
    'src/remotion/index.tsx',
  ];
  for (const rel of candidates) {
    const full = path.resolve(cwd, rel);
    if (fs.existsSync(full)) return full;
  }

  const pkgPath = path.join(cwd, 'package.json');
  if (fs.existsSync(pkgPath)) {
    try {
      const pkg = JSON.parse(fs.readFileSync(pkgPath, 'utf8'));
      if (typeof pkg.main === 'string') {
        const mainPath = path.resolve(cwd, pkg.main);
        if (fs.existsSync(mainPath)) return mainPath;
      }
    } catch {
      // Ignore malformed package.json here; bundler will report any problem.
    }
  }

  return null;
}

// The words of a title share one selector: without the text, one word that enters after another looks like a lasting defect.
// A letter is told by its place too: a word has more than one of the same.
const keyOf = (finding) =>
  `${finding.rule}|${finding.selector}|${finding.text}${finding.text?.length < 3 ? `|${Math.round(finding.x / 50)}` : ''}`;

// Only the CLI reads remotion.config.* (webpack override, publicDir, entry point...), and the stills stage renders with it.
// So the bundle measured here is made by it too: `remotion bundle` since 4.0.89, its config loader before that.
async function bundleProject(cwd, outDir) {
  const cliPackage = createRequire(path.join(cwd, 'package.json')).resolve('@remotion/cli/package.json');
  const cliDir = path.dirname(cliPackage);

  if (fs.existsSync(path.join(cliDir, 'dist', 'bundle.js'))) {
    const args = [path.join(cliDir, 'remotion-cli.js'), 'bundle', `--out-dir=${outDir}`];
    const run = spawnSync(process.execPath, args, { cwd, encoding: 'utf8', maxBuffer: 64 * 1024 * 1024 });
    if (run.error) throw run.error;
    if (run.status !== 0) {
      const output = `${run.stdout}${run.stderr}`.replace(/\u001b\[[0-9;]*m/g, '').trim();
      throw new Error(`remotion bundle failed: ${output.slice(-2000)}`);
    }
    return outDir;
  }

  const fromCli = createRequire(cliPackage);
  await fromCli(cliDir).CliInternals.loadConfig(cwd);
  const { ConfigInternals } = fromCli('@remotion/cli/config');

  const configured = ConfigInternals.getEntryPoint();
  const entryPoint = configured ? path.resolve(cwd, configured) : findEntryPoint(cwd);
  if (!entryPoint) throw new Error('Could not find a Remotion entry point (expected src/index.ts, src/index.tsx, or remotion.config.*).');

  return fromCli('@remotion/bundler').bundle({
    entryPoint,
    outDir,
    rootDir: cwd,
    publicDir: ConfigInternals.getPublicDir(),
    webpackOverride: ConfigInternals.getWebpackOverrideFn(),
    onProgress: () => {},
  });
}

// The component of each scene, by the name it has in its file: src/scenes/S1Opening.tsx gives S1Opening.
function sceneComponents(cwd) {
  const plain = (name) => name.toLowerCase().replace(/[^a-z0-9]/g, '');
  const names = new Set();
  const src = path.join(cwd, 'src');
  if (!fs.existsSync(src)) return [];
  for (const rel of fs.readdirSync(src, { recursive: true }).map(String)) {
    const parts = rel.split(/[\\/]/);
    if (!parts.slice(0, -1).includes('scenes') || !/\.[jt]sx$/.test(rel)) continue;
    const text = fs.readFileSync(path.join(src, rel), 'utf8');
    const file = plain(parts.at(-1).replace(/\.[jt]sx$/, ''));
    const exported = [...text.matchAll(/export\s+(?:default\s+)?(?:const|function)\s+([A-Z]\w*)/g)].map((m) => m[1]);
    for (const name of exported.length === 1 ? exported : exported.filter((n) => plain(n) === file)) names.add(name);
  }
  return [...names];
}

// The frame of the film where the clock of each mounted scene starts, read from the sequence that holds it.
function sceneStartsInPage(names) {
  const wanted = new Set(names);
  const found = [];
  const container = [...document.querySelectorAll('*')].find((el) => Object.keys(el).some((k) => k.startsWith('__reactContainer$')));
  if (!container) return found;
  const pending = [[container[Object.keys(container).find((k) => k.startsWith('__reactContainer$'))], 0]];
  while (pending.length > 0) {
    let [fiber, start] = pending.pop();
    if (fiber.sibling) pending.push([fiber.sibling, start]);
    const value = fiber.memoizedProps?.value;
    if (typeof value?.cumulatedFrom === 'number' && typeof value.relativeFrom === 'number') start = value.cumulatedFrom + value.relativeFrom;
    const type = fiber.type?.type ?? fiber.type;
    if (typeof type === 'function' && wanted.has(type.displayName || type.name)) found.push({ name: type.displayName || type.name, start });
    if (fiber.child) pending.push([fiber.child, start]);
  }
  return found;
}

// A scene mounted again, in another <Sequence>, begins from its first frame in the middle of the film.
function restartedScenes(startsByFrame, fps) {
  const findings = [];
  const last = new Map();
  let before = null;
  for (const frame of [...startsByFrame.keys()].sort((a, b) => a - b)) {
    for (const { name, start } of startsByFrame.get(frame)) {
      const known = last.get(name);
      // Seen in the frame before this one, or in this very one: a scene the film comes back to later may start over.
      if (known && known.start !== start && (known.frame === frame || known.frame === before) && !findings.some((f) => f.selector === name)) {
        const again = Math.max(known.start, start);
        findings.push({
          severity: 'blocking',
          rule: 'restarted',
          message: `${name} starts over at frame ${again}, in the middle of the film: it is mounted a second time in another <Sequence>, where useCurrentFrame() is 0 again, so the picture jumps back to its first frame. Mount each scene once, in one <Sequence> that lasts from its entrance to the end of its exit, and make the transition in a wrapper whose style depends on the frame.`,
          selector: name,
          timeSeconds: Number((again / fps).toFixed(3)),
        });
      }
      last.set(name, { frame, start });
    }
    before = frame;
  }
  return findings;
}

async function inspectDomInPage({ canvasWidth, canvasHeight, timeSeconds, photoData }) {
  const findings = [];
  const IGNORED_TAGS = new Set(['SCRIPT', 'STYLE', 'NOSCRIPT', 'TEMPLATE', 'HEAD', 'META', 'LINK', 'TITLE']);
  const OVERFLOW_TOLERANCE = 1;
  const CLIP_TOLERANCE = 1;
  const fontFloor = 28 * (canvasHeight / 1080);

  function parseRgba(value) {
    if (!value || value === 'transparent') return { r: 0, g: 0, b: 0, a: 0 };
    const match = value.match(/rgba?\(\s*([\d.]+)[,\s]+([\d.]+)[,\s]+([\d.]+)(?:[,\s/]+([\d.]+%?))?\s*\)/i);
    if (!match) return null;
    let alpha = 1;
    if (match[4] !== undefined) {
      alpha = match[4].endsWith('%') ? parseFloat(match[4]) / 100 : parseFloat(match[4]);
    }
    return {
      r: Math.max(0, Math.min(255, parseFloat(match[1]))),
      g: Math.max(0, Math.min(255, parseFloat(match[2]))),
      b: Math.max(0, Math.min(255, parseFloat(match[3]))),
      a: Math.max(0, Math.min(1, Number.isFinite(alpha) ? alpha : 1)),
    };
  }

  function compositeOver(fg, bg) {
    const a = fg.a + bg.a * (1 - fg.a);
    if (a <= 0) return { r: 0, g: 0, b: 0, a: 0 };
    return {
      r: (fg.r * fg.a + bg.r * bg.a * (1 - fg.a)) / a,
      g: (fg.g * fg.a + bg.g * bg.a * (1 - fg.a)) / a,
      b: (fg.b * fg.a + bg.b * bg.a * (1 - fg.a)) / a,
      a,
    };
  }

  function srgbToLinear(channel) {
    const v = channel / 255;
    return v <= 0.03928 ? v / 12.92 : Math.pow((v + 0.055) / 1.055, 2.4);
  }

  function luminance(rgb) {
    return 0.2126 * srgbToLinear(rgb.r) + 0.7152 * srgbToLinear(rgb.g) + 0.0722 * srgbToLinear(rgb.b);
  }

  function contrastRatio(c1, c2) {
    const l1 = luminance(c1);
    const l2 = luminance(c2);
    return (Math.max(l1, l2) + 0.05) / (Math.min(l1, l2) + 0.05);
  }

  function selectorFor(el) {
    if (el.id) return `#${el.id}`;
    const tag = el.tagName.toLowerCase();
    const classes = Array.from(el.classList || []).filter((c) => c && !c.startsWith('__remotion')).slice(0, 2);
    const part = classes.length > 0 ? `${tag}.${classes.join('.')}` : tag;
    let ancestor = el.parentElement;
    while (ancestor && !ancestor.id) ancestor = ancestor.parentElement;
    return ancestor?.id ? `#${ancestor.id} ${part}` : part;
  }

  function effectiveOpacity(el) {
    let opacity = 1;
    let cur = el;
    while (cur && cur.nodeType === 1) {
      const style = window.getComputedStyle(cur);
      if (style.display === 'none' || style.visibility === 'hidden' || style.visibility === 'collapse') return 0;
      const own = parseFloat(style.opacity);
      if (Number.isFinite(own)) opacity *= own;
      if (opacity <= 0.05) return 0;
      cur = cur.parentElement;
    }
    return opacity;
  }

  function effectiveScale(el) {
    let sx = 1;
    let sy = 1;
    let cur = el;
    while (cur && cur.nodeType === 1) {
      const transform = window.getComputedStyle(cur).transform;
      if (transform && transform !== 'none') {
        try {
          const m = new DOMMatrix(transform);
          sx *= Math.hypot(m.a, m.b);
          sy *= Math.hypot(m.c, m.d);
        } catch {
          // Ignore unparseable transforms.
        }
      }
      cur = cur.parentElement;
    }
    return Math.min(sx, sy);
  }

  function resolveBackground(el) {
    const layers = [];
    let hasUnresolvedImage = false;
    let cur = el;
    while (cur && cur.nodeType === 1) {
      const style = window.getComputedStyle(cur);
      const bg = parseRgba(style.backgroundColor);
      const ownOpacity = parseFloat(style.opacity);
      const alphaScale = Number.isFinite(ownOpacity) ? ownOpacity : 1;
      if (bg && bg.a > 0) {
        layers.push({ r: bg.r, g: bg.g, b: bg.b, a: bg.a * alphaScale });
        if (bg.a * alphaScale >= 0.999) break;
      }
      if (style.backgroundImage && style.backgroundImage !== 'none') {
        hasUnresolvedImage = true;
      }
      cur = cur.parentElement;
    }
    if (layers.length === 0 && hasUnresolvedImage) {
      return null;
    }
    if (hasUnresolvedImage && layers.every((l) => l.a < 0.999)) {
      return null;
    }
    let acc = { r: 255, g: 255, b: 255, a: 1 };
    for (let i = layers.length - 1; i >= 0; i--) {
      acc = compositeOver(layers[i], acc);
    }
    return acc;
  }

  function hasDirectText(el) {
    for (const node of el.childNodes) {
      if (node.nodeType === 3 && node.textContent && node.textContent.trim().length > 0) {
        return true;
      }
    }
    return false;
  }

  function boxOf(rect) {
    return {
      x: Math.round(rect.left),
      y: Math.round(rect.top),
      width: Math.round(rect.width),
      height: Math.round(rect.height),
    };
  }

  // The boxes the letters themselves fill, one per line. The box of the element has the leading in it: the lines of a tight
  // title share some of that without a letter touching another.
  const pen = document.createElement('canvas').getContext('2d');
  function inkOf(el, style, rect) {
    const lines = [];
    for (const node of el.childNodes) {
      const raw = node.nodeType === 3 ? node.textContent.trim() : '';
      if (!raw) continue;
      pen.font = `${style.fontStyle} ${style.fontWeight} ${style.fontSize} ${style.fontFamily}`;
      const m = pen.measureText(style.textTransform === 'uppercase' ? raw.toUpperCase() : raw);
      const full = m.fontBoundingBoxAscent + m.fontBoundingBoxDescent;
      const above = full > 0 ? (m.fontBoundingBoxAscent - m.actualBoundingBoxAscent) / full : 0;
      const below = full > 0 ? (m.fontBoundingBoxDescent - m.actualBoundingBoxDescent) / full : 0;
      const range = document.createRange();
      range.selectNodeContents(node);
      for (const r of range.getClientRects()) {
        if (r.width <= 0.5 || r.height <= 0.5) continue;
        lines.push({ left: r.left, right: r.right, top: r.top + r.height * above, bottom: r.bottom - r.height * below });
      }
    }
    return lines.length > 0 ? lines : [rect];
  }

  // What a canvas, a picture or a gradient shows has no color in the DOM: it is read from the photo of the frame without its letters.
  const photo = await readPhoto();
  async function readPhoto() {
    if (!photoData) return null;
    const image = new Image();
    image.src = `data:image/jpeg;base64,${photoData}`;
    await image.decode();
    const copy = document.createElement('canvas');
    copy.width = image.naturalWidth;
    copy.height = image.naturalHeight;
    const context = copy.getContext('2d', { willReadFrequently: true });
    context.drawImage(image, 0, 0);
    return context.getImageData(0, 0, copy.width, copy.height);
  }

  function pixelAt(x, y) {
    const px = Math.floor((x / canvasWidth) * photo.width);
    const py = Math.floor((y / canvasHeight) * photo.height);
    if (px < 0 || py < 0 || px >= photo.width || py >= photo.height) return null;
    const i = (py * photo.width + px) * 4;
    return { r: photo.data[i], g: photo.data[i + 1], b: photo.data[i + 2], a: 1 };
  }

  // Whether a picture shows through behind this point of the text, with no solid panel in between.
  function overPicture(el, x, y) {
    const stack = document.elementsFromPoint(x, y);
    const from = stack.indexOf(el);
    if (from < 0) return false;
    for (const under of stack.slice(from)) {
      const opacity = effectiveOpacity(under);
      if (opacity <= 0) continue;
      const style = window.getComputedStyle(under);
      if (['CANVAS', 'IMG', 'VIDEO'].includes(under.tagName) || (style.backgroundImage && style.backgroundImage !== 'none')) return true;
      if ((parseRgba(style.backgroundColor)?.a ?? 0) * opacity >= 0.999) return false;
    }
    return false;
  }

  // How much of a text over a picture cannot be told from it; null when the text is not over one.
  function lostOver(item, fg, threshold) {
    if (!photo) return null;
    let seen = 0;
    let lost = 0;
    for (const line of item.ink) {
      for (let column = 0; column < 16; column++) {
        for (const row of [0.25, 0.5, 0.75]) {
          const x = line.left + ((column + 0.5) / 16) * (line.right - line.left);
          const y = line.top + row * (line.bottom - line.top);
          const back = overPicture(item.el, x, y) ? pixelAt(x, y) : null;
          if (!back) continue;
          seen++;
          if (contrastRatio(compositeOver(fg, back), back) < threshold) lost++;
        }
      }
    }
    return seen > 0 ? lost / seen : null;
  }

  // elementsFromPoint leaves out what takes no clicks, which is most of a film.
  const clickable = document.createElement('style');
  clickable.textContent = '* { pointer-events: auto !important; }';
  document.head.appendChild(clickable);

  // The solid color an element paints; null for one that lets what is behind it show.
  const fills = new Map();
  function fillOf(el) {
    if (!fills.has(el)) {
      const color = parseRgba(window.getComputedStyle(el).backgroundColor);
      fills.set(el, color && color.a * effectiveOpacity(el) >= 0.9 ? { ...color, a: 1 } : null);
    }
    return fills.get(el);
  }

  // The panels, other than the ones it is in, that a text meets: how much of it each one hides, or is behind it.
  function panelsMet(item) {
    const met = new Map();
    let seen = 0;
    for (const line of item.ink) {
      for (let column = 0; column < 24; column++) {
        for (const row of [0.2, 0.5, 0.8]) {
          const stack = document.elementsFromPoint(
            line.left + ((column + 0.5) / 24) * (line.right - line.left), line.top + row * (line.bottom - line.top));
          const own = stack.indexOf(item.el);
          if (own < 0) continue;
          seen++;
          for (let i = 0; i < stack.length; i++) {
            if (i === own || stack[i].contains(item.el) || item.el.contains(stack[i])) {
              // What is behind the panel the text is in does not touch it.
              if (i > own && fillOf(stack[i])) break;
              continue;
            }
            if (!fillOf(stack[i])) continue;
            const panel = met.get(stack[i]) ?? { el: stack[i], hides: 0, holds: 0 };
            if (i < own) panel.hides++;
            else panel.holds++;
            met.set(stack[i], panel);
            if (i > own) break;
          }
        }
      }
    }
    return [...met.values()].map((p) => ({ ...p, hides: p.hides / seen, holds: p.holds / seen }));
  }

  const root = document.getElementById('__remotion-root') || document.body;
  const textItems = [];
  let text = '';
  const report = (finding) => findings.push({ ...finding, message: `${finding.message} Text: "${text}".`, text });
  const walker = document.createTreeWalker(root, NodeFilter.SHOW_ELEMENT);
  let node = walker.nextNode();
  while (node) {
    if (!IGNORED_TAGS.has(node.tagName) && hasDirectText(node)) {
      const opacity = effectiveOpacity(node);
      if (opacity > 0.05) {
        const rect = node.getBoundingClientRect();
        if (rect.width > 0.5 && rect.height > 0.5) {
          const style = window.getComputedStyle(node);
          textItems.push({
            el: node,
            rect,
            ink: inkOf(node, style, rect),
            style,
            opacity,
            selector: selectorFor(node),
            text: node.textContent.trim().replace(/\s+/g, ' ').slice(0, 40),
            allowOverflow: Boolean(node.closest('[data-layout-allow-overflow]')),
          });
        }
      }
    }
    node = walker.nextNode();
  }

  for (const item of textItems) {
    const { el, rect, style, opacity, selector, allowOverflow } = item;
    text = item.text;
    const box = boxOf(rect);

    // 1. overflow: extends beyond the composition canvas
    if (!allowOverflow) {
      const outLeft = rect.left < -OVERFLOW_TOLERANCE;
      const outTop = rect.top < -OVERFLOW_TOLERANCE;
      const outRight = rect.right > canvasWidth + OVERFLOW_TOLERANCE;
      const outBottom = rect.bottom > canvasHeight + OVERFLOW_TOLERANCE;
      if (outLeft || outTop || outRight || outBottom) {
        const sides = [outLeft && 'left', outTop && 'top', outRight && 'right', outBottom && 'bottom'].filter(Boolean);
        report({
          severity: 'blocking',
          rule: 'overflow',
          message: `${selector} overflows the ${canvasWidth}x${canvasHeight} frame on the ${sides.join(', ')} edge.`,
          selector,
          timeSeconds,
          ...box,
        });
      }

      // 2. clipped: extends past an overflow: hidden/clip box (self or ancestor)
      const selfClipX = style.overflowX === 'hidden' || style.overflowX === 'clip';
      const selfClipY = style.overflowY === 'hidden' || style.overflowY === 'clip';
      let reportedClipped = false;
      if ((selfClipX && el.scrollWidth > el.clientWidth + 2) || (selfClipY && el.scrollHeight > el.clientHeight + 2)) {
        reportedClipped = true;
        report({
          severity: 'blocking',
          rule: 'clipped',
          message: `${selector} is clipped by its own overflow: ${style.overflowX}/${style.overflowY} (${el.scrollWidth}x${el.scrollHeight} inside ${el.clientWidth}x${el.clientHeight}).`,
          selector,
          timeSeconds,
          ...box,
        });
      }
      if (!reportedClipped) {
        let ancestor = el.parentElement;
        while (ancestor && ancestor !== document.documentElement) {
          const aStyle = window.getComputedStyle(ancestor);
          const clipX = aStyle.overflowX === 'hidden' || aStyle.overflowX === 'clip';
          const clipY = aStyle.overflowY === 'hidden' || aStyle.overflowY === 'clip';
          if (clipX || clipY) {
            const aRect = ancestor.getBoundingClientRect();
            const clippedX = clipX && (rect.left < aRect.left - CLIP_TOLERANCE || rect.right > aRect.right + CLIP_TOLERANCE);
            const clippedY = clipY && (rect.top < aRect.top - CLIP_TOLERANCE || rect.bottom > aRect.bottom + CLIP_TOLERANCE);
            if (clippedX || clippedY) {
              report({
                severity: 'blocking',
                rule: 'clipped',
                message: `${selector} is clipped by ancestor ${selectorFor(ancestor)} (overflow: hidden).`,
                selector,
                timeSeconds,
                ...box,
              });
              break;
            }
          }
          ancestor = ancestor.parentElement;
        }
      }
    }

    // A panel laid over a part of the text, or one whose edge runs through it
    const panels = panelsMet(item);
    const under = panels.find((p) => p.holds > 0.92);
    if (!allowOverflow && opacity >= 0.5) {
      const own = under ? fillOf(under.el) : resolveBackground(el);
      const over = panels.find((p) => p.hides >= 0.08 && p.hides <= 0.92);
      const crossed = panels.find((p) => p.holds >= 0.08 && p.holds <= 0.92 && own && contrastRatio(fillOf(p.el), own) >= 1.3);
      if (over || crossed) {
        const { el: panel, hides, holds } = over ?? crossed;
        const b = boxOf(panel.getBoundingClientRect());
        report({
          severity: 'blocking',
          rule: 'covered',
          message: over
            ? `${selector} is partly hidden: ${Math.round(hides * 100)}% of it is behind the panel ${selectorFor(panel)} at ${b.x},${b.y} (${b.width}x${b.height}).`
            : `${selector} runs over the edge of the panel ${selectorFor(panel)} at ${b.x},${b.y} (${b.width}x${b.height}): ${Math.round(holds * 100)}% of it is on the panel and the rest is outside.`,
          selector,
          timeSeconds,
          ...box,
        });
      }
    }

    // A text pushed against one side of its panel. A label that fits tight on both sides is a label.
    const baseFontPx = parseFloat(style.fontSize);
    const scale = effectiveScale(el);
    const effectiveFontPx = Number.isFinite(baseFontPx) ? baseFontPx * scale : 0;
    if (!allowOverflow && opacity >= 0.5) {
      let holder = under?.el ?? el;
      while (holder && !fillOf(holder)) holder = holder.parentElement;
      const p = holder?.getBoundingClientRect();
      if (p && (p.width < canvasWidth * 0.98 || p.height < canvasHeight * 0.98)) {
        const top = Math.min(...item.ink.map((l) => l.top)) - p.top;
        const bottom = p.bottom - Math.max(...item.ink.map((l) => l.bottom));
        const left = Math.min(...item.ink.map((l) => l.left)) - p.left;
        const right = p.right - Math.max(...item.ink.map((l) => l.right));
        const [x, y] = [(rect.left + rect.right) / 2, (rect.top + rect.bottom) / 2];
        for (const [side, gap, other, outX, outY] of [
          ['top', top, bottom, x, p.top - 3], ['bottom', bottom, top, x, p.bottom + 3],
          ['left', left, right, p.left - 3, y], ['right', right, left, p.right + 3, y]]) {
          if (gap < -1 || gap >= 0.2 * effectiveFontPx || other < effectiveFontPx) continue;
          // A box of the color of what is around it has no edge to be seen.
          const around = document.elementsFromPoint(outX, outY).find((e) => fillOf(e));
          if (!around || around === holder || contrastRatio(fillOf(around), fillOf(holder)) < 1.15) continue;
          report({
            severity: 'blocking',
            rule: 'at_edge',
            message: `${selector} touches the ${side} edge of its panel ${selectorFor(holder)}: ${Math.max(0, Math.round(gap))}px from it, and ${Math.round(other)}px on the opposite side. Leave at least half of the size of the letters.`,
            selector,
            timeSeconds,
            ...box,
          });
          break;
        }
      }
    }

    // 4. text_below_floor: 28px scaled for 1080p
    if (effectiveFontPx > 0 && effectiveFontPx < fontFloor - 0.5) {
      report({
        severity: 'blocking',
        rule: 'text_below_floor',
        message: `${selector} has effective font size ${effectiveFontPx.toFixed(1)}px, below the ${fontFloor.toFixed(1)}px minimum (28px at 1080p).`,
        selector,
        timeSeconds,
        ...box,
      });
    }

    // 5. contrast: WCAG AA (4.5:1 normal text, 3:1 large text)
    const fgRaw = parseRgba(style.color);
    const bg = under ? fillOf(under.el) : resolveBackground(el);
    const weight = parseInt(style.fontWeight, 10) || (style.fontWeight === 'bold' ? 700 : 400);
    const isLarge = effectiveFontPx >= 24 || (weight >= 700 && effectiveFontPx >= 18.67);
    const threshold = isLarge ? 3.0 : 4.5;
    const lost = fgRaw ? lostOver(item, { ...fgRaw, a: fgRaw.a * opacity }, threshold) : null;
    if (lost !== null) {
      if (lost >= 0.2) {
        report({
          severity: 'blocking',
          rule: 'contrast',
          message: `${selector} is lost over the picture behind it: ${Math.round(lost * 100)}% of it has a contrast below ${threshold.toFixed(1)}:1.`,
          selector,
          timeSeconds,
          ...box,
        });
      }
    } else if (fgRaw && bg) {
      const fg = compositeOver({ r: fgRaw.r, g: fgRaw.g, b: fgRaw.b, a: fgRaw.a * opacity }, bg);
      const ratio = contrastRatio(fg, bg);
      if (ratio < threshold) {
        report({
          severity: 'blocking',
          rule: 'contrast',
          message: `${selector} has WCAG contrast ratio ${ratio.toFixed(2)}:1, below AA ${threshold.toFixed(1)}:1 (${isLarge ? 'large' : 'normal'} text).`,
          selector,
          timeSeconds,
          ...box,
        });
      }
    }
  }

  // A panel with nothing on it: a slab over the scene, which the viewer takes for an error.
  const paints = (el) => {
    if (effectiveOpacity(el) <= 0.05) return false;
    const style = window.getComputedStyle(el);
    return ['CANVAS', 'IMG', 'VIDEO'].includes(el.tagName) || el instanceof SVGGeometryElement || hasDirectText(el)
      || (parseRgba(style.backgroundColor)?.a ?? 0) > 0.05 || (style.backgroundImage && style.backgroundImage !== 'none')
      || ['Top', 'Right', 'Bottom', 'Left'].some((side) => parseFloat(style[`border${side}Width`]) > 0 && (parseRgba(style[`border${side}Color`])?.a ?? 0) > 0.05);
  };
  for (const panel of root.querySelectorAll('*')) {
    const fill = IGNORED_TAGS.has(panel.tagName) || panel.closest('[data-layout-allow-overflow]') ? null : fillOf(panel);
    if (!fill) continue;
    const r = panel.getBoundingClientRect();
    const left = Math.max(0, r.left);
    const top = Math.max(0, r.top);
    const width = Math.min(canvasWidth, r.right) - left;
    const height = Math.min(canvasHeight, r.bottom) - top;
    // Smaller is a detail; of the width or the height of the frame, it is a field, a band or a mask.
    if (width <= 0 || height <= 0 || width * height < 0.12 * canvasWidth * canvasHeight) continue;
    if (width >= 0.95 * canvasWidth || height >= 0.95 * canvasHeight) continue;
    let own = 0;
    let seen = 0;
    for (let column = 0; column < 32; column++) {
      for (let row = 0; row < 18; row++) {
        const stack = document.elementsFromPoint(left + ((column + 0.5) / 32) * width, top + ((row + 0.5) / 18) * height);
        if (!stack.includes(panel)) continue;
        seen++;
        const first = stack.find(paints);
        if (first === panel || (first && fillOf(first) && !hasDirectText(first) && contrastRatio(fillOf(first), fill) < 1.15)) own++;
      }
    }
    if (seen === 0 || own < 0.985 * seen) continue;
    // A detail too small for the points above, as the buttons of a window, still says what the panel is.
    const shown = (e) => {
      const box = e.getBoundingClientRect();
      const [x, y] = [(box.left + box.right) / 2, (box.top + box.bottom) / 2];
      if (x <= left || x >= left + width || y <= top || y >= top + height || e.contains(panel) || !paints(e)) return false;
      if (fillOf(e) && !hasDirectText(e) && contrastRatio(fillOf(e), fill) < 1.15) return false;
      return document.elementsFromPoint(x, y).find(paints) === e;
    };
    if ([...root.querySelectorAll('*')].some(shown)) continue;
    const behind = document.elementsFromPoint(left + width / 2, top + height / 2).find((e) => e !== panel && !panel.contains(e) && !(fillOf(e) && contrastRatio(fillOf(e), fill) < 1.15) && paints(e));
    if (!behind) continue;
    findings.push({
      severity: 'blocking',
      rule: 'empty_panel',
      message: `${selectorFor(panel)} is an empty panel of ${Math.round(width)}x${Math.round(height)}px: nothing is drawn on it, and it hides what is behind. What the shot says goes on it, over it in the order of the elements (HTML covers the whole canvas of a 3D scene), from the frame where it comes in; or take it out.`,
      selector: selectorFor(panel),
      timeSeconds,
      ...boxOf({ left, top, width, height }),
    });
    break;
  }

  clickable.remove();

  // 3. overlap: the letters of non-ancestor visible texts intersecting meaningfully
  for (let i = 0; i < textItems.length; i++) {
    for (let j = i + 1; j < textItems.length; j++) {
      const a = textItems[i];
      const b = textItems[j];
      if (a.el.contains(b.el) || b.el.contains(a.el)) continue;
      let worst = null;
      for (const p of a.ink) {
        for (const q of b.ink) {
          const x = Math.max(p.left, q.left);
          const y = Math.max(p.top, q.top);
          const w = Math.min(p.right, q.right) - x;
          const h = Math.min(p.bottom, q.bottom) - y;
          if (w <= 2 || h <= 2 || (worst && w * h <= worst.w * worst.h)) continue;
          const area = Math.min((p.right - p.left) * (p.bottom - p.top), (q.right - q.left) * (q.bottom - q.top));
          if (w * h >= 0.04 * area) worst = { x, y, w, h };
        }
      }
      if (worst) {
        text = `${a.text} / ${b.text}`;
        report({
          severity: 'blocking',
          rule: 'overlap',
          message: `${a.selector} overlaps ${b.selector} (${Math.round(worst.w)}x${Math.round(worst.h)}px).`,
          selector: a.selector,
          timeSeconds,
          x: Math.round(worst.x),
          y: Math.round(worst.y),
          width: Math.round(worst.w),
          height: Math.round(worst.h),
        });
      }
    }
  }

  return findings;
}

// The frame without its letters, at half its size, in base64; null when nothing in it hides its colors from the DOM.
async function photograph(page, width, height) {
  const hide = 'capataz-no-letters';
  const needed = await page.evaluate((id) => {
    if (!document.querySelector('canvas, img, video')) return false;
    const style = document.createElement('style');
    style.id = id;
    style.textContent =
      '* { color: transparent !important; -webkit-text-fill-color: transparent !important; -webkit-text-stroke-color: transparent !important; text-shadow: none !important; }';
    document.head.appendChild(style);
    return true;
  }, hide);
  if (!needed) return null;
  try {
    const answer = await page._client().send('Page.captureScreenshot', {
      format: 'jpeg',
      quality: 85,
      clip: { x: 0, y: 0, width, height, scale: 0.5 },
      captureBeyondViewport: true,
      fromSurface: true,
    });
    return (answer?.value ?? answer)?.data || null;
  } catch {
    // Without a photo only what the DOM says is judged: this part of the browser changes between Remotion versions.
    return null;
  } finally {
    await page.evaluate((id) => document.getElementById(id)?.remove(), hide);
  }
}

// renderStill does what the bundle needs to show a frame (composition mode, seek, delayRender, fonts), through an internal
// protocol that changes between Remotion versions. So the page is never driven here: the DOM is read just before
// renderStill closes the page it opened in our browser. Several are drawn at once: the store says whose page each one is.
function inspectPagesOnClose(browser) {
  const newPage = browser.newPage.bind(browser);
  const hooks = new AsyncLocalStorage();
  browser.newPage = async (...args) => {
    const hook = hooks.getStore();
    const page = await newPage(...args);
    const close = page.close.bind(page);
    page.close = async (...closeArgs) => {
      if (hook && !hook.result) {
        // Kept, never thrown here: Remotion does not always await the close.
        hook.result = hook.inspect(page).then(
          (findings) => ({ findings }),
          (error) => ({ error }),
        );
        await hook.result;
      }
      return close(...closeArgs);
    };
    return page;
  };
  return hooks;
}

// The same defect is seen in every frame it lasts: one finding says it, with the time it goes on for.
function onePerDefect(findings) {
  const known = new Map();
  for (const finding of findings) {
    const key = keyOf(finding);
    const same = known.get(key);
    if (same && finding.timeSeconds - same.until <= 1.01) same.until = finding.timeSeconds;
    else if (!same) known.set(key, { finding, until: finding.timeSeconds });
  }
  return [...known.values()].map(({ finding, until }) =>
    until > finding.timeSeconds ? { ...finding, message: `${finding.message} Seen from ${finding.timeSeconds}s to ${until}s.` } : finding);
}

async function main() {
  const [compositionId, framesPath, gl] = process.argv.slice(2);
  if (!compositionId || !framesPath) {
    emit([setupFinding('Usage: node .capataz/remotion-geometry.mjs <composition> <frames-json-path> [gl]')], 1);
    return;
  }

  let parsedFrames;
  try {
    parsedFrames = parseFramesFile(framesPath);
  } catch (err) {
    emit([setupFinding(`Could not read frames JSON '${framesPath}': ${err?.message || err}`)], 1);
    return;
  }

  if (parsedFrames.samples.length === 0) {
    emit([], 0);
    return;
  }

  // Keep stdout reserved exclusively for the JSON findings report.
  console.log = (...args) => console.error(...args);

  let browser = null;
  let bundleDir = null;

  try {
    const renderer = await import('@remotion/renderer');
    const { selectComposition, openBrowser, renderStill } = renderer;
    bundleDir = fs.mkdtempSync(path.join(os.tmpdir(), 'capataz-bundle-'));
    // A folder that does not exist yet: the first `remotion bundle` refuses one that does, even when empty.
    const serveUrl = await bundleProject(process.cwd(), path.join(bundleDir, 'bundle'));

    // A scene in WebGL needs the renderer the CLI is given with --gl: the config file does not reach this browser.
    const chromiumOptions = gl ? { gl } : {};
    browser = await openBrowser('chrome', { chromiumOptions });
    const hooks = inspectPagesOnClose(browser);

    const inputProps = parsedFrames.propsFile ? JSON.parse(fs.readFileSync(parsedFrames.propsFile, 'utf8').replace(/^\uFEFF/, '')) : {};
    const composition = await selectComposition({ serveUrl, id: compositionId, chromiumOptions, puppeteerInstance: browser, inputProps });
    for (const field of ['width', 'height', 'fps', 'durationInFrames']) {
      const expected = parsedFrames[field];
      if (expected != null && Math.abs(composition[field] - expected) > 0.00001)
        throw new Error(`Composition ${compositionId}: ${field}=${composition[field]}, timeline.json expects ${expected}. Check composition and props.`);
    }
    const canvasWidth = composition.width || parsedFrames.width || 1920;
    const canvasHeight = composition.height || parsedFrames.height || 1080;
    const fps = composition.fps || 30;

    const lastFrame = Math.max(0, (composition.durationInFrames || 1) - 1);
    const scenes = sceneComponents(process.cwd());
    const startsByFrame = new Map();
    async function drawAndInspect(frame) {
      const hook = {
        result: null,
        inspect: async (page) => {
          startsByFrame.set(frame, await page.evaluate(sceneStartsInPage, scenes));
          return page.evaluate(inspectDomInPage,
            { canvasWidth, canvasHeight, timeSeconds: Number((frame / fps).toFixed(3)), photoData: await photograph(page, canvasWidth, canvasHeight) });
        },
      };
      try {
        await hooks.run(hook, () =>
          renderStill({ composition, serveUrl, inputProps, frame, output: null, chromiumOptions, puppeteerInstance: browser }));
      } catch (err) {
        if (err && typeof err === 'object') err.drawing ??= frame;
        throw err;
      }

      // A frame nobody looked at must not pass as a frame without findings.
      if (!hook.result) throw new Error(`Frame ${frame} was rendered but its page could not be inspected.`);
      const { findings, error } = await hook.result;
      if (error) throw error;
      return findings;
    }

    // Each frame is drawn once, also when it is half a second from another that is looked at.
    const drawn = new Map();
    function inspectFrame(frame) {
      // A font or a picture may fail to load with several pages open: only what fails again is the fault of the film.
      if (!drawn.has(frame)) drawn.set(frame, drawAndInspect(frame).catch(() => drawAndInspect(frame)));
      return drawn.get(frame);
    }

    const frames = [...new Set(parsedFrames.samples.map((s) => Math.min(Math.max(0, s.frame), lastFrame)))].sort((a, b) => a - b);
    const found = new Map();
    async function checkFrame(frame) {
      const findings = await inspectFrame(frame);
      // Half a second on either side: what is there only while something enters or leaves is the animation, not a defect.
      const lasting = new Set();
      for (const other of [frame + Math.round(fps / 2), frame - Math.round(fps / 2)]) {
        if (other < 0 || other > lastFrame || findings.every((f) => lasting.has(keyOf(f)))) continue;
        for (const there of await inspectFrame(other)) lasting.add(keyOf(there));
      }
      // A text read for one second has its defect for less than that: a quarter of a second before and after counts too.
      const [before, after] = [frame - Math.round(fps / 4), frame + Math.round(fps / 4)];
      if (before >= 0 && after <= lastFrame && findings.some((f) => !lasting.has(keyOf(f)))) {
        const then = new Set((await inspectFrame(before)).map(keyOf));
        for (const there of await inspectFrame(after)) if (then.has(keyOf(there))) lasting.add(keyOf(there));
      }
      found.set(frame, findings.filter((f) => lasting.has(keyOf(f))));
    }

    const waiting = [...frames];
    await Promise.all(Array.from({ length: Math.min(3, Math.max(1, Math.floor(os.cpus().length / 2))) }, async () => {
      while (waiting.length > 0) await checkFrame(waiting.shift());
    }));

    const allFindings = onePerDefect(frames.flatMap((f) => found.get(f)));
    allFindings.push(...restartedScenes(startsByFrame, fps));
    console.log = originalConsoleLog;
    emit(allFindings, 0);
  } catch (err) {
    console.log = originalConsoleLog;
    emit([setupFinding(`Remotion geometry check failed: ${err?.message || err}${whereItBroke(err, err?.drawing ?? null)}`)], 1);
  } finally {
    try {
      if (browser) await browser.close({ silent: true });
    } catch {
      // Ignore cleanup errors.
    }
    if (bundleDir) {
      try {
        fs.rmSync(bundleDir, { recursive: true, force: true });
      } catch {
        // Ignore temp bundle cleanup errors.
      }
    }
  }
}

await main();
