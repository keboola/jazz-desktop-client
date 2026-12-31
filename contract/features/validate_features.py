#!/usr/bin/env python3
# /// script
# requires-python = ">=3.11"
# dependencies = ["jsonschema>=4.23,<5"]
# ///
"""Validate the desktop feature parity ledger and report parity debt.

Checks features.json against its schema, requires unique feature ids, and requires every
evidence path and ADR link to exist in the repository. Parity debt (a capability shipped on one
client and partial or planned on the other) is reported, not failed: see
docs/adr/0005-platform-parity.md for how debt is gated.
"""

from __future__ import annotations

import json
import sys
from pathlib import Path

from jsonschema import Draft202012Validator

HERE = Path(__file__).resolve().parent
REPO = HERE.parent.parent
SCHEMA_PATH = HERE / "schema" / "features.schema.json"
LEDGER_PATH = HERE / "features.json"
PLATFORMS = ("macos", "windows")
DEBT = {"partial", "planned"}


def check(ledger: dict, schema: dict, repo: Path) -> tuple[list[str], list[str]]:
    """Return (errors, debt lines) for a ledger document."""
    errors = [
        f"{'/'.join(map(str, e.absolute_path)) or '<root>'}: {e.message}"
        for e in sorted(Draft202012Validator(schema).iter_errors(ledger), key=str)
    ]
    if errors:
        return errors, []

    debt: list[str] = []
    seen: set[str] = set()
    for feature in ledger["features"]:
        fid = feature["id"]
        if fid in seen:
            errors.append(f"{fid}: duplicate feature id")
        seen.add(fid)
        for platform in PLATFORMS:
            entry = feature[platform]
            for path in entry.get("evidence", []):
                if not (repo / path).exists():
                    errors.append(f"{fid}.{platform}: evidence path does not exist: {path}")
            if "adr" in entry and not (repo / entry["adr"].split("#")[0]).is_file():
                errors.append(f"{fid}.{platform}: ADR does not exist: {entry['adr']}")
            if entry["status"] in DEBT:
                debt.append(f"{fid}: {platform} {entry['status']} - {entry['gap']}")
        if all(feature[p]["status"] == "not-applicable" for p in PLATFORMS):
            errors.append(f"{fid}: not applicable on every platform; remove the entry")
    return errors, debt


def self_test(schema: dict) -> None:
    """Negative controls: each broken ledger must be rejected."""
    ok = {"status": "shipped", "evidence": ["contract/features/features.json"]}
    base = {"id": "x", "title": "X", "macos": ok, "windows": ok}
    broken = {
        "missing evidence": {**base, "macos": {"status": "shipped"}},
        "planned without gap": {**base, "macos": {"status": "planned"}},
        "divergence without adr": {**base, "macos": {"status": "accepted-divergence"}},
        "nonexistent path": {**base, "macos": {"status": "shipped", "evidence": ["macos/nope.swift"]}},
        "nonexistent adr": {
            **base,
            "macos": {"status": "accepted-divergence", "adr": "docs/adr/9999-nope.md"},
        },
    }
    for name, feature in broken.items():
        errors, _ = check({"schema": 1, "features": [feature]}, schema, REPO)
        assert errors, f"self-test: {name} was accepted"
    errors, _ = check({"schema": 1, "features": [base, base]}, schema, REPO)
    assert any("duplicate" in e for e in errors), "self-test: duplicate id was accepted"
    errors, debt = check({"schema": 1, "features": [base]}, schema, REPO)
    assert not errors and not debt, f"self-test: valid ledger rejected: {errors}"


def main() -> int:
    schema = json.loads(SCHEMA_PATH.read_text(encoding="utf-8"))
    self_test(schema)
    ledger = json.loads(LEDGER_PATH.read_text(encoding="utf-8"))
    errors, debt = check(ledger, schema, REPO)
    if errors:
        for line in errors:
            print(line, file=sys.stderr)
        return 1
    print(f"validated {len(ledger['features'])} feature(s); parity debt: {len(debt)}")
    for line in debt:
        print(f"  {line}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
