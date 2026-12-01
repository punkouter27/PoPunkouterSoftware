# Sourced by the docker launchers here. Mounts the PoRaceUnreal app into the trainer container at /app (read by path,
# never copied: porace_paths.py reads PORACE_ROOT=/app), plus its docs/ at /docs and Assets/ at /assets as before.
# The app is the workspace sibling ../../../../../PoRaceUnreal unless PORACE_ROOT names another checkout.
APP="${PORACE_ROOT:-$(cd "$(dirname "${BASH_SOURCE[0]}")/../../../../../PoRaceUnreal" && pwd)}"
APPW="$(cygpath -m "$APP" 2>/dev/null || echo "$APP")"   # C:/... : docker accepts it
APP_MOUNT="-v ${APPW}:/app -e PORACE_ROOT=/app -v ${APPW}/docs:/docs -v ${APPW}/Assets:/assets"   # no spaces in the path
