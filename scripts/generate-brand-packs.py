#!/usr/bin/env python3
"""Generates the kiosk's runtime brand packs from their brand sources (ADR 1124).

A pack is the PROJECTION of a brand file, never written by hand:

    tools/brands/<slug>/brand.json (+ assets/)  ──projection──▶  tools/kiosk/brand-packs/<slug>/

    productName    ← name
    colors         ← colors            (all 17 tokens, every palette; the store crashes on one missing)
    colorVariants  ← colorVariants     (omitted when the source has none)
    wordmarkLight  ← mark.light  ?? wordmark.light   (a pack's wordmark is the brand's MARK, ADR 1105)
    wordmarkDark   ← mark.dark   ?? wordmark.dark
    favicon        ← icon ?? mark.light ?? wordmark.light

The referenced asset files are copied in under their bare names; files a previous projection wrote and this one does
not are deleted. showcase.json (the kiosk's own half: tenant, login, password env key) and README.md are NEVER touched
— the server ignores showcase.json, but it is inside the pack's content hash and is the seed script's discovery input.

    scripts/generate-brand-packs.py --write   # regenerate in place
    scripts/generate-brand-packs.py --check   # project to a temp dir and diff; the guard test runs this

WCAG AA is deliberately NOT re-implemented here: the guard test loads every generated pack through
DirectoryBrandPackStore, which applies the same contrast rules the server does.
"""
import argparse
import json
import pathlib
import re
import shutil
import sys
import tempfile

ROOT = pathlib.Path(__file__).resolve().parents[1]
SOURCES = ROOT / "tools" / "brands"
PACKS = ROOT / "tools" / "kiosk" / "brand-packs"

# The pack contract's palette (DirectoryBrandPackStore → ThemeTokensReader): these groups and tokens, in both themes.
TOKENS = {
    "accent": ["primary", "hover", "onPrimary", "text", "tint", "selection"],
    "semantic": ["danger", "success", "warning"],
    "neutral": ["canvas", "surface", "sunken", "hairline", "text", "textSecondary", "textFaint", "folder"],
}
COLOUR = re.compile(r"^#[0-9A-Fa-f]{6}$")
HAND_MAINTAINED = {"showcase.json", "README.md"}


def fail(message):
    sys.exit(f"generate-brand-packs: {message}")


def check_palette(where, palette):
    for group, tokens in TOKENS.items():
        if group not in palette:
            fail(f"{where}: palette has no '{group}' group")
        for token in tokens:
            value = palette[group].get(token)
            if value is None:
                fail(f"{where}: palette has no '{group}.{token}'")
            if not COLOUR.match(str(value)):
                fail(f"{where}: '{group}.{token}' is {value!r}, not #RRGGBB")


def asset_name(where, value):
    """A bare file name inside the source's assets/ directory — the manifest is the whitelist the server serves."""
    if not isinstance(value, str) or not value or value != pathlib.Path(value).name:
        fail(f"{where}: {value!r} is not a bare file name")
    return value


def projection(slug, source_dir):
    """The pack for one source: (pack.json document, {bare name: source file})."""
    doc = json.loads((source_dir / "brand.json").read_text())
    where = f"tools/brands/{slug}/brand.json"
    if "brand" in doc and "fileStem" not in doc:
        fail(f"{where} is a pointer; a source must be a brand document")
    name = doc.get("name")
    if not isinstance(name, str) or not name.strip():
        fail(f"{where}: no name")
    colors = doc.get("colors") or {}
    check_palette(f"{where} colors.light", colors.get("light") or {})
    check_palette(f"{where} colors.dark", colors.get("dark") or {})
    for variant_id, variant in (doc.get("colorVariants") or {}).items():
        check_palette(f"{where} colorVariants.{variant_id}.light", variant.get("light") or {})
        check_palette(f"{where} colorVariants.{variant_id}.dark", variant.get("dark") or {})

    mark = doc.get("mark") or doc.get("wordmark") or {}
    wordmark = doc.get("wordmark") or mark
    light = asset_name(where, (mark.get("light") or wordmark.get("light")))
    dark = asset_name(where, (mark.get("dark") or wordmark.get("dark")))
    favicon = asset_name(where, doc.get("icon") or light)

    assets = {}
    for key, file in (("wordmarkLight", light), ("wordmarkDark", dark), ("favicon", favicon)):
        source = source_dir / "assets" / file
        if not source.is_file():
            fail(f"{where}: assets/{file} does not exist")
        assets[key] = file

    pack = {"productName": name}
    pack["colors"] = colors
    if doc.get("colorVariants"):
        pack["colorVariants"] = doc["colorVariants"]
    pack["assets"] = assets
    return pack, {file: source_dir / "assets" / file for file in set(assets.values())}


def canonical(pack):
    return json.dumps(pack, indent=2, ensure_ascii=False) + "\n"


def project(slug, destination):
    source = SOURCES / slug
    if not (source / "brand.json").is_file():
        fail(f"tools/kiosk/brand-packs/{slug} has no source at tools/brands/{slug}/brand.json")
    pack, files = projection(slug, source)
    destination.mkdir(parents=True, exist_ok=True)
    (destination / "pack.json").write_text(canonical(pack))
    for name, file in files.items():
        shutil.copy2(file, destination / name)
    # Stale projection output goes; anything hand-maintained stays.
    for existing in destination.iterdir():
        if existing.name in files or existing.name == "pack.json" or existing.name in HAND_MAINTAINED:
            continue
        existing.unlink()
    return pack


def diffs(slug, committed, generated):
    """What --check reports for one pack: pack.json bytes, managed assets, unexpected files."""
    problems = []
    expected = json.loads((generated / "pack.json").read_text())
    managed = set(expected.get("assets", {}).values())
    theirs = json.loads((committed / "pack.json").read_text())
    if canonical(theirs) != canonical(expected):
        problems.append(f"{slug}/pack.json does not match its source")
    for name in managed:
        a, b = committed / name, generated / name
        if not a.is_file() or a.read_bytes() != b.read_bytes():
            problems.append(f"{slug}/assets/{name} missing or differs from tools/brands/{slug}/assets/{name}")
    for existing in committed.iterdir():
        if existing.name in managed or existing.name in HAND_MAINTAINED or existing.name == "pack.json":
            continue
        problems.append(f"{slug}/{existing.name} is not projection output — regenerate (the generator deletes it)")
    return problems


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--write", action="store_true", help="Regenerate the packs in place")
    mode.add_argument("--check", action="store_true", help="Project to a temporary directory and diff; exit 1 on drift")
    parser.add_argument("--pack", help="Only this pack (the directory name under tools/kiosk/brand-packs)")
    args = parser.parse_args()

    slugs = sorted(
        d.name for d in PACKS.iterdir() if d.is_dir() and (d / "pack.json").is_file()
    ) if PACKS.is_dir() else []
    if args.pack:
        slugs = [s for s in slugs if s == args.pack]
        if not slugs:
            fail(f"no pack named {args.pack!r}")
    if not slugs:
        fail("no packs under tools/kiosk/brand-packs")

    if args.write:
        for slug in slugs:
            project(slug, PACKS / slug)
            print(f"wrote tools/kiosk/brand-packs/{slug}")
        return

    problems = []
    with tempfile.TemporaryDirectory() as temporary:
        for slug in slugs:
            generated = pathlib.Path(temporary) / slug
            project(slug, generated)
            problems.extend(diffs(slug, PACKS / slug, generated))
    if problems:
        print("The committed packs are not the projection of their sources (ADR 1124):", file=sys.stderr)
        for problem in problems:
            print(f"  {problem}", file=sys.stderr)
        print("Regenerate with: scripts/generate-brand-packs.py --write", file=sys.stderr)
        sys.exit(1)
    print(f"{len(slugs)} packs match their sources.")


if __name__ == "__main__":
    main()
