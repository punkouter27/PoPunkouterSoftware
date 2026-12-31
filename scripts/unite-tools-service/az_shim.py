#!/usr/bin/env python3
"""A stand-in for the few `az storage blob` commands unite/tools/brains.py runs (owner, 2026-12-10).

The UNITE tools service has no Azure CLI (it would double the image): it is installed as `az` in the image, and
signs in with the Container App's managed identity, like the service itself. Only what brains.py calls is here:

    az storage blob list          -c C --prefix P [--query "[].name"]
    az storage blob show          -c C -n NAME --query properties.etag [-o tsv]
    az storage blob upload        -c C -n NAME -f FILE [--overwrite true|false] [--if-match ETAG | --if-none-match "*"]
    az storage blob upload-batch  -d C -s DIR --destination-path P
    az storage blob download      -c C -n NAME -f FILE [--overwrite true|false] [--if-match ETAG]
    az storage blob download-batch -s C -d DIR --pattern "P/*"
    az storage blob delete-batch  -s C --pattern "P/*"          (brains.py remove)

    az storage blob delete        -c C -n NAME                   (unite_factory.py)
    az account get-access-token   --resource URL [--query accessToken -o tsv]  (unite_factory.py Table Storage)

with --account-name A (--auth-mode, --only-show-errors, --no-progress are accepted and ignored). Exit 2 on anything else. A failed
ETag check prints the service's error code (ConditionNotMet, BlobAlreadyExists) like az does, so brains.py retries it.
"""

from __future__ import annotations

import fnmatch
import json
import sys
from pathlib import Path


def parse(argv: list[str]) -> tuple[list[str], dict[str, str]]:
    words, opts = [], {}
    bare_flags = {"--only-show-errors", "--no-progress"}
    i = 0
    while i < len(argv):
        a = argv[i]
        if a.startswith("-"):
            if a in bare_flags:
                i += 1
                continue
            if a == "--overwrite":
                if i + 1 < len(argv) and argv[i + 1].lower() in ("true", "false"):
                    opts[a] = argv[i + 1]
                    i += 2
                else:
                    opts[a] = "true"
                    i += 1
                continue
            if i + 1 >= len(argv):
                raise SystemExit(f"az shim: {a} needs a value")
            opts[a] = argv[i + 1]
            i += 2
        else:
            words.append(a)
            i += 1
    return words, opts


def container(opts: dict[str, str], key: str):
    from azure.identity import DefaultAzureCredential
    from azure.storage.blob import BlobServiceClient

    account = opts.get("--account-name") or ""
    if not account.isalnum():
        raise SystemExit("az shim: --account-name is required")
    service = BlobServiceClient(
        f"https://{account}.blob.core.windows.net",
        credential=DefaultAzureCredential(exclude_interactive_browser_credential=True),
    )
    name = opts.get(key) or opts.get("--container-name") or ""
    if not name:
        raise SystemExit(f"az shim: {key} is required")
    return service.get_container_client(name)


def opt(opts: dict[str, str], *keys: str) -> str:
    for k in keys:
        if opts.get(k):
            return opts[k]
    raise SystemExit(f"az shim: {keys[0]} is required")


def conditions(opts: dict[str, str]) -> dict:
    """The ETag check of --if-match, as azure-storage-blob keyword arguments."""
    from azure.core import MatchConditions

    if etag := opts.get("--if-match"):
        return {"etag": etag, "match_condition": MatchConditions.IfNotModified}
    return {}


def main(argv: list[str]) -> int:
    words, opts = parse(argv)
    if words == ["account", "get-access-token"]:
        from azure.identity import DefaultAzureCredential

        resource = (opts.get("--resource") or "https://storage.azure.com/").rstrip("/")
        token = DefaultAzureCredential(exclude_interactive_browser_credential=True).get_token(f"{resource}/.default").token
        if opts.get("--query") == "accessToken" or opts.get("-o") == "tsv":
            print(token)
        else:
            print(json.dumps({"accessToken": token}))
        return 0
    if words[:2] != ["storage", "blob"] or len(words) != 3:
        print(f"az shim: unsupported command: az {' '.join(words)}", file=sys.stderr)
        return 2
    verb = words[2]
    if verb == "list":
        c = container(opts, "-c")
        names = [b.name for b in c.list_blobs(name_starts_with=opts.get("--prefix") or None)]
        if opts.get("--query") == "[].name":
            print(json.dumps(names))
        else:
            print(json.dumps([{"name": n} for n in names]))
        return 0
    if verb == "show":
        if opts.get("--query") != "properties.etag":
            print("az shim: blob show supports only --query properties.etag", file=sys.stderr)
            return 2
        c = container(opts, "-c")
        print(c.get_blob_client(opt(opts, "-n", "--name")).get_blob_properties().etag)
        return 0
    if verb == "upload":
        c = container(opts, "-c")
        overwrite = opts.get("--overwrite", "false").lower() == "true"
        if opts.get("--if-none-match") == "*":
            overwrite = False  # create only: fails with BlobAlreadyExists when it is there
        with open(opt(opts, "-f", "--file"), "rb") as f:
            c.upload_blob(opt(opts, "-n", "--name"), f, overwrite=overwrite, **conditions(opts))
        return 0
    if verb == "upload-batch":
        c = container(opts, "-d")
        src = Path(opt(opts, "-s", "--source"))
        dest = (opts.get("--destination-path") or "").strip("/")
        for p in sorted(x for x in src.rglob("*") if x.is_file()):
            rel = p.relative_to(src).as_posix()
            with p.open("rb") as f:
                c.upload_blob(f"{dest}/{rel}" if dest else rel, f, overwrite=True)
        return 0
    if verb == "download":
        c = container(opts, "-c")
        target = Path(opt(opts, "-f", "--file"))
        if target.exists() and opts.get("--overwrite", "true").lower() != "true":
            print(f"az shim: {target} exists", file=sys.stderr)
            return 1
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(c.download_blob(opt(opts, "-n", "--name"), **conditions(opts)).readall())
        return 0
    if verb == "download-batch":
        c = container(opts, "-s")
        dest = Path(opt(opts, "-d", "--destination"))
        pattern = opts.get("--pattern") or "*"
        prefix = pattern.split("*", 1)[0]
        for b in c.list_blobs(name_starts_with=prefix or None):
            if fnmatch.fnmatchcase(b.name, pattern) and ".." not in b.name.split("/"):
                target = dest.joinpath(*b.name.split("/"))
                target.parent.mkdir(parents=True, exist_ok=True)
                target.write_bytes(c.download_blob(b.name).readall())
        return 0
    if verb == "delete":
        c = container(opts, "-c")
        c.delete_blob(opt(opts, "-n", "--name"), delete_snapshots="include")
        return 0
    if verb == "delete-batch":
        c = container(opts, "-s")
        pattern = opt(opts, "--pattern")
        prefix = pattern.split("*", 1)[0]
        if not prefix.strip("/"):
            print("az shim: delete-batch needs a folder in --pattern", file=sys.stderr)
            return 2
        for b in list(c.list_blobs(name_starts_with=prefix)):
            if fnmatch.fnmatchcase(b.name, pattern):
                c.delete_blob(b.name, delete_snapshots="include")
        return 0
    print(f"az shim: unsupported command: az storage blob {verb}", file=sys.stderr)
    return 2


if __name__ == "__main__":
    try:
        raise SystemExit(main(sys.argv[1:]))
    except Exception as ex:  # noqa: BLE001 - az prints the error and exits non-zero
        if isinstance(ex, SystemExit):
            raise
        print(f"az shim: {ex}", file=sys.stderr)
        raise SystemExit(2) from ex
