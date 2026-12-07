#!/usr/bin/env bash
# Compiles the user manual, English and German, from manual/*.typ and the committed screenshots: the ONE compile
# every caller uses (generate-manual.sh, the manual workflow, the release image's build). Three copies of this line is
# how the title page's stamp went missing: the workflow's copy never passed it (#2022, ADR 1016).
#
#   scripts/compile-manual.sh [--release vX.Y.Z] [<english.pdf>]
#
# The title page reads "generated <UTC date>" ("erstellt am" in German), or with --release "vX.Y.Z · generated <date>". Only a release
# build names a version: main's manual is regenerated BEFORE the release is tagged, so a version read from git there
# would name the previous release (ADR 1016, correcting ADR 0817). The German manual lands beside the English one,
# under -de. The product's name is the brand file's (ADR 0989).
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/.."

release=""
if [[ "${1:-}" == "--release" ]]; then
  release="${2:?--release needs the tag, for example v0.56.0}"
  [[ "$release" =~ ^v[0-9]+\.[0-9]+\.[0-9]+([-.][0-9A-Za-z.-]+)?$ ]] || { echo "not a release tag: $release" >&2; exit 1; }
  shift 2
fi

# A palette variant (#2319): --variant <id> --screenshots <dir> compiles <fileStem>-Manual-<id>.pdf in that palette, from
# a copy of manual/ whose figures are the variant's captures (the sources name screenshots/… as they are).
variant=""; screenshots=""
while [[ "${1:-}" == --variant || "${1:-}" == --screenshots ]]; do
  [[ "$1" == --variant ]] && variant="${2:?--variant needs an id}" || screenshots="${2:?--screenshots needs a directory}"
  shift 2
done
source scripts/brand.sh
default_pdf="src/Alcifra.Api/wwwroot/download/manual/$BRAND_FILE_STEM-Manual${variant:+-$variant}.pdf"
pdf="${1:-$default_pdf}"
# The typst sources read /brand/brand.json and /brand/assets/... from their root, and brand/brand.json is a POINTER
# (ADR 1124) — so EVERY compile stages the manual and the RESOLVED brand source as $root/brand. The variant path
# swaps the screenshots in the staged copy.
root="$(mktemp -d)"; trap 'rm -rf "$root"' EXIT
mkdir -p "$root/docs"
# The benchmark appendix embeds the compiled report itself (one source — the site publishes the SAME PDF), so the
# stage carries it where the manual reads it: /docs/benchmark.pdf.
cp docs/benchmark/alcifra-benchmark.pdf "$root/docs/benchmark.pdf"
cp docs/benchmark/alcifra-benchmark.pdf.pages "$root/docs/benchmark.pages"
cp -R manual "$root/"
cp -R "$BRAND_DIR" "$root/brand"
if [[ -n "$variant" ]]; then
  [[ -d "$screenshots" ]] || { echo "--variant needs --screenshots <dir> with that palette's captures" >&2; exit 1; }
  rm -rf "$root/manual/screenshots"; cp -R "$screenshots" "$root/manual/screenshots"
fi
mkdir -p "$(dirname "$pdf")"

# Date only, never the time of day (ADR 0817), and — since #2537 — the date of the manual's LAST TEXT CHANGE rather
# than the clock: so a rebuild on any later day is byte-identical, the push-to-main job commits nothing unless the
# manual actually changed, and a branch that touches the PDFs stops colliding with the bot's daily regeneration.
# The bot's own commits touch the screenshots and the PDFs, NEVER these files — deriving the date from them would
# feed each regeneration into the next.
today="$(git log -1 --format=%cs -- manual/manual.typ manual/manual.de.typ manual/template.typ 2>/dev/null || true)"
today="${today:-$(date -u +%F)}"
stamp_en="${release:+$release · }generated $today"
stamp_de="${release:+$release · }erstellt am $today"

# SOURCE_DATE_EPOCH pins the PDF's internal timestamps and the copyright year to the capture clock (ADR 0510).
for lang in en de; do
  source_typ="manual/manual.typ"; out="$pdf"; stamp="$stamp_en"
  [[ "$lang" == de ]] && { source_typ="manual/manual.de.typ"; out="${pdf%.pdf}-de.pdf"; stamp="$stamp_de"; }
  # --ignore-system-fonts: what prints is decided by the fonts this repository carries — the brand's typeface plus the
  # two vendored symbol faces (manual/fonts, OFL; #2331) — never by what the build machine happens to have installed.
  # Without it a runner image chose the glyphs for ⟲⟳☰⋮▸⌘, and one build printed boxes.
  SOURCE_DATE_EPOCH=1780304400 typst compile "$root/$source_typ" "$out" --root "$root" --font-path "$root/brand/assets/fonts" --font-path "$root/manual/fonts" --ignore-system-fonts \
    --input generated="$stamp" --input product="$BRAND_NAME" ${variant:+--input variant="$variant"}
done

echo "Manual compiled ($stamp_en): $pdf and ${pdf%.pdf}-de.pdf"
