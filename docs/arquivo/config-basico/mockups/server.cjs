// Serves the built wwwroot with a simulated, in-memory configuration. Nothing is written to disk.
const http = require('http'), fs = require('fs'), path = require('path');
const root = path.resolve(__dirname, '../../../../src/Capataz.Server/wwwroot');
const raw = JSON.parse(fs.readFileSync(path.join(__dirname, 'fields.json'), 'utf8'));
const fields = Array.isArray(raw) ? raw : raw.fields;
const view = { fields, baseOrigin: 'repo', basePath: 'config/base.json', baseDirty: false, pendingRestart: false,
  dataDirectory: 'C:\\Users\\dev\\AppData\\Local\\Capataz', machinePath: 'C:\\Users\\dev\\AppData\\Local\\Capataz\\config.json' };
const caps = { ollamaUp: false, openCodeFound: true, openRouterKey: false, agyPath: null, dshPath: null,
  claudeFound: true, codexFound: true, geminiKey: false, notes: { Ollama: 'sem resposta em http://127.0.0.1:11434 em 1,5s' } };
const win = (label, usedPercent) => ({ label, usedPercent, ring: true });
const entry = (id, name, windows) => ({ id, name, short: name, mark: id, kind: 'subscription', active: true, checking: false,
  blocked: false, windows, breakdown: [], workers: [id], statsOnly: false });
const usage = [entry('claude', 'Claude', [win('5 h', 38), win('Semana', 52)]), entry('codex', 'Codex', [win('5 h', 12), win('Semana', 88)])];
const find = (p) => fields.find((f) => f.path.toLowerCase() === p.toLowerCase());
const fallback = (f) => f.detected ?? f.base ?? f.default ?? null;
const has = (v) => v !== null && v !== undefined;
const type = { '.html': 'text/html', '.js': 'text/javascript', '.css': 'text/css', '.woff2': 'font/woff2', '.woff': 'font/woff', '.png': 'image/png' };

function save({ set = {}, remove = [] }) {
  const errors = {};
  if (Number(set.MaxConcurrency) > 64) errors.MaxConcurrency = ['Use um valor de 1 a 64.'];
  if (Object.keys(errors).length) return { status: 400, body: { title: 'Configuração inválida', status: 400, errors } };
  for (const [p, v] of Object.entries(set)) {
    let f = find(p);
    if (!f) fields.push(f = { path: p, type: 'string', default: null });
    f.machine = v; f.origin = has(v) ? 'machine' : 'default';
  }
  for (const p of remove) {
    const f = find(p);
    if (f) { f.machine = null; f.origin = has(f.detected) ? 'detected' : has(f.base) ? 'base' : 'default'; }
  }
  view.pendingRestart = true;
  return { status: 200, body: view };
}

http.createServer((req, res) => {
  const url = new URL(req.url, 'http://x').pathname;
  const json = (body, status = 200) => { res.writeHead(status, { 'content-type': 'application/json' }); res.end(JSON.stringify(body)); };
  let text = '';
  req.on('data', (c) => { text += c; });
  req.on('end', () => {
    if (url === '/config/machine' && req.method === 'PUT') {
      console.log('PUT /config/machine', text);
      const r = save(JSON.parse(text));
      return json(r.body, r.status);
    }
    if (url === '/config/apply' && req.method === 'POST') {
      for (const f of fields) f.effective = f.machine ?? fallback(f);
      view.pendingRestart = false;
      return json({ status: 'restarting', runningJobs: 0 });
    }
    if (url === '/config') return json(view);
    if (url === '/config/capabilities') return json(caps);
    if (url === '/usage') return json(usage);
    const file = path.join(root, url === '/' ? 'index.html' : url);
    if (file.startsWith(root) && fs.existsSync(file) && fs.statSync(file).isFile()) {
      res.writeHead(200, { 'content-type': (type[path.extname(file)] ?? 'text/plain') + ';charset=utf-8', 'cache-control': 'no-store' });
      return res.end(fs.readFileSync(file));
    }
    if (/^\/(jobs|threads|workspaces|workers)/.test(url)) return json([]);
    return json({}, 404);
  });
}).listen(5399, '127.0.0.1', () => console.log('http://127.0.0.1:5399'));
