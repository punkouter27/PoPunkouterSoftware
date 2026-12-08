// Tier switcher + Mermaid boot, shared by every page in this folder.
(function () {
  var KEY = "po-docs-tier";
  function setTier(t) {
    document.body.setAttribute("data-show", t);
    document.querySelectorAll(".tiers button").forEach(function (b) {
      b.setAttribute("aria-pressed", String(b.dataset.t === t));
    });
    try { localStorage.setItem(KEY, t); } catch (e) { /* file:// may block storage */ }
  }
  document.addEventListener("DOMContentLoaded", function () {
    var start = new URLSearchParams(location.search).get("tier");
    if (!start) { try { start = localStorage.getItem(KEY); } catch (e) { start = null; } }
    setTier(start === "1" || start === "2" || start === "3" ? start : "2");
    document.querySelectorAll(".tiers button").forEach(function (b) {
      b.addEventListener("click", function () { setTier(b.dataset.t); });
    });
  });
})();
