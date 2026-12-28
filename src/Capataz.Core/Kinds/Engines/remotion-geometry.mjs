import fs from 'node:fs';
import http from 'node:http';
import os from 'node:os';
import path from 'node:path';

const originalConsoleLog = console.log;

function emit(findings, exitCode = 0) {
  process.stdout.write(JSON.stringify({ findings }) + '\n');
  process.exitCode = exitCode;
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
    width: typeof parsed?.width === 'number' && parsed.width > 0 ? parsed.width : null,
    height: typeof parsed?.height === 'number' && parsed.height > 0 ? parsed.height : null,
    samples,
  };
}

function findEntryPoint(cwd) {
  for (const configName of ['remotion.config.ts', 'remotion.config.mjs', 'remotion.config.js']) {
    const configPath = path.join(cwd, configName);
    if (!fs.existsSync(configPath)) continue;
    const text = fs.readFileSync(configPath, 'utf8');
    const match = text.match(/setEntryPoint\s*\(\s*['"]([^'"]+)['"]\s*\)/);
    if (match) {
      const configured = path.resolve(cwd, match[1]);
      if (fs.existsSync(configured)) return configured;
    }
  }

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

const MIME_TYPES = {
  '.html': 'text/html; charset=utf-8',
  '.js': 'application/javascript; charset=utf-8',
  '.mjs': 'application/javascript; charset=utf-8',
  '.css': 'text/css; charset=utf-8',
  '.json': 'application/json; charset=utf-8',
  '.svg': 'image/svg+xml',
  '.png': 'image/png',
  '.jpg': 'image/jpeg',
  '.jpeg': 'image/jpeg',
  '.webp': 'image/webp',
  '.woff': 'font/woff',
  '.woff2': 'font/woff2',
  '.ttf': 'font/ttf',
  '.otf': 'font/otf',
  '.mp4': 'video/mp4',
  '.webm': 'video/webm',
  '.wav': 'audio/wav',
  '.mp3': 'audio/mpeg',
};

function startStaticServer(rootDir) {
  const resolvedRoot = path.resolve(rootDir);
  return new Promise((resolve, reject) => {
    const server = http.createServer((req, res) => {
      try {
        const reqUrl = new URL(req.url || '/', 'http://127.0.0.1');
        let relPath = decodeURIComponent(reqUrl.pathname).replace(/^\/+/, '');
        if (!relPath) relPath = 'index.html';
        const fullPath = path.resolve(resolvedRoot, relPath);
        if (!fullPath.startsWith(resolvedRoot + path.sep) && fullPath !== resolvedRoot) {
          res.writeHead(403);
          res.end('Forbidden');
          return;
        }
        const target = fs.existsSync(fullPath) && fs.statSync(fullPath).isDirectory()
          ? path.join(fullPath, 'index.html')
          : fullPath;
        if (!fs.existsSync(target) || !fs.statSync(target).isFile()) {
          res.writeHead(404);
          res.end('Not found');
          return;
        }
        const ext = path.extname(target).toLowerCase();
        res.writeHead(200, { 'Content-Type': MIME_TYPES[ext] || 'application/octet-stream' });
        fs.createReadStream(target).pipe(res);
      } catch {
        res.writeHead(500);
        res.end('Internal error');
      }
    });
    server.on('error', reject);
    server.listen(0, '127.0.0.1', () => {
      const address = server.address();
      resolve({ server, url: `http://127.0.0.1:${address.port}` });
    });
  });
}

function inspectDomInPage({ canvasWidth, canvasHeight, timeSeconds }) {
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

  const root = document.getElementById('__remotion-root') || document.body;
  const textItems = [];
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
            area: rect.width * rect.height,
            style,
            opacity,
            selector: selectorFor(node),
            allowOverflow: Boolean(node.closest('[data-layout-allow-overflow]')),
          });
        }
      }
    }
    node = walker.nextNode();
  }

  for (const item of textItems) {
    const { el, rect, style, opacity, selector, allowOverflow } = item;
    const box = boxOf(rect);

    // 1. overflow: extends beyond the composition canvas
    if (!allowOverflow) {
      const outLeft = rect.left < -OVERFLOW_TOLERANCE;
      const outTop = rect.top < -OVERFLOW_TOLERANCE;
      const outRight = rect.right > canvasWidth + OVERFLOW_TOLERANCE;
      const outBottom = rect.bottom > canvasHeight + OVERFLOW_TOLERANCE;
      if (outLeft || outTop || outRight || outBottom) {
        const sides = [outLeft && 'left', outTop && 'top', outRight && 'right', outBottom && 'bottom'].filter(Boolean);
        findings.push({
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
        findings.push({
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
              findings.push({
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

    // 4. text_below_floor: 28px scaled for 1080p
    const baseFontPx = parseFloat(style.fontSize);
    const scale = effectiveScale(el);
    const effectiveFontPx = Number.isFinite(baseFontPx) ? baseFontPx * scale : 0;
    if (effectiveFontPx > 0 && effectiveFontPx < fontFloor - 0.5) {
      findings.push({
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
    const bg = resolveBackground(el);
    if (fgRaw && bg) {
      const fg = compositeOver({ r: fgRaw.r, g: fgRaw.g, b: fgRaw.b, a: fgRaw.a * opacity }, bg);
      const ratio = contrastRatio(fg, bg);
      const weight = parseInt(style.fontWeight, 10) || (style.fontWeight === 'bold' ? 700 : 400);
      const isLarge = effectiveFontPx >= 24 || (weight >= 700 && effectiveFontPx >= 18.67);
      const threshold = isLarge ? 3.0 : 4.5;
      if (ratio < threshold) {
        findings.push({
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

  // 3. overlap: non-ancestor visible text boxes intersecting meaningfully
  for (let i = 0; i < textItems.length; i++) {
    for (let j = i + 1; j < textItems.length; j++) {
      const a = textItems[i];
      const b = textItems[j];
      if (a.el.contains(b.el) || b.el.contains(a.el)) continue;
      const ix1 = Math.max(a.rect.left, b.rect.left);
      const iy1 = Math.max(a.rect.top, b.rect.top);
      const ix2 = Math.min(a.rect.right, b.rect.right);
      const iy2 = Math.min(a.rect.bottom, b.rect.bottom);
      const iw = ix2 - ix1;
      const ih = iy2 - iy1;
      if (iw <= 2 || ih <= 2) continue;
      const minArea = Math.min(a.area, b.area);
      if (minArea > 0 && iw * ih >= 0.04 * minArea) {
        findings.push({
          severity: 'blocking',
          rule: 'overlap',
          message: `${a.selector} overlaps ${b.selector} (${Math.round(iw)}x${Math.round(ih)}px).`,
          selector: a.selector,
          timeSeconds,
          x: Math.round(ix1),
          y: Math.round(iy1),
          width: Math.round(iw),
          height: Math.round(ih),
        });
      }
    }
  }

  return findings;
}

async function main() {
  const [compositionId, framesPath] = process.argv.slice(2);
  if (!compositionId || !framesPath) {
    emit([setupFinding('Usage: node .capataz/remotion-geometry.mjs <composition> <frames-json-path>')], 1);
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

  const cwd = process.cwd();
  const entryPoint = findEntryPoint(cwd);
  if (!entryPoint) {
    emit([setupFinding('Could not find a Remotion entry point (expected src/index.ts, src/index.tsx, or remotion.config.*).')], 1);
    return;
  }

  // Keep stdout reserved exclusively for the JSON findings report.
  console.log = (...args) => console.error(...args);

  let serverHandle = null;
  let browserHandle = null;
  let page = null;
  let bundleDirToClean = null;

  try {
    const renderer = await import('@remotion/renderer');
    const { selectComposition, openBrowser } = renderer;
    let bundle = renderer.bundle;
    if (typeof bundle !== 'function') {
      const bundler = await import('@remotion/bundler');
      bundle = bundler.bundle;
    }

    const serveUrl = await bundle({ entryPoint, onProgress: () => {} });
    if (typeof serveUrl === 'string' && !/^https?:\/\//i.test(serveUrl)) {
      const resolvedBundle = path.resolve(serveUrl);
      if (resolvedBundle.startsWith(path.resolve(os.tmpdir()))) {
        bundleDirToClean = resolvedBundle;
      }
    }

    const composition = await selectComposition({ serveUrl, id: compositionId });
    const canvasWidth = composition.width || parsedFrames.width || 1920;
    const canvasHeight = composition.height || parsedFrames.height || 1080;
    const fps = composition.fps || 30;

    let baseUrl = serveUrl;
    if (!/^https?:\/\//i.test(serveUrl)) {
      serverHandle = await startStaticServer(serveUrl);
      baseUrl = serverHandle.url;
    }

    browserHandle = await openBrowser('chrome');
    const puppeteerBrowser =
      typeof browserHandle?.newPage === 'function'
        ? browserHandle
        : typeof browserHandle?.getPuppeteerInstance === 'function'
          ? browserHandle.getPuppeteerInstance()
          : browserHandle?.browser ?? browserHandle;

    page = await puppeteerBrowser.newPage();
    await page.setViewport({ width: canvasWidth, height: canvasHeight, deviceScaleFactor: 1 });
    await page.evaluateOnNewDocument((comp) => {
      window.remotion_isStudio = false;
      window.remotion_numberOfAudioTags = 0;
      window.remotion_compositionId = comp.id;
      window.remotion_initialFrame = 0;
      window.remotion_frame = 0;
      window.remotion_width = comp.width;
      window.remotion_height = comp.height;
      window.remotion_fps = comp.fps;
      window.remotion_durationInFrames = comp.durationInFrames;
      window.remotion_defaultProps = comp.defaultProps ?? {};
      window.remotion_props = comp.props ?? comp.defaultProps ?? {};
    }, composition);

    const indexUrl = `${baseUrl.replace(/\/$/, '')}/index.html`;
    await page.goto(indexUrl, { waitUntil: 'networkidle0', timeout: 60000 });

    const allFindings = [];
    for (const sample of parsedFrames.samples) {
      const frame = Math.min(Math.max(0, sample.frame), Math.max(0, (composition.durationInFrames || 1) - 1));
      const timeSeconds = Number((sample.seconds ?? frame / fps).toFixed(3));

      const seeked = await page.evaluate(async (targetFrame) => {
        if (typeof window.remotion_setFrame === 'function') {
          window.remotion_setFrame(targetFrame);
        } else if (typeof window.setFrame === 'function') {
          window.setFrame(targetFrame);
        } else if (window.remotion_renderInternals && typeof window.remotion_renderInternals.setFrame === 'function') {
          window.remotion_renderInternals.setFrame(targetFrame);
        } else {
          return false;
        }
        if (document.fonts && document.fonts.ready) {
          await document.fonts.ready;
        }
        await new Promise((resolve) => requestAnimationFrame(() => requestAnimationFrame(resolve)));
        return true;
      }, frame);

      if (!seeked) {
        const frameUrl = `${indexUrl}?composition=${encodeURIComponent(compositionId)}&frame=${frame}`;
        await page.goto(frameUrl, { waitUntil: 'networkidle0', timeout: 60000 });
        await page.evaluate(async () => {
          if (document.fonts && document.fonts.ready) {
            await document.fonts.ready;
          }
          await new Promise((resolve) => requestAnimationFrame(() => requestAnimationFrame(resolve)));
        });
      }

      const frameFindings = await page.evaluate(inspectDomInPage, { canvasWidth, canvasHeight, timeSeconds });
      allFindings.push(...frameFindings);
    }

    console.log = originalConsoleLog;
    emit(allFindings, 0);
  } catch (err) {
    console.log = originalConsoleLog;
    emit([setupFinding(`Remotion geometry check failed: ${err?.message || err}`)], 1);
  } finally {
    try {
      if (page) await page.close();
    } catch {
      // Ignore cleanup errors.
    }
    try {
      if (browserHandle && typeof browserHandle.close === 'function') {
        await browserHandle.close({ silent: true });
      }
    } catch {
      // Ignore cleanup errors.
    }
    try {
      if (serverHandle?.server) {
        await new Promise((resolve) => serverHandle.server.close(resolve));
      }
    } catch {
      // Ignore cleanup errors.
    }
    if (bundleDirToClean) {
      try {
        fs.rmSync(bundleDirToClean, { recursive: true, force: true });
      } catch {
        // Ignore temp bundle cleanup errors.
      }
    }
  }
}

await main();
