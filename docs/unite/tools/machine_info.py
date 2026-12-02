"""Describe the machine a training run is on, so runs on different laptops and cloud VMs can be compared
(docs/unite/speed, the site's Training speed page). Standard library only: it runs on the cloud VMs too.

    python tools/machine_info.py      # print this machine's description

`name` is how the machine is shown and grouped. It is UNITE_MACHINE_NAME when set (name each laptop once, e.g.
`setx UNITE_MACHINE_NAME "Office laptop"`), else the cloud machine type + zone on a Google Cloud VM, else the
computer name. Nothing here is secret: CPU model, core count, RAM, GPU name, OS and, on a VM, its type and zone.
"""

from __future__ import annotations

import json
import os
import platform
import re
import shutil
import socket
import subprocess
import urllib.request

_GCE = "http://metadata.google.internal/computeMetadata/v1/instance/"


def _run(cmd: list[str], timeout: float = 5.0) -> str:
    try:
        return subprocess.run(cmd, capture_output=True, text=True, timeout=timeout, check=False).stdout.strip()
    except (OSError, subprocess.SubprocessError):
        return ""


def _gce(path: str) -> str | None:
    """A Google Cloud VM's own metadata (machine type, zone); None anywhere else (fails fast off GCE)."""
    try:
        req = urllib.request.Request(_GCE + path, headers={"Metadata-Flavor": "Google"})
        with urllib.request.urlopen(req, timeout=0.5) as r:
            return r.read().decode().rsplit("/", 1)[-1]
    except (OSError, ValueError):
        return None


def _cpu_model() -> str:
    if platform.system() == "Windows":
        out = _run(["powershell", "-NoProfile", "-Command",
                    "(Get-CimInstance Win32_Processor | Select-Object -First 1).Name"])
        if out:
            return out
    try:
        with open("/proc/cpuinfo", encoding="utf-8") as fh:
            m = re.search(r"^model name\s*:\s*(.+)$", fh.read(), re.M)
            if m:
                return m.group(1).strip()
    except OSError:
        pass
    return platform.processor() or platform.machine()


def _ram_gb() -> float | None:
    if platform.system() == "Windows":
        out = _run(["powershell", "-NoProfile", "-Command",
                    "(Get-CimInstance Win32_ComputerSystem).TotalPhysicalMemory"])
        return round(int(out) / 2**30, 1) if out.isdigit() else None
    try:
        with open("/proc/meminfo", encoding="utf-8") as fh:
            m = re.search(r"^MemTotal:\s*(\d+) kB", fh.read(), re.M)
            return round(int(m.group(1)) / 2**20, 1) if m else None
    except OSError:
        return None


def _gpu() -> str | None:
    if not shutil.which("nvidia-smi"):
        return None
    out = _run(["nvidia-smi", "--query-gpu=name", "--format=csv,noheader"])
    return out.splitlines()[0].strip() if out else None


def _is_laptop() -> bool | None:
    if platform.system() == "Windows":
        out = _run(["powershell", "-NoProfile", "-Command", "[bool](Get-CimInstance Win32_Battery)"])
        return out.lower() == "true" if out else None
    return os.path.isdir("/sys/class/power_supply/BAT0") or None


def describe() -> dict:
    """This machine, as recorded in every run's speed.json."""
    machine_type, zone = _gce("machine-type"), _gce("zone")
    cloud = machine_type is not None
    kind = "cloud" if cloud else ("laptop" if _is_laptop() else "pc")
    host = socket.gethostname()
    name = os.environ.get("UNITE_MACHINE_NAME") or (f"Google Cloud {machine_type} ({zone})" if cloud else host)
    return {
        "name": name,
        "kind": kind,
        "host": host,
        "os": f"{platform.system()} {platform.release()}",
        "cpu": _cpu_model(),
        "logical_cores": os.cpu_count(),
        "ram_gb": _ram_gb(),
        "gpu": _gpu(),
        "cloud": {"provider": "gcp", "machine_type": machine_type, "zone": zone} if cloud else None,
    }


if __name__ == "__main__":
    print(json.dumps(describe(), indent=2))
