#!/usr/bin/env bash
# Benchmark the on-demand k3s + Helm cell on the NUC (docs/deploy/bench-vm.md).
#
# One window: pause the runner pool and start VM 230, deploy the chart at a released version, reset to clean
# seed data, seed the dedicated Benchmark tenant, run the steady30/steady60 scenarios against
# https://bench.hebel.dev, keep the logs, and stop the VM / resume the pool again (always, via the EXIT trap).
#
# Records land under loadtest-results/cell-<label>/ — NOT under docs/benchmark/runs/: the published trend stays
# on the kiosk (docs/benchmark/next-night.md); this cell is the isolated environment for capacity work
# (docs/benchmark/capacity.md) and for exercising the Helm chart.
#
# The Mac running this must reach https://bench.hebel.dev with a trusted certificate (owner DNS + firewall; see
# docs/deploy/bench-vm.md). The management path (start/deploy/logs/stop) goes through `ssh -J pve`, so it works
# before that.
#
# Usage:
#   scripts/benchmark-cell.sh [--label <name>] [--version <x.y.z>] [--users "30 60"] [--keep-running]
#
# Exit: worst scenario status (0 PASS · 1 degraded · 2 usage/infrastructure · 3 INVALID).
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$repo_root"

target="https://bench.hebel.dev"
label="$(date -u +%Y-%m-%d-%H%M)"
version=""
users="30 60"
keep="0"
while [ $# -gt 0 ]; do
  case "$1" in
    --label) label="${2:?--label needs a name}"; shift 2 ;;
    --version) version="${2:?--version needs a release version}"; shift 2 ;;
    --users) users="${2:?--users needs a list like \"30 60\"}"; shift 2 ;;
    --keep-running) keep="1"; shift ;;
    *) echo "benchmark-cell: unknown argument $1" >&2; exit 2 ;;
  esac
done

out="loadtest-results/cell-$label"
mkdir -p "$out"
progress="$out/progress.log"
: > "$progress"
say() { echo "$(date -u +%FT%TZ) $*" | tee -a "$progress"; }

if [ -z "$version" ]; then
  version="$(gh release view --repo HebelConsulting/Alcifra --json tagName --jq .tagName 2>/dev/null | sed 's/^v//')"
  [ -n "$version" ] || { say "FAILED: --version not given and the latest public release could not be read"; exit 2; }
fi

# The generator runs ON THIS MACHINE and the cell takes 45 minutes unattended, so an idle Mac sleeps in the
# middle of a scenario. On the first cell run (2026-12-31) macOS slept 208 s during steady60's warm-up and 24 s
# inside its steady window (pmset: "Entering Sleep state due to 'Maintenance Sleep'"); on wake every native
# client's first requests failed with "An error occurred while sending the request" (52 warm-up failures) and
# a 23 s hole sat in the steady samples. Hold an idle-sleep assertion for the script's lifetime (#3140).
caffeinate_pid=""
if command -v caffeinate >/dev/null 2>&1; then
  caffeinate -dimsu -w "$$" &
  caffeinate_pid=$!
fi

seed_dir=""
cleanup() {
  local rc=$?
  if [ -n "$caffeinate_pid" ]; then kill "$caffeinate_pid" 2>/dev/null || true; fi
  if [ -n "$seed_dir" ]; then rm -rf "$seed_dir"; fi
  if [ "$keep" = 1 ]; then
    say "leaving the cell running (--keep-running): tools/nuc-bench/bench-vm.sh stop stops it and resumes the pool"
  else
    say "stopping the cell and resuming the runner pool"
    "$repo_root/tools/nuc-bench/bench-vm.sh" stop >> "$progress" 2>&1 || say "WARNING: stopping the cell failed; run tools/nuc-bench/bench-vm.sh stop by hand"
  fi
  exit "$rc"
}
trap cleanup EXIT

ssh_cell() {
  ssh -o BatchMode=yes -o ConnectTimeout=10 -o StrictHostKeyChecking=no -o UserKnownHostsFile=/dev/null \
      -o LogLevel=ERROR -J "${BENCH_PVE_HOST:-pve}" -i "${BENCH_SSH_KEY:-$HOME/.ssh/id_ed25519}" \
      "${BENCH_SSH_USER:-rocky}@${BENCH_IP4:-10.0.10.61}" "$@"
}

say "== cell $label: version $version, users [$users], target $target"
say "stage start: pause runner pool, start VM 230"
"$repo_root/tools/nuc-bench/bench-vm.sh" start >> "$progress" 2>&1 || { say "FAILED during start"; exit 2; }
say "stage done: start (VM up)"

# A just-booted VM restarts the previous release's containers before the upgrade runs: wait for its running pods
# to be Ready (the old OpenBao re-provisions, API pods recover) so the helm upgrade does not run db-init over a pod
# still mid-provisioning — the #3140 race. A fresh cluster has no pods yet; a cell already running returns at once.
say "stage start: wait for the cell stack to settle after boot"
ssh_cell 'set -e
  pods=$(kubectl -n alcifra get pods --field-selector=status.phase=Running -o name 2>/dev/null || true)
  if [ -n "$pods" ]; then
    kubectl -n alcifra wait --for=condition=Ready $pods --timeout=300s >/dev/null 2>&1 \
      || echo "WARNING: not every running pod became Ready within 300s; continuing with the deploy"
  fi' >> "$progress" 2>&1 || true
say "stage done: settle"

say "stage start: deploy chart $version"
"$repo_root/tools/nuc-bench/bench-vm.sh" deploy "$version" >> "$progress" 2>&1 || { say "FAILED during deploy"; exit 2; }
say "stage done: deploy"

# The cell must answer with a trusted certificate from this machine: the chrome/desktop/mobile clients of the
# harness rely on it.
say "stage start: wait for $target/health/ready"
ready="0"
for _ in $(seq 1 120); do
  if curl -fsS -m 5 "$target/health/ready" >/dev/null 2>&1; then ready="1"; break; fi
  sleep 5
done
if [ "$ready" != 1 ]; then
  say "FAILED: $target/health/ready did not answer 200 with a trusted certificate in 10 minutes"
  say "  (owner inputs: bench.hebel.dev + s3.bench.hebel.dev -> 2a02:169:3c28:a::3d, ports 80/443 open — docs/deploy/bench-vm.md)"
  say "  (inside the VM: kubectl -n alcifra get certificate,pods)"
  exit 2
fi
say "stage done: ready"

say "stage start: reset to clean seed data"
ssh_cell 'set -e
  kubectl -n alcifra delete job reset-cell --ignore-not-found >/dev/null
  kubectl -n alcifra create job --from=cronjob/alcifra-reset reset-cell >/dev/null
  kubectl -n alcifra wait --for=condition=complete job/reset-cell --timeout=300s >/dev/null
  kubectl -n alcifra rollout status deployment/alcifra --timeout=300s >/dev/null' >> "$progress" 2>&1 \
  || { say "FAILED: reset job did not complete"; exit 2; }
for _ in $(seq 1 60); do
  if curl -fsS -m 5 "$target/health/ready" >/dev/null 2>&1; then break; fi
  sleep 5
done
say "stage done: reset"

# kubelet rotates a container's log at 10 MiB and `kubectl logs --since` reads only the current file. A
# Debug-level (Development) run of 45 minutes fills that, so collecting at the end left only the last minute
# (first cell run, 2026-12-31). Follow the API pods into files on the VM from before the seed and the scenarios
# until collection; they cover the whole run regardless of rotation.
say "stage start: stream API pod logs"
ssh_cell 'set -e
  rm -rf "$HOME/cell-logs"; mkdir -p "$HOME/cell-logs"; : > "$HOME/cell-logs/pids"
  for p in $(kubectl -n alcifra get pods -l app.kubernetes.io/component=api -o name | sed "s|^pod/||"); do
    nohup kubectl -n alcifra logs -f --timestamps "$p" > "$HOME/cell-logs/$p.log" 2>&1 &
    echo $! >> "$HOME/cell-logs/pids"
  done
  echo "streaming $(wc -l < "$HOME/cell-logs/pids") API pod(s)"' >> "$progress" 2>&1 \
  || { say "FAILED: could not start streaming the API pod logs"; exit 2; }
streamed="$(ssh_cell 'wc -l < "$HOME/cell-logs/pids"' 2>/dev/null | tr -d '[:space:]')"
if [ -z "$streamed" ] || [ "$streamed" -eq 0 ]; then
  say "FAILED: no API pod was found to stream logs from"
  exit 2
fi
say "stage done: stream API pod logs ($streamed pod(s))"

# The Benchmark tenant (ADR 1202) uses the kiosk's seed script unchanged; its inputs come from the chart:
# the platform administrator's bootstrap secret is the in-cluster OpenBao default (Development cell).
say "stage start: seed Benchmark tenant"
seed_dir="$(mktemp -d)"
cp tools/kiosk/benchmark-seed.sh tools/kiosk/alcifra-session.sh tools/kiosk/approve-device-login.py "$seed_dir/"
cp -R tools/kiosk/benchmark "$seed_dir/"
bench_email="bench-admin@bench.hebel.dev"
bench_password="BenchDemo2026!"
umask 077
cat > "$seed_dir/.env" <<EOF
PLATFORM_ADMIN_SECRET=dev-bootstrap-secret
BENCHMARK_ADMIN_EMAIL=$bench_email
BENCHMARK_ADMIN_PASSWORD=$bench_password
EOF
umask 022
ALCIFRA_SEED_HOST="$target" bash "$seed_dir/benchmark-seed.sh" >> "$progress" 2>&1 \
  || { say "FAILED: seeding the Benchmark tenant"; exit 2; }
say "stage done: seed"

worst=0
staged=()
for u in $users; do
  scenario="steady$u"
  say "stage start: $scenario"
  rc=0
  ALCIFRA_LOAD_EMAIL="$bench_email" ALCIFRA_LOAD_PASSWORD="$bench_password" \
    scripts/load-test.sh --scenario steady --users "$u" --bench-accounts \
      --target "$target" --i-know-what-im-doing \
      --out "$out/$scenario" >> "$progress" 2>&1 || rc=$?
  say "stage done: $scenario rc=$rc"
  # Keep the harness's stamp-named files under stable names too.
  if [ -d "$out/$scenario" ]; then
    md="$(ls "$out/$scenario"/steady"$u"-*.md 2>/dev/null | head -1 || true)"
    json="$(ls "$out/$scenario"/steady"$u"-*.json 2>/dev/null | head -1 || true)"
    [ -n "$md" ] && cp "$md" "$out/$scenario/verdict.md"
    [ -n "$json" ] && { cp "$json" "$out/$scenario/summary.json"; staged+=("$scenario"); }
  fi
  case "$rc" in
    0) ;;
    1) [ "$worst" = 0 ] && worst=1 ;;
    *) worst=3 ;;
  esac
done

say "stage start: collect logs"
mkdir -p "$out/logs"
ssh_cell 'kubectl -n alcifra get pods -o wide; echo; kubectl -n alcifra get certificate; echo; free -m; uptime' \
  > "$out/logs/cluster.txt" 2>&1 || true
ssh_cell 'for pid in $(cat "$HOME/cell-logs/pids" 2>/dev/null); do kill "$pid" 2>/dev/null || true; done; sleep 1; true' \
  >/dev/null 2>&1 || true
ssh_cell 'tar -C "$HOME/cell-logs" -cf - --exclude=pids .' 2>/dev/null | tar -C "$out/logs" -xf - 2>/dev/null || true
for pod in $(ssh_cell 'kubectl -n alcifra get pods -o name 2>/dev/null' | sed 's|^pod/||'); do
  # The API pods were streamed whole; do not replace their files with the rotated tail.
  if [ -s "$out/logs/$pod.log" ]; then continue; fi
  ssh_cell "kubectl -n alcifra logs $pod --timestamps --since=2h" > "$out/logs/$pod.log" 2>&1 || true
done
say "stage done: logs ($(ls "$out/logs" | wc -l | tr -d ' ') files)"

scenarios_json="$(printf '%s\n' "${staged[@]}" | python3 -c 'import json,sys; print(json.dumps([l.strip() for l in sys.stdin if l.strip()]))')"
python3 - "$out" "$label" "$target" "$version" "$scenarios_json" <<'PY'
import json, sys
from datetime import datetime, timezone
out, label, target, version, scenarios = sys.argv[1:6]
json.dump({"label": label, "target": target, "cell": "nuc-k3s-helm", "serverVersion": version,
           "scenarios": json.loads(scenarios),
           "mix": {"browser": "one third", "desktop": "one third", "mobile": "one third"},
           "publishedAt": datetime.now(timezone.utc).isoformat(timespec="seconds"),
           "note": "on-demand k3s + Helm cell (docs/deploy/bench-vm.md); recorded separately from the kiosk nightly trend",
           "installation": {
               "hardware": "12 vCPU \u00b7 48 GiB RAM \u00b7 80 GiB disk (Proxmox VM on the NUC)",
               "runtime": "Rocky Linux 10.3 \u00b7 k3s v1.35.7+k3s1 \u00b7 Helm chart; the Alcifra image with two application instances",
               "services": "PostgreSQL, OpenSearch, S3-compatible object storage, Gotenberg, Tika, OCR, Valkey, OpenBao",
           }},
          open(f"{out}/run.json", "w"), indent=2)
PY

say "== cell $label done: worst rc=$worst; records in $out"
exit "$worst"
