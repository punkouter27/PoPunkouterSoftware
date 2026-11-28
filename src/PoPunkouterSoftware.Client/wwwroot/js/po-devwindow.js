// po-devwindow.js — the developer window. This repo owns this file.
// Ctrl+K → "Open developer window" (command-palette.js calls window.poOpenDevWindow) opens a
// separate window (/po-dev.html) with live diagnostics and stats. It used to open on the first
// Tab of a page view, which swallowed the keypress meant for the "Skip to content" link
// (removed 2026-11-28). The page also collects the stats that window reads through
// window.opener: frame rate, errors, long tasks, navigations.
(function () {
  if (window.__poStats) return;
  var stats = window.__poStats = {
    startedAt: Date.now(), fps: 0, errors: [], longTasks: 0, navigations: 0,
    lastRoute: location.pathname
  };

  function pushError(msg) {
    stats.errors.push({ at: new Date().toISOString(), msg: String(msg).slice(0, 300) });
    if (stats.errors.length > 50) stats.errors.shift();
  }
  window.addEventListener('error', function (e) { pushError(e.message || 'error'); });
  window.addEventListener('unhandledrejection', function (e) {
    pushError('Unhandled promise: ' + (e.reason && e.reason.message || e.reason));
  });

  // Frame rate, sampled once a second. Stops while the tab is hidden (rAF does not run).
  var frames = 0, last = performance.now();
  function tick(now) {
    frames++;
    if (now - last >= 1000) { stats.fps = Math.round(frames * 1000 / (now - last)); frames = 0; last = now; }
    requestAnimationFrame(tick);
  }
  requestAnimationFrame(tick);

  try {
    new PerformanceObserver(function (list) { stats.longTasks += list.getEntries().length; })
      .observe({ type: 'longtask', buffered: true });
  } catch (_) { /* longtask is Chromium-only */ }

  setInterval(function () {
    if (location.pathname !== stats.lastRoute) { stats.lastRoute = location.pathname; stats.navigations++; }
  }, 500);

  var devWin = null;
  function openDevWindow() {
    if (devWin && !devWin.closed) { devWin.focus(); return true; }
    devWin = window.open('/po-dev.html', 'po-dev', 'popup,width=560,height=820');
    return !!devWin;
  }
  window.poOpenDevWindow = openDevWindow;

})();
