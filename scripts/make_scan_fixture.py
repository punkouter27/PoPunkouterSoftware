"""Write tests/fixtures/azure-full-report.json: the local Azure scan with every private value replaced.

The repo is public, so the E2E fixture keeps only the scan's shape, numbers, timestamps and enum values
(statuses, SKUs, regions, resource types). Names, hosts, URLs, GUIDs, emails, shas and free text become stable
tokens: the same input always gives the same token, so values that refer to each other still match. Values the
public app catalog (wwwroot/data/apps.json) already publishes are kept, so the scan still joins to it.
The script refuses to write if anything identifying survives.

    python scripts/make_scan_fixture.py [source.json]
"""

from __future__ import annotations

import hashlib
import json
import pathlib
import re
import sys
import uuid
from urllib.parse import urlsplit

ROOT = pathlib.Path(__file__).resolve().parent.parent
SOURCE = ROOT / "src" / "PoPunkouterSoftware.Api" / "App_Data" / "azure-full-report.json"
TARGET = ROOT / "tests" / "fixtures" / "azure-full-report.json"
# Already public: committed and served at /data/apps.json. Values found here are kept, so the scan still joins to
# the catalog (app names, hosts, URLs) the way the real one does.
CATALOG = ROOT / "src" / "PoPunkouterSoftware.Client" / "wwwroot" / "data" / "apps.json"


def _public_values() -> set[str]:
    found: set[str] = set()

    def walk(node):
        if isinstance(node, dict):
            for v in node.values():
                walk(v)
        elif isinstance(node, list):
            for v in node:
                walk(v)
        elif isinstance(node, str) and node:
            found.add(node.lower())
            if node.startswith(("http://", "https://")) and (host := urlsplit(node).hostname):
                found.add(host.lower())
                found.add(host.split(".")[0].lower())

    walk(json.loads(CATALOG.read_text(encoding="utf-8")))
    return found


PUBLIC = _public_values()

# Values that describe Azure or the scan itself, not the owner: statuses, SKUs, regions, types, times, formatting.
KEEP = {
    "appServicePlanSku",
    "availabilityState",
    "category",
    "completedAt",
    "conclusion",
    "date",
    "deployedAt",
    "eventTimestamp",
    "expiry",
    "firstSeen",
    "generatedAt",
    "generatedAtUtc",
    "gitHubWorkflowCompletedAt",
    "gitHubWorkflowConclusion",
    "gitHubWorkflowStatus",
    "httpStatus",
    "impact",
    "impactedType",
    "kind",
    "lastSeen",
    "level",
    "location",
    "minTls",
    "model",
    "operationName",
    "planSku",
    "planStatus",
    "platformState",
    "projectedFormatted",
    "region",
    "resourceType",
    "riskLevel",
    "severity",
    "sku",
    "source",
    "status",
    "statusText",
    "step",
    "topType",
    "totalFormatted",
    "type",
    "usageState",
}
# Prose written about the owner's resources: replaced wholesale.
TEXT = {
    "issue",
    "likelyCause",
    "message",
    "outdated",
    "problem",
    "recommendation",
    "solution",
    "subject",
    "suggestedFix",
    "text",
}
# Path and resource-id segments that are Azure or GitHub vocabulary, not names.
VOCAB = {
    "subscriptions",
    "resourcegroups",
    "resourceGroups",
    "providers",
    "sites",
    "serverfarms",
    "staticsites",
    "staticSites",
    "storageaccounts",
    "storageAccounts",
    "components",
    "workspaces",
    "accounts",
    "actions",
    "runs",
    "health",
    "live",
    "diag",
    "api",
    "slots",
    "vaults",
    "deployments",
}
PUBLIC_SUFFIXES = ("azurewebsites.net", "azurestaticapps.net", "github.com", "core.windows.net", "azure.com")

GUID = re.compile(r"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$")
SHA = re.compile(r"^[0-9a-f]{7,64}$")
EMAIL = re.compile(r"^[^@\s]+@[^@\s]+$")
TITLE = re.compile(r"^<title>(.*)</title>$")

_names: dict[str, str] = {}


def name(value: str) -> str:
    key = value.lower()
    if key not in _names:
        _names[key] = f"name-{len(_names) + 1:03d}"
    return _names[key]


def digest(value: str, length: int) -> str:
    return hashlib.sha256(("fixture:" + value).encode()).hexdigest()[:length]


def segment(seg: str) -> str:
    if not seg or seg.lower() in PUBLIC or seg in VOCAB or seg.startswith("Microsoft.") or seg.isdigit():
        return seg
    if GUID.match(seg):
        return str(uuid.UUID(digest(seg, 32)))
    return name(seg)


def url(value: str) -> str:
    parts = urlsplit(value)
    host = parts.hostname or ""
    if value.lower() in PUBLIC or host.lower() in PUBLIC:
        return value
    suffix = next((s for s in PUBLIC_SUFFIXES if host == s or host.endswith("." + s)), None)
    if suffix and host != suffix:
        host = name(host[: -len(suffix) - 1]) + "." + suffix
    elif not suffix:
        host = name(host) + ".example.net"
    path = "/".join(segment(s) for s in parts.path.split("/"))
    return f"{parts.scheme}://{host}{path}"


def scrub(value: str, key: str | None) -> str:
    if key in KEEP or not value or value.lower() in PUBLIC:
        return value
    if key in TEXT:
        return "Sample text for the E2E fixture."
    if m := TITLE.match(value):
        return value if m.group(1).lower() in PUBLIC else f"<title>{name(m.group(1))}</title>"
    if GUID.match(value):
        return str(uuid.UUID(digest(value, 32)))
    if EMAIL.match(value):
        return f"{name(value)}@example.com"
    if value.startswith(("http://", "https://")):
        return url(value)
    if value.startswith("/subscriptions/") or value.count("/") >= 2:
        return "/".join(segment(s) for s in value.split("/"))
    if SHA.match(value):
        return digest(value, len(value))
    return name(value)


def walk(node, key=None):
    if isinstance(node, dict):
        return {k: walk(v, k) for k, v in node.items()}
    if isinstance(node, list):
        return [walk(v, key) for v in node]
    if isinstance(node, str):
        return scrub(node, key)
    return node


def leaks(data, source_text: str) -> list[str]:
    """Identifying values in the output, ignoring whole values the public catalog already publishes."""
    needles = {"punkouter", "gmail", "kv-poshared"}
    needles |= {p.name.lower() for p in ROOT.parent.iterdir() if p.is_dir() and p.name.startswith("Po")}
    needles -= PUBLIC  # repo names the public catalog already lists are not private
    guid = r"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}"
    needles |= {g.lower() for g in re.findall(guid, source_text)}
    private: list[str] = []

    def collect(node):
        if isinstance(node, dict):
            for v in node.values():
                collect(v)
        elif isinstance(node, list):
            for v in node:
                collect(v)
        elif isinstance(node, str):
            low = node.lower()
            host = (urlsplit(node).hostname or "").lower() if low.startswith(("http://", "https://")) else ""
            if low not in PUBLIC and host not in PUBLIC:
                private.append(low)

    collect(data)
    return sorted({n for n in needles if n and any(n in v for v in private)})


def main() -> int:
    source = pathlib.Path(sys.argv[1]) if len(sys.argv) > 1 else SOURCE
    source_text = source.read_text(encoding="utf-8")
    data = walk(json.loads(source_text))
    out = json.dumps(data, indent=2, ensure_ascii=False) + "\n"
    found = leaks(data, source_text)
    if found:
        print("refusing to write; identifying values survived:", ", ".join(found))
        return 1
    TARGET.parent.mkdir(parents=True, exist_ok=True)
    TARGET.write_text(out, encoding="utf-8", newline="\n")
    print(f"wrote {TARGET.relative_to(ROOT)} ({len(out):,} bytes, {len(_names)} names replaced)")
    return 0


if __name__ == "__main__":
    sys.exit(main())
