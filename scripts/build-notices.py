#!/usr/bin/env python3
"""Writes THIRD-PARTY-NOTICES.txt from the license files of the packages that end up in the executable.

Run after `dotnet publish` (the packages must be in the NuGet cache):
    python3 scripts/build-notices.py <output folder> [win-x64 | win-arm64]
"""
import json
import pathlib
import re
import sys

ROOT = pathlib.Path(__file__).resolve().parent.parent

MIT = """Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated
documentation files (the "Software"), to deal in the Software without restriction, including without limitation the
rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit
persons to whom the Software is furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all copies or substantial portions of the
Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE
WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR
COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR
OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE."""


def main():
    output = pathlib.Path(sys.argv[1] if len(sys.argv) > 1 else "release")
    assets = json.loads((ROOT / "src/FieldNetworkAssistant.App/obj/project.assets.json").read_text(encoding="utf-8"))
    cache = pathlib.Path(next(iter(assets["packageFolders"])))
    runtime = sys.argv[2] if len(sys.argv) > 2 else "win-x64"
    target = next(v for k, v in assets["targets"].items() if k.endswith("/" + runtime))

    packages = []
    for key, value in sorted(target.items()):
        files = [f for section in ("runtime", "native") for f in value.get(section, {}) if not f.endswith("_._")]
        if value.get("type") == "package" and files:
            packages.append(tuple(key.split("/")))
    for framework in assets["project"]["frameworks"].values():
        for dependency in framework.get("downloadDependencies", []):
            if dependency["name"] == f"Microsoft.NETCore.App.Runtime.{runtime}":
                packages.append((dependency["name"], dependency["version"].strip("[]").split(",")[0]))

    parts = ["Field Network Assistant (VMVFNA), VMV Systems, https://vmvsys.net\nIt includes the following third-party components. Npcap is not included; if installed for packet capture,\nit is a separate product under its own license.\n"]
    seen = set()
    for name, version in packages:
        folder = cache / name.lower() / version
        nuspec = (folder / f"{name.lower()}.nuspec").read_text(encoding="utf-8-sig", errors="replace")
        expression = re.search(r'<license type="expression">([^<]+)</license>', nuspec)
        copyright_line = re.search(r"<copyright>([^<]+)</copyright>", nuspec)
        authors = re.search(r"<authors>([^<]+)</authors>", nuspec)
        parts.append("=" * 100 + f"\n{name} {version}\n")
        if expression:
            parts.append(f"License: {expression.group(1)}\n")
        parts.append((copyright_line.group(1) if copyright_line else f"Authors: {authors.group(1) if authors else 'see package'}") + "\n")
        texts = [p for p in sorted(folder.iterdir()) if p.is_file() and re.match(r"(?i)(license|third-?party-?notices)(\.\w+)?$", p.name)]
        for path in texts:
            text = path.read_text(encoding="utf-8-sig", errors="replace").replace("\r\n", "\n").strip()
            if text in seen:
                parts.append(f"\n{path.name}: identical to a text reproduced above.\n")
            else:
                seen.add(text)
                parts.append(f"\n--- {path.name} ---\n{text}\n")
        if not any(p.name.lower().startswith("license") for p in texts):
            if not expression or expression.group(1) != "MIT":
                sys.exit(f"No license text found for {name} {version}")
            parts.append(f"\n{MIT}\n")

    parts.append(
        "=" * 100 + "\nMAC address vendor data\n"
        "Compiled from the public listings of the IEEE Registration Authority (MA-L, MA-M, MA-S, IAB),\n"
        "https://standards-oui.ieee.org/. Organisation names belong to their owners.\n"
    )
    font_license = (ROOT / "data/fonts/OFL.txt").read_text(encoding="utf-8").replace("\r\n", "\n").strip()
    parts.append("=" * 100 + "\nNoto Sans fonts (used in PDF reports)\n\n" + font_license + "\n")
    output.mkdir(parents=True, exist_ok=True)
    target_file = output / "THIRD-PARTY-NOTICES.txt"
    with open(target_file, "w", encoding="utf-8", newline="\r\n") as handle:
        handle.write("\n".join(parts))
    print(f"{target_file}: {len(packages)} components, {target_file.stat().st_size} bytes")


if __name__ == "__main__":
    main()
