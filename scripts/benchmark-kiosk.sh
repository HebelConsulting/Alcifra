#!/usr/bin/env bash
#
# benchmark-kiosk.sh — the PUBLISHED benchmark evidence (#2634, owner decisions 2026-12-06: LOAD ONLY against the
# kiosk — no resource-exhaustion run; the report goes to docs/, the manual appendix and the website extract).
#
# It wraps scripts/load-test.sh — the harness of ADR 0700 — and stages the run's OWN artefacts under
# docs/benchmark/runs/<label>/, so the report is compiled from them (docs/benchmark/benchmark.typ reads summary.json
# and samples.csv) rather than from numbers somebody retyped.
#
# THE NIGHT WINDOW IS load-test.sh's OWN (01:00–03:30): degradation reaches few visitors, and the 04:00 reset
# (`reset.sh`, `down -v`) erases what the run creates. This script adds no second rule; it simply publishes.
#
# Usage:
#   scripts/benchmark-kiosk.sh [--label <name>]
#
# Then:  scripts/compile-benchmark.sh --run <name>
#
# Exit: the load test's own (0 PASS · 1 the target degraded · 2 usage · 3 INVALID, the generator saturated).
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$repo_root"

label="$(date +%Y-%m-%d)"
if [[ "${1:-}" == --label ]]; then
  label="${2:?--label needs a name}"
fi

out="$(mktemp -d)"
trap 'rm -rf "$out"' EXIT

echo "Benchmark run '$label' — the harness prints the verdict; its artefacts are staged under docs/benchmark/runs/$label/."
# A DEGRADED verdict (exit 1) is still a verdict with evidence: the harness's exit status decides what is PUBLISHED,
# never whether the artefacts live (they were deleted by set -e's early exit on the first night run, 2026-12-07).
# Exit 3 (INVALID, the generator saturated) is staged too, so a bad run leaves its record; compiling it is the
# caller's gate.
rc=0
scripts/load-test.sh --scenario steady10 --out "$out" || rc=$?

run_dir="docs/benchmark/runs/$label"
mkdir -p "$run_dir"

# The harness names its files by the run's own stamp; the report wants stable names — a run is its directory.
md="$(ls "$out"/steady10-*.md | head -1)"
csv="$(ls "$out"/steady10-*.csv | head -1)"
json="$(ls "$out"/steady10-*.json | head -1)"
cp "$md" "$run_dir/verdict.md"
cp "$csv" "$run_dir/samples.csv"
cp "$json" "$run_dir/summary.json"

# What the run was against: the installation names its build, and the date is the label.
server_version="$(curl -fsS https://demo.alcifra.dev/api | python3 -c 'import json,sys; print(json.load(sys.stdin).get("serverVersion",""))' 2>/dev/null || true)"
python3 - "$run_dir" "$label" "$server_version" <<'PY'
import json, sys
from datetime import datetime, timezone
run_dir, label, version = sys.argv[1:4]
json.dump(
    {"label": label, "target": "https://demo.alcifra.dev", "scenario": "steady10",
     "serverVersion": version, "publishedAt": datetime.now(timezone.utc).isoformat(timespec="seconds"),
     "note": "load only (owner decision 2026-12-06): no resource-exhaustion run"},
    open(f"{run_dir}/run.json", "w"), indent=2)
PY

echo "Staged $run_dir (verdict.md, samples.csv, summary.json, run.json)."
echo "Compile the report with: scripts/compile-benchmark.sh --run $label"
exit "$rc"
