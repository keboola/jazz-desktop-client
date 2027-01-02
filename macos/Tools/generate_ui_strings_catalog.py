#!/usr/bin/env python3
"""Build UiStrings.xcstrings for macOS from the Windows Strings*.resx trio."""

from __future__ import annotations

import json
import re
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
LOC = ROOT / "windows" / "Sources" / "JazzCaptureCore" / "Localization"
OUT = ROOT / "macos" / "Sources" / "JazzCaptureCore" / "Localization" / "UiStrings.xcstrings"
FIXTURE_OUT = ROOT / "macos" / "Tests" / "JazzCaptureCoreTests" / "Fixtures" / "UiStrings.xcstrings"


def read_resx(name: str) -> dict[str, str]:
    tree = ET.parse(LOC / name)
    return {
        data.attrib["name"]: (data.find("value").text or "")
        for data in tree.getroot().findall("data")
    }


def dotnet_to_swift_format(text: str) -> str:
    """Map .NET String.Format placeholders to NSString-style for Swift String(format:)."""

    def repl(match: re.Match[str]) -> str:
        index = int(match.group(1))
        spec = match.group(2) or ""
        letter = "@"
        if spec.startswith("hh"):
            letter = "@"
        elif spec == "d" or (index >= 1 and "event" in text.lower()):
            letter = "d"
        elif not spec:
            letter = "@" if index == 0 else "d" if "event" in text.lower() else "@"
        return f"%{index + 1}${letter}"

    return re.sub(r"\{(\d+)(?::([^}]*))?\}", repl, text)


def main() -> int:
    english = read_resx("Strings.resx")
    czech = read_resx("Strings.cs.resx")
    slovak = read_resx("Strings.sk.resx")

    for name, table in [("cs", czech), ("sk", slovak)]:
        missing = set(english) - set(table)
        extra = set(table) - set(english)
        if missing or extra:
            print(f"Key mismatch in {name}: missing={sorted(missing)} extra={sorted(extra)}", file=sys.stderr)
            return 1

    def align_placeholders(template: str, translated: str) -> str:
        import re as _re

        slots = _re.findall(r"%(\d+)\$([@d])", template)
        out = translated
        for index, kind in slots:
            out = _re.sub(rf"%{index}\$[@d]", f"%{index}${kind}", out, count=1)
        return out

    strings: dict[str, object] = {}
    for key, en_value in sorted(english.items()):
        en_swift = dotnet_to_swift_format(en_value)
        strings[key] = {
            "extractionState": "manual",
            "localizations": {
                "en": {"stringUnit": {"state": "translated", "value": en_swift}},
                "cs": {
                    "stringUnit": {
                        "state": "translated",
                        "value": align_placeholders(en_swift, dotnet_to_swift_format(czech[key])),
                    }
                },
                "sk": {
                    "stringUnit": {
                        "state": "translated",
                        "value": align_placeholders(en_swift, dotnet_to_swift_format(slovak[key])),
                    }
                },
            },
        }

    catalog = {
        "sourceLanguage": "en",
        "strings": strings,
        "version": "1.0",
    }
    OUT.parent.mkdir(parents=True, exist_ok=True)
    FIXTURE_OUT.parent.mkdir(parents=True, exist_ok=True)
    encoded = json.dumps(catalog, indent=2, ensure_ascii=False) + "\n"
    OUT.write_text(encoded, encoding="utf-8")
    FIXTURE_OUT.write_text(encoded, encoding="utf-8")
    print(f"Wrote {len(strings)} keys to {OUT}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())