# .NET Blazor Apps & Games — Shared Standards

This folder holds shared architecture, UI, testing, and deployment conventions across all `.NET` / Blazor projects in `_CODEMATT`.

## Scope
- Blazor Server / WebAssembly / Hybrid project layout & component patterns
- Shared CSS / dark-theme tokens, responsive layout, and accessibility rules
- Automated testing (xUnit / bUnit / Playwright) & GitHub Actions CI templates
- Deployment & live URL conventions tracked by `GLOBAL/station/pages/fleet_health.html` and `readiness.html`

## Shell
The shell every Po Blazor app shares is defined as data in [shell.json](shell.json): app title top-left
(`.po-header__title`), signed-in email top-right (`.po-header__email`, OAuth apps only), `vYYMMDD` stamp
(`.po-version`) bottom-right on desktop and after the page content on phones, no sideways scroll at 390 px.
Each repo copies `shell.json` beside its E2E tests and checks its pages against it; no code is shared.
PoPunkouterSoftware's check: `tests/PoPunkouterSoftware.E2EUI/ShellSpec.cs`.
