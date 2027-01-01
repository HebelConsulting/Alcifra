#!/usr/bin/env bash
#
# compile-benchmark.sh --run <label> [--out <pdf>] — the published benchmark (#2634) from
# docs/benchmark/benchmark.typ, compiled from the run's own staged artefacts under docs/benchmark/runs/<label>/.
#
# A run is ONE NIGHT: since the nightly benchmark (owner decisions 2026-12-07) a night stages BOTH gating scenarios
# (steady40/ and steady80/ on the NUC cell since ADR 1291) plus run.json; a best-effort probe (steady120/ since
# ADR 1291) is recorded beside them and excluded from the published trend and the gates. Older shapes (steady30/ and
# steady60/; one summary.json at the run's root) are still read, so earlier recorded nights keep compiling.
#
# The report also carries the trend over the recorded nights: history.json is GENERATED here from every staged
# NIGHTLY run's gating summary.json, so the chart is drawn from the data and never from a retyped number. A
# rehearsal run (directory name or run.json label contains "rehearsal") is never a published night: it is excluded
# from the history and refused when named with --run; a best-effort scenario is excluded from the history too.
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

# A rehearsal is never a published night: identified by its directory name or its run.json label, so a manual
# dispatch outside the post-reset window cannot replace the published report or enter the trend.
is_rehearsal() {
  local dir="$1"
  case "$(basename "$dir" | tr '[:upper:]' '[:lower:]')" in
    *rehearsal*) return 0 ;;
  esac
  [ -f "$dir/run.json" ] || return 1
  python3 - "$dir/run.json" <<'PY'
import json, sys
try:
    label = json.load(open(sys.argv[1], encoding="utf-8")).get("label", "")
except (OSError, ValueError):
    label = ""
raise SystemExit(0 if "rehearsal" in str(label).lower() else 1)
PY
}

run=""
out="manual/benchmark/alcifra-benchmark.pdf"
while [ $# -gt 0 ]; do
  case "$1" in
    --run) run="${2:?--run needs the label of a staged run}"; shift 2 ;;
    --out) out="${2:?--out needs a path}"; shift 2 ;;
    *) echo "compile-benchmark: unknown argument $1" >&2; exit 2 ;;
  esac
done

if [ -z "$run" ]; then
  run=""
  while IFS= read -r candidate; do
    [ -n "$candidate" ] && [ -d "docs/benchmark/runs/$candidate" ] || continue
    is_rehearsal "docs/benchmark/runs/$candidate" && continue
    run="$candidate"
  done < <(ls docs/benchmark/runs 2>/dev/null | sort)
  [ -n "$run" ] || {
    echo "compile-benchmark: no staged nightly run under docs/benchmark/runs (the benchmark-cell-nightly workflow stages nightly cell runs there; rehearsals are never published)" >&2
    exit 2
  }
fi

if is_rehearsal "docs/benchmark/runs/$run"; then
  echo "compile-benchmark: '$run' is a rehearsal run; the published report only uses nightly runs." >&2
  exit 2
fi

# A night's summaries live in its scenario directories; the first recorded run kept one at the root.
if [ ! -f "docs/benchmark/runs/$run/summary.json" ] && ! compgen -G "docs/benchmark/runs/$run/steady*/summary.json" >/dev/null; then
  echo "compile-benchmark: docs/benchmark/runs/$run holds no summary.json (neither at its root nor in a scenario directory)" >&2
  exit 2
fi

SOURCE_DATE_EPOCH="$(git log -1 --format=%ct -- docs/benchmark/benchmark.typ 2>/dev/null || true)"
export SOURCE_DATE_EPOCH="${SOURCE_DATE_EPOCH:-0}"

# The source reads /brand/brand.json (a POINTER since ADR 1124) and the run's artefacts from docs/benchmark/runs/.
stage="$(mktemp -d)"; trap 'rm -rf "$stage"' EXIT
mkdir -p "$stage/docs"
cp -R docs/benchmark "$stage/docs/"
cp -R "$BRAND_DIR" "$stage/brand"

# The trend's data: one entry per (night, scenario), normalised across the old single-scenario shape and the new
# multi-scenario one. TimeSpans arrive as "hh:mm:ss.fffffff" and are turned into seconds here, so the Typst chart
# does arithmetic rather than string parsing — and a reader can check every point against the summary beside it.
python3 - "$repo_root/docs/benchmark/runs" "$stage/docs/benchmark/history.json" <<'PY'
import json, re, sys
from pathlib import Path

runs_dir, target = Path(sys.argv[1]), Path(sys.argv[2])
TIME = re.compile(r"^(\d+):(\d{2}):(\d{2})(?:\.(\d+))?$")

def seconds(value):
    if isinstance(value, (int, float)):
        return float(value)
    m = TIME.match(str(value))
    if not m:
        return None
    h, mm, ss, frac = m.groups()
    return int(h) * 3600 + int(mm) * 60 + int(ss) + (float("0." + frac) if frac else 0.0)

def convert(times):
    out = {}
    for action, value in (times or {}).items():
        s = seconds(value)
        if s is not None:
            out[action] = round(s, 3)
    return out

def is_rehearsal(night):
    if "rehearsal" in night.name.lower():
        return True
    try:
        label = json.loads((night / "run.json").read_text()).get("label", "")
    except (OSError, json.JSONDecodeError):
        label = ""
    return "rehearsal" in str(label).lower()

entries = []
rehearsals = 0
best_effort_excluded = 0
for night in sorted(p for p in runs_dir.iterdir() if p.is_dir()):
    if is_rehearsal(night):
        rehearsals += 1
        continue
    try:
        best_effort = set(json.loads((night / "run.json").read_text()).get("bestEffortScenarios", []))
    except (OSError, json.JSONDecodeError):
        best_effort = set()
    summaries = [night / "summary.json"] if (night / "summary.json").is_file() else sorted(night.glob("steady*/summary.json"))
    for path in summaries:
        try:
            summary = json.loads(path.read_text())
        except (OSError, json.JSONDecodeError):
            continue
        scenario_name = summary.get("scenario", path.parent.name if path.parent != night else "steady")
        if scenario_name in best_effort:
            best_effort_excluded += 1
            continue
        # New shape: kinds map. Old shape: one browser population in the flat maps.
        kinds = summary.get("kinds") or {
            "browser": {
                "users": summary.get("users", 0),
                "baseline": summary.get("baseline", {}),
                "steady": summary.get("steady", {}),
                "failuresByAction": summary.get("failuresByAction", {}),
            }
        }
        entries.append({
            "label": night.name,
            "scenario": summary.get("scenario", "steady"),
            "users": summary.get("users", 0),
            "kinds": {kind: {
                "users": data.get("users", 0),
                "baseline": convert(data.get("baseline")),
                "steady": convert(data.get("steady")),
                "failures": data.get("failuresByAction", {}),
            } for kind, data in kinds.items()},
            "failures": summary.get("failures", 0),
            "valid": summary.get("generatorValid", False),
            # A summary written before the verdict became a field: derive it from the same rule the harness uses
            # (generator validity, then failures) — degradation-only runs of that era are already known good.
            "verdict": summary.get("verdict") or (
                "INVALID" if not summary.get("generatorValid", False)
                else "PASS" if summary.get("failures", 0) == 0 else "FAIL"),
            "generatorPeakCpu": round(summary.get("generatorPeakCpu", 0), 1),
        })

target.write_text(json.dumps(entries, indent=1))
print(f"history: {len(entries)} (night, scenario) point(s) from {runs_dir.name}/; excluded {rehearsals} rehearsal run(s) and {best_effort_excluded} best-effort scenario(s)")
PY

mkdir -p "$(dirname "$out")"
typst compile --root "$stage" --font-path "$stage/brand/assets/fonts" \
  --input "product=$BRAND_NAME" --input "run=$run" \
  "$stage/docs/benchmark/benchmark.typ" "$out" >&2

# What the report renders, asked of the same source (the bundle's contract wants each developer document's section
# ids; a document with none is refused — found by the site attach's first CI run, 2026-12-07). Written beside the PDF
# so the workflow attaches both from the same build.
typst eval 'query(<benchmark-section>).map(it => it.value.id)' --in "$stage/docs/benchmark/benchmark.typ" --root "$stage" \
  --font-path "$stage/brand/assets/fonts" --input "product=$BRAND_NAME" --input "run=$run" > "$out.sections.json"

# The manual's benchmark appendix embeds this report's PAGES; the count is queried from the same source, beside the
# PDF, so a report that grows a page grows the appendix with it.
typst eval 'query(<benchmark-pages>).first().value.pages' --in "$stage/docs/benchmark/benchmark.typ" --root "$stage" \
  --font-path "$stage/brand/assets/fonts" --input "product=$BRAND_NAME" --input "run=$run" > "$out.pages"

echo "$out"
