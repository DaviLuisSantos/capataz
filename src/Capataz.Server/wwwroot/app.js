(function () {
  'use strict';
  var $ = function (id) { return document.getElementById(id); };
  var stream = null, pollTimer = null, currentId = null;

  function el(tag, attrs, children) {
    var e = document.createElement(tag);
    if (attrs) Object.keys(attrs).forEach(function (k) {
      if (k === 'class') e.className = attrs[k];
      else if (k === 'text') e.textContent = attrs[k];
      else if (k.indexOf('on') === 0) e.addEventListener(k.slice(2), attrs[k]);
      else e.setAttribute(k, attrs[k]);
    });
    (children || []).forEach(function (c) { if (c) e.appendChild(c); });
    return e;
  }
  function clear(n) { while (n.firstChild) n.removeChild(n.firstChild); }
  function money(n) { return '$' + (Number(n) || 0).toFixed(2); }
  function dur(ms) { var s = Math.round((ms || 0) / 1000); return s >= 60 ? Math.floor(s / 60) + 'm' + (s % 60) + 's' : s + 's'; }
  function status(s) { return String(s || '').toLowerCase(); }
  function badge(s) { return el('span', { class: 'badge s-' + status(s), text: String(s) }); }

  function api(path, opts) {
    return fetch(path, opts).then(function (r) {
      if (!r.ok) return r.text().then(function (t) {
        var msg = t;
        try {
          var j = JSON.parse(t);
          msg = j.detail || j.title || (j.errors ? Object.keys(j.errors).map(function (k) { return k + ': ' + j.errors[k].join(', '); }).join('; ') : t);
        } catch (e) { }
        throw new Error(msg || ('HTTP ' + r.status));
      });
      return r;
    });
  }
  function json(path, opts) { return api(path, opts).then(function (r) { return r.json(); }); }

  // Budget bar
  function loadBudget() {
    json('/budget').then(function (b) {
      var box = $('budget'); clear(box);
      var txt = 'Mês ' + b.month + ': ' + money(b.moneySpentUsd) + (b.moneyLimitUsd != null ? ' / ' + money(b.moneyLimitUsd) : ' (sem limite)') +
        ' · assinatura eq. ' + money(b.subscriptionEquivalentUsd) +
        ' · Claude hoje ' + b.claudeCallsToday + (b.claudeCallsPerDay != null ? '/' + b.claudeCallsPerDay : '') +
        ', semana ' + b.claudeCallsThisWeek + (b.claudeCallsPerWeek != null ? '/' + b.claudeCallsPerWeek : '');
      box.appendChild(el('div', { text: txt }));
      if (b.moneyLimitUsd) {
        var f = Math.min(1, b.moneySpentUsd / b.moneyLimitUsd);
        var bar = el('div', { class: 'bar' + (b.moneyBlocked || f >= 1 ? ' full' : f >= 0.8 ? ' warn' : '') }, [el('span')]);
        bar.firstChild.style.width = (f * 100) + '%';
        box.appendChild(bar);
      }
      if (b.moneyBlocked) box.appendChild(el('div', { class: 'error', text: 'Orçamento em dinheiro esgotado' }));
      if (b.claudeBlocked) box.appendChild(el('div', { class: 'error', text: 'Limite de chamadas Claude atingido' }));
    }).catch(function () { $('budget').textContent = 'Orçamento indisponível'; });
  }

  // Job list
  function loadJobs() {
    json('/jobs?limit=50').then(function (list) {
      var ul = $('jobs'); clear(ul);
      if (!list.length) ul.appendChild(el('li', { text: 'Nenhum job.' }));
      list.forEach(function (j) {
        ul.appendChild(el('li', { onclick: function () { location.hash = '#/job/' + encodeURIComponent(j.id); } }, [
          el('div', { class: 'row' }, [el('strong', { text: j.id }), badge(j.status)]),
          el('div', { class: 'prompt', text: j.prompt }),
          el('div', { class: 'meta', text: j.repoPath + ' · ' + money(j.estimatedCostUsd) + ' · ' + dur(j.durationMs) + ' · ' + new Date(j.createdAt).toLocaleString() })
        ]));
      });
    }).catch(function (e) { var ul = $('jobs'); clear(ul); ul.appendChild(el('li', { class: 'error', text: e.message })); });
  }

  function splitList(s) { return String(s || '').split(',').map(function (x) { return x.trim(); }).filter(Boolean); }

  function submitForm(ev) {
    ev.preventDefault();
    var f = ev.target, d = new FormData(f);
    var body = { repoPath: d.get('repoPath'), prompt: d.get('prompt'), planOnly: !!d.get('planOnly') };
    if (d.get('testCommand')) body.testCommand = d.get('testCommand');
    if (d.get('buildCommand')) body.buildCommand = d.get('buildCommand');
    var w = splitList(d.get('workers')); if (w.length) body.allowedWorkers = w;
    $('form-error').textContent = '';
    json('/jobs', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) })
      .then(function (s) { f.reset(); location.hash = '#/job/' + encodeURIComponent(s.id); })
      .catch(function (e) { $('form-error').textContent = e.message; });
  }

  // Job detail
  function stopStream() {
    if (stream) { stream.abort(); stream = null; }
    if (pollTimer) { clearTimeout(pollTimer); pollTimer = null; }
  }

  function showDetail(id) {
    currentId = id;
    $('view-list').hidden = true; $('view-detail').hidden = false;
    var root = $('detail'); clear(root);
    root.appendChild(el('div', { id: 'job-head' }));
    root.appendChild(el('div', { id: 'job-plan' }));
    root.appendChild(el('h3', { text: 'Eventos' }));
    root.appendChild(el('pre', { id: 'job-log', class: 'log' }));
    root.appendChild(el('div', { id: 'job-diff' }));
    refreshJob(id);
    startStream(id);
  }

  function refreshJob(id) {
    json('/jobs/' + encodeURIComponent(id)).then(function (j) {
      if (currentId !== id) return;
      renderJob(j);
      if (pollTimer) clearTimeout(pollTimer);
      if (!j.isTerminal) pollTimer = setTimeout(function () { refreshJob(id); }, 3000);
    }).catch(function (e) { var h = $('job-head'); if (h) h.textContent = e.message; });
  }

  function renderJob(j) {
    var head = $('job-head'); clear(head);
    head.appendChild(el('h2', { text: j.id + ' ' }, [badge(j.status)]));
    head.appendChild(el('p', { text: j.prompt }));
    head.appendChild(el('div', { class: 'meta', text: j.repoPath + ' · base ' + (j.baseRef || '') + ' · ' + dur(j.durationMs) + ' · total ' + money(j.estimatedCostUsd) }));
    var c = j.costByRole || {};
    head.appendChild(el('div', { class: 'meta', text: 'Custo por papel: lead ' + money(c.lead) + ' · workers ' + money(c.workers) + ' · reparo ' + money(c.repair) + ' · escalonamento ' + money(c.escalation) }));
    if (j.reason) head.appendChild(el('p', { class: 'error', text: (j.failureKind ? j.failureKind + ': ' : '') + j.reason }));

    var actions = el('div', { class: 'actions' });
    if (!j.isTerminal) actions.appendChild(el('button', { class: 'danger', text: 'Cancelar', onclick: function () {
      api('/jobs/' + encodeURIComponent(j.id) + '/cancel', { method: 'POST' }).then(function () { refreshJob(j.id); }).catch(function (e) { alert(e.message); });
    } }));
    if (j.integrationBranch) actions.appendChild(el('button', { text: 'Ver diff', onclick: function () { loadDiff(j.id); } }));
    head.appendChild(actions);

    if (j.suggestedMergeCommand) {
      var cmd = j.suggestedMergeCommand;
      head.appendChild(el('div', { class: 'merge' }, [el('code', { text: cmd }), el('button', { text: 'Copiar', onclick: function (ev) {
        var b = ev.target;
        if (navigator.clipboard) navigator.clipboard.writeText(cmd).then(function () {
          b.textContent = 'Copiado'; setTimeout(function () { b.textContent = 'Copiar'; }, 1500);
        }, function () { });
      } })]));
    }

    var plan = $('job-plan'); clear(plan);
    var subs = j.subtasks || [];
    if (subs.length) {
      plan.appendChild(el('h3', { text: 'Plano' }));
      if (j.plan && j.plan.summary) plan.appendChild(el('p', { text: j.plan.summary }));
      var tb = el('tbody');
      subs.forEach(function (s) {
        tb.appendChild(el('tr', null, [
          el('td', { text: s.id }), el('td', { text: s.title }), el('td', { text: s.worker }),
          el('td', { text: (s.dependsOn || []).join(', ') || '-' }),
          el('td', null, [badge(s.status)]),
          el('td', { text: s.costUsd != null ? money(s.costUsd) : '' }),
          el('td', { text: s.reason || '' })
        ]));
      });
      var th = el('thead', null, [el('tr', null, ['Id', 'Título', 'Worker', 'Depende de', 'Estado', 'Custo', 'Motivo'].map(function (t) { return el('th', { text: t }); }))]);
      plan.appendChild(el('table', null, [th, tb]));
    }
  }

  function loadDiff(id) {
    var box = $('job-diff'); clear(box);
    api('/jobs/' + encodeURIComponent(id) + '/diff').then(function (r) { return r.text(); }).then(function (t) {
      box.appendChild(el('h3', { text: 'Diff' }));
      var pre = el('pre', { class: 'diff' });
      t.split('\n').forEach(function (l) {
        var cls = l.indexOf('+++') === 0 || l.indexOf('---') === 0 ? '' : l[0] === '+' ? 'add' : l[0] === '-' ? 'del' : l.indexOf('@@') === 0 ? 'hunk' : '';
        pre.appendChild(el('div', { class: cls, text: l || ' ' }));
      });
      box.appendChild(pre);
    }).catch(function (e) { box.appendChild(el('p', { class: 'error', text: e.message })); });
  }

  // Live events: fetch-based SSE reader (the server uses named events, which EventSource cannot catch-all).
  function startStream(id) {
    var ctrl = new AbortController(); stream = ctrl;
    fetch('/jobs/' + encodeURIComponent(id) + '/events', { signal: ctrl.signal }).then(function (r) {
      if (!r.ok || !r.body) return;
      var reader = r.body.getReader(), dec = new TextDecoder(), buf = '';
      function pump() {
        return reader.read().then(function (res) {
          if (res.done) { if (currentId === id) refreshJob(id); return; }
          buf += dec.decode(res.value, { stream: true });
          var parts = buf.split(/\r?\n\r?\n/); buf = parts.pop();
          parts.forEach(function (p) { handleFrame(p, id); });
          return pump();
        });
      }
      return pump();
    }).catch(function () { });
  }

  function handleFrame(frame, id) {
    var type = '', data = [];
    frame.split(/\r?\n/).forEach(function (l) {
      if (l.indexOf('event:') === 0) type = l.slice(6).trim();
      else if (l.indexOf('data:') === 0) data.push(l.slice(5).replace(/^ /, ''));
    });
    if (!type && !data.length) return;
    var log = $('job-log'); if (!log || currentId !== id) return;
    var text = data.join('\n'), summary = '', label = type;
    try {
      var o = JSON.parse(text), p = o.payload !== undefined ? o.payload : o.data;
      summary = typeof p === 'string' ? p : p ? JSON.stringify(p) : '';
      if (o.subtaskId) label += ' [' + o.subtaskId + ']';
    } catch (e) { summary = text; }
    if (summary.length > 300) summary = summary.slice(0, 300) + '...';
    log.appendChild(document.createTextNode(label + (summary ? ' ' + summary : '') + '\n'));
    log.scrollTop = log.scrollHeight;
    if (type.indexOf('job.') === 0 || type.indexOf('plan.') === 0 || type.indexOf('subtask.') === 0) refreshJob(id);
  }

  // Routing
  function route() {
    stopStream(); currentId = null;
    var m = /^#\/job\/(.+)$/.exec(location.hash);
    if (m) { showDetail(decodeURIComponent(m[1])); return; }
    $('view-detail').hidden = true; $('view-list').hidden = false;
    loadJobs();
  }

  $('job-form').addEventListener('submit', submitForm);
  $('back').addEventListener('click', function (e) { e.preventDefault(); location.hash = ''; route(); });
  window.addEventListener('hashchange', route);
  loadBudget(); setInterval(loadBudget, 30000);
  route();
  setInterval(function () { if (!currentId) loadJobs(); }, 5000);
})();
