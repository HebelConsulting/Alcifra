#!/usr/bin/env bash
# Capacity benchmark for the scalability target (ADR 1259, Tranche 0): drive an ISOLATED, representative cell at
# several steady populations (default 200 / 500 / 1,000 concurrent mixed users) so the capacity model and the
# Tranche 1-3 effects can be measured. This is NOT the nightly benchmark (scripts/benchmark-cell.sh, ADR 1289/1291): that measures the isolated NUC cell at
# 40/80 gating users plus a best-effort 120 probe; this one is expected to load hundreds of simulated users and must never point at a shared demo.
#
# It wraps scripts/load-test.sh with --bench-accounts: every simulated user signs in as its own account
# (bench00..bench<users+3>@<admin's domain>); the target's benchmark repository must exist and the admin named
# by ALCIFRA_LOAD_EMAIL / ALCIFRA_LOAD_PASSWORD must be able to create users and grant on it (the nightly's
# Benchmark tenant, ADR 1202, is the model). The first level creates missing accounts and grants; the later
# levels reuse them.
#
# Usage:
#   ALCIFRA_LOAD_EMAIL=… ALCIFRA_LOAD_PASSWORD=… \
#     scripts/benchmark-capacity.sh --target https://cell.example --i-know-what-im-doing \
#       [--users "200 500 1000"] [--minutes 15] [--mix "b,d,m,w"] [--ramp-seconds 180] [--out DIR] [--label NAME]
#
# The target is deliberately required and every run needs --i-know-what-im-doing: a capacity run at 1,000 users
# must be an explicit act, not a mistyped host. Progress is appended to <out>/progress.log as each level starts
# and ends (ADR 0999). Exit: the worst run's status (0 PASS · 1 degraded · 2 usage · 3 invalid); a level that
# returns INVALID stops the remaining, higher levels.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
TARGET=""
USERS=(200 500 1000)
MINUTES=15
MIX=""
RAMP_SECONDS=180
LABEL="$(date -u +%Y-%m-%d)"
OUT=""
SCENARIO="steady"
OVERRIDE=0

usage() {
  cat >&2 <<'EOF'
usage: scripts/benchmark-capacity.sh --target <url> --i-know-what-im-doing
         [--users "200 500 1000"] [--minutes 15] [--mix "b,d,m,w"] [--ramp-seconds 180]
         [--out DIR] [--label NAME] [--scenario steady|upload]
Requires ALCIFRA_LOAD_EMAIL and ALCIFRA_LOAD_PASSWORD for an administrator of the target's benchmark repository.
EOF
  exit 2
}

while [ $# -gt 0 ]; do
  case "$1" in
    --target) TARGET="${2:-}"; shift 2 ;;
    --users) read -ra USERS <<< "${2:-}"; shift 2 ;;
    --minutes) MINUTES="${2:-}"; shift 2 ;;
    --mix) MIX="${2:-}"; shift 2 ;;
    --ramp-seconds) RAMP_SECONDS="${2:-}"; shift 2 ;;
    --out) OUT="${2:-}"; shift 2 ;;
    --label) LABEL="${2:-}"; shift 2 ;;
    --scenario) SCENARIO="${2:-}"; shift 2 ;;
    --i-know-what-im-doing) OVERRIDE=1; shift ;;
    -h|--help) usage ;;
    *) echo "benchmark-capacity: unknown argument $1" >&2; usage ;;
  esac
done

[ -n "$TARGET" ] || { echo "benchmark-capacity: --target is required (an isolated, representative cell)." >&2; usage; }
[ "$OVERRIDE" = 1 ] || {
  echo "refused: a capacity run loads hundreds of users; pass --i-know-what-im-doing when $TARGET is the cell you mean." >&2
  exit 2
}
[ "$SCENARIO" = "steady" ] || [ "$SCENARIO" = "upload" ] || { echo "benchmark-capacity: unknown scenario '$SCENARIO'." >&2; usage; }
[ "${#USERS[@]}" -gt 0 ] || { echo "benchmark-capacity: --users needs at least one population." >&2; exit 2; }
for users in "${USERS[@]}"; do
  case "$users" in ''|*[!0-9]*) echo "benchmark-capacity: --users values must be integers (got '$users')." >&2; exit 2 ;; esac
  [ "$users" -ge 1 ] || { echo "benchmark-capacity: --users values must be >= 1 (got '$users')." >&2; exit 2; }
done

[ -n "${ALCIFRA_LOAD_EMAIL:-}" ] && [ -n "${ALCIFRA_LOAD_PASSWORD:-}" ] || {
  echo "benchmark-capacity: set ALCIFRA_LOAD_EMAIL and ALCIFRA_LOAD_PASSWORD to the target's benchmark administrator." >&2
  exit 2
}

[ -n "$OUT" ] || OUT="$ROOT/loadtest-results/capacity-$LABEL"
mkdir -p "$OUT"
PROGRESS="$OUT/progress.log"
: >> "$PROGRESS"
export ALCIFRA_PROGRESS_FILE="$PROGRESS"

echo "Capacity benchmark label=$LABEL target=$TARGET scenario=$SCENARIO users=(${USERS[*]}) minutes=$MINUTES ramp=${RAMP_SECONDS}s out=$OUT" | tee -a "$PROGRESS"

worst=0
ran=()
for users in "${USERS[@]}"; do
  level="$SCENARIO$users"
  level_dir="$OUT/$level"
  mkdir -p "$level_dir"
  echo "== $level: starting at $(date -u +%FT%TZ)" | tee -a "$PROGRESS"

  args=(--scenario "$SCENARIO" --target "$TARGET" --i-know-what-im-doing --users "$users"
        --bench-accounts --minutes "$MINUTES" --ramp-seconds "$RAMP_SECONDS" --out "$level_dir")
  [ -n "$MIX" ] && args+=(--mix "$MIX")

  rc=0
  scripts/load-test.sh "${args[@]}" || rc=$?
  echo "== $level: rc=$rc at $(date -u +%FT%TZ)" | tee -a "$PROGRESS"

  case "$rc" in
    0) ;;
    3) worst=3 ;;
    1) [ "$worst" = 0 ] && worst=1 ;;
    *) worst=3 ;;
  esac
  ran+=("$level")
  if [ "$rc" != 0 ] && [ "$rc" != 1 ]; then
    echo "== $level INVALID (rc=$rc): stopping; higher populations would measure the generator, not the target." | tee -a "$PROGRESS"
    break
  fi
done

python3 - "$OUT" "$LABEL" "$TARGET" "$SCENARIO" "$MINUTES" "$RAMP_SECONDS" "$MIX" "${ran[@]}" <<'PY'
import json, sys
from datetime import datetime, timezone
out, label, target, scenario, minutes, ramp, mix, *levels = sys.argv[1:]
json.dump(
    {"label": label, "target": target, "scenario": scenario, "minutes": float(minutes), "rampSeconds": float(ramp),
     "mix": mix or "quarters", "levels": levels, "finishedAt": datetime.now(timezone.utc).isoformat(timespec="seconds"),
     "note": "capacity run (ADR 1259 Tranche 0): isolated cell, dedicated bench accounts; not the nightly cell trend"},
    open(f"{out}/capacity.json", "w"), indent=2)
PY

echo "Capacity run staged under $OUT; per-level reports are in $OUT/<scenario><users>/."
exit "$worst"
