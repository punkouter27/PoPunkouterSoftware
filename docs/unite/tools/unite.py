# /// script
# requires-python = "==3.12.*"
# dependencies = [
#   "jsonschema==4.26.0",
#   "mujoco==4.1.0",
#   "numpy==2.5.5",
#   "onnx==1.23.2",
#   "onnxruntime==1.32.0",
#   "pyyaml==6.0.4",
# ]
# ///
"""One entry point for the UNITE checks. Each subcommand runs an existing tool's main() with the rest
of the command line, so `unite.py build --check` is exactly `build_creatures.py --check`.

    uv run docs/unite/tools/unite.py creatures                 # check_creatures.py
    uv run docs/unite/tools/unite.py build [--check|--page-only] [ids...]
    uv run docs/unite/tools/unite.py cross-app [--policy p]    # check_cross_app.py
    uv run docs/unite/tools/unite.py training card <path>      # check_training.py
    uv run docs/unite/tools/unite.py validate                  # validate.py
    uv run docs/unite/tools/unite.py verify-policy <onnx> --creature <id> --check

Exit codes (one contract for every subcommand): 0 OK, 1 STALE/FAIL, 2 drift or contract gap only.
build's 2 is source drift; check_training's 3 ("card OK, not portable") is a gap, so it maps to 2. Any
other non-zero code, including a usage error or a missing input file, maps to 1.
The old scripts keep working on their own.
"""

import importlib
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

COMMANDS = {
    "creatures": ("check_creatures", "portability + split fidelity + Earth asserts"),
    "build": ("build_creatures", "build creatures/, INDEX.md and _CODEMATT/creatures.html (--check, --page-only)"),
    "cross-app": ("check_cross_app", "is a trained agent usable in every other app?"),
    "training": ("check_training", "a training card or app world against the training envelope"),
    "validate": ("validate", "every contract against the JSON schema"),
    "verify-policy": ("verify_policy", "a policy and its sidecar against a creature contract"),
    "eyes": ("unite_eyes", "eyes v1 (R48) against eyes_golden/ (--check), or rewrite them (--golden)"),
    "sync": ("sync", "rebuild creatures, skins, goldens, gallery runtimes, and unite.json in one step ([ids...])"),
}
# the codes that mean "drift or contract gap only"; every other non-zero code is a failure. (verify_policy and
# check_training return 2 for a missing input file, which is a failure here, not drift.)
GAP_CODES = {"build_creatures": {2}, "check_training": {3}}


def usage():
    lines = ["usage: unite.py <command> [args...]", "", "commands:"]
    lines += [f"  {name:14s} {mod}.py: {why}" for name, (mod, why) in COMMANDS.items()]
    return "\n".join(lines)


def run(module, args):
    """Run module.main() as if invoked as `module.py args...`; returns the 0/1/2 exit code."""
    mod = importlib.import_module(module)
    argv = sys.argv
    sys.argv = [f"{module}.py", *args]
    try:
        code = mod.main()
    except SystemExit as e:  # argparse (--help 0, usage error 2) and tools that raise SystemExit("message")
        if e.code is not None and not isinstance(e.code, int):
            print(e.code, file=sys.stderr)
        # a usage error is a failure, not drift: only a returned 2 means drift / contract gap
        code = e.code if e.code in (None, 0) else 1
    finally:
        sys.argv = argv
    code = int(code or 0)
    if code == 0:
        return 0
    return 2 if code in GAP_CODES.get(module, ()) else 1


def sync(args):
    """Run build_creatures -> build_skin -> role_obs --golden -> unite_gallery -> build_global_data --only unite."""
    import subprocess

    repo = Path(__file__).resolve().parents[3]
    ids = [a for a in args if not a.startswith("-")]
    for mod, margs in (
        ("build_creatures", ids),
        ("build_skin", ids),
        ("role_obs", ["--golden", *ids]),
    ):
        rc = run(mod, margs)
        if rc != 0:
            return rc

    gallery_cmd = [sys.executable, str(repo / "scripts" / "global" / "unite_gallery.py")]
    if len(ids) == 1:
        gallery_cmd += ["--creature", ids[0]]
    r = subprocess.run(gallery_cmd, cwd=repo)
    if r.returncode != 0:
        return 1
    r2 = subprocess.run([sys.executable, str(repo / "scripts" / "global" / "build_global_data.py"), "--only", "unite"], cwd=repo)  # noqa: E501
    return 0 if r2.returncode == 0 else 1


def main(argv=None):
    argv = sys.argv[1:] if argv is None else argv
    if not argv or argv[0] in ("-h", "--help", "help"):
        print(usage())
        return 0
    if argv[0] == "sync":
        return sync(argv[1:])
    if argv[0] not in COMMANDS:
        print(f"unknown command {argv[0]!r}\n\n{usage()}", file=sys.stderr)
        return 1
    return run(COMMANDS[argv[0]][0], argv[1:])


if __name__ == "__main__":
    sys.exit(main())
