// po-dev.js — drives po-dev.html (the Tab developer window). This repo owns this file.
// Polls the server every 2 s and reads the opener page's live stats (window.__poStats).
// A separate file because some Po apps forbid inline script in their CSP.
(function () {
  var DIAG_CANDIDATES = ['/api/diag', '/health/json', '/health'];
  var diagUrl = null;
  var $ = function (id) { return document.getElementById(id); };

  function el(tag, className, text) {
    var node = document.createElement(tag);
    if (className) node.className = className;
    if (text !== undefined && text !== null) node.textContent = String(text);
    return node;
  }

  function badgeEl(status) {
    var s = String(status || '').toLowerCase();
    var cls = /healthy|ok|up|reachable|pass|working|ready/.test(s) ? 'ok'
            : /degraded|warn|slow|not.?configured|unknown|skipped/.test(s) ? 'warn' : 'bad';
    return el('span', 'po-badge po-badge--' + cls, status || '?');
  }

  function setEmptyMessage(container, text) {
    container.replaceChildren(el('p', 'empty', text));
  }

  // Collect {name, status, ms} entries from whatever shape the app's diag JSON has.
  function collect(node, out, nameHint) {
    if (!node || typeof node !== 'object' || out.length > 60) return;
    if (Array.isArray(node)) { node.forEach(function (n) { collect(n, out); }); return; }
    var status = node.status || node.Status || node.state || node.verdict;
    var name = node.label || node.name || node.Name || node.key || node.title || nameHint;
    if (status && name && typeof status === 'string') {
      var ms = node.durationMs || node.latencyMs || node.duration || node.elapsedMs || node.ms;
      out.push({ name: name, status: status, ms: typeof ms === 'number' ? Math.round(ms) : (typeof ms === 'string' ? ms : '') });
    }
    Object.keys(node).forEach(function (k) {
      var v = node[k];
      if (v && typeof v === 'object') collect(v, out, k);
    });
  }

  // The first candidate that answers OK with JSON holding at least one named check. An app may
  // answer an unknown /api/* path with a JSON 404 body, so content type alone is not enough.
  async function findDiag() {
    for (var i = 0; i < DIAG_CANDIDATES.length; i++) {
      try {
        var r = await fetch(DIAG_CANDIDATES[i], { headers: { Accept: 'application/json' }, cache: 'no-store' });
        var ct = r.headers.get('content-type') || '';
        if (!r.ok || ct.indexOf('json') < 0) continue;
        var found = []; collect(await r.json(), found);
        if (found.length) return DIAG_CANDIDATES[i];
      } catch (_) { }
    }
    return null;
  }

  async function pollServer() {
    var t0 = performance.now();
    try {
      var r = await fetch('/health/live', { cache: 'no-store' });
      $('latency').textContent = Math.round(performance.now() - t0);
      $('live').textContent = r.ok ? 'UP' : r.status;
      var c = r.headers.get('x-commit');
      $('commit').textContent = c ? c.slice(0, 7) : '–';
    } catch (e) {
      $('live').textContent = 'DOWN'; $('latency').textContent = '–';
    }
    var deps = $('deps');
    if (diagUrl === null) diagUrl = (await findDiag()) || '';
    if (!diagUrl) { setEmptyMessage(deps, 'This app exposes no JSON diagnostics endpoint.'); return; }
    $('source').textContent = diagUrl;
    try {
      var d = await fetch(diagUrl, { headers: { Accept: 'application/json' }, cache: 'no-store' });
      var json = await d.json();
      var items = []; collect(json, items);
      var seen = {}; items = items.filter(function (i) { var k = i.name + '|' + i.status; if (seen[k]) return false; seen[k] = 1; return true; });
      if (!items.length) {
        setEmptyMessage(deps, diagUrl + ' answered ' + d.status + ' with no named checks.');
        return;
      }
      var rows = items.map(function (i) {
        var row = el('div', 'row');
        row.append(
          el('span', null, i.name),
          el('code', null, i.ms !== '' ? i.ms + ' ms' : ''),
          badgeEl(i.status)
        );
        return row;
      });
      deps.replaceChildren.apply(deps, rows);
    } catch (e) {
      setEmptyMessage(deps, 'Could not read ' + diagUrl + ': ' + e.message);
    }
  }

  function readOpener() {
    var o = null;
    try { o = window.opener && !window.opener.closed ? window.opener : null; } catch (_) { }
    var s = o && o.__poStats;
    if (!s) { $('route').textContent = 'The app window is closed, so page stats are paused.'; return; }
    try {
      var title = o.document.title;
      $('app').textContent = title ? title + ' · developer view' : 'Developer view';
      document.title = $('app').textContent;
      var stamp = o.document.querySelector('.po-version');
      $('build').textContent = stamp ? stamp.textContent.trim() : '–';
      $('route').textContent = 'Route ' + o.location.pathname + ' · ' + s.navigations + ' navigations';
      var mem = o.performance && o.performance.memory;
      $('mem').textContent = mem ? (mem.usedJSHeapSize / 1048576).toFixed(1) : 'n/a';
    } catch (_) { }
    $('fps').textContent = s.fps;
    $('longtasks').textContent = s.longTasks;
    var secs = Math.round((Date.now() - s.startedAt) / 1000);
    $('uptime').textContent = secs < 120 ? secs + 's' : Math.round(secs / 60) + 'm';
    var errors = $('errors');
    if (s.errors.length) {
      var listItems = s.errors.slice(-15).reverse().map(function (e) {
        return el('li', null, e.at.slice(11, 19) + ' ' + e.msg);
      });
      errors.replaceChildren.apply(errors, listItems);
    } else {
      var empty = el('li', 'empty', 'No errors since the page opened.');
      empty.style.listStyle = 'none';
      empty.style.marginLeft = '-18px';
      errors.replaceChildren(empty);
    }
  }

  function loop() {
    readOpener();
    pollServer().finally(function () { $('updated').textContent = 'updated ' + new Date().toLocaleTimeString(); });
  }
  loop();
  setInterval(readOpener, 1000);
  setInterval(function () { pollServer().finally(function () { $('updated').textContent = 'updated ' + new Date().toLocaleTimeString(); }); }, 2000);
})();
