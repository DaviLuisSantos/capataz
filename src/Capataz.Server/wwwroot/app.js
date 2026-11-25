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
  function hhmmss(d) { d = new Date(d); return two(d.getHours()) + ':' + two(d.getMinutes()) + ':' + two(d.getSeconds()); }
  function dur(ms) {
    var s = Math.max(0, Math.round((ms || 0) / 1000));
    if (s >= 3600) return Math.floor(s / 3600) + 'h' + two(Math.floor((s % 3600) / 60)) + 'm';
    return s >= 60 ? Math.floor(s / 60) + 'm' + two(s % 60) + 's' : s + 's';
  }
  function plural(n, one, many) { return n + ' ' + (n === 1 ? one : many); }
  function norm(p) { return String(p || '').replace(/\\/g, '/').replace(/\/+$/, '').toLowerCase(); }
  function unique(a) { return a.filter(function (x, i) { return a.indexOf(x) === i; }); }

  var WORKER_NAMES = { dsh: 'DeepSeek', codex: 'Codex', claude: 'Claude' };
  function workerShort(w) { return WORKER_NAMES[w] || w; }
  function workerFull(w) { return WORKER_NAMES[w] ? WORKER_NAMES[w] + ' (' + w + ')' : w; }

  function reasonShort(kind, reason) {
    if (kind === 'needs_human') return 'precisa de você';
    if (kind === 'budget_exceeded') return 'orçamento';
    var t = reason || kind || '';
    return t.length > 48 ? t.slice(0, 47) + '…' : t;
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

  // ---------- estado ----------
  var S = {
    project: null,          // ProjectInfo
    folders: { last: null, recent: [] },
    textMode: false,        // seletor de pasta indisponível: campo de texto
    cmdEdit: false,         // editando os comandos de build/teste do projeto
    jobs: [],
    jobId: null,
    job: null,              // JobState
    events: [],
    seen: {},
    es: null,
    tab: 'diff',
    diff: null,             // { files: [...] }
    diffState: 'idle',      // idle | loading | ready | error
    diffMsg: '',
    sel: 0,
    sending: false,
    copied: false,
    discardError: '',
    sideReq: 0
  };

  var ta = $('pedido');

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

  // ---------- pasta e comandos ----------
  function setMsg(id, text) {
    var n = $(id);
    n.textContent = text || '';
    n.hidden = !text;
  }
  function showError(text) { setMsg('form-error', text); }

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
    renderFolder(); renderCmd(); renderRecent(); renderSend();
    if (changed) {
      if (S.jobId && S.job && norm(S.job.repoPath) !== norm(info.path)) location.hash = '';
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
      kids.push(el('span', { class: 'folder-change', text: '· trocar' }));
    } else {
      kids.push(el('span', { class: 'folder-name', text: 'Escolher a pasta do projeto' }));
    }
    slot.appendChild(el('button', {
      type: 'button', class: 'folder-btn', 'aria-label': 'Escolher a pasta do projeto', title: p ? p.path : '',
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
        setMsg('folder-msg', e.message);
        var inp = $('folder-input'); if (inp) inp.focus();
      } else {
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
    var items = (S.folders.recent || []).filter(function (p) { return norm(p) !== cur; }).slice(0, 5);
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
    slot.appendChild(el('button', { type: 'button', class: 'small-btn primary', text: 'Salvar', onclick: save }));
    slot.appendChild(el('button', { type: 'button', class: 'small-btn', text: 'Cancelar', onclick: cancel }));
  }

  // ---------- envio ----------
  // Commands never block sending: without a test command the job ends "concluído sem verificação".
  function blockReason() {
    var p = S.project;
    if (!p) return 'Escolha a pasta do projeto.';
    if (!p.isRepo) return 'Esta pasta não é um repositório git.';
    return '';
  }
  function renderSend() {
    $('send').disabled = S.sending || !ta.value.trim() || !!blockReason();
  }

  function send() {
    var text = ta.value.trim();
    if (!text || S.sending) return;
    var why = blockReason();
    if (why) { showError(why); return; }
    S.sending = true; renderSend(); showError('');
    var p = S.project;
    var body = { repoPath: p.path, prompt: text, skipPlan: !$('plano').checked };
    if (body.skipPlan) body.escalateOnFailure = true;
    if (p.testCommand) body.testCommand = p.testCommand;
    if (p.buildCommand) body.buildCommand = p.buildCommand;
    json('/jobs', post(body)).then(function (s) {
      ta.value = ''; S.sending = false; renderSend();
      refreshSide();
      refreshHeader();
      location.hash = '#/job/' + enc(s.id);
      ta.focus();
    }).catch(function (e) {
      S.sending = false; renderSend(); showError(e.message);
    });
  }

  // ---------- lista lateral ----------
  function statusInfo(j) {
    switch (j.status) {
      case 'completed':
        return j.unverified ? { text: 'concluído sem verificação', cls: 'c-warn' } : { text: 'aprovado', cls: 'c-ok' };
      case 'failed': {
        var r = reasonShort(j.failureKind, j.reason);
        return { text: 'falhou' + (r ? ' · ' + r : ''), cls: 'c-bad' };
      }
      case 'cancelled': return { text: 'cancelado', cls: 'c-muted' };
      case 'planned': return { text: 'plano pronto', cls: 'c-info' };
      default: return { text: 'rodando', cls: 'c-run' };
    }
  }

  function renderSide() {
    $('side-title').textContent = 'Pedidos' + (S.project ? ' · ' + S.project.name : '');
    var box = $('jobs'); clear(box);
    if (!S.jobs.length) {
      box.appendChild(el('div', { class: 'jobs-empty',
        text: S.project && S.project.isRepo ? 'Nenhum pedido nesta pasta ainda.' : 'Escolha uma pasta para ver os pedidos.' }));
      return;
    }
    S.jobs.forEach(function (j) {
      var st = statusInfo(j);
      var ms = j.isTerminal ? j.durationMs : Date.now() - Date.parse(j.createdAt);
      var meta = [hhmm(j.createdAt)];
      if (ms > 0) meta.push(dur(ms));
      meta.push(usd2(j.estimatedCostUsd));
      var sel = j.id === S.jobId;
      box.appendChild(el('a', {
        class: 'job-item' + (sel ? ' sel' : ''), href: '#/job/' + enc(j.id), 'aria-current': sel ? 'true' : null
      }, [
        el('div', { class: 'job-item-top' }, [el('span', { class: st.cls, text: st.text }), el('span', { text: meta.join(' · ') })]),
        j.escalatedTo ? el('div', { class: 'job-item-text c-info', role: 'link', text: 'replanejado → abrir pedido', onclick: function (ev) {
          ev.preventDefault(); ev.stopPropagation(); location.hash = '#/job/' + enc(j.escalatedTo);
        } }) : null,
        el('div', { class: 'job-item-text', text: j.prompt })
      ]));
    });
  }

  function refreshSide() {
    var p = S.project;
    if (!p || !p.isRepo) { S.jobs = []; renderSide(); return Promise.resolve(); }
    var req = ++S.sideReq;
    return json('/jobs?repo=' + enc(p.path) + '&limit=50').then(function (list) {
      if (req !== S.sideReq) return;
      S.jobs = list || [];
      renderSide();
    }).catch(function () { });
  }

  // ---------- pedido aberto ----------
  var TYPES = [
    'job.created', 'plan.requested', 'plan.created', 'plan.rejected', 'subtask.scheduled', 'subtask.skipped',
    'integration.started', 'integration.merged', 'integration.conflict', 'job.verify.started', 'job.verify.finished',
    'repair.started', 'repair.finished', 'escalation.started', 'budget.warning', 'budget.blocked',
    'job.completed', 'job.failed', 'job.cancelled',
    'worker.started', 'worker.finished', 'changes.committed', 'verify.started', 'verify.finished',
    'task.completed', 'task.failed', 'task.cancelled'
  ];
  var TERMINAL = ['job.completed', 'job.failed', 'job.cancelled'];

  function closeStream() {
    if (S.es) { S.es.close(); S.es = null; }
    if (refreshTimer) { clearTimeout(refreshTimer); refreshTimer = null; }
    if (renderTimer) { clearTimeout(renderTimer); renderTimer = null; }
  }

  function closeJob() {
    closeStream();
    S.jobId = null; S.job = null; S.events = []; S.seen = {};
    $('job').hidden = true; $('hint').hidden = false;
    renderSide();
  }

  function openJob(id) {
    closeStream();
    S.jobId = id; S.job = null; S.events = []; S.seen = {};
    S.tab = 'diff'; S.diff = null; S.diffState = 'idle'; S.diffMsg = ''; S.sel = 0;
    S.copied = false; S.discardError = '';
    $('job').hidden = false; $('hint').hidden = true;
    renderAll();
    renderSide();
    refreshJob(id);
    openStream(id);
  }

  var refreshTimer = null, renderTimer = null;

  function openStream(id) {
    var es = new EventSource('/jobs/' + enc(id) + '/events');
    S.es = es;
    TYPES.forEach(function (t) {
      es.addEventListener(t, function (e) { onFrame(id, t, e); });
    });
  }

  function onFrame(id, type, e) {
    if (id !== S.jobId) return;
    var d;
    try { d = JSON.parse(e.data); } catch (x) { return; }
    if (!d || d.id === undefined || d.id === null) return; // saída ao vivo do worker
    if (S.seen[d.id]) return;
    S.seen[d.id] = true;
    S.events.push({ id: d.id, type: type, at: d.occurredAt, subtaskId: d.subtaskId || null, payload: d.payload || {} });
    scheduleRender();
    scheduleRefresh();
    if (TERMINAL.indexOf(type) >= 0 && S.es) { S.es.close(); S.es = null; }
  }

  function scheduleRefresh() {
    if (refreshTimer) clearTimeout(refreshTimer);
    var id = S.jobId;
    refreshTimer = setTimeout(function () { refreshTimer = null; refreshJob(id); }, 300);
  }
  function scheduleRender() {
    if (renderTimer) return;
    renderTimer = setTimeout(function () { renderTimer = null; renderAll(); }, 120);
  }

  function refreshJob(id) {
    return json('/jobs/' + enc(id)).then(function (j) {
      if (id !== S.jobId) return;
      var was = S.job && S.job.isTerminal;
      S.job = j;
      renderAll();
      if (j.isTerminal && !was) {
        refreshHeader(); refreshSide();
        if (j.status === 'completed' && j.integrationBranch && !isDiscarded(id)) loadDiff(id);
      }
    }).catch(function () { });
  }

  function sortedEvents() {
    return S.events.slice().sort(function (a, b) { return a.id - b.id; });
  }

  // ---------- renderização do pedido ----------
  function liveMs(j) { return j.isTerminal ? j.durationMs : Date.now() - Date.parse(j.createdAt); }

  function renderAll() {
    var j = S.job;
    if (!j) {
      $('job-state').textContent = 'carregando…'; $('job-title').textContent = '';
      clear($('job-actions')); clear($('job-cost')); clear($('job-steps')); clear($('job-cards')); clear($('job-box'));
      renderTabs(); renderPanel();
      return;
    }
    renderHead(j); renderSteps(j); renderCards(j); renderBox(j); renderTabs(); renderPanel();
  }

  function lastVerify(evs) {
    for (var i = evs.length - 1; i >= 0; i--)
      if (evs[i].type === 'job.verify.finished') return evs[i];
    return null;
  }

  function renderHead(j) {
    var evs = sortedEvents();
    var st = $('job-state'); clear(st);
    var d = dur(liveMs(j));
    var txt, cls;
    if (j.status === 'completed' && j.unverified) {
      txt = 'concluído sem verificação · nada foi testado · ' + d; cls = 'c-warn';
    } else if (j.status === 'completed') {
      var v = lastVerify(evs);
      txt = 'aprovado · ' + (v && !v.payload.passed ? 'testes falharam' : 'testes passaram') + ' · ' + d; cls = 'c-ok';
    } else if (j.status === 'failed') {
      var r = reasonShort(j.failureKind, j.reason);
      txt = 'falhou' + (r ? ' · ' + r : '') + ' · ' + d; cls = 'c-bad';
    } else if (j.status === 'cancelled') { txt = 'cancelado · ' + d; cls = 'c-muted'; }
    else if (j.status === 'planned') { txt = 'plano pronto · ' + d; cls = 'c-info'; }
    else { txt = 'rodando · ' + d; cls = 'c-run'; }
    st.className = 'job-state ' + cls;
    st.textContent = txt;
    if (j.escalatedTo) {
      st.appendChild(document.createTextNode(' · '));
      st.appendChild(el('a', { href: '#/job/' + enc(j.escalatedTo), text: 'replanejado → abrir pedido' }));
    }
    $('job-title').textContent = j.prompt;

    var act = $('job-actions');
    if (!j.isTerminal) {
      if (!act.firstChild) {
        act.appendChild(el('button', { type: 'button', class: 'btn-danger', text: 'Cancelar', onclick: cancelJob }));
      }
    } else clear(act);

    renderCost(j);
  }

  function cancelJob() {
    var id = S.jobId;
    api('/jobs/' + enc(id) + '/cancel', { method: 'POST' }).then(function () { refreshJob(id); })
      .catch(function (e) { showError(e.message); });
  }

  function renderCost(j) {
    var box = $('job-cost'); clear(box);
    var c = j.costByRole || {};
    var plan = c.lead || 0, exec = c.workers || 0, rep = (c.repair || 0) + (c.escalation || 0);
    var total = j.estimatedCostUsd || 0;
    box.appendChild(el('div', { class: 'cost-row' }, [el('span', { text: 'Custo total' }), el('b', { text: usd4(total) })]));
    var sum = plan + exec + rep;
    var parts = [
      { n: 'plano', v: plan, c: '#F0B352' },
      { n: 'execução', v: exec, c: '#7AB0FF' },
      { n: 'reparo', v: rep, c: '#5DD39E' }
    ].filter(function (p) { return p.v > 0; });
    var bar = el('div', { class: 'cost-bar', 'aria-hidden': 'true' });
    parts.forEach(function (p) {
      var s = el('span'); s.style.width = (sum > 0 ? p.v / sum * 100 : 0) + '%'; s.style.background = p.c; bar.appendChild(s);
    });
    box.appendChild(bar);
    var legend = el('div', { class: 'cost-legend' });
    parts.forEach(function (p) {
      var n = el('span', { text: p.n }); n.style.color = p.c;
      legend.appendChild(el('span', null, [n, ' ' + nf4.format(p.v)]));
    });
    box.appendChild(legend);
  }

  function lastOf(evs, types) {
    for (var i = evs.length - 1; i >= 0; i--) if (types.indexOf(evs[i].type) >= 0) return evs[i];
    return null;
  }

  function stagesOf(j) {
    var evs = sortedEvents();
    var term = j.isTerminal;
    var subs = j.subtasks || [];
    var out = [];

    // 1 · Plano
    if (j.skipPlan) out.push({ name: '1 · Plano', line: 'sem plano', st: 'execução direta', cls: 'c-muted' });
    else if (j.plan) {
      var n = (j.plan.subtasks || []).length || subs.length;
      out.push({ name: '1 · Plano', line: 'Claude · ' + plural(n, 'subtarefa', 'subtarefas'), st: 'feito', cls: 'c-ok' });
    } else if (j.status === 'failed') out.push({ name: '1 · Plano', line: 'Claude', st: 'falhou', cls: 'c-bad' });
    else if (j.status === 'cancelled') out.push({ name: '1 · Plano', line: 'Claude', st: 'cancelado', cls: 'c-muted' });
    else out.push({ name: '1 · Plano', line: 'Claude', st: 'rodando', cls: 'c-run' });

    // 2 · Execução
    var repairs = evs.filter(function (e) { return e.type === 'repair.finished'; }).length;
    var ex = { name: '2 · Execução', line: '—', st: term ? 'não executado' : 'aguardando', cls: term ? 'c-muted' : 'c-wait' };
    if (subs.length) {
      var workers = unique(subs.map(function (s) { return workerShort(s.worker); })).join(', ');
      var parallel = subs.length > 1 && subs.every(function (s) { return !(s.dependsOn && s.dependsOn.length); });
      ex.line = subs.length === 1 ? '1 subtarefa · ' + workers
        : (parallel ? subs.length + ' em paralelo' : plural(subs.length, 'subtarefa', 'subtarefas')) + ' · ' + workers;
      var failed = subs.some(function (s) { return s.status === 'failed'; });
      var cancelled = subs.some(function (s) { return s.status === 'cancelled'; }) || j.status === 'cancelled';
      var done = subs.every(function (s) { return s.status === 'succeeded' || s.status === 'skipped'; });
      var idle = subs.every(function (s) { return s.status === 'pending' || s.status === 'queued'; });
      if (failed) { ex.st = 'falhou'; ex.cls = 'c-bad'; }
      else if (done) { ex.st = 'feito'; ex.cls = 'c-ok'; }
      else if (cancelled) { ex.st = 'cancelado'; ex.cls = 'c-muted'; }
      else if (term) { ex.st = 'não executado'; ex.cls = 'c-muted'; }
      else if (idle) { ex.st = 'aguardando'; ex.cls = 'c-wait'; }
      else { ex.st = 'rodando'; ex.cls = 'c-run'; }
      if (repairs > 0) ex.st += ' · ' + plural(repairs, 'reparo', 'reparos');
    }
    out.push(ex);

    // 3 · Integração
    var ig = { name: '3 · Integração', line: '—', st: term ? 'não executado' : 'aguardando', cls: term ? 'c-muted' : 'c-wait' };
    var started = lastOf(evs, ['integration.started']);
    var res = lastOf(evs, ['integration.merged', 'integration.conflict', 'integration.started']);
    var nBr = started && started.payload.branches ? started.payload.branches.length : (j.completedSubtasks || []).length;
    if (res && res.type === 'integration.merged' || (!res && j.integrationBranch)) {
      ig.line = plural(nBr, 'branch unida', 'branches unidas'); ig.st = 'sem conflito'; ig.cls = 'c-ok';
    } else if (res && res.type === 'integration.conflict') {
      ig.line = plural(nBr, 'branch', 'branches'); ig.st = 'conflito'; ig.cls = 'c-bad';
    } else if (res) {
      ig.line = plural(nBr, 'branch', 'branches'); ig.st = term ? 'interrompido' : 'rodando'; ig.cls = term ? 'c-muted' : 'c-run';
    }
    out.push(ig);

    // 4 · Testes
    var ts = { name: '4 · Testes', line: j.testCommand || 'sem comando de teste', mono: !!j.testCommand,
      st: !j.testCommand ? 'não verificado' : term ? 'não executado' : 'aguardando',
      cls: !j.testCommand ? 'c-warn' : term ? 'c-muted' : 'c-wait' };
    var lv = lastOf(evs, ['job.verify.started', 'job.verify.finished']);
    if (lv && lv.type === 'job.verify.finished') {
      ts.st = lv.payload.passed ? 'passaram' : 'falharam'; ts.cls = lv.payload.passed ? 'c-ok' : 'c-bad';
    } else if (lv) {
      ts.st = term ? 'interrompido' : 'rodando'; ts.cls = term ? 'c-muted' : 'c-run';
    } else if (j.status === 'completed' && j.testCommand) { ts.st = 'passaram'; ts.cls = 'c-ok'; }
    out.push(ts);
    return out;
  }

  function renderSteps(j) {
    var ol = $('job-steps'); clear(ol);
    stagesOf(j).forEach(function (s) {
      ol.appendChild(el('li', { class: 'step' }, [
        el('div', { class: 'step-name', text: s.name }),
        el('div', { class: 'step-line' + (s.mono ? ' mono' : ''), text: s.line }),
        el('div', { class: 'step-state ' + s.cls, text: s.st })
      ]));
    });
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

  function renderCards(j) {
    var box = $('job-cards'); clear(box);
    (j.subtasks || []).forEach(function (s) {
      var info = SUB_STATE[s.status] || [String(s.status), 'c-muted'];
      box.appendChild(el('div', { class: 'card' }, [
        el('div', { class: 'card-top' }, [
          el('b', { class: 'card-id', text: s.id }),
          el('span', { class: 'card-state ' + info[1], text: info[0] })
        ]),
        el('div', { class: 'card-title', text: s.title }),
        el('div', { class: 'card-meta', text: subtaskMeta(s) })
      ]));
    });
    box.hidden = !(j.subtasks || []).length;
  }

  // ---- descartar / copiar ----
  function isDiscarded(id) {
    try { return localStorage.getItem('capataz.discarded.' + id) === '1'; } catch (e) { return false; }
  }
  function markDiscarded(id) {
    try { localStorage.setItem('capataz.discarded.' + id, '1'); } catch (e) { }
  }

  function copyText(text, done) {
    function fallback() {
      var t = el('textarea', { 'aria-hidden': 'true' });
      t.value = text; t.style.position = 'fixed'; t.style.opacity = '0';
      document.body.appendChild(t); t.select();
      var ok = false;
      try { ok = document.execCommand('copy'); } catch (e) { }
      document.body.removeChild(t);
      if (ok) done();
    }
    if (navigator.clipboard && navigator.clipboard.writeText) {
      navigator.clipboard.writeText(text).then(done, fallback);
    } else fallback();
  }

  function confirmDialog(text, okLabel, onOk) {
    var prev = document.activeElement;
    var back, close = function () {
      document.removeEventListener('keydown', onKey, true);
      if (back.parentNode) back.parentNode.removeChild(back);
      if (prev && prev.focus) prev.focus();
    };
    function onKey(e) { if (e.key === 'Escape') { e.preventDefault(); close(); } }
    var cancel = el('button', { type: 'button', class: 'btn-ghost', text: 'Cancelar', onclick: close });
    var ok = el('button', { type: 'button', class: 'btn-danger', text: okLabel, onclick: function () { close(); onOk(); } });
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

  function discardJob() {
    var id = S.jobId;
    confirmDialog('Apagar as branches deste pedido? Isso não mexe na sua branch.', 'Apagar', function () {
      S.discardError = '';
      api('/jobs/' + enc(id) + '/discard', { method: 'POST' }).then(function () {
        markDiscarded(id);
        if (id !== S.jobId) return;
        S.diffState = 'idle';
        return refreshJob(id).then(function () { renderAll(); });
      }).catch(function (e) { S.discardError = e.message; renderAll(); });
    });
  }

  function renderBox(j) {
    var box = $('job-box'); clear(box);
    if (j.status === 'completed' && j.integrationBranch) {
      if (isDiscarded(j.id)) {
        box.appendChild(el('div', { class: 'deliver' }, [
          el('div', { class: 'deliver-text' }, [el('div', { class: 'deliver-note', text: 'Branches descartadas.' })])
        ]));
        return;
      }
      var cmd = j.suggestedMergeCommand || ('git merge ' + j.integrationBranch);
      var copy = el('button', { type: 'button', class: 'btn-green', text: S.copied ? 'Copiado' : 'Copiar comando', onclick: function () {
        copyText(cmd, function () {
          S.copied = true; renderBox(S.job);
          setTimeout(function () { S.copied = false; if (S.job) renderBox(S.job); }, 2000);
        });
      } });
      var kids = [
        el('div', { class: 'deliver-text' }, [
          el('div', { class: 'deliver-note', text: 'Pronto para você juntar. Sua branch não foi tocada.' }),
          el('code', { text: cmd })
        ]),
        el('div', { class: 'deliver-btns' }, [copy, el('button', { type: 'button', class: 'btn-ghost', text: 'Descartar', onclick: discardJob })])
      ];
      if (S.discardError) kids.push(el('p', { class: 'deliver-error', text: S.discardError }));
      box.appendChild(el('div', { class: 'deliver' }, kids));
      return;
    }
    if (j.status === 'failed' || j.status === 'cancelled') {
      var title = j.status === 'failed'
        ? 'Falhou' + (j.failureKind === 'needs_human' ? ' · precisa de você' : j.failureKind === 'budget_exceeded' ? ' · orçamento' : '')
        : 'Cancelado';
      var kids2 = [el('div', { class: 'fail-title', text: title })];
      if (j.reason) kids2.push(el('div', { class: 'fail-reason', text: j.reason }));
      if (j.escalatedTo) kids2.push(el('a', { class: 'fail-reason', href: '#/job/' + enc(j.escalatedTo), text: 'replanejado → abrir pedido' }));
      var out = j.lastTestOutput || [];
      var pre = null;
      if (out.length) {
        pre = el('pre', { class: 'fail-out', tabindex: '0', 'aria-label': 'Final da saída dos testes' });
        pre.textContent = out.join('\n');
        kids2.push(pre);
      }
      box.appendChild(el('div', { class: 'fail', role: 'group', 'aria-label': 'Motivo da falha' }, kids2));
      if (pre) pre.scrollTop = pre.scrollHeight;
    }
  }

  // ---- abas ----
  function setTab(t) {
    S.tab = t;
    renderTabs(); renderPanel();
  }

  function renderTabs() {
    var n = S.diff && S.diff.files ? S.diff.files.length : null;
    $('t-diff').textContent = 'Alterações' + (n !== null ? ' · ' + plural(n, 'arquivo', 'arquivos') : '');
    var d = S.tab === 'diff';
    $('t-diff').setAttribute('aria-selected', d ? 'true' : 'false'); $('t-diff').tabIndex = d ? 0 : -1;
    $('t-log').setAttribute('aria-selected', d ? 'false' : 'true'); $('t-log').tabIndex = d ? -1 : 0;
    $('panel').setAttribute('aria-labelledby', d ? 't-diff' : 't-log');
  }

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

  function loadDiff(id) {
    S.diffState = 'loading'; renderPanel();
    api('/jobs/' + enc(id) + '/diff').then(function (r) { return r.text(); }).then(function (t) {
      if (id !== S.jobId) return;
      S.diff = parseDiff(t); S.diffState = 'ready'; S.sel = 0;
      renderTabs(); renderPanel();
    }).catch(function (e) {
      if (id !== S.jobId) return;
      S.diffState = 'error'; S.diffMsg = e.message;
      renderPanel();
    });
  }

  function msgPanel(text) { return el('div', { class: 'panel-msg', text: text }); }

  function renderPanel() {
    var panel = $('panel'); clear(panel);
    var j = S.job;
    if (S.tab === 'log') { renderLog(panel); return; }
    if (!j || !j.isTerminal) { panel.appendChild(msgPanel('As alterações aparecem quando o pedido terminar.')); return; }
    if (j.status !== 'completed' || !j.integrationBranch) {
      panel.appendChild(msgPanel('Este pedido não deixou alterações para juntar.')); return;
    }
    if (isDiscarded(j.id)) { panel.appendChild(msgPanel('As branches foram descartadas; as alterações não estão mais disponíveis.')); return; }
    if (S.diffState === 'loading' || S.diffState === 'idle') { panel.appendChild(msgPanel('Carregando as alterações…')); return; }
    if (S.diffState === 'error') { panel.appendChild(msgPanel('Não foi possível carregar as alterações: ' + S.diffMsg)); return; }
    var files = S.diff.files;
    if (!files.length) { panel.appendChild(msgPanel('Nenhuma alteração.')); return; }
    if (S.sel >= files.length) S.sel = 0;

    var list = el('ul', { class: 'diff-files', 'aria-label': 'Arquivos alterados' });
    files.forEach(function (f, i) {
      var nums = el('span', { class: 'nums' });
      if (f.add) nums.appendChild(el('span', { class: 'add-n', text: '+' + f.add }));
      if (f.del) nums.appendChild(el('span', { class: 'del-n', text: '-' + f.del }));
      list.appendChild(el('li', null, [el('button', {
        type: 'button', class: 'diff-file' + (i === S.sel ? ' sel' : ''), 'aria-pressed': i === S.sel ? 'true' : 'false',
        onclick: function () { S.sel = i; renderPanel(); }
      }, [el('span', { class: 'fname', text: f.name }), nums])]));
    });
    var code = el('pre', { class: 'diff-code', tabindex: '0', 'aria-label': 'Alterações de ' + files[S.sel].name });
    files[S.sel].lines.forEach(function (l) {
      code.appendChild(el('span', { class: 'dl' + (l.k === 'ctx' ? '' : ' ' + l.k), text: l.t === '' ? ' ' : l.t }));
    });
    panel.appendChild(el('div', { class: 'diff-wrap' }, [list, code]));
  }

  // ---- atividade ----
  function evDur(ms) { return dur(ms); }

  function describe(e, ctx) {
    var p = e.payload || {}, sub = e.subtaskId ? e.subtaskId + ' ' : '';
    switch (e.type) {
      case 'job.created': return p.skipPlan ? 'pedido criado · sem plano' : 'pedido criado';
      case 'plan.requested': return 'plano pedido ao Claude' + (p.attempt > 1 ? ' · tentativa ' + p.attempt : '');
      case 'plan.created': {
        var n = p.plan && p.plan.subtasks ? p.plan.subtasks.length : 0;
        var cost = (p.attempts || []).reduce(function (a, x) { return a + (x.costUsd || 0); }, 0);
        if (!(p.attempts || []).length) return 'execução direta · sem plano';
        return 'plano criado · ' + plural(n, 'subtarefa', 'subtarefas') + ' · ' + usd4(cost);
      }
      case 'plan.rejected': return 'plano rejeitado' + (p.reason ? ' · ' + p.reason : '');
      case 'subtask.scheduled': return p.subtaskId + ' → ' + p.worker;
      case 'subtask.skipped': return p.subtaskId + ' ignorada' + (p.reason ? ' · ' + p.reason : '');
      case 'worker.started': return sub + 'começou';
      case 'worker.finished': return sub + 'worker terminou · ' + evDur(p.durationMs) + (p.timedOut ? ' · estourou o tempo' : '');
      case 'changes.committed': return sub + 'alterações salvas · ' + plural((p.files || []).length, 'arquivo', 'arquivos');
      case 'verify.started': return sub + 'verificando' + (p.command ? ' · ' + p.command : '');
      case 'verify.finished': return sub + (p.passed ? 'terminou · build passou' : 'verificação falhou');
      case 'task.completed': return sub + (p.approved ? 'aprovada' : 'rejeitada');
      case 'task.failed': return sub + 'falhou' + (p.reason ? ' · ' + p.reason : '');
      case 'task.cancelled': return sub + 'cancelada';
      case 'integration.started': return 'integração · ' + plural((p.branches || []).length, 'branch', 'branches');
      case 'integration.merged': return 'integração · branches unidas, sem conflito';
      case 'integration.conflict': return 'integração · conflito' + (p.conflictFiles && p.conflictFiles.length ? ' em ' + plural(p.conflictFiles.length, 'arquivo', 'arquivos') : '');
      case 'job.verify.started': ctx.cmd = p.command; return (p.command || 'testes') + ' · rodando';
      case 'job.verify.finished': return (ctx.cmd || 'testes') + ' · ' + (p.passed ? 'passou' : 'falhou');
      case 'repair.started': {
        var tr = { build_failed: 'build falhou', no_changes: 'sem alterações', merge_conflict: 'conflito de merge', test_failed: 'testes falharam' };
        return 'reparo · ' + String(p.target || '').replace('subtask:', '') + ' no degrau ' + p.rung + ' (' + p.worker + ') · ' + (tr[p.trigger] || p.trigger);
      }
      case 'repair.finished': return 'reparo · ' + String(p.target || '').replace('subtask:', '') + (p.succeeded ? ' reparada' : ' não resolveu');
      case 'escalation.started': return 'escalonado para ' + p.worker + ' (degrau ' + p.toRung + ')';
      case 'budget.warning': return 'aviso de orçamento · ' + p.kind + ' em ' + Math.round((p.fraction || 0) * 100) + '%';
      case 'budget.blocked': return 'orçamento · ' + (p.action === 'swapped' ? 'worker trocado' : 'recusado') + ' · ' + p.kind;
      case 'job.completed':
        if (p.planOnly) return 'plano pronto';
        return (ctx.unverified ? 'concluído sem verificação em ' : 'aprovado em ') + evDur(ctx.start ? Date.parse(e.at) - ctx.start : 0);
      case 'job.failed': return 'falhou' + (p.reason ? ' · ' + p.reason : '');
      case 'job.cancelled': return 'cancelado' + (p.reason ? ' · ' + p.reason : '');
      default: return e.type;
    }
  }

  function renderLog(panel) {
    var evs = sortedEvents();
    var ctx = { start: evs.length ? Date.parse(evs[0].at) : 0, cmd: null, unverified: !!(S.job && S.job.unverified) };
    var lines = evs.map(function (e) { return hhmmss(e.at) + '  ' + describe(e, ctx); });
    var pre = el('pre', { class: 'log', tabindex: '0', 'aria-label': 'Linha do tempo do pedido' });
    pre.textContent = lines.length ? lines.join('\n') : 'Sem eventos ainda.';
    panel.appendChild(pre);
  }

  // ---------- rotas ----------
  function route() {
    var m = /^#\/job\/(.+)$/.exec(location.hash);
    if (m) {
      var id = decodeURIComponent(m[1]);
      if (id !== S.jobId) openJob(id);
    } else if (S.jobId) closeJob();
  }

  // ---------- ligações ----------
  ta.addEventListener('input', renderSend);
  ta.addEventListener('keydown', function (e) {
    if (e.key === 'Enter' && !e.shiftKey && !e.isComposing) { e.preventDefault(); send(); }
  });
  $('send').addEventListener('click', send);
  $('t-diff').addEventListener('click', function () { setTab('diff'); });
  $('t-log').addEventListener('click', function () { setTab('log'); });
  [$('t-diff'), $('t-log')].forEach(function (b) {
    b.addEventListener('keydown', function (e) {
      if (e.key === 'ArrowRight' || e.key === 'ArrowLeft') {
        var t = S.tab === 'diff' ? 'log' : 'diff';
        setTab(t); $(t === 'diff' ? 't-diff' : 't-log').focus();
      }
    });
  });
  window.addEventListener('hashchange', route);
  window.addEventListener('focus', function () { refreshSide(); });

  setInterval(refreshHeader, 15000);
  setInterval(function () {
    var running = S.jobs.some(function (j) { return !j.isTerminal; });
    if (running) refreshSide();
    if (S.job && !S.job.isTerminal && S.jobId) refreshJob(S.jobId);
  }, 5000);
  setInterval(function () { if (S.job && !S.job.isTerminal) renderHead(S.job); }, 1000);

  // ---------- início ----------
  renderFolder(); renderCmd(); renderSend(); renderSide();
  refreshHeader();
  ta.focus();
  loadFolders().then(function (f) {
    if (!f.last) return null;
    return json('/ui/project?path=' + enc(f.last)).then(setProject);
  }).catch(function () { }).then(function () { route(); });
})();
