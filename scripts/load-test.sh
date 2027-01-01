#!/usr/bin/env bash
# Load-test a running Alcifra deployment (#705, ADR 0700) — never a PR gate.
#
# WHY NEVER A GATE. A load test in a PR gate is cost with no verdict value: it cannot fail a change honestly (the
# runner is not the deployment) and it cannot pass one meaningfully. It is a question somebody asks on purpose,
# about a specific machine, at a time when loading it is acceptable. A SCHEDULED caller exists — the nightly
# benchmark on the owner's Mac measures the published 30/60 populations (ADR 1141, scripts/benchmark-kiosk.sh) —
# but it records a measurement, it does not gate a change.
#
# POST-RESET WINDOW DISCIPLINE. Run against the kiosk after the 22:45 UTC reset, in a quiet attempt window
# (23:15–23:45, 03:40–04:15 or 06:00–06:30 UTC; ADR 1284): degradation then reaches few visitors, the run starts
# on clean seed data, and everything it creates — uploads, sessions — is erased by the next nightly reset
# (`reset.sh`, `down -v`), so the cleanup is free and already guaranteed. Running at noon means loading a public
# demo in front of whoever happens to be looking at it.
#
# THE TARGET GUARD. This script refuses any target but the kiosk unless --i-know-what-im-doing is passed. A
# mistyped host must not load-test somebody else's server: a wrong URL here is not a failed command, it is
# traffic somebody else has to explain.
#
# Usage:
#   scripts/load-test.sh --scenario steady --users 40            # against the kiosk, quarters across client kinds
#   scripts/load-test.sh --scenario steady --users 4 --mix 1,1,1,1 --local   # self-host one and prove the harness
#   scripts/load-test.sh --scenario steady --target https://…    # needs --i-know-what-im-doing
#   scripts/load-test.sh --scenario upload --users 6 --mix 0,1,2,3 --local  # upload-only calibration (#2916 T4)
#
# Credentials: ALCIFRA_LOAD_EMAIL and ALCIFRA_LOAD_PASSWORD in the environment select the account (the nightly runs
# the dedicated Benchmark tenant, ADR 1202); without them a kiosk run falls back to the README's demo login.
#
# Exit: 0 PASS · 1 FAIL (the target degraded) · 2 usage · 3 INVALID (the generator saturated; nothing learned)

set -euo pipefail

KIOSK_URL="https://demo.alcifra.dev"
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
README="$ROOT/publish/README.public.md"

SCENARIO="steady"
TARGET="$KIOSK_URL"
LOCAL=0
OVERRIDE=0
AGGRESSIVE=0
BENCH=0
USERS=10
EXTRA=()

while [ $# -gt 0 ]; do
  case "$1" in
    --scenario) SCENARIO="$2"; shift 2 ;;
    --target) TARGET="$2"; shift 2 ;;
    --local) LOCAL=1; shift ;;
    --i-know-what-im-doing) OVERRIDE=1; shift ;;
    --users) USERS="$2"; EXTRA+=("$1" "$2"); shift 2 ;;
    --mix|--minutes|--out|--think-ms|--think-max-ms|--ramp-seconds) EXTRA+=("$1" "$2"); shift 2 ;;
    # DEDICATED BENCH ACCOUNTS (owner decision 2026-12-10): every simulated user signs in as its own account —
    # one shared account puts all clients in one refresh-token family and a rotated-token reuse revokes it for
    # everyone, which is what the 2026-12-10 night measured as "session ended and could not be renewed".
    # The harness ensures bench00..bench<users+2>@<admin's domain> exist and grant them the repository's rights.
    --bench-accounts) BENCH=1; shift ;;
    # Deliberately drive the target to saturation. Announced here as well as in the report, because against the
    # KIOSK this is a decision to make a public demo slow on purpose, not a tuning detail.
    --aggressive) EXTRA+=("$1"); AGGRESSIVE=1; shift ;;
    *) echo "Unknown argument: $1" >&2; exit 2 ;;
  esac
done

if [ "$LOCAL" = 1 ] && [ "$BENCH" = 1 ]; then
  echo "REFUSED: --bench-accounts measures a remote target's account pool; a self-hosted run keeps its seed's admin." >&2
  exit 2
fi

if [ "$LOCAL" = 1 ]; then
  # No target at all: the harness self-hosts an instance. This is the calibration path — prove the workload and
  # the report here, where a mistake costs nothing, before ever pointing it at a live deployment.
  echo "Local calibration run (self-hosted instance, not the kiosk)."
  exec dotnet run --project "$ROOT/tests/Alcifra.LoadTest" -c Release -- \
    --scenario "$SCENARIO" ${EXTRA+"${EXTRA[@]}"}
fi

if [ "$TARGET" != "$KIOSK_URL" ] && [ "$OVERRIDE" != 1 ]; then
  echo "REFUSED: '$TARGET' is not the kiosk ($KIOSK_URL)." >&2
  echo "Loading a host you did not mean to load is traffic somebody else has to explain. If you do mean it," >&2
  echo "pass --i-know-what-im-doing." >&2
  exit 2
fi

# The credentials: ALCIFRA_LOAD_EMAIL / ALCIFRA_LOAD_PASSWORD from the environment (the nightly's dedicated
# Benchmark tenant, ADR 1202 — benchmark-kiosk.sh reads them from the kiosk's .env over SSH) take precedence; a
# manual run without them falls back to the PUBLISHED README's demo login, exactly as verify-kiosk-logins.sh takes
# it. Either way the values travel only in the environment — never on argv, never printed.
ENV_EMAIL="${ALCIFRA_LOAD_EMAIL:-}"
ENV_PASSWORD="${ALCIFRA_LOAD_PASSWORD:-}"
if [ -n "$ENV_EMAIL" ] || [ -n "$ENV_PASSWORD" ]; then
  if [ -z "$ENV_EMAIL" ] || [ -z "$ENV_PASSWORD" ]; then
    echo "FAIL: set both ALCIFRA_LOAD_EMAIL and ALCIFRA_LOAD_PASSWORD, or neither." >&2
    exit 2
  fi
  EMAIL="$ENV_EMAIL"
  PASSWORD="$ENV_PASSWORD"
else
  if [ ! -f "$README" ]; then
    echo "FAIL: $README not found — this reads the target's advertised credentials from it." >&2
    exit 2
  fi

  CREDS=$(awk '
    /\|/ {
      line = $0
      email = ""; password = ""
      while (match(line, /`[^`]+`/)) {
        tok = substr(line, RSTART + 1, RLENGTH - 2)
        line = substr(line, RSTART + RLENGTH)
        if (tok ~ /^[^ @]+@[^ @]+\.[^ @]+$/) { email = tok }
        else if (tok !~ /^https?:/ && tok !~ / /) { password = tok }
      }
      if (email != "" && password != "") { print email " " password }
    }
  ' "$README" | head -1)

  if [ -z "$CREDS" ]; then
    echo "FAIL: no advertised credentials parsed from the README — has the live-demo table changed shape?" >&2
    exit 2
  fi

  EMAIL=${CREDS%% *}
  PASSWORD=${CREDS#* }
fi

NOW_UTC=$((10#$(date -u +%H%M)))
quiet=0
if { [ "$NOW_UTC" -ge 2315 ] && [ "$NOW_UTC" -le 2345 ]; } \
  || { [ "$NOW_UTC" -ge 340 ] && [ "$NOW_UTC" -le 415 ]; } \
  || { [ "$NOW_UTC" -ge 600 ] && [ "$NOW_UTC" -le 630 ]; }; then
  quiet=1
fi
if [ "$quiet" -eq 0 ]; then
  # A warning, not a refusal: the discipline is a judgement about who is watching, and only the person running
  # it knows. Silence here would let the habit erode without anyone deciding to erode it.
  echo "NOTE: it is $(date -u +%H:%M) UTC — outside the quiet windows (23:15-23:45, 03:40-04:15, 06:00-06:30) this run is meant for." >&2
  echo "      Visitors will feel this, and the seed may carry yesterday's data." >&2
fi

if [ "$AGGRESSIVE" = 1 ]; then
  echo "AGGRESSIVE pacing: this drives $TARGET to saturation ON PURPOSE. Visitors will see it struggle." >&2
  echo "      Use it to reproduce a failure or to prove a fix changed the failure mode — not to measure" >&2
  echo "      what users experience, which is what the default pacing is for." >&2
fi

if [ "$BENCH" = 1 ]; then
  # The pool's shape is the harness's: baseline kinds take indices 0-3, steady users take 4..users+3 — so
  # users+4 accounts cover the run. The domain is the admin's, exactly as load-test.sh reads the admin itself.
  BENCH_TEMPLATE="bench{n}@${EMAIL#*@}"
  BENCH_COUNT=$((USERS + 4))
  EXTRA+=(--email-template "$BENCH_TEMPLATE" --bench-accounts "$BENCH_COUNT")
  echo "Dedicated bench accounts: ${BENCH_TEMPLATE//\{n\}/NN} — $BENCH_COUNT ensured by the harness as $EMAIL."
fi

echo "Load-testing $TARGET as $EMAIL — scenario $SCENARIO"

# BUILD FIRST, AS ITS OWN REPORTED STAGE (#2672). `dotnet run` performing its implicit restore/build was where the
# 2026-12-08 night sat SILENT for two and a half hours — one line, then nothing, and only the outer timeout ended it.
# A stage that can take minutes says that it is taking them, and the run itself then starts with --no-build.
echo "Building the harness…"
DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 dotnet build "$ROOT/tests/Alcifra.LoadTest" -c Release --nologo -v q
echo "Harness built — starting the run."

# RUN THE BUILT ASSEMBLY, not `dotnet run` (#2672). `dotnet run --no-build` still evaluates the project through
# MSBuild, and on the 2026-12-09 night that step produced NO output for 109 minutes — the harness's own first line
# never arrived — until the job's timeout killed it. `dotnet exec` on the built DLL removes MSBuild from the
# runtime path entirely.
harness_dll="$(ls "$ROOT"/tests/Alcifra.LoadTest/bin/Release/*/Alcifra.LoadTest.dll 2>/dev/null | head -1 || true)"
if [ -z "$harness_dll" ]; then
  echo "FAIL: the harness build produced no Alcifra.LoadTest.dll — nothing to run." >&2
  exit 2
fi

# The credentials go to the harness in the ENVIRONMENT, never on argv: a password on a command line ends up in a
# process list and a log (ADR 0886). The harness reads ALCIFRA_LOAD_EMAIL / ALCIFRA_LOAD_PASSWORD.
export ALCIFRA_LOAD_EMAIL="$EMAIL" ALCIFRA_LOAD_PASSWORD="$PASSWORD"
run_harness() {
  dotnet exec "$harness_dll" -- \
    --scenario "$SCENARIO" --target "$TARGET" ${EXTRA+"${EXTRA[@]}"}
}

# Progress goes to a FILE as each line arrives (ADR 0999), when the caller names one — the nightly's stage runner
# keeps one inside the run's own directory, which travels as the artefact even when the job dies. Around it sits a
# FIRST-LINE WATCHDOG (#2672): a harness that produces nothing within a minute is stuck BEFORE the run, and saying
# so with the runner's own state beats sitting silent until the job timeout. The harness's later silences are
# covered by its own heartbeat.
if [ -n "${ALCIFRA_PROGRESS_FILE:-}" ]; then
  set +e
  before=$(wc -c < "$ALCIFRA_PROGRESS_FILE" | tr -d ' ')
  run_harness > >(tee -a "$ALCIFRA_PROGRESS_FILE") 2>&1 &
  harness=$!
  deadline=$((SECONDS + 60))
  while [ "$SECONDS" -lt "$deadline" ] \
    && kill -0 "$harness" 2>/dev/null \
    && [ "$(wc -c < "$ALCIFRA_PROGRESS_FILE" | tr -d ' ')" -le "$before" ]; do
    sleep 2
  done
  if kill -0 "$harness" 2>/dev/null && [ "$(wc -c < "$ALCIFRA_PROGRESS_FILE" | tr -d ' ')" -le "$before" ]; then
    echo "FAIL: the harness produced no output for 60 s — it is stuck before the run started (#2672)." >&2
    echo "--- runner state at the stall ---" >&2
    DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 dotnet --info 2>&1 | head -12 >&2 || true
    ps -Ao pid,etime,comm | grep -iE "alcifra|dotnet" | head -10 >&2 || true
    kill -TERM "$harness" 2>/dev/null || true
    wait "$harness" 2>/dev/null || true
    exit 3
  fi
  wait "$harness"
  exit $?
fi

run_harness
