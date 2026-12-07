#!/usr/bin/env bash
#
# compile-benchmark.sh --run <label> [--out <pdf>] — the published benchmark (#2634) from
# docs/benchmark/benchmark.typ, compiled from the run's own staged artefacts under docs/benchmark/runs/<label>/.
#
# The same PDF serves the manual appendix's source of truth and the WEBSITE (site-bundle.py
# attach-developers --id benchmark): there is nothing private in it, so one source, one file.
#
# Reproducible: dated by the last commit touching the source, never by the clock (SOURCE_DATE_EPOCH), and typeset in
# the brand's document typeface from brand/assets/fonts, as the harness landscape and the user manual are.
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$repo_root"
source scripts/brand.sh

run=""
out="docs/benchmark/alcifra-benchmark.pdf"
while [ $# -gt 0 ]; do
  case "$1" in
    --run) run="${2:?--run needs the label of a staged run}"; shift 2 ;;
    --out) out="${2:?--out needs a path}"; shift 2 ;;
    *) echo "compile-benchmark: unknown argument $1" >&2; exit 2 ;;
  esac
done

if [ -z "$run" ]; then
  run="$(ls docs/benchmark/runs 2>/dev/null | sort | tail -1)"
  [ -n "$run" ] || { echo "compile-benchmark: no staged run under docs/benchmark/runs (run scripts/benchmark-kiosk.sh at night first)" >&2; exit 2; }
fi

[ -f "docs/benchmark/runs/$run/summary.json" ] || { echo "compile-benchmark: docs/benchmark/runs/$run/summary.json is missing" >&2; exit 2; }

SOURCE_DATE_EPOCH="$(git log -1 --format=%ct -- docs/benchmark/benchmark.typ 2>/dev/null || true)"
export SOURCE_DATE_EPOCH="${SOURCE_DATE_EPOCH:-0}"

# The source reads /brand/brand.json (a POINTER since ADR 1124) and the run's artefacts from docs/benchmark/runs/.
stage="$(mktemp -d)"; trap 'rm -rf "$stage"' EXIT
mkdir -p "$stage/docs"
cp -R docs/benchmark "$stage/docs/"
cp -R "$BRAND_DIR" "$stage/brand"

mkdir -p "$(dirname "$out")"
typst compile --root "$stage" --font-path "$stage/brand/assets/fonts" \
  --input "product=$BRAND_NAME" --input "run=$run" \
  "$stage/docs/benchmark/benchmark.typ" "$out" >&2

# What the report renders, asked of the same source (the bundle's contract wants each developer document's section
# ids; a document with none is refused — found by the site attach's first CI run, 2026-12-07). Written beside the PDF
# so the workflow attaches both from the same build.
typst eval 'query(<benchmark-section>).map(it => it.value.id)' --in "$stage/docs/benchmark/benchmark.typ" --root "$stage" \
  --font-path "$stage/brand/assets/fonts" --input "product=$BRAND_NAME" --input "run=$run" > "$out.sections.json"

echo "$out"
