(function () {
  'use strict';

  // ---------- utilidades ----------
  var $ = function (id) { return document.getElementById(id); };
  var SVG_NS = 'http://www.w3.org/2000/svg';
  var enc = encodeURIComponent;

  function el(tag, attrs, children) {
    var e = document.createElement(tag);
    if (attrs) Object.keys(attrs).forEach(function (k) {
      var v = attrs[k];
      if (v === null || v === undefined || v === false) return;
      if (k === 'class') e.className = v;
      else if (k === 'text') e.textContent = v;
      else if (k.indexOf('on') === 0) e.addEventListener(k.slice(2), v);
      else e.setAttribute(k, v === true ? '' : v);
    });
    (children || []).forEach(function (c) {
      if (c === null || c === undefined || c === false) return;
      e.appendChild(typeof c === 'string' ? document.createTextNode(c) : c);
    });
    return e;
  }
  function clear(n) { while (n.firstChild) n.removeChild(n.firstChild); }
  function svgIcon(d, size, stroke) {
    var s = document.createElementNS(SVG_NS, 'svg');
    s.setAttribute('aria-hidden', 'true');
    s.setAttribute('width', size); s.setAttribute('height', size);
    s.setAttribute('viewBox', '0 0 24 24'); s.setAttribute('fill', 'none');
    s.setAttribute('stroke', stroke); s.setAttribute('stroke-width', '2');
    s.setAttribute('stroke-linecap', 'round'); s.setAttribute('stroke-linejoin', 'round');
    var p = document.createElementNS(SVG_NS, 'path'); p.setAttribute('d', d); s.appendChild(p);
    return s;
  }

  var nf2 = new Intl.NumberFormat('pt-BR', { minimumFractionDigits: 2, maximumFractionDigits: 2 });
  var nf4 = new Intl.NumberFormat('pt-BR', { minimumFractionDigits: 4, maximumFractionDigits: 4 });
  var nf1 = new Intl.NumberFormat('pt-BR', { minimumFractionDigits: 1, maximumFractionDigits: 1 });
  function usd2(n) { return 'US$ ' + nf2.format(Number(n) || 0); }
  function usd4(n) { return 'US$ ' + nf4.format(Number(n) || 0); }
  function two(n) { return (n < 10 ? '0' : '') + n; }
  function hhmm(d) { d = new Date(d); return two(d.getHours()) + ':' + two(d.getMinutes()); }
  function ddmm(d) { d = new Date(d); return two(d.getDate()) + '/' + two(d.getMonth() + 1); }
  function dur(ms) {
    var s = Math.max(0, Math.round((ms || 0) / 1000));
    if (s >= 3600) return Math.floor(s / 3600) + 'h' + two(Math.floor((s % 3600) / 60)) + 'm';
    return s >= 60 ? Math.floor(s / 60) + 'm' + two(s % 60) + 's' : s + 's';
  }
  function plural(n, one, many) { return n + ' ' + (n === 1 ? one : many); }
  function norm(p) { return String(p || '').replace(/\\/g, '/').replace(/\/+$/, '').toLowerCase(); }
  function unique(a) { return a.filter(function (x, i) { return a.indexOf(x) === i; }); }
  function clip(t, n) { t = String(t || ''); return t.length > n ? t.slice(0, n - 1) + '…' : t; }

  var WORKER_NAMES = { dsh: 'DeepSeek', codex: 'Codex', claude: 'Claude' };
  function workerShort(w) { return WORKER_NAMES[w] || w; }
  function workerFull(w) { return WORKER_NAMES[w] ? WORKER_NAMES[w] + ' (' + w + ')' : w; }

  function reasonShort(kind, reason) {
    if (kind === 'needs_human') return 'precisa de você';
    if (kind === 'budget_exceeded') return 'orçamento';
    return clip(reason || kind || '', 48);
  }

  function api(path, opts) {
    return fetch(path, opts).then(function (r) {
      if (r.ok) return r;
      return r.text().then(function (t) {
        var msg = t;
        try {
          var j = JSON.parse(t);
          msg = j.detail || j.title ||
            (j.errors ? Object.keys(j.errors).map(function (k) { return [].concat(j.errors[k]).join(', '); }).join('; ') : t);
        } catch (e) { }
        var err = new Error(msg || ('HTTP ' + r.status));
        err.status = r.status;
        throw err;
      });
    });
  }
  function json(path, opts) { return api(path, opts).then(function (r) { return r.json(); }); }
  function post(path, body) {
    return { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body || {}) };
  }

  function lsGet(k) { try { return localStorage.getItem(k); } catch (e) { return null; } }
  function lsSet(k, v) { try { localStorage.setItem(k, v); } catch (e) { } }
  function isDiscarded(id) { return lsGet('capataz.discarded.' + id) === '1'; }
  function markDiscarded(id) { lsSet('capataz.discarded.' + id, '1'); }
  function isMerged(id) { return lsGet('capataz.merged.' + id) === '1'; }
  function markMerged(id) { lsSet('capataz.merged.' + id, '1'); }

  // ---------- estado ----------
  var S = {
    project: null,          // ProjectInfo
    folders: { last: null, recent: [] },
    textMode: false,        // seletor de pasta indisponível: campo de texto
    cmdEdit: false,         // editando os comandos de build/teste do projeto
    jobs: [],               // resumos do projeto atual (JobSummary)
    extra: {},              // jobs abertos por link que não vieram na lista
    threads: [],            // fios calculados a partir de jobs + extra
    byId: {},               // id -> resumo
    esc: {},                // id do job replanejado -> id do job que falhou
    cur: null,              // id raiz do fio aberto
    jd: {},                 // id -> { j: JobState, events, seen, es, done, wasRunning, rt }
    expanded: {},           // cartões de plano expandidos
    merge: {},              // id -> { busy, res }
    discardErr: {},
    diffFor: null,
    diffs: {},              // id -> { state, files, sel, msg }
    plan: lsGet('capataz.plan') === '1',
    sending: false,
    sideReq: 0,
    sig: null,
    forceBottom: false,
    loadingExtra: false,
    slash: { items: [], idx: 0, open: false }
  };

  var ta = $('pedido');
  var renderTimer = null;

  var CMDS = [
    { name: 'planejar', desc: 'Ligar o plano com o Claude (ou /planejar texto: envia já com plano)', arg: true },
    { name: 'sem-plano', desc: 'Execução direta, sem plano (ou /sem-plano texto)', arg: true },
    { name: 'diff', desc: 'Ver as alterações do último pedido' },
    { name: 'merge', desc: 'Juntar o último pedido na sua branch' },
    { name: 'descartar', desc: 'Apagar as branches do último pedido' },
    { name: 'cancelar', desc: 'Cancelar o pedido em andamento' },
    { name: 'novo', desc: 'Começar um novo pedido em outro fio (Ctrl+K)' }
  ];

  function announce(text) {
    var a = $('announce');
    a.textContent = '';
    setTimeout(function () { a.textContent = text; }, 30);
  }

  // ---------- cabeçalho ----------
  function refreshHeader() {
    json('/health').then(function (h) {
      $('health-dot').className = 'dot ok';
      $('health-text').textContent = 'servidor no ar · ' + Math.round((h.workingSetBytes || 0) / 1048576) + ' MB';
    }).catch(function () {
      $('health-dot').className = 'dot bad';
      $('health-text').textContent = 'servidor fora do ar';
    });
    json('/budget').then(function (b) {
      var t = $('budget-text'); clear(t);
      t.appendChild(document.createTextNode('Dinheiro real no mês · '));
      t.appendChild(el('b', { text: usd2(b.moneySpentUsd) }));
      var fill = $('budget-fill');
      if (b.moneyLimitUsd !== undefined && b.moneyLimitUsd !== null && b.moneyLimitUsd > 0) {
        t.appendChild(document.createTextNode(' de ' + nf2.format(b.moneyLimitUsd)));
        var f = Math.min(1, (b.moneySpentUsd || 0) / b.moneyLimitUsd);
        fill.style.width = Math.max(f > 0 ? 1 : 0, f * 100) + '%';
        fill.className = 'fill' + (f >= 1 ? ' full' : f >= 0.8 ? ' warn' : '');
      } else {
        t.appendChild(document.createTextNode(' · sem limite'));
        fill.style.width = '0'; fill.className = 'fill';
      }
      var c = $('claude-text'); clear(c);
      var n = b.claudeCallsToday || 0;
      c.appendChild(document.createTextNode('Claude hoje · '));
      c.appendChild(el('b', { text: plural(n, 'plano', 'planos') }));
      c.appendChild(document.createTextNode(' · ' + usd2(b.subscriptionEquivalentUsd) + ' em cota'));
    }).catch(function () { });
  }

  // ---------- pasta e comandos (lateral) ----------
  function setMsg(id, text) {
    var n = $(id);
    n.textContent = text || '';
    n.hidden = !text;
  }
  function showError(text) { setMsg('form-error', text); }
  function showNote(text) { setMsg('form-note', text); }

  function loadFolders() {
    return json('/ui/folders').then(function (f) {
      S.folders = { last: f.last || null, recent: f.recent || [] };
      renderRecent();
      return S.folders;
    });
  }

  function setProject(info) {
    var changed = !S.project || norm(S.project.path) !== norm(info.path);
    S.project = info;
    setMsg('folder-msg', info.isRepo ? '' : 'Esta pasta não é um repositório git.');
    showError('');
    renderFolder(); renderCmd(); renderRecent(); renderComposer();
    if (changed) {
      var t = curThread();
      if (t && norm(t.jobs[0].repoPath) !== norm(info.path)) newThread(true);
      refreshSide();
    }
  }

  function renderFolder() {
    var slot = $('folder-slot'); clear(slot);
    var p = S.project;
    if (S.textMode) {
      var input = el('input', {
        id: 'folder-input', class: 'field mono', type: 'text', value: p ? p.path : '',
        placeholder: 'Caminho da pasta do projeto', 'aria-label': 'Caminho da pasta do projeto', spellcheck: 'false'
      });
      input.value = p ? p.path : '';
      var ok = el('button', { type: 'button', class: 'small-btn', text: 'OK', onclick: function () { submitFolderText(input.value); } });
      input.addEventListener('keydown', function (e) {
        if (e.key === 'Enter') { e.preventDefault(); submitFolderText(input.value); }
      });
      slot.appendChild(el('div', { class: 'folder-text' }, [input, ok]));
      return;
    }
    var kids = [svgIcon('M3 7a2 2 0 0 1 2-2h4l2 2h8a2 2 0 0 1 2 2v8a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2z', 16, '#F0B352')];
    if (p) {
      kids.push(el('span', { class: 'folder-name', text: p.name }));
      kids.push(el('span', { class: 'folder-path', text: p.path }));
    } else {
      kids.push(el('span', { class: 'folder-name', text: 'Escolher a pasta do projeto' }));
    }
    slot.appendChild(el('button', {
      type: 'button', class: 'folder-btn', 'aria-label': 'Trocar a pasta do projeto', title: p ? p.path : '',
      onclick: pickFolder
    }, kids));
  }

  function pickFolder() {
    setMsg('folder-msg', '');
    api('/ui/pick-folder', post(S.project ? { initialPath: S.project.path } : {})).then(function (r) {
      if (r.status === 204) return null;
      return r.json().then(function (j) {
        return loadFolders().catch(function () { }).then(function () {
          return json('/ui/project?path=' + enc(j.path));
        }).then(setProject);
      });
    }).catch(function (e) {
      if (e.status === 501 || e.status === 403) {
        S.textMode = true;
        renderFolder();
        openSide();
        setMsg('folder-msg', e.message);
        var inp = $('folder-input'); if (inp) inp.focus();
      } else {
        openSide();
        setMsg('folder-msg', e.message);
      }
    });
  }

  function submitFolderText(path) {
    path = String(path || '').trim();
    if (!path) { setMsg('folder-msg', 'Digite o caminho da pasta.'); return; }
    json('/ui/folders', post({ path: path })).then(function (info) {
      return loadFolders().catch(function () { }).then(function () { setProject(info); });
    }).catch(function (e) { setMsg('folder-msg', e.message); });
  }

  function useRecent(path) {
    json('/ui/folders', post({ path: path })).then(function (info) {
      return loadFolders().catch(function () { }).then(function () { setProject(info); });
    }).catch(function (e) { setMsg('folder-msg', e.message); });
  }

  function renderRecent() {
    var box = $('recent'); clear(box);
    var cur = S.project ? norm(S.project.path) : '';
    var items = (S.folders.recent || []).filter(function (p) { return norm(p) !== cur; }).slice(0, 4);
    if ((S.folders.recent || []).length <= 1 || !items.length) { box.hidden = true; return; }
    box.hidden = false;
    box.appendChild(el('span', { text: 'Recentes' }));
    items.forEach(function (p) {
      box.appendChild(el('button', { type: 'button', class: 'recent-btn', title: p, text: p, onclick: function () { useRecent(p); } }));
    });
  }

  // Commands are detected by the server; here they are only a discreet line that opens an editor when clicked.
  function renderCmd() {
    var slot = $('cmd-slot'); clear(slot);
    slot.className = 'cmd-slot';
    var p = S.project;
    if (!p || !p.isRepo) { S.cmdEdit = false; return; }
    if (!S.cmdEdit) {
      var parts = [];
      if (p.buildCommand) parts.push(p.buildCommand);
      if (p.testCommand) parts.push(p.testCommand);
      var label = p.testCommand ? parts.join(' · ')
        : (parts.length ? parts.join(' · ') + ' · ' : '') + 'sem testes detectados';
      slot.appendChild(el('button', {
        type: 'button', id: 'cmd-line', class: 'cmd-line' + (p.testCommand ? '' : ' c-warn'),
        title: 'Editar os comandos deste projeto', 'aria-label': 'Comandos: ' + label + '. Clique para editar.',
        text: label, onclick: function () { S.cmdEdit = true; renderCmd(); var t = $('cfg-build'); if (t) t.focus(); }
      }));
      return;
    }
    slot.className = 'cmd-slot cfg';
    var build = el('input', {
      id: 'cfg-build', class: 'field mono', type: 'text', placeholder: 'Comando de build (opcional)',
      'aria-label': 'Comando de build', spellcheck: 'false'
    });
    var test = el('input', {
      id: 'cfg-test', class: 'field mono', type: 'text', placeholder: 'Comando de testes (vazio = sem testes)',
      'aria-label': 'Comando de testes', spellcheck: 'false'
    });
    if (p.testCommand) test.value = p.testCommand;
    if (p.buildCommand) build.value = p.buildCommand;
    function save() {
      showError('');
      json('/ui/project', { method: 'PUT', headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ path: p.path, testCommand: test.value.trim() || null, buildCommand: build.value.trim() || null }) })
        .then(function (info) { S.cmdEdit = false; setProject(info); })
        .catch(function (e) { showError(e.message); });
    }
    function cancel() { S.cmdEdit = false; renderCmd(); }
    [test, build].forEach(function (i) {
      i.addEventListener('keydown', function (e) {
        if (e.key === 'Enter') { e.preventDefault(); save(); }
        else if (e.key === 'Escape') { e.preventDefault(); cancel(); }
      });
    });
    slot.appendChild(build); slot.appendChild(test);
    slot.appendChild(el('div', { class: 'cfg-btns' }, [
      el('button', { type: 'button', class: 'small-btn primary', text: 'Salvar', onclick: save }),
      el('button', { type: 'button', class: 'small-btn', text: 'Cancelar', onclick: cancel })
    ]));
  }

  // ---------- gaveta lateral (telas estreitas) ----------
  function openSide() {
    $('side').classList.add('open'); $('scrim').hidden = false; $('scrim').className = 'scrim show';
    $('menu-btn').setAttribute('aria-expanded', 'true');
  }
  function closeSide() {
    $('side').classList.remove('open'); $('scrim').hidden = true; $('scrim').className = 'scrim';
    $('menu-btn').setAttribute('aria-expanded', 'false');
  }

  // ---------- fios ----------
  function summaryOf(j) {
    return {
      id: j.id, status: j.status, repoPath: j.repoPath, prompt: j.prompt, estimatedCostUsd: j.estimatedCostUsd,
      durationMs: j.durationMs, createdAt: j.createdAt, isTerminal: j.isTerminal, reason: j.reason, failureKind: j.failureKind,
      skipPlan: j.skipPlan, unverified: j.unverified, escalatedTo: j.escalatedTo, continuesFrom: j.continuesFrom,
      integrationBranch: j.integrationBranch
    };
  }

  // A thread is a root job plus its continuations (continuesFrom) and its replanned jobs (escalatedTo).
  function buildThreads() {
    var all = {}, list = [];
    S.jobs.forEach(function (j) { all[j.id] = j; list.push(j); });
    Object.keys(S.extra).forEach(function (id) { if (!all[id]) { all[id] = S.extra[id]; list.push(S.extra[id]); } });
    var parent = {}, esc = {};
    list.forEach(function (j) {
      if (j.continuesFrom && all[j.continuesFrom]) parent[j.id] = j.continuesFrom;
    });
    list.forEach(function (j) {
      if (j.escalatedTo && all[j.escalatedTo]) { parent[j.escalatedTo] = j.id; esc[j.escalatedTo] = j.id; }
    });
    var children = {};
    list.forEach(function (j) { if (parent[j.id]) (children[parent[j.id]] = children[parent[j.id]] || []).push(j); });
    function byDate(a, b) { return Date.parse(a.createdAt) - Date.parse(b.createdAt); }
    function walk(j, out, seen) {
      if (seen[j.id]) return;
      seen[j.id] = true; out.push(j);
      (children[j.id] || []).sort(byDate).forEach(function (c) { walk(c, out, seen); });
    }
    var threads = [];
    list.filter(function (j) { return !parent[j.id]; }).forEach(function (r) {
      var jobs = []; walk(r, jobs, {});
      var last = jobs.reduce(function (a, b) { return Date.parse(b.createdAt) >= Date.parse(a.createdAt) ? b : a; });
      threads.push({ rootId: r.id, jobs: jobs, last: last });
    });
    threads.sort(function (a, b) { return Date.parse(b.last.createdAt) - Date.parse(a.last.createdAt); });
    S.threads = threads; S.byId = all; S.esc = esc;
  }

  function curThread() {
    if (!S.cur) return null;
    for (var i = 0; i < S.threads.length; i++) if (S.threads[i].rootId === S.cur) return S.threads[i];
    return null;
  }
  function threadOfJob(id) {
    for (var i = 0; i < S.threads.length; i++)
      for (var k = 0; k < S.threads[i].jobs.length; k++) if (S.threads[i].jobs[k].id === id) return S.threads[i];
    return null;
  }
  function canContinue(sum) {
    return !!sum && sum.status === 'completed' && !!sum.integrationBranch && !isDiscarded(sum.id);
  }
  function liveSummary(sum) {
    var d = S.jd[sum.id];
    return d && d.j ? d.j : sum;
  }

  function statusInfo(j, t) {
    var x;
    switch (j.status) {
      case 'completed':
        x = j.unverified ? { text: 'concluído sem verificação', cls: 'c-warn' } : { text: 'aprovado', cls: 'c-ok' };
        break;
      case 'failed': {
        if (j.escalatedTo) { x = { text: 'replanejado', cls: 'c-info' }; break; }
        var r = reasonShort(j.failureKind, j.reason);
        x = { text: 'falhou' + (r ? ' · ' + r : ''), cls: 'c-bad' };
        break;
      }
      case 'cancelled': x = { text: 'cancelado', cls: 'c-muted' }; break;
      case 'planned': x = { text: 'plano pronto', cls: 'c-info' }; break;
      default: x = { text: 'rodando', cls: 'c-run' };
    }
    if (t && S.esc[j.id] && j.status !== 'failed') x.text += ' · replanejado';
    return x;
  }

  function groupOf(iso) {
    var now = new Date();
    var s0 = new Date(now.getFullYear(), now.getMonth(), now.getDate()).getTime();
    var t = Date.parse(iso);
    if (t >= s0) return 'Hoje';
    if (t >= s0 - 86400000) return 'Ontem';
    return 'Anteriores';
  }

  function renderSide() {
    $('side-title').textContent = 'Pedidos' + (S.project ? ' · ' + S.project.name : '');
    var box = $('threads'); clear(box);
    if (!S.threads.length) {
      box.appendChild(el('div', { class: 'jobs-empty',
        text: S.project && S.project.isRepo ? 'Nenhum pedido nesta pasta ainda.' : 'Escolha uma pasta para ver os pedidos.' }));
      return;
    }
    var group = null;
    S.threads.forEach(function (t) {
      var lastS = liveSummary(t.last);
      var g = groupOf(t.last.createdAt);
      if (g !== group) { group = g; box.appendChild(el('div', { class: 'group-title', text: g })); }
      var st = statusInfo(lastS, t);
      var when = g === 'Anteriores' ? ddmm(t.last.createdAt) : hhmm(t.last.createdAt);
      var meta = when + (t.jobs.length > 1 ? ' · ' + t.jobs.length + ' pedidos' : '');
      var sel = t.rootId === S.cur;
      box.appendChild(el('a', {
        class: 'thread-item' + (sel ? ' sel' : ''), href: '#/fio/' + enc(t.rootId), 'aria-current': sel ? 'true' : null,
        onclick: closeSide
      }, [
        el('div', { class: 'ti-top' }, [el('span', { class: st.cls, text: st.text }), el('span', { text: meta })]),
        el('div', { class: 'ti-text', text: t.jobs[0].prompt })
      ]));
    });
  }

  function refreshSide() {
    var p = S.project;
    if (!p || !p.isRepo) { S.jobs = []; buildThreads(); renderSide(); renderThread(); return Promise.resolve(); }
    var req = ++S.sideReq;
    return json('/jobs?repo=' + enc(p.path) + '&limit=100').then(function (list) {
      if (req !== S.sideReq) return;
      S.jobs = list || [];
      afterJobsChange();
    }).catch(function () { });
  }

  function afterJobsChange() {
    buildThreads();
    var t = curThread();
    if (t) t.jobs.forEach(function (s) { ensureJob(s.id); });
    renderSide(); renderComposer(); renderThread();
  }

  // ---------- dados de cada job (estado + SSE) ----------
  var TYPES = [
    'job.created', 'plan.requested', 'plan.created', 'plan.rejected', 'subtask.scheduled', 'subtask.skipped',
    'integration.started', 'integration.merged', 'integration.conflict', 'job.verify.started', 'job.verify.finished',
    'repair.started', 'repair.finished', 'escalation.started', 'budget.warning', 'budget.blocked',
    'job.completed', 'job.failed', 'job.cancelled',
    'worker.started', 'worker.finished', 'changes.committed', 'verify.started', 'verify.finished',
    'task.completed', 'task.failed', 'task.cancelled'
  ];
  var TERMINAL = ['job.completed', 'job.failed', 'job.cancelled'];

  function ensureJob(id) {
    var d = S.jd[id];
    if (!d) { d = S.jd[id] = { j: null, events: [], seen: {}, es: null, done: false, wasRunning: false, rt: null }; refreshJob(id); }
    if (!d.es && !d.done) openStream(id);
  }

  function openStream(id) {
    var d = S.jd[id];
    if (typeof EventSource === 'undefined') return;
    var es = new EventSource('/jobs/' + enc(id) + '/events');
    d.es = es;
    TYPES.forEach(function (t) { es.addEventListener(t, function (e) { onFrame(id, t, e); }); });
    es.onerror = function () { if (d.j && d.j.isTerminal) closeStream(id, true); };
  }

  function closeStream(id, done) {
    var d = S.jd[id];
    if (!d) return;
    if (d.es) { d.es.close(); d.es = null; }
    if (done) d.done = true;
    if (d.rt) { clearTimeout(d.rt); d.rt = null; }
  }

  function onFrame(id, type, e) {
    var d = S.jd[id];
    if (!d) return;
    var f;
    try { f = JSON.parse(e.data); } catch (x) { return; }
    if (!f || f.id === undefined || f.id === null) return; // saída ao vivo do worker
    if (d.seen[f.id]) return;
    d.seen[f.id] = true;
    d.events.push({ id: f.id, type: type, at: f.occurredAt, subtaskId: f.subtaskId || null, payload: f.payload || {} });
    scheduleRender();
    if (d.rt) clearTimeout(d.rt);
    d.rt = setTimeout(function () { d.rt = null; refreshJob(id); }, 300);
    if (TERMINAL.indexOf(type) >= 0) { if (d.es) { d.es.close(); d.es = null; } d.done = true; }
  }

  function scheduleRender() {
    if (renderTimer) return;
    renderTimer = setTimeout(function () { renderTimer = null; renderThread(); }, 120);
  }

  function refreshJob(id) {
    return json('/jobs/' + enc(id)).then(function (j) {
      var d = S.jd[id];
      if (!d) return;
      var old = d.j;
      d.j = j;
      announceChanges(old, j);
      var inCur = !!(curThread() && curThread().jobs.some(function (s) { return s.id === id; }));
      if (!j.isTerminal) d.wasRunning = true;
      if (j.isTerminal && d.wasRunning) {
        d.wasRunning = false;
        refreshHeader(); refreshSide();
      }
      if (inCur) { scheduleRender(); renderComposer(); }
    }).catch(function () { });
  }

  function announceChanges(old, j) {
    if (!old) return;
    (j.subtasks || []).forEach(function (s) {
      var o = (old.subtasks || []).filter(function (x) { return x.id === s.id; })[0];
      if (o && o.status !== s.status && (s.status === 'succeeded' || s.status === 'failed'))
        announce('Subtarefa ' + s.id + (s.status === 'succeeded' ? ' aprovada' : ' falhou'));
    });
    if (old.status !== j.status && j.isTerminal) {
      announce(j.status === 'completed' ? (j.unverified ? 'Pedido concluído sem verificação' : 'Pedido entregue, testes passaram')
        : j.status === 'failed' ? (j.escalatedTo ? 'Pedido replanejado' : 'Pedido falhou') : 'Pedido cancelado');
    }
  }

  function sortedEvents(id) {
    var d = S.jd[id];
    return d ? d.events.slice().sort(function (a, b) { return a.id - b.id; }) : [];
  }
  function lastOf(evs, types) {
    for (var i = evs.length - 1; i >= 0; i--) if (types.indexOf(evs[i].type) >= 0) return evs[i];
    return null;
  }

  // ---------- rotas e navegação ----------
  function go(rootId) {
    var h = rootId ? '#/fio/' + enc(rootId) : '#/';
    if (location.hash === h) openThread(rootId);
    else location.hash = h;
  }

  function newThread(silent) {
    closeDiff(true);
    go(null);
    if (!silent) { ta.focus(); }
  }

  function route() {
    var h = location.hash, m;
    if ((m = /^#\/fio\/(.+)$/.exec(h))) { openThread(decodeURIComponent(m[1])); return; }
    if ((m = /^#\/job\/(.+)$/.exec(h))) {
      var id = decodeURIComponent(m[1]);
      var t = threadOfJob(id);
      if (t) { history.replaceState(null, '', '#/fio/' + enc(t.rootId)); openThread(t.rootId); return; }
      loadExtra(id).then(function () {
        var t2 = threadOfJob(id);
        if (t2) { history.replaceState(null, '', '#/fio/' + enc(t2.rootId)); openThread(t2.rootId); }
        else openThread(null);
      });
      return;
    }
    openThread(null);
  }

  function loadExtra(id) {
    S.loadingExtra = true;
    return json('/jobs/' + enc(id)).then(function (j) {
      S.extra[id] = summaryOf(j);
      var d = S.jd[id] || (S.jd[id] = { j: null, events: [], seen: {}, es: null, done: false, wasRunning: false, rt: null });
      d.j = j;
      // pull the whole chain this job belongs to
      var chain = [];
      if (j.continuesFrom && !S.byId[j.continuesFrom]) chain.push(loadExtra(j.continuesFrom));
      return Promise.all(chain);
    }).catch(function () { }).then(function () { S.loadingExtra = false; buildThreads(); });
  }

  function openThread(rootId) {
    var prev = curThread();
    S.cur = rootId;
    var t = curThread();
    if (rootId && !t) {
      // not in the project's list (older, or another folder): fetch it
      S.sig = null; renderThread();
      loadExtra(rootId).then(function () {
        if (S.cur !== rootId) return;
        var t2 = curThread() || threadOfJob(rootId);
        if (t2 && t2.rootId !== rootId) S.cur = t2.rootId;
        finishOpen(prev);
      });
      return;
    }
    finishOpen(prev);
  }

  function finishOpen(prev) {
    var t = curThread();
    var keep = {};
    if (t) t.jobs.forEach(function (s) { keep[s.id] = true; });
    Object.keys(S.jd).forEach(function (id) { if (!keep[id]) closeStream(id, false); });
    if (t) t.jobs.forEach(function (s) { ensureJob(s.id); });
    if (S.diffFor && !keep[S.diffFor]) closeDiff(true);
    S.sig = null; S.forceBottom = true;
    showError(''); showNote('');
    renderSide(); renderComposer(); renderThread();
    if (prev !== t && !t) ta.focus();
  }

  // ---------- renderização do fio ----------
  function signature(t) {
    var parts = [S.cur || '', S.project ? S.project.path + (S.project.isRepo ? '1' : '0') : '', S.loadingExtra ? 'x' : ''];
    if (t) t.jobs.forEach(function (s) {
      var d = S.jd[s.id];
      var skip = function (k) { return k === 'durationMs' || k === 'updatedAt' || k === 'lastEventId'; };
      var rep = function (k, v) { return (this === s || (d && this === d.j)) && skip(k) ? undefined : v; };
      parts.push(JSON.stringify(s, rep), d && d.j ? JSON.stringify(d.j, rep) : '-', d ? String(d.events.length) : '0',
        JSON.stringify(S.merge[s.id] || null), isDiscarded(s.id) ? 'd' : '', isMerged(s.id) ? 'm' : '',
        S.expanded[s.id + ':plan'] ? 'e' : '', S.discardErr[s.id] || '');
    });
    return parts.join('|');
  }

  function renderThread() {
    var box = $('thread'), sc = $('scroller');
    var t = curThread();
    var sig = signature(t);
    if (sig === S.sig) return;
    S.sig = sig;
    var near = sc.scrollHeight - sc.scrollTop - sc.clientHeight < 90;
    var top = sc.scrollTop;
    var ae = document.activeElement;
    var fk = ae && ae.getAttribute && box.contains(ae) ? ae.getAttribute('data-k') : null;
    clear(box);
    if (!t) {
      if (S.cur && S.loadingExtra) box.appendChild(el('div', { class: 'empty' }, [el('p', { text: 'Carregando o pedido…' })]));
      else if (S.cur) box.appendChild(el('div', { class: 'empty' }, [el('h1', { text: 'Pedido não encontrado' }),
        el('p', { text: 'Ele pode ter sido apagado. Use + Novo pedido para começar outro.' })]));
      else renderEmpty(box);
    } else {
      t.jobs.forEach(function (s) { box.appendChild(renderJobMsg(s, t)); });
    }
    if (S.forceBottom || near) { sc.scrollTop = sc.scrollHeight; S.forceBottom = false; }
    else sc.scrollTop = top;
    if (fk) { var f = box.querySelector('[data-k="' + fk + '"]'); if (f) f.focus(); }
  }

  function renderEmpty(box) {
    var p = S.project;
    var kids = [el('h1', { text: 'O que você quer que seja feito?' })];
    if (!p) kids.push(el('p', { text: 'Escolha a pasta do projeto na lateral para começar.' }));
    else if (!p.isRepo) kids.push(el('p', { class: 'c-warn', text: 'A pasta ' + p.name + ' não é um repositório git.' }));
    else {
      kids.push(el('p', { text: 'Projeto ' + p.name + '. Escreva o pedido embaixo e aperte Enter; os workers fazem o trabalho em branches separadas.' }));
      kids.push(el('p', { text: 'Depois de entregue, escreva no mesmo fio para continuar de onde ele parou.' }));
    }
    kids.push(el('p', {}, [el('code', { text: '/' }), ' mostra os comandos: /planejar, /sem-plano, /diff, /merge, /descartar, /cancelar, /novo.']));
    box.appendChild(el('div', { class: 'empty' }, kids));
  }

  function whenLabel(iso) {
    return groupOf(iso) === 'Hoje' ? hhmm(iso) : ddmm(iso) + ' ' + hhmm(iso);
  }

  function renderJobMsg(sum, t) {
    var d = S.jd[sum.id];
    var j = d && d.j;
    var wrap = el('section', { class: 'msg', id: 'job-' + sum.id, 'aria-label': 'Pedido: ' + clip(sum.prompt, 60) });
    if (S.esc[sum.id]) {
      wrap.appendChild(el('div', { class: 'sys-note', text: 'Replanejado com o lead depois da falha' }));
    } else {
      wrap.appendChild(el('div', { class: 'bubble-row' }, [
        el('div', { class: 'bubble', text: sum.prompt }),
        el('div', { class: 'bubble-meta', text: whenLabel(sum.createdAt) + (sum.continuesFrom ? ' · continuação' : '') })
      ]));
    }
    if (!j) {
      wrap.appendChild(el('div', { class: 'sys-note', text: 'carregando…' }));
      return wrap;
    }
    var evs = sortedEvents(sum.id);
    wrap.appendChild(planCard(j, evs));
    (j.subtasks || []).forEach(function (s) { wrap.appendChild(subtaskCard(s, evs)); });
    var ig = integrationInfo(j, evs);
    if (ig) wrap.appendChild(simpleCard(ig.cls, 'Integração', ig.st, ig.line, false));
    var ts = testInfo(j, evs);
    if (ts) wrap.appendChild(simpleCard(ts.cls, 'Testes', ts.st, ts.line, ts.mono));
    var fin = finalCard(j, sum, t);
    if (fin) wrap.appendChild(fin);
    return wrap;
  }

  var CLS_BORDER = { 'c-ok': 'ok', 'c-run': 'run', 'c-bad': 'bad', 'c-warn': 'warn', 'c-info': 'info', 'c-muted': '', 'c-wait': '' };

  function simpleCard(cls, title, state, line, mono) {
    return el('div', { class: 'cc ' + (CLS_BORDER[cls] || ''), role: 'group', 'aria-label': title + ': ' + state }, [
      el('div', { class: 'cc-top' }, [el('span', { class: 'cc-title', text: title }), el('span', { class: 'cc-state ' + cls, text: state })]),
      line ? el('div', { class: 'cc-meta' + (mono ? ' mono' : ''), text: line }) : null
    ]);
  }

  function planCard(j, evs) {
    var key = j.id + ':plan';
    if (j.skipPlan) return simpleCard('c-muted', 'Plano', 'sem plano', 'execução direta pelo worker', false);
    if (j.plan) {
      var subs = j.plan.subtasks || [];
      var n = subs.length || (j.subtasks || []).length;
      var att = (j.planAttempts || []).slice(-1)[0];
      var meta = [plural(n, 'subtarefa', 'subtarefas')];
      if (j.plan.atomic) meta.push('atômico');
      if (att && att.model) meta.push('lead ' + att.model);
      if (j.costByRole && j.costByRole.lead > 0) meta.push(usd4(j.costByRole.lead));
      var open = !!S.expanded[key];
      var kids = [
        el('div', { class: 'cc-top' }, [el('span', { class: 'cc-title', text: 'Plano' }), el('span', { class: 'cc-state c-ok', text: 'pronto' })]),
        el('div', { class: 'cc-meta', text: meta.join(' · ') })
      ];
      if (subs.length) {
        kids.push(el('button', {
          type: 'button', class: 'cc-toggle', 'data-k': 'plan-' + j.id, 'aria-expanded': open ? 'true' : 'false',
          text: open ? 'Esconder subtarefas' : 'Ver subtarefas',
          onclick: function () { S.expanded[key] = !open; S.sig = null; renderThread(); }
        }));
      }
      if (open) {
        if (j.plan.summary) kids.push(el('div', { class: 'cc-sum', text: j.plan.summary }));
        kids.push(el('ul', { class: 'cc-list' }, subs.map(function (s) {
          return el('li', null, [el('span', { class: 'sid', text: s.id }),
            el('span', { class: 'stxt', text: s.title + ' · ' + workerShort(s.worker) })]);
        })));
      }
      return el('div', { class: 'cc ok', role: 'group', 'aria-label': 'Plano: ' + plural(n, 'subtarefa', 'subtarefas') }, kids);
    }
    if (j.status === 'failed') return simpleCard('c-bad', 'Plano', 'falhou', j.reason || null, false);
    if (j.status === 'cancelled') return simpleCard('c-muted', 'Plano', 'cancelado', null, false);
    var rejected = lastOf(evs, ['plan.rejected']);
    return simpleCard('c-run', 'Plano', 'planejando', rejected ? 'plano rejeitado, tentando de novo' : 'o Claude está lendo o repositório e montando as subtarefas', false);
  }

  var SUB_STATE = {
    succeeded: ['aprovada', 'c-ok'], running: ['rodando', 'c-run'], verifying: ['verificando', 'c-run'],
    failed: ['falhou', 'c-bad'], skipped: ['ignorada', 'c-muted'], cancelled: ['cancelada', 'c-muted'],
    pending: ['aguardando', 'c-wait'], queued: ['aguardando', 'c-wait']
  };

  function subtaskMeta(s) {
    var parts = [workerFull(s.worker)];
    if (s.durationMs !== undefined && s.durationMs !== null) {
      parts.push(s.durationMs < 60000 ? nf1.format(s.durationMs / 1000) + ' s' : dur(s.durationMs));
    }
    var tk = s.tokens ? (s.tokens.totalTokens || ((s.tokens.inputTokens || 0) + (s.tokens.outputTokens || 0))) : 0;
    if (tk > 0) parts.push(tk >= 1000 ? Math.round(tk / 1000) + ' mil tokens' : tk + ' tokens');
    var nf = (s.files || []).length;
    if (nf > 0) parts.push(plural(nf, 'arquivo', 'arquivos'));
    if (s.reason && s.status !== 'succeeded') parts.push(s.reason);
    return parts.join(' · ');
  }

  function repairNote(evs, sid) {
    var n = 0, last = null, esc = null;
    function tgt(p) { return String((p && p.target) || '').replace('subtask:', ''); }
    evs.forEach(function (e) {
      if (e.type === 'repair.started' && tgt(e.payload) === sid) { n++; last = e.payload; }
      if (e.type === 'escalation.started' && tgt(e.payload) === sid) esc = e.payload;
    });
    var parts = [];
    if (n) parts.push(plural(n, 'reparo', 'reparos') + (last && last.worker ? ' · último com ' + workerShort(last.worker) : ''));
    if (esc) parts.push('escalonado para ' + workerShort(esc.worker));
    return parts.join(' · ');
  }

  function subtaskCard(s, evs) {
    var info = SUB_STATE[s.status] || [String(s.status), 'c-muted'];
    var note = repairNote(evs, s.id);
    return el('div', { class: 'cc ' + (CLS_BORDER[info[1]] || ''), role: 'group', 'aria-label': 'Subtarefa ' + s.id + ': ' + info[0] }, [
      el('div', { class: 'cc-top' }, [
        el('span', { class: 'cc-title mono', text: s.id }),
        el('span', { class: 'cc-state ' + info[1], text: info[0] })
      ]),
      el('div', { class: 'cc-sub', text: s.title }),
      el('div', { class: 'cc-meta', text: subtaskMeta(s) }),
      note ? el('div', { class: 'cc-meta c-info', text: note }) : null
    ]);
  }

  function integrationInfo(j, evs) {
    var term = j.isTerminal;
    var started = lastOf(evs, ['integration.started']);
    var res = lastOf(evs, ['integration.merged', 'integration.conflict', 'integration.started']);
    if (!res && !j.integrationBranch) return null;
    var nBr = started && started.payload.branches ? started.payload.branches.length : (j.completedSubtasks || []).length;
    if ((res && res.type === 'integration.merged') || (!res && j.integrationBranch))
      return { line: plural(nBr, 'branch unida', 'branches unidas'), st: 'sem conflito', cls: 'c-ok' };
    if (res.type === 'integration.conflict') return { line: plural(nBr, 'branch', 'branches'), st: 'conflito', cls: 'c-bad' };
    return { line: plural(nBr, 'branch', 'branches'), st: term ? 'interrompido' : 'rodando', cls: term ? 'c-muted' : 'c-run' };
  }

  function testInfo(j, evs) {
    var term = j.isTerminal;
    var lv = lastOf(evs, ['job.verify.started', 'job.verify.finished']);
    if (lv && lv.type === 'job.verify.finished')
      return { line: j.testCommand, mono: true, st: lv.payload.passed ? 'passaram' : 'falharam', cls: lv.payload.passed ? 'c-ok' : 'c-bad' };
    if (lv) return { line: j.testCommand, mono: true, st: term ? 'interrompido' : 'rodando', cls: term ? 'c-muted' : 'c-run' };
    if (j.status === 'completed' && j.testCommand) return { line: j.testCommand, mono: true, st: 'passaram', cls: 'c-ok' };
    return null;
  }

  function filesOf(j) {
    var all = [];
    (j.subtasks || []).forEach(function (s) { (s.files || []).forEach(function (f) { all.push(f); }); });
    return unique(all);
  }

  function mergeText(res) {
    var br = res.branch ? ' (' + res.branch + ')' : '';
    switch (res.status) {
      case 'merged': return { ok: true, text: 'Merge feito na sua branch' + (res.commit ? ' · ' + String(res.commit).slice(0, 8) : '') + '.' };
      case 'dirty': return { ok: false, text: 'Sua árvore de trabalho tem alterações não commitadas. Faça commit ou stash e tente de novo. Nada foi alterado.' };
      case 'detached': return { ok: false, text: 'O repositório está com HEAD solto (sem branch). Entre numa branch e tente de novo.' };
      case 'conflict': return { ok: false, text: 'Conflito ao juntar' + br + '. O merge foi abortado e o repositório ficou como estava.' };
      case 'no_integration': return { ok: false, text: 'Este pedido não tem branch de integração.' };
      case 'not_finished': return { ok: false, text: 'O pedido ainda está rodando.' };
      case 'not_found': return { ok: false, text: 'Pedido não encontrado no servidor.' };
      default: return { ok: false, text: res.message || 'Não foi possível fazer o merge.' };
    }
  }

  function finalCard(j, sum, t) {
    var id = j.id;
    if (!j.isTerminal) {
      var tick = el('span', { class: 'live-elapsed', 'data-start': j.createdAt, text: dur(Date.now() - Date.parse(j.createdAt)) });
      return el('div', { class: 'cc run', role: 'group', 'aria-label': 'Pedido em andamento' }, [
        el('div', { class: 'runbar' }, [
          el('span', { class: 'pulse', 'aria-hidden': 'true' }),
          el('span', { class: 'c-run', text: j.status === 'planning' ? 'planejando' : 'rodando' }),
          tick,
          el('span', { class: 'muted', text: usd4(j.estimatedCostUsd) }),
          el('span', { class: 'grow' }),
          el('button', { type: 'button', class: 'btn-danger', 'data-k': 'cancel-' + id, text: 'Cancelar', onclick: function () { cancelJob(id); } })
        ])
      ]);
    }
    var cost = usd4(j.estimatedCostUsd), time = dur(j.durationMs);
    if (j.status === 'completed' && j.integrationBranch) {
      if (isDiscarded(id)) return el('div', { class: 'cc final-info', role: 'group', 'aria-label': 'Branches descartadas' }, [
        el('div', { class: 'final-title c-info', text: 'Branches descartadas' }),
        el('div', { class: 'final-note', text: 'As alterações deste pedido foram apagadas; sua branch não foi tocada.' })
      ]);
      var files = filesOf(j);
      var mg = S.merge[id] || {};
      var merged = isMerged(id) || (mg.res && mg.res.status === 'merged');
      var warn = j.unverified;
      var cmd = j.suggestedMergeCommand || ('git merge ' + j.integrationBranch);
      var btns = [
        el('button', { type: 'button', class: 'btn-ghost', 'data-k': 'diff-' + id, text: 'Ver diff', onclick: function () { openDiff(id, 'diff-' + id); } })
      ];
      if (!merged) btns.push(el('button', {
        type: 'button', class: 'btn-green', 'data-k': 'merge-' + id, disabled: !!mg.busy,
        text: mg.busy ? 'Juntando…' : 'Merge', onclick: function () { mergeJob(id); }
      }));
      btns.push(el('button', { type: 'button', class: 'btn-ghost', 'data-k': 'discard-' + id, text: 'Descartar', onclick: function () { discardJob(id); } }));
      var kids = [
        el('div', { class: 'final-title ' + (warn ? 'c-warn' : 'c-ok'), text: warn ? 'Concluído sem verificação' : 'Entregue' }),
        el('div', { class: 'cc-meta', text: [files.length ? plural(files.length, 'arquivo', 'arquivos') : null, time, cost].filter(Boolean).join(' · ') })
      ];
      if (warn) kids.push(el('div', { class: 'final-warn-text', text: 'Nada foi testado: este projeto não tem comando de teste. Confira o diff antes de juntar.' }));
      kids.push(el('code', { class: 'final-code', text: j.integrationBranch }));
      kids.push(el('div', { class: 'final-note', text: merged ? 'Sua branch recebeu este pedido.' : 'Sua branch não foi tocada. Merge junta com git merge --no-ff (ou rode você mesmo: ' + cmd + ').' }));
      kids.push(el('div', { class: 'final-btns' }, btns));
      if (mg.res) {
        var mt = mergeText(mg.res);
        kids.push(el('p', { class: 'merge-res ' + (mt.ok ? 'c-ok' : 'c-bad'), role: 'status', text: mt.text }));
      } else if (merged) kids.push(el('p', { class: 'merge-res c-ok', text: 'Merge feito.' }));
      if (S.discardErr[id]) kids.push(el('p', { class: 'merge-res c-bad', role: 'alert', text: S.discardErr[id] }));
      return el('div', { class: 'cc ' + (warn ? 'final-warn' : 'final-ok'), role: 'group', 'aria-label': warn ? 'Concluído sem verificação' : 'Pedido entregue' }, kids);
    }
    if (j.status === 'completed') {
      return el('div', { class: 'cc final-info', role: 'group', 'aria-label': 'Concluído sem alterações' }, [
        el('div', { class: 'final-title c-info', text: j.unverified ? 'Concluído sem verificação' : 'Concluído' }),
        el('div', { class: 'final-note', text: 'Este pedido não deixou alterações para juntar. ' + time + ' · ' + cost })
      ]);
    }
    if (j.status === 'planned') {
      return el('div', { class: 'cc final-info', role: 'group', 'aria-label': 'Plano pronto' }, [
        el('div', { class: 'final-title c-info', text: 'Plano pronto' }),
        el('div', { class: 'final-note', text: 'Só o plano foi pedido; nada foi executado. ' + cost })
      ]);
    }
    if (j.status === 'failed' && j.escalatedTo) {
      return el('div', { class: 'cc final-info', role: 'group', 'aria-label': 'Pedido replanejado' }, [
        el('div', { class: 'final-title c-info', text: 'Replanejado' }),
        el('div', { class: 'final-note', text: (j.reason ? j.reason + '. ' : '') + 'O Capataz abriu um pedido novo com o lead para refazer o trabalho.' }),
        el('div', { class: 'final-btns' }, [el('button', {
          type: 'button', class: 'btn-ghost', 'data-k': 'esc-' + id, text: 'Ir para o pedido novo',
          onclick: function () { jumpTo('job-' + j.escalatedTo); }
        })])
      ]);
    }
    if (j.status === 'failed') {
      var title = 'Falhou' + (j.failureKind === 'needs_human' ? ' · precisa de você' : j.failureKind === 'budget_exceeded' ? ' · orçamento' : '');
      var fk = [el('div', { class: 'final-title c-bad', text: title })];
      if (j.reason) fk.push(el('div', { class: 'cc-sub', text: j.reason }));
      fk.push(el('div', { class: 'cc-meta', text: time + ' · ' + cost }));
      var out = (j.lastTestOutput || []).slice(-12);
      if (out.length) {
        var pre = el('pre', { class: 'fail-out', tabindex: '0', 'aria-label': 'Final da saída dos testes' });
        pre.textContent = out.join('\n');
        fk.push(pre);
      }
      return el('div', { class: 'cc final-bad', role: 'group', 'aria-label': 'Motivo da falha' }, fk);
    }
    return el('div', { class: 'cc', role: 'group', 'aria-label': 'Cancelado' }, [
      el('div', { class: 'final-title c-muted', text: 'Cancelado' }),
      j.reason ? el('div', { class: 'final-note', text: j.reason }) : null
    ]);
  }

  function jumpTo(domId) {
    var n = $(domId);
    if (n) { n.scrollIntoView({ block: 'start' }); n.setAttribute('tabindex', '-1'); n.focus(); }
  }

  // ---------- ações sobre um job ----------
  function confirmDialog(text, okLabel, onOk, okClass) {
    var prev = document.activeElement;
    var back, close = function () {
      document.removeEventListener('keydown', onKey, true);
      if (back.parentNode) back.parentNode.removeChild(back);
      if (prev && prev.focus) prev.focus();
    };
    function onKey(e) { if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); close(); } }
    var cancel = el('button', { type: 'button', class: 'btn-ghost', text: 'Cancelar', onclick: close });
    var ok = el('button', { type: 'button', class: okClass || 'btn-danger', text: okLabel, onclick: function () { close(); onOk(); } });
    back = el('div', { class: 'modal-back', onclick: function (e) { if (e.target === back) close(); } }, [
      el('div', { class: 'modal', role: 'dialog', 'aria-modal': 'true', 'aria-labelledby': 'modal-text' }, [
        el('p', { id: 'modal-text', text: text }),
        el('div', { class: 'modal-btns' }, [cancel, ok])
      ])
    ]);
    document.addEventListener('keydown', onKey, true);
    document.body.appendChild(back);
    cancel.focus();
  }

  function forceRender() { S.sig = null; renderThread(); }

  function cancelJob(id) {
    api('/jobs/' + enc(id) + '/cancel', { method: 'POST' }).then(function () { refreshJob(id); refreshSide(); })
      .catch(function (e) { showError(e.message); });
  }

  function discardJob(id) {
    confirmDialog('Apagar as branches deste pedido? Isso não mexe na sua branch.', 'Apagar', function () {
      S.discardErr[id] = '';
      api('/jobs/' + enc(id) + '/discard', { method: 'POST' }).then(function () {
        markDiscarded(id);
        if (S.diffFor === id) closeDiff(true);
        refreshJob(id).then(function () { forceRender(); renderComposer(); renderSide(); });
      }).catch(function (e) { S.discardErr[id] = e.message; forceRender(); });
    });
  }

  function mergeJob(id) {
    var sum = S.byId[id];
    var br = sum && sum.integrationBranch ? sum.integrationBranch : 'a branch de integração';
    confirmDialog('Juntar ' + br + ' na branch atual do seu repositório com git merge --no-ff? É a única ação do Capataz que altera a sua branch.',
      'Fazer merge', function () { doMerge(id); }, 'btn-green');
  }

  function doMerge(id) {
    S.merge[id] = { busy: true }; forceRender();
    fetch('/jobs/' + enc(id) + '/merge', { method: 'POST' }).then(function (r) {
      return r.text().then(function (t) {
        var b = null;
        try { b = JSON.parse(t); } catch (e) { }
        return { http: r.status, body: b, text: t };
      });
    }).then(function (x) {
      var res = x.body && x.body.status ? x.body
        : { status: x.http === 404 ? 'not_found' : 'error', message: (x.body && (x.body.detail || x.body.title)) || x.text || ('HTTP ' + x.http) };
      if (res.status === 'merged') markMerged(id);
      S.merge[id] = { res: res };
      announce(mergeText(res).text);
      forceRender();
    }).catch(function (e) {
      S.merge[id] = { res: { status: 'error', message: e.message } };
      forceRender();
    });
  }

  // ---------- painel de alterações ----------
  var diffOpener = null;

  function parseDiff(text) {
    var files = [], cur = null, inHunk = false;
    text.split(/\r?\n/).forEach(function (line) {
      if (line.indexOf('diff --git ') === 0) {
        var m = /^diff --git a\/(.*?) b\/(.*)$/.exec(line);
        cur = { name: m ? m[2] : line.slice(11), add: 0, del: 0, lines: [], head: [] };
        files.push(cur); inHunk = false;
        return;
      }
      if (!cur) return;
      if (line.indexOf('@@') === 0) { inHunk = true; cur.lines.push({ k: 'hunk', t: line }); return; }
      if (!inHunk) { if (line) cur.head.push(line); return; }
      if (line.charAt(0) === '+') { cur.add++; cur.lines.push({ k: 'add', t: line }); }
      else if (line.charAt(0) === '-') { cur.del++; cur.lines.push({ k: 'del', t: line }); }
      else cur.lines.push({ k: 'ctx', t: line });
    });
    // O texto termina com uma quebra de linha: descarta a última linha de contexto vazia.
    files.forEach(function (f) {
      var l = f.lines[f.lines.length - 1];
      if (l && l.k === 'ctx' && l.t === '') f.lines.pop();
      if (!f.lines.length && f.head.length) {
        f.lines = f.head.filter(function (h) { return !/^(index |--- |\+\+\+ )/.test(h); }).map(function (h) { return { k: 'ctx', t: h }; });
      }
    });
    return { files: files };
  }

  function openDiff(id, openerKey) {
    var sum = S.byId[id];
    if (!sum) return;
    diffOpener = openerKey || null;
    S.diffFor = id;
    var df = S.diffs[id];
    if (!df || df.state === 'error') {
      S.diffs[id] = { state: 'loading', files: [], sel: 0, msg: '' };
      api('/jobs/' + enc(id) + '/diff').then(function (r) { return r.text(); }).then(function (txt) {
        var parsed = parseDiff(txt);
        S.diffs[id] = { state: 'ready', files: parsed.files, sel: 0, msg: '' };
        if (S.diffFor === id) renderDiff();
      }).catch(function (e) {
        S.diffs[id] = { state: 'error', files: [], sel: 0, msg: e.message };
        if (S.diffFor === id) renderDiff();
      });
    }
    $('diffpanel').hidden = false;
    renderDiff();
    $('dp-close').focus();
  }

  function closeDiff(silent) {
    if (!S.diffFor) return;
    S.diffFor = null;
    $('diffpanel').hidden = true;
    if (!silent && diffOpener) {
      var b = document.querySelector('[data-k="' + diffOpener + '"]');
      if (b) b.focus(); else ta.focus();
    }
  }

  function renderDiff() {
    var id = S.diffFor;
    var body = $('dp-body'); clear(body);
    if (!id) return;
    var sum = S.byId[id];
    $('dp-title').textContent = 'Alterações · ' + clip(sum ? sum.prompt : id, 70);
    var df = S.diffs[id] || { state: 'loading', files: [], sel: 0 };
    function msg(t) { body.appendChild(el('div', { class: 'panel-msg', text: t })); }
    if (isDiscarded(id)) { msg('As branches foram descartadas; as alterações não estão mais disponíveis.'); return; }
    if (df.state === 'loading') { msg('Carregando as alterações…'); return; }
    if (df.state === 'error') { msg('Não foi possível carregar as alterações: ' + df.msg); return; }
    if (!df.files.length) { msg('Nenhuma alteração.'); return; }
    if (df.sel >= df.files.length) df.sel = 0;
    var list = el('ul', { class: 'diff-files', 'aria-label': 'Arquivos alterados: ' + plural(df.files.length, 'arquivo', 'arquivos') });
    df.files.forEach(function (f, i) {
      var nums = el('span', { class: 'nums' });
      if (f.add) nums.appendChild(el('span', { class: 'add-n', text: '+' + f.add }));
      if (f.del) nums.appendChild(el('span', { class: 'del-n', text: '-' + f.del }));
      list.appendChild(el('li', null, [el('button', {
        type: 'button', class: 'diff-file' + (i === df.sel ? ' sel' : ''), 'aria-pressed': i === df.sel ? 'true' : 'false',
        onclick: function () { df.sel = i; renderDiff(); }
      }, [el('span', { class: 'fname', text: f.name }), nums])]));
    });
    var code = el('pre', { class: 'diff-code', tabindex: '0', 'aria-label': 'Alterações de ' + df.files[df.sel].name });
    df.files[df.sel].lines.forEach(function (l) {
      code.appendChild(el('span', { class: 'dl' + (l.k === 'ctx' ? '' : ' ' + l.k), text: l.t === '' ? ' ' : l.t }));
    });
    body.appendChild(list); body.appendChild(code);
  }

  // ---------- composer ----------
  function lastJobOfCur() {
    var t = curThread();
    return t ? t.last : null;
  }

  function renderComposer() {
    var p = S.project;
    var chip = $('chip-folder');
    chip.textContent = p ? p.name : 'Escolher pasta';
    chip.title = p ? p.path : 'Escolher a pasta do projeto';
    chip.setAttribute('aria-label', p ? 'Pasta do projeto: ' + p.name + '. Clique para trocar.' : 'Escolher a pasta do projeto');
    var tg = $('plan-toggle');
    tg.setAttribute('aria-checked', S.plan ? 'true' : 'false');
    tg.title = S.plan ? 'O Claude monta um plano antes de executar' : 'Execução direta, sem plano (mais barato)';
    var last = lastJobOfCur();
    var live = last ? liveSummary(last) : null;
    var ph;
    if (live && !live.isTerminal) ph = 'Há um pedido rodando neste fio. Só /cancelar por enquanto.';
    else if (live && canContinue(live)) ph = 'Continue este fio: peça o próximo ajuste. Enter envia, / mostra os comandos';
    else ph = 'Diga o que você quer que seja feito. Enter envia, / mostra os comandos';
    ta.placeholder = ph;
    renderSend();
  }

  function renderSend() {
    $('send').disabled = S.sending || !ta.value.trim();
  }

  function autoGrow() {
    ta.style.height = 'auto';
    ta.style.height = Math.min(ta.scrollHeight, 220) + 'px';
  }

  function setPlan(on) {
    S.plan = !!on; lsSet('capataz.plan', S.plan ? '1' : '0');
    renderComposer();
  }

  function submit() {
    var text = ta.value.trim();
    if (!text || S.sending) return;
    showError(''); showNote('');
    var m = /^\/([^\s]*)(?:\s+([\s\S]*))?$/.exec(text);
    if (m) { runCommand(m[1].toLowerCase(), (m[2] || '').trim()); return; }
    sendText(text, undefined);
  }

  function resetDraft() { ta.value = ''; autoGrow(); renderSend(); hideSlash(); }

  function runCommand(name, arg) {
    var known = CMDS.some(function (c) { return c.name === name; });
    if (!known) { showError('Comando desconhecido: /' + name + '. Digite / para ver a lista.'); return; }
    var last = lastJobOfCur();
    var live = last ? liveSummary(last) : null;
    switch (name) {
      case 'planejar':
        if (arg) { sendText(arg, true); return; }
        setPlan(true); resetDraft(); showNote('Planejar ligado: o próximo pedido passa pelo Claude.'); return;
      case 'sem-plano':
        if (arg) { sendText(arg, false); return; }
        setPlan(false); resetDraft(); showNote('Planejar desligado: execução direta.'); return;
      case 'novo':
        resetDraft(); newThread(false); return;
      case 'cancelar':
        if (!live || live.isTerminal) { showError('Não há pedido rodando neste fio.'); return; }
        resetDraft(); cancelJob(live.id); return;
      case 'diff':
        if (!live || !live.integrationBranch || live.status !== 'completed' || isDiscarded(live.id)) {
          showError('O último pedido deste fio não tem alterações para mostrar.'); return;
        }
        resetDraft(); openDiff(live.id, 'diff-' + live.id); return;
      case 'merge':
        if (!live || live.status !== 'completed' || !live.integrationBranch || isDiscarded(live.id)) {
          showError('O último pedido deste fio não tem branch para juntar.'); return;
        }
        if (isMerged(live.id)) { showError('O último pedido já foi juntado.'); return; }
        resetDraft(); mergeJob(live.id); return;
      case 'descartar':
        if (!live || live.status !== 'completed' || !live.integrationBranch || isDiscarded(live.id)) {
          showError('O último pedido deste fio não tem branches para descartar.'); return;
        }
        resetDraft(); discardJob(live.id); return;
    }
  }

  function sendText(text, planOverride) {
    if (S.sending) return;
    var last = lastJobOfCur();
    var live = last ? liveSummary(last) : null;
    if (live && !live.isTerminal) { showError('Há um pedido rodando neste fio. Use /cancelar para interromper.'); return; }
    var plan = planOverride === undefined ? S.plan : planOverride;
    var body = { prompt: text, skipPlan: !plan };
    if (!plan) body.escalateOnFailure = true;
    if (live && canContinue(live)) {
      body.continuesFrom = live.id;
    } else {
      var p = S.project;
      if (!p) { showError('Escolha a pasta do projeto.'); return; }
      if (!p.isRepo) { showError('Esta pasta não é um repositório git.'); return; }
      body.repoPath = p.path;
      if (p.testCommand) body.testCommand = p.testCommand;
      if (p.buildCommand) body.buildCommand = p.buildCommand;
    }
    S.sending = true; renderSend();
    json('/jobs', post(body)).then(function (s) {
      S.sending = false;
      resetDraft();
      refreshHeader();
      S.jd[s.id] = S.jd[s.id] || { j: s, events: [], seen: {}, es: null, done: false, wasRunning: !s.isTerminal, rt: null };
      return refreshSide().then(function () {
        var t = threadOfJob(s.id);
        if (!t) { S.extra[s.id] = summaryOf(s); buildThreads(); t = threadOfJob(s.id); }
        if (t) { S.forceBottom = true; go(t.rootId); }
        ta.focus();
      });
    }).catch(function (e) {
      S.sending = false; renderSend(); showError(e.message);
    });
  }

  // ---------- menu de comandos "/" ----------
  function updateSlash() {
    var m = /^\/([^\s]*)$/.exec(ta.value);
    if (!m) { hideSlash(); return; }
    var q = m[1].toLowerCase();
    var items = CMDS.filter(function (c) { return c.name.indexOf(q) === 0; });
    if (!items.length) { hideSlash(); return; }
    S.slash.items = items;
    if (S.slash.idx >= items.length) S.slash.idx = 0;
    S.slash.open = true;
    renderSlash();
  }
  function hideSlash() {
    S.slash.open = false; S.slash.idx = 0;
    var box = $('slash'); box.hidden = true; clear(box);
    ta.setAttribute('aria-expanded', 'false'); ta.removeAttribute('aria-activedescendant');
  }
  function renderSlash() {
    var box = $('slash'); clear(box);
    S.slash.items.forEach(function (c, i) {
      box.appendChild(el('div', {
        id: 'slash-' + i, class: 'slash-item', role: 'option', 'aria-selected': i === S.slash.idx ? 'true' : 'false',
        onmousedown: function (e) { e.preventDefault(); pickSlash(i, true); }
      }, [el('span', { class: 'slash-name', text: '/' + c.name }), el('span', { class: 'slash-desc', text: c.desc })]));
    });
    box.hidden = false;
    ta.setAttribute('aria-expanded', 'true');
    ta.setAttribute('aria-activedescendant', 'slash-' + S.slash.idx);
  }
  function pickSlash(i, execute) {
    var c = S.slash.items[i];
    if (!c) return;
    hideSlash();
    if (c.arg || !execute) {
      ta.value = '/' + c.name + (c.arg ? ' ' : '');
      autoGrow(); renderSend(); ta.focus();
      return;
    }
    ta.value = '/' + c.name;
    showError(''); showNote('');
    runCommand(c.name, '');
    ta.focus();
  }

  // ---------- ligações ----------
  ta.addEventListener('input', function () { autoGrow(); renderSend(); updateSlash(); });
  ta.addEventListener('keydown', function (e) {
    if (S.slash.open) {
      if (e.key === 'ArrowDown') { e.preventDefault(); S.slash.idx = (S.slash.idx + 1) % S.slash.items.length; renderSlash(); return; }
      if (e.key === 'ArrowUp') { e.preventDefault(); S.slash.idx = (S.slash.idx + S.slash.items.length - 1) % S.slash.items.length; renderSlash(); return; }
      if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); hideSlash(); return; }
      if (e.key === 'Tab') { e.preventDefault(); pickSlash(S.slash.idx, false); return; }
      if (e.key === 'Enter' && !e.shiftKey && !e.isComposing) {
        var c = S.slash.items[S.slash.idx];
        if (ta.value.trim().toLowerCase() !== '/' + c.name) { e.preventDefault(); pickSlash(S.slash.idx, true); return; }
      }
    }
    if (e.key === 'Enter' && !e.shiftKey && !e.isComposing) { e.preventDefault(); submit(); }
  });
  ta.addEventListener('blur', function () { setTimeout(function () { if (document.activeElement !== ta) hideSlash(); }, 120); });
  $('send').addEventListener('click', submit);
  $('chip-folder').addEventListener('click', pickFolder);
  $('plan-toggle').addEventListener('click', function () { setPlan(!S.plan); });
  $('new-thread').addEventListener('click', function () { closeSide(); newThread(false); });
  $('menu-btn').addEventListener('click', function () { if ($('side').classList.contains('open')) closeSide(); else openSide(); });
  $('scrim').addEventListener('click', closeSide);
  $('dp-close').addEventListener('click', function () { closeDiff(false); });
  document.addEventListener('keydown', function (e) {
    if ((e.ctrlKey || e.metaKey) && !e.shiftKey && !e.altKey && e.key.toLowerCase() === 'k') {
      e.preventDefault(); closeSide(); newThread(false);
    } else if (e.key === 'Escape') {
      if (document.querySelector('.modal-back')) return;
      if (S.diffFor) closeDiff(false);
      else if ($('side').classList.contains('open')) closeSide();
    }
  });
  window.addEventListener('hashchange', route);
  window.addEventListener('focus', function () { refreshSide(); });

  setInterval(refreshHeader, 15000);
  setInterval(function () {
    var running = S.jobs.some(function (j) { return !j.isTerminal; });
    if (running) refreshSide();
    var t = curThread();
    if (t) t.jobs.forEach(function (s) {
      var d = S.jd[s.id];
      if (d && d.j && !d.j.isTerminal) refreshJob(s.id);
    });
  }, 5000);
  setInterval(function () {
    var nodes = document.querySelectorAll('.live-elapsed');
    for (var i = 0; i < nodes.length; i++) nodes[i].textContent = dur(Date.now() - Date.parse(nodes[i].getAttribute('data-start')));
  }, 1000);

  // ---------- início ----------
  S.sig = null;
  renderFolder(); renderCmd(); renderComposer(); renderSide(); renderThread();
  refreshHeader();
  ta.focus();
  loadFolders().then(function (f) {
    if (!f.last) return null;
    return json('/ui/project?path=' + enc(f.last)).then(setProject);
  }).catch(function () { }).then(function () { return refreshSide(); }).then(function () { route(); });
})();
