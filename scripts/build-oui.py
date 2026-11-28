#!/usr/bin/env python3
"""Rebuilds data/oui.tsv.gz from the public IEEE Registration Authority CSV listings.

Usage:
  python3 scripts/build-oui.py                 # download from standards-oui.ieee.org
  python3 scripts/build-oui.py <directory>     # use oui.csv, mam.csv, oui36.csv, iab.csv from a directory
"""
import csv
import datetime
import gzip
import io
import pathlib
import sys
import urllib.request

FILES = {
    "oui.csv": "https://standards-oui.ieee.org/oui/oui.csv",
    "mam.csv": "https://standards-oui.ieee.org/oui28/mam.csv",
    "oui36.csv": "https://standards-oui.ieee.org/oui36/oui36.csv",
    "iab.csv": "https://standards-oui.ieee.org/iab/iab.csv",
}


def read(name, url, directory):
    if directory:
        return (directory / name).read_text(encoding="utf-8-sig")
    request = urllib.request.Request(url, headers={"User-Agent": "FieldNetworkAssistant/1.0"})
    with urllib.request.urlopen(request, timeout=180) as response:
        return response.read().decode("utf-8-sig")


def main():
    directory = pathlib.Path(sys.argv[1]) if len(sys.argv) > 1 else None
    entries = {}
    for name, url in FILES.items():
        rows = csv.reader(io.StringIO(read(name, url, directory), newline=""))
        header = next(rows)
        assert header[:2] == ["Registry", "Assignment"], name
        for row in rows:
            if len(row) < 3:
                continue
            prefix = row[1].strip().upper()
            organisation = " ".join(row[2].split())
            if len(prefix) in (6, 7, 9) and organisation:
                int(prefix, 16)
                entries[(len(prefix) * 4, prefix)] = organisation
    large = sum(1 for bits, _ in entries if bits == 24)
    if large < 10000:
        sys.exit(f"Registry looks incomplete: only {large} MA-L entries")
    target = pathlib.Path(__file__).resolve().parent.parent / "data" / "oui.tsv.gz"
    body = f"#generated\t{datetime.date.today().isoformat()}\n" + "".join(
        f"{bits}\t{prefix}\t{name}\n" for (bits, prefix), name in sorted(entries.items())
    )
    target.write_bytes(gzip.compress(body.encode("utf-8"), 9, mtime=0))
    print(f"{target}: {len(entries)} entries ({large} MA-L), {target.stat().st_size} bytes")


if __name__ == "__main__":
    main()
