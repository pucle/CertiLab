#!/usr/bin/env python3
"""Verify VERSION is the single source of truth across .NET csproj, Web package.json, and CI workflows."""
from __future__ import annotations

import json
import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent


def main() -> int:
    errors: list[str] = []
    ver_file = ROOT / "VERSION"
    if not ver_file.exists():
        print("FAIL: VERSION file missing at repo root", file=sys.stderr)
        return 1

    base_ver = ver_file.read_text(encoding="utf-8").strip()
    if not re.fullmatch(r"\d+\.\d+\.\d+", base_ver):
        errors.append(f"VERSION must be SemVer X.Y.Z, got: {base_ver!r}")

    props_file = ROOT / "Directory.Build.props"
    if not props_file.exists():
        errors.append("Directory.Build.props missing (required to inject VERSION into all .NET projects)")
    else:
        props_txt = props_file.read_text(encoding="utf-8")
        if "VERSION" not in props_txt or "<Version" not in props_txt:
            errors.append("Directory.Build.props must read VERSION and set <Version>")

    for csproj in sorted(ROOT.rglob("*.csproj")):
        if any(part in ("bin", "obj", "node_modules") for part in csproj.parts):
            continue
        txt = csproj.read_text(encoding="utf-8")
        m = re.search(r"<Version>([^<]+)</Version>", txt)
        if m:
            errors.append(
                f"{csproj.relative_to(ROOT)} hardcodes <Version>{m.group(1)}</Version>; "
                "remove it so Directory.Build.props injects VERSION"
            )

    pkg_json = ROOT / "Web" / "package.json"
    pkg_data = json.loads(pkg_json.read_text(encoding="utf-8"))
    if pkg_data.get("version") != base_ver:
        errors.append(f"Web/package.json version={pkg_data.get('version')!r} != VERSION={base_ver!r}")

    lock_json = ROOT / "Web" / "package-lock.json"
    if lock_json.exists():
        lock_data = json.loads(lock_json.read_text(encoding="utf-8"))
        if lock_data.get("version") != base_ver:
            errors.append(f"Web/package-lock.json version={lock_data.get('version')!r} != VERSION={base_ver!r}")

    wf = ROOT / ".github" / "workflows" / "build-addin.yml"
    if wf.exists():
        wf_txt = wf.read_text(encoding="utf-8")
        if "check_version_sync.py" not in wf_txt:
            errors.append(".github/workflows/build-addin.yml does not invoke Tools/check_version_sync.py")
        if "MosPractice.CrossPlatform.csproj" in wf_txt and "-p:Version=" not in wf_txt:
            errors.append(".github/workflows/build-addin.yml does not pass -p:Version to MosPractice.CrossPlatform")

    if errors:
        for e in errors:
            print(f"FAIL: {e}", file=sys.stderr)
        return 1

    print(f"OK: VERSION={base_ver} synced across Directory.Build.props, all .csproj, Web/package.json, and CI.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
