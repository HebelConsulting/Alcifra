#!/usr/bin/env bash
#
# benchmark-kiosk.sh — one manual kiosk REHEARSAL of the benchmark (#2634, ADR 1138; mixed clients, owner
# decisions 2026-12-07): the 30-user and the 60-user scenario, back to back, staged under
# docs/benchmark/runs/<label>/ so the report and its trend are compiled from the runs' OWN artefacts.
#
# It runs against the DEDICATED Benchmark tenant (ADR 1202), never the public Demo tenant: its administrator
# credentials are read over SSH from the kiosk's /opt/alcifra/.env (BENCHMARK_ADMIN_EMAIL / BENCHMARK_ADMIN_PASSWORD)
# and passed to the harness in the environment. benchmark-seed.sh recreates the tenant and a small fixed corpus
# on every reset; visitors' Demo data is untouched.
#
# It wraps scripts/load-test.sh — the harness of ADR 0700. Each scenario mixes the client kinds in quarters (ADR 1289)
# (browser / desktop / mobile / WebDAV); the harness signs the native users in through the real desktop and mobile OIDC
# registrations, so their sessions renew like the apps' do.
#
# THREE QUIET ATTEMPTS A NIGHT (ADR 1284, 2026-12-30): the kiosk resets at 22:45 UTC (it used to be 04:00) and
# the benchmark tries the calm stretches of the shared OpenVZ host in order — attempt a starts 23:15, attempt b
# 03:40, attempt c 06:00 UTC. Each attempt is ~45 min; the workflow decides whether the previous attempt was
# host-contended (INVALID) and only then runs the next. For a NIGHTLY run outside the attempt's window, pass
# --require-night-window: a scheduled job whose Mac woke up late must SKIP the attempt (a visible gap in the
# history) rather than start on stale data or load a public demo in office hours. The 22:45 reset (`reset.sh`,
# `down -v`) erases what the run creates and leaves a clean seed before attempt a.
#
# Usage:
#   scripts/benchmark-kiosk.sh [--label <name>] [--attempt a|b|c|rehearsal] [--require-night-window]
#
# Then:  scripts/compile-benchmark.sh --run <name>
#
# Exit: the WORST of the two runs' own statuses (0 PASS · 1 the target degraded · 2 usage · 3 INVALID).
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$repo_root"

label="$(date +%Y-%m-%d)"
attempt="rehearsal"
require_window=0
check_window=0
while [ $# -gt 0 ]; do
  case "$1" in
    --label) label="${2:?--label needs a name}"; shift 2 ;;
    --attempt) attempt="${2:?--attempt needs a name}"; shift 2 ;;
    --require-night-window) require_window=1; shift ;;
    # Preflight only: judge the start window and exit (0 inside it, 2 outside), touching nothing else — the
    # workflow runs this BEFORE archiving the previous attempt, so a refused start leaves the night's record in
    # place (night 2026-12-30, #3135).
    --check-window) check_window=1; shift ;;
    *) echo "benchmark-kiosk: unknown argument $1" >&2; exit 2 ;;
  esac
done

case "$attempt" in
  a|b|c|rehearsal) ;;
  *) echo "benchmark-kiosk: --attempt must be a, b, c or rehearsal (got '$attempt')" >&2; exit 2 ;;
esac

if [ "$require_window" = 1 ]; then
  # UTC, because the kiosk's reset cron and its host timezone are UTC: each attempt has its own quiet start
  # window. The measured run spans ~45 min from start (steady30 +7…+22 min, steady60 +29…+44 min), so the
  # ranges below keep the steady states inside the host's calm blocks from the 15-day pressure log (ADR 1284):
  #   a 23:15  → steady 23:22–23:37 and 23:44–23:59 (calm 23:15–23:45; allow the scheduler's few minutes' delay)
  #   b 03:40  → steady 03:47–04:02 and 04:09–04:24 (calm 03:45–04:30; must end before 04:30)
  #   c 06:00  → steady 06:07–06:22 and 06:29–06:44 (calm 06:00–06:45)
  now_utc=$((10#$(date -u +%H%M)))
  case "$attempt" in
    a) lo=2310; hi=2325 ;;
    b) lo=0335; hi=0346 ;;
    c) lo=0555; hi=0610 ;;
    rehearsal) lo=0; hi=2400 ;;
    *) lo=0; hi=-1 ;;
  esac
  if [ "$now_utc" -lt "$lo" ] || [ "$now_utc" -gt "$hi" ]; then
    # A skipped attempt is a gap the trend shows honestly; loading the demo at office hours is the failure this
    # guard exists to prevent (the scheduled job can start late when its Mac is asleep).
    echo "SKIPPED: it is $(date -u +%H:%M) UTC — outside attempt $attempt's start window; not loading the demo." >&2
    exit 2
  fi
fi

if [ "$check_window" = 1 ]; then
  echo "Inside attempt $attempt's start window at $(date -u +%H:%M) UTC."
  exit 0
fi

# THE DEDICATED BENCHMARK TENANT (ADR 1202): the nightly never loads the public Demo tenant. The tenant's
# administrator credentials live in the kiosk's private .env (written by the operator; benchmark-seed.sh creates
# the tenant from the same two keys each reset) and are read over the existing SSH channel — never on argv, never
# in the public README, never echoed. Without them the night fails here instead of silently falling back to Demo.
KIOSK_SSH="${KIOSK_SSH:-kiosk}"
if ! bench_env="$(ssh -o BatchMode=yes -o ConnectTimeout=10 "$KIOSK_SSH" \
    "sed -n 's/^BENCHMARK_ADMIN_EMAIL=/EMAIL=/p' /opt/alcifra/.env 2>/dev/null | head -1; sed -n 's/^BENCHMARK_ADMIN_PASSWORD=/PASSWORD=/p' /opt/alcifra/.env 2>/dev/null | head -1")"; then
  echo "benchmark-kiosk: FAILED -- could not read /opt/alcifra/.env from '$KIOSK_SSH' (BENCHMARK_ADMIN_EMAIL / BENCHMARK_ADMIN_PASSWORD)." >&2
  exit 2
fi
bench_email=""
bench_password=""
while IFS= read -r bench_line; do
  case "$bench_line" in
    EMAIL=*) bench_email="${bench_line#EMAIL=}" ;;
    PASSWORD=*) bench_password="${bench_line#PASSWORD=}" ;;
  esac
done <<< "$bench_env"
unset bench_env bench_line
unquote_env_value() {
  printf '%s' "$1" | sed -e 's/\r$//' -e 's/^"\(.*\)"$/\1/' -e "s/^'\(.*\)'\$/\1/"
}
bench_email="$(unquote_env_value "$bench_email")"
bench_password="$(unquote_env_value "$bench_password")"
if [ -z "$bench_email" ] || [ -z "$bench_password" ]; then
  echo "benchmark-kiosk: FAILED -- the kiosk's /opt/alcifra/.env needs BENCHMARK_ADMIN_EMAIL and BENCHMARK_ADMIN_PASSWORD" >&2
  echo "  (the dedicated Benchmark tenant's administrator; tools/kiosk/benchmark-seed.sh creates the tenant from them)." >&2
  exit 2
fi

out="$(mktemp -d)"
trap 'rm -rf "$out"' EXIT

run_dir="docs/benchmark/runs/$label"
mkdir -p "$run_dir"

# 30 and 60 the same night, in one report (owner decision 2026-12-07): ten users were not significant, and the
# population is mostly native. Both runs stage whatever they produced — a DEGRADED (1) or INVALID (3) run's
# artefacts are evidence too (set -e once deleted them, 2026-12-07), and compiling them is the caller's gate.
worst=0
staged=()
# Every stage's start and verdict is written to this file AS IT HAPPENS (ADR 0999, #2672): "how is the night going?"
# has an answer mid-run, and the file sits inside the artefact so it survives a job that dies.
export ALCIFRA_PROGRESS_FILE="$out/progress.log"
: > "$ALCIFRA_PROGRESS_FILE"
for users in 30 60; do
  scenario="steady$users"
  rc=0
  echo "== $scenario: starting at $(date -u +%FT%TZ)" | tee -a "$ALCIFRA_PROGRESS_FILE"
  # --bench-accounts: every simulated user signs in as its OWN account (owner decision 2026-12-10) — one shared
  # account put all clients in one refresh-token family whose rotation cascade failed the native users.
  # The credentials travel in the environment (load-test.sh → harness), never on argv.
  ALCIFRA_LOAD_EMAIL="$bench_email" ALCIFRA_LOAD_PASSWORD="$bench_password" \
    scripts/load-test.sh --scenario steady --users "$users" --bench-accounts --out "$out/$scenario" || rc=$?
  echo "== $scenario: rc=$rc at $(date -u +%FT%TZ)" | tee -a "$ALCIFRA_PROGRESS_FILE"
  # 0 PASS · 1 degraded · 2 usage · 3 invalid (the harness's own vocabulary). Anything ELSE is a crash (134 abort,
  # 139 signal, a transport kill): the scenario produced no evidence, so the night is INVALID — never a pass. The
  # 2026-12-11 night had both scenarios abort mid-start and was recorded as PASS, the exact "green, tests nothing" trap.
  case "$rc" in
    0) ;;
    3) worst=3 ;;
    1) [ "$worst" = 0 ] && worst=1 ;;
    *) worst=3 ;;
  esac

  mkdir -p "$run_dir/$scenario"
  # The harness names its files by the run's own stamp; the report wants stable names — a scenario is its directory.
  # Each copy is guarded: a scenario that died before writing (usage error, transport failure) must not abort the
  # night's other artefacts — the record is evidence, including of a run that produced none.
  md="$(ls "$out"/"$scenario"/steady"$users"-*.md 2>/dev/null | head -1 || true)"
  csv="$(ls "$out"/"$scenario"/steady"$users"-*.csv 2>/dev/null | head -1 || true)"
  json="$(ls "$out"/"$scenario"/steady"$users"-*.json 2>/dev/null | head -1 || true)"
  [ -n "$md" ] && cp "$md" "$run_dir/$scenario/verdict.md"
  [ -n "$csv" ] && cp "$csv" "$run_dir/$scenario/samples.csv"
  # Browser failure screenshots and JSON sidecars (#2916 T1) travel with the scenario's evidence.
  if [ -d "$out/$scenario/failures" ]; then
    rm -rf "$run_dir/$scenario/failures"
    cp -R "$out/$scenario/failures" "$run_dir/$scenario/failures"
  fi
  if [ -n "$json" ]; then
    cp "$json" "$run_dir/$scenario/summary.json"
    staged+=("$scenario")
  fi
done

# Only the scenarios that actually produced a summary are declared: run.json must never name a scenario the report
# would then try to read from a file that does not exist.
scenarios_json="$(printf '%s\n' "${staged[@]+"${staged[@]}"}" | python3 -c 'import json,sys; print(json.dumps([l.strip() for l in sys.stdin if l.strip()]))')"

# What the night was against: the installation names its build, and the date is the label.
server_version="$(curl -fsS https://demo.alcifra.dev/api | python3 -c 'import json,sys; print(json.load(sys.stdin).get("serverVersion",""))' 2>/dev/null || true)"
python3 - "$run_dir" "$label" "$server_version" "$scenarios_json" "$attempt" <<'PY'
import json, sys
from datetime import datetime, timezone
run_dir, label, version, scenarios, attempt = sys.argv[1:6]
json.dump(
    {"label": label, "target": "https://demo.alcifra.dev", "scenarios": json.loads(scenarios),
     "mix": {"browser": "one quarter", "desktop": "one quarter", "mobile": "one quarter", "webdav": "one quarter"},
     "serverVersion": version, "publishedAt": datetime.now(timezone.utc).isoformat(timespec="seconds"),
     "attempt": attempt,
     "note": "load only (owner decision 2026-12-06): no resource-exhaustion run; mixed clients (2026-12-07)"},
    open(f"{run_dir}/run.json", "w"), indent=2)
PY

echo "Staged $run_dir (steady30/, steady60/, run.json)."
echo "Compile the report with: scripts/compile-benchmark.sh --run $label"
exit "$worst"
