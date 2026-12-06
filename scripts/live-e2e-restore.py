#!/usr/bin/env python3
"""Restore the cached Jellyfin baseline into a fresh per-run folder.

The baseline was built at one absolute path. Jellyfin stores absolute
paths inside its SQLite database and XML configuration, so copying the
folder alone is not enough: every old path is rewritten to the new run
folder, and the Music library is pointed at the run's managed library.
Only test setup is changed here; no scenario or assertion is bypassed.
"""

from __future__ import annotations

import argparse
import json
import os
import shutil
import sqlite3
import sys
from pathlib import Path

TEXT_SUFFIXES = {".xml", ".json", ".txt", ".config", ".mblink"}


def fail(message: str) -> "NoReturn":
    print(f"ERROR: {message}", file=sys.stderr)
    raise SystemExit(1)


def read_meta(baseline: Path) -> dict:
    meta_path = baseline / "baseline-meta.json"
    if not meta_path.is_file():
        fail(f"baseline metadata is missing: {meta_path}")
    return json.loads(meta_path.read_text(encoding="utf-8"))


def copy_tree(source: Path, target: Path) -> None:
    if not source.is_dir():
        fail(f"baseline folder is missing: {source}")
    shutil.copytree(source, target, dirs_exist_ok=True)


def rewrite_text_files(target: Path, replacements: list[tuple[str, str]]) -> int:
    changed = 0
    for root, _, files in os.walk(target):
        for name in files:
            path = Path(root) / name
            if path.suffix.lower() not in TEXT_SUFFIXES:
                continue
            try:
                text = path.read_text(encoding="utf-8")
            except (UnicodeDecodeError, OSError):
                continue
            updated = text
            for old, new in replacements:
                if old and old != new:
                    updated = updated.replace(old, new)
            if updated != text:
                path.write_text(updated, encoding="utf-8")
                changed += 1
    return changed


def rewrite_database(db_path: Path, replacements: list[tuple[str, str]]) -> int:
    if not db_path.is_file():
        fail(f"baseline database is missing: {db_path}")
    connection = sqlite3.connect(str(db_path))
    try:
        connection.execute("PRAGMA busy_timeout=30000")
        tables = [
            row[0]
            for row in connection.execute(
                "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%'"
            )
        ]
        changed_rows = 0
        for table in tables:
            columns = [
                row[1]
                for row in connection.execute(f'PRAGMA table_info("{table}")')
                if (row[2] or "").upper() in {"TEXT", "VARCHAR", "NVARCHAR"}
                or (row[2] or "").upper().startswith(("TEXT", "VARCHAR", "NVARCHAR"))
            ]
            for column in columns:
                for old, new in replacements:
                    if not old or old == new:
                        continue
                    cursor = connection.execute(
                        f'UPDATE "{table}" SET "{column}" = replace("{column}", ?, ?) '
                        f'WHERE "{column}" LIKE ?',
                        (old, new, f"%{old}%"),
                    )
                    changed_rows += cursor.rowcount
        connection.commit()
        connection.execute("PRAGMA wal_checkpoint(TRUNCATE)")
        return changed_rows
    finally:
        connection.close()


def rewrite_network_ports(config_dir: Path, port: int) -> None:
    network = config_dir / "network.xml"
    if not network.is_file():
        fail(f"baseline network configuration is missing: {network}")
    text = network.read_text(encoding="utf-8")
    for tag in ("InternalHttpPort", "PublicHttpPort"):
        start = text.find(f"<{tag}>")
        end = text.find(f"</{tag}>", start)
        if start < 0 or end < 0:
            fail(f"network.xml has no {tag}")
        text = text[: start + len(tag) + 2] + str(port) + text[end:]
    secure = port + 1
    for tag in ("InternalHttpsPort", "PublicHttpsPort"):
        start = text.find(f"<{tag}>")
        end = text.find(f"</{tag}>", start)
        if start >= 0 and end >= 0:
            text = text[: start + len(tag) + 2] + str(secure) + text[end:]
    network.write_text(text, encoding="utf-8")


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--baseline", required=True)
    parser.add_argument("--target", required=True)
    parser.add_argument("--managed-library", required=True)
    parser.add_argument("--port", required=True, type=int)
    args = parser.parse_args()

    baseline = Path(args.baseline).resolve()
    target = Path(args.target).resolve()
    managed = Path(args.managed_library).resolve()
    meta = read_meta(baseline)

    if target.exists():
        shutil.rmtree(target)
    target.mkdir(parents=True)
    managed.mkdir(parents=True, exist_ok=True)

    config = target / "config"
    data = target / "data"
    copy_tree(baseline / "config", config)
    copy_tree(baseline / "data", data)

    replacements = [
        (str(meta["work_config"]), str(config)),
        (str(meta["work_data"]), str(data)),
        (str(meta["library_path"]), str(managed)),
    ]
    text_changes = rewrite_text_files(target, replacements)
    db_changes = rewrite_database(data / "data" / "jellyfin.db", replacements)
    rewrite_network_ports(config, args.port)

    # A restored baseline must contain no reference to its build folder.
    leftovers = []
    for old, _ in replacements:
        if not old:
            continue
        for root, _, files in os.walk(target):
            for name in files:
                path = Path(root) / name
                if path.suffix.lower() not in TEXT_SUFFIXES:
                    continue
                try:
                    if old in path.read_text(encoding="utf-8"):
                        leftovers.append(str(path))
                except (UnicodeDecodeError, OSError):
                    continue
    if leftovers:
        fail("baseline paths survived the copy: " + ", ".join(sorted(set(leftovers))))

    print(
        f"Restored Jellyfin {meta.get('jellyfin_version', 'unknown')} baseline "
        f"to {target} ({text_changes} text files, {db_changes} database cells), "
        f"library {managed}, port {args.port}"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
