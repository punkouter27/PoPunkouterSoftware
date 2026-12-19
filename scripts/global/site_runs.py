"""Tell the local site that a UNITE training run started or moved, so /global/training lists it (Step 4, then Step 5).

    python scripts/global/site_runs.py adopt     # record every run on this PC that the site does not know yet

unite_pipeline.py and gcp_queue.py call register_run() when a run starts (and the pipeline after every chunk and at
the end). It posts to the site on this PC only (POST /api/global/training/runs, which answers loopback callers only
and needs no sign-in there); a site that is not running costs nothing: the run trains anyway and `adopt` (or the next
registration) records it later. PO_SITE_URL overrides http://localhost:8000; an empty value switches it off.
Python standard library only.
"""

from __future__ import annotations

import json
import os
import re
import sys
import urllib.error
import urllib.parse
import urllib.request

DEFAULT_SITE = "http://localhost:8000"
LOOPBACK = {"localhost", "127.0.0.1", "::1"}


def site_url() -> str | None:
    """The site to tell, or None when switched off or not on this PC (never a remote host)."""
    url = os.environ.get("PO_SITE_URL", DEFAULT_SITE).strip()
    if not url:
        return None
    if urllib.parse.urlsplit(url).hostname not in LOOPBACK:
        print(f"[site] PO_SITE_URL {url} is not this PC; runs are only registered with a local site", flush=True)
        return None
    return url.rstrip("/")


def post(path: str, body: dict | None, timeout: float = 10.0) -> dict | None:
    """POST JSON to the local site; the parsed answer, or None (logged) when it is not running or refuses."""
    url = site_url()
    if url is None:
        return None
    req = urllib.request.Request(
        url + path,
        data=json.dumps(body or {}).encode("utf-8"),
        method="POST",
        # the site's same-origin guard for writes; no cookie, so on localhost the request is the local owner
        headers={"Content-Type": "application/json", "X-Management-Request": "1"},
    )
    try:
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            return json.loads(resp.read().decode("utf-8") or "{}")
    except urllib.error.HTTPError as exc:
        detail = exc.read().decode("utf-8", errors="replace")
        try:
            detail = json.loads(detail).get("detail") or detail
        except ValueError:
            pass
        print(f"[site] {path}: HTTP {exc.code} {str(detail)[:300]}", flush=True)
    except (OSError, ValueError) as exc:
        print(
            f"[site] {url} did not answer ({exc}); the run trains anyway, adopt it later "
            "(python scripts/global/site_runs.py adopt)",
            flush=True,
        )
    return None


def register_run(
    run_id: str,
    target: str,
    creature: str,
    skill: str,
    state: str = "running",
    subfolder: str | None = None,
    started: str | None = None,
    source: str | None = None,
    iters: int | None = None,
) -> bool:
    """Record the run as a session of the behaviour that trains `creature` + `skill`; True when the site took it.
    `iters` is the trainer's --iters (a pipeline chunk's length): Step 4's percent is of it, not of a default."""
    body = {
        "runId": run_id,
        "target": target,
        "creature": creature,
        "skill": skill,
        "state": state,
        "subfolder": subfolder or None,
        "startedAt": started,
        "source": source,
        "iterations": iters if iters and iters > 0 else None,
    }
    answer = post("/api/global/training/runs", body, timeout=5.0)
    if answer is None:
        return False
    lines = answer.get("adopted", []) + answer.get("known", [])
    line = lines[0] if lines else run_id + " recorded"
    print(f"[site] {line}".encode("ascii", "replace").decode("ascii"), flush=True)
    return True


TRAINER_ARGS = re.compile(r"unite_train\.py\b(?P<args>.*)")


def trainer_identity(command: str) -> tuple[str, str, str | None] | None:
    """(creature, skill, --out) of the one unite_train.py call in a shell command, or None (other trainer, a loop
    over several outputs, or several calls)."""
    if command.count("unite_train.py") != 1:
        return None
    words = TRAINER_ARGS.search(command).group("args").split()

    def arg(flag: str) -> str | None:
        return words[words.index(flag) + 1].strip("'\"") if flag in words[:-1] else None

    creature, skill, out = arg("--creature"), arg("--skill"), arg("--out")
    if not creature or not skill or (out and "$" in out):
        return None
    return creature, skill, out


ITERS = re.compile(r"--iters\s+(\d+)")


def trainer_iters(command: str) -> int | None:
    """The --iters of the unite_train.py call in a shell command, or None."""
    found = TRAINER_ARGS.search(command or "")
    m = ITERS.search(found.group("args")) if found else None
    return int(m.group(1)) if m and int(m.group(1)) > 0 else None


def cloud_subfolder(run_id: str, out: str | None) -> str | None:
    """The folder below cloud_runs/<run>/ a cloud job writes to ('' for the run folder itself), None if elsewhere."""
    marker = f"cloud_runs/{run_id}"
    if not out or marker not in out:
        return None
    return out.split(marker, 1)[1].strip("/")


def main(argv=None) -> int:
    args = sys.argv[1:] if argv is None else argv
    if args != ["adopt"]:
        print(__doc__.strip().split("\n\n")[1])
        return 2
    answer = post("/api/global/training/adopt", {}, timeout=300.0)
    if answer is None:
        return 1
    for key in ("adopted", "known", "skipped"):
        for line in answer.get(key, []):
            print(f"{key:<8} {line}".encode("ascii", "replace").decode("ascii"))
    return 0


if __name__ == "__main__":
    sys.exit(main())
