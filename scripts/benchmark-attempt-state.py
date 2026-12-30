#!/usr/bin/env python3
"""Prints the state of one benchmark night's staged attempt: PASS, FAIL, INVALID_HOST, INVALID_OTHER or MISSING.

Usage: scripts/benchmark-attempt-state.py docs/benchmark/runs/<night>

Used by benchmark-nightly.yml to run attempt b/c ONLY when the night's previous attempt was host-contended
(INVALID with verdictReason host-contended) or never produced a record. A clean PASS, a product FAIL, or an
invalid run for another reason stops the retries — a product regression must not be retried away (#3003, ADR 1284).
"""
from __future__ import annotations

import glob
import json
import os
import sys


def main() -> int:
    if len(sys.argv) != 2:
        print("usage: benchmark-attempt-state.py <night-dir>", file=sys.stderr)
        return 2
    paths = sorted(glob.glob(os.path.join(sys.argv[1], "steady*/summary.json")))
    if not paths:
        print("MISSING")
        return 0
    verdicts = []
    for path in paths:
        try:
            with open(path, encoding="utf-8") as handle:
                summary = json.load(handle)
        except (OSError, json.JSONDecodeError):
            verdicts.append(("INVALID", "unreadable"))
            continue
        verdicts.append((summary.get("verdict", "INVALID"), summary.get("verdictReason", "")))
    if any(verdict == "FAIL" for verdict, _ in verdicts):
        print("FAIL")
    elif all(verdict == "PASS" for verdict, _ in verdicts):
        print("PASS")
    elif any(verdict == "INVALID" and reason != "host-contended" for verdict, reason in verdicts):
        print("INVALID_OTHER")
    else:
        print("INVALID_HOST")
    return 0


if __name__ == "__main__":
    sys.exit(main())
