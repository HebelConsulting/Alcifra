#!/usr/bin/env bash
# Benchmark the on-demand k3s + Helm cell on the NUC (docs/deploy/bench-vm.md).
#
# One window: pause the runner pool and start VM 230, deploy the chart at a released version, reset to clean
# seed data, seed the dedicated Benchmark tenant, run the GATING steady40/steady80 scenarios against
# https://bench.hebel.dev — then, only if both passed, a best-effort steady120 probe whose verdict never gates the
# night (ADR 1291) — keep the logs, and stop the VM / resume the pool again (always, via the EXIT trap).
#
# Records land under loadtest-results/cell-<label>/; the nightly workflow (.github/workflows/benchmark-cell-nightly.yml,
# ADR 1289) stages run.json and the scenario verdicts into docs/benchmark/runs/<label>/ and commits them. The
# kiosk nightly is manual dispatch only since ADR 1289; this cell is the nightly benchmark and the isolated
# environment for capacity work (docs/benchmark/capacity.md) and for exercising the Helm chart.
#
# The Mac running this must reach https://bench.hebel.dev with a trusted certificate (owner DNS + firewall; see
# docs/deploy/bench-vm.md). The management path (start/deploy/logs/stop) goes through `ssh -J pve`, so it works
# before that.
#
# Usage:
#   scripts/benchmark-cell.sh [--label <name>] [--version <x.y.z>] [--users "40 80"]
#                             [--probe-users "120"] [--no-probe] [--keep-running]
#
# Logs: the API pod logs are streamed on the VM; a CPU sampler writes `/proc/stat` and `crictl stats` every ~10 s
# under logs/cpu-samples.log, summarised into logs/cpu-summary.txt/.json (node CPU % and per-container CPU %).
#
# Exit: worst GATING scenario status (0 PASS · 1 degraded · 2 usage/infrastructure · 3 INVALID). The best-effort
# probe's own exit status is recorded in its verdict but never changes this status; it is skipped when a gating
# scenario failed or came out INVALID.
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$repo_root"

target="https://bench.hebel.dev"
label="$(date -u +%Y-%m-%d-%H%M)"
version=""
users="40 80"
probe_users="120"
probe_timeout_seconds=$((30 * 60))
keep="0"
while [ $# -gt 0 ]; do
  case "$1" in
    --label) label="${2:?--label needs a name}"; shift 2 ;;
    --version) version="${2:?--version needs a release version}"; shift 2 ;;
    --users) users="${2:?--users needs a list like \"40 80\"}"; shift 2 ;;
    --probe-users)
      [ $# -ge 2 ] || { echo "benchmark-cell: --probe-users needs a list like \"120\" (or empty to skip)" >&2; exit 2; }
      probe_users="$2"; shift 2 ;;
    --no-probe) probe_users=""; shift ;;
    --keep-running) keep="1"; shift ;;
    *) echo "benchmark-cell: unknown argument $1" >&2; exit 2 ;;
  esac
done
case "$probe_users" in none|off|-) probe_users="" ;; esac

out="loadtest-results/cell-$label"
mkdir -p "$out"
progress="$out/progress.log"
: > "$progress"
say() { echo "$(date -u +%FT%TZ) $*" | tee -a "$progress"; }

if [ -z "$version" ]; then
  tag="$(gh release view --repo HebelConsulting/Alcifra --json tagName --jq .tagName 2>/dev/null || true)"
  if [ -z "$tag" ]; then
    tag="$(curl -fsSL -m 20 https://api.github.com/repos/HebelConsulting/Alcifra/releases/latest 2>/dev/null \
      | python3 -c 'import json,sys; print(json.load(sys.stdin).get("tag_name", ""))' 2>/dev/null || true)"
  fi
  version="${tag#v}"
  [ -n "$version" ] || { say "FAILED: --version not given and the latest public release could not be read"; exit 2; }
fi

# The generator runs ON THIS MACHINE and the cell takes over an hour unattended, so an idle Mac sleeps in the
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
trap 'exit 143' TERM
trap 'exit 130' INT

ssh_cell() {
  ssh -o BatchMode=yes -o ConnectTimeout=10 -o StrictHostKeyChecking=no -o UserKnownHostsFile=/dev/null \
      -o LogLevel=ERROR -J "${BENCH_PVE_HOST:-pve}" -i "${BENCH_SSH_KEY:-$HOME/.ssh/id_ed25519}" \
      "${BENCH_SSH_USER:-rocky}@${BENCH_IP4:-10.0.10.61}" "$@"
}

say "== cell $label: version $version, users [$users], best-effort probe [${probe_users:-none}], target $target"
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
# Debug-level (Development) run of over an hour fills that, so collecting at the end left only the last minute
# (first cell run, 2026-12-31). Follow the API pods into files on the VM from before the seed and the scenarios
# until collection; they cover the whole run regardless of rotation.
say "stage start: stream API pod logs"
ssh_cell 'set -e
  rm -rf "$HOME/cell-logs"; mkdir -p "$HOME/cell-logs"; : > "$HOME/cell-logs/pids"
  for p in $(kubectl -n alcifra get pods -l app.kubernetes.io/component=api -o name | sed "s|^pod/||"); do
    nohup kubectl -n alcifra logs -f --timestamps "$p" > "$HOME/cell-logs/$p.log" 2>&1 &
    echo $! >> "$HOME/cell-logs/pids"
  done
  (
    while :; do
      printf "=== %s\n" "$(date -u +%FT%TZ)"
      head -1 /proc/stat
      sudo -n /usr/local/bin/k3s crictl stats 2>/dev/null | sed -E "s/\x1b\[[0-9;]*[A-Za-z]//g" | tail -n +2
      sleep 10
    done
  ) > "$HOME/cell-logs/cpu-samples.log" 2>&1 &
  echo $! > "$HOME/cell-logs/cpu.pid"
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

# The best-effort probe gets a hard time budget: macOS has no coreutils `timeout`. The watchdog kills the whole
# process tree (load-test.sh and the harness it runs), and answers 124 when it fired.
stop_tree() {
  local parent="$1" signal="$2" child
  for child in $(pgrep -P "$parent" 2>/dev/null || true); do
    stop_tree "$child" "$signal"
  done
  kill "-$signal" "$parent" 2>/dev/null || true
}

run_with_timeout() {
  local seconds="$1"; shift
  local marker_dir; marker_dir="$(mktemp -d)"
  "$@" &
  local pid=$!
  (
    sleep "$seconds" &
    local sleeper=$!
    wait "$sleeper" 2>/dev/null || exit 0
    : > "$marker_dir/fired"
    stop_tree "$pid" TERM
    sleep 5
    stop_tree "$pid" KILL
  ) &
  local watchdog=$!
  local rc=0
  wait "$pid" || rc=$?
  local child
  for child in $(pgrep -P "$watchdog" 2>/dev/null || true); do kill "$child" 2>/dev/null || true; done
  kill "$watchdog" 2>/dev/null || true
  wait "$watchdog" 2>/dev/null || true
  if [ -e "$marker_dir/fired" ]; then rc=124; fi
  rm -rf "$marker_dir"
  return "$rc"
}

# Marks a probe scenario's verdict as best-effort (and writes one when the probe ran out of time before producing
# its own): the night's verdict never rests on it (ADR 1291).
mark_best_effort_verdict() {
  local scenario="$1" rc="$2"
  python3 - "$out/$scenario/verdict.md" "$scenario" "$rc" <<'PY'
import os, sys
path, scenario, rc = sys.argv[1], sys.argv[2], sys.argv[3]
label = {"0": "PASS", "1": "FAIL", "3": "INVALID", "124": "TIMEOUT"}.get(rc, f"EXIT {rc}")
lines = open(path, encoding="utf-8").read().splitlines() if os.path.exists(path) else []
if lines and lines[0].startswith("# Load test"):
    lines[0] = lines[0].rstrip() + " (best-effort, not a gate)"
else:
    lines = [f"# Load test — {scenario} — {label} (best-effort, not a gate)", ""] + lines
lines += ["", f"Best-effort probe (exit status {rc}): its verdict never affects the night's gating verdict (steady40/steady80)."]
os.makedirs(os.path.dirname(path), exist_ok=True)
open(path, "w", encoding="utf-8").write("\n".join(lines) + "\n")
PY
}

# The GATING scenarios (ADR 1291): their worst status is the night's verdict.
worst=0
staged=()
best_effort=()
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

# The BEST-EFFORT probe runs only after every gating scenario passed (a night already failed saves the time); its
# status is recorded and never changes `worst` (ADR 1291).
if [ -n "$probe_users" ] && [ "$worst" = 0 ]; then
  for u in $probe_users; do
    scenario="steady$u"
    say "stage start: $scenario (best-effort probe, never gating)"
    rc=0
    run_with_timeout "$probe_timeout_seconds" \
      env ALCIFRA_LOAD_EMAIL="$bench_email" ALCIFRA_LOAD_PASSWORD="$bench_password" \
      scripts/load-test.sh --scenario steady --users "$u" --bench-accounts \
        --target "$target" --i-know-what-im-doing \
        --out "$out/$scenario" >> "$progress" 2>&1 || rc=$?
    say "stage done: $scenario rc=$rc (best-effort, not gating)"
    if [ -d "$out/$scenario" ]; then
      md="$(ls "$out/$scenario"/steady"$u"-*.md 2>/dev/null | head -1 || true)"
      json="$(ls "$out/$scenario"/steady"$u"-*.json 2>/dev/null | head -1 || true)"
      [ -n "$md" ] && cp "$md" "$out/$scenario/verdict.md"
      [ -n "$json" ] && cp "$json" "$out/$scenario/summary.json"
    fi
    mark_best_effort_verdict "$scenario" "$rc"
    staged+=("$scenario")
    best_effort+=("$scenario")
  done
elif [ -n "$probe_users" ]; then
  say "skipping best-effort probe (a gating scenario failed; worst rc=$worst)"
fi

say "stage start: collect logs"
mkdir -p "$out/logs"
ssh_cell 'kubectl -n alcifra get pods -o wide; echo; kubectl -n alcifra get certificate; echo; free -m; uptime' \
  > "$out/logs/cluster.txt" 2>&1 || true
ssh_cell 'for pid in $(cat "$HOME/cell-logs/pids" 2>/dev/null) $(cat "$HOME/cell-logs/cpu.pid" 2>/dev/null); do kill "$pid" 2>/dev/null || true; done; sleep 1; true' \
  >/dev/null 2>&1 || true
ssh_cell 'tar -C "$HOME/cell-logs" -cf - --exclude=pids --exclude=cpu.pid .' 2>/dev/null | tar -C "$out/logs" -xf - 2>/dev/null || true
for pod in $(ssh_cell 'kubectl -n alcifra get pods -o name 2>/dev/null' | sed 's|^pod/||'); do
  # The API pods were streamed whole; do not replace their files with the rotated tail.
  if [ -s "$out/logs/$pod.log" ]; then continue; fi
  ssh_cell "kubectl -n alcifra logs $pod --timestamps --since=2h" > "$out/logs/$pod.log" 2>&1 || true
done
python3 - "$out" <<'PY' || true
import datetime, glob, json, os, sys
out = sys.argv[1]
path = f"{out}/logs/cpu-samples.log"
if not os.path.exists(path):
    raise SystemExit(0)
samples, cur = [], None
for raw in open(path, encoding="utf-8", errors="replace"):
    line = raw.strip()
    if line.startswith("==="):
        cur = {"t": datetime.datetime.fromisoformat(line.split(None, 1)[1].replace("Z", "+00:00")),
               "total": None, "idle": None, "containers": {}}
        samples.append(cur)
    elif cur is not None and line.startswith("cpu "):
        try:
            vals = [int(x) for x in line.split()[1:]]
        except ValueError:
            continue
        vals += [0] * (8 - len(vals))
        cur["total"] = sum(vals[:8])
        cur["idle"] = vals[3] + vals[4]
    elif cur is not None and line and not line.startswith(("CONTAINER", "time=")):
        parts = line.split()
        if len(parts) >= 3:
            try:
                pct = float(parts[2].rstrip("%"))
            except ValueError:
                continue
            cur["containers"][parts[1]] = cur["containers"].get(parts[1], 0.0) + pct
for i, s in enumerate(samples):
    prev = samples[i - 1] if i else None
    s["node_pct"] = (None if prev is None or prev["total"] is None or s["total"] is None or s["total"] <= prev["total"]
                     else (s["total"] - prev["total"] - (s["idle"] - prev["idle"])) / (s["total"] - prev["total"]) * 100.0)

def stat(values):
    return {"n": len(values), "avg": round(sum(values) / len(values), 2), "max": round(max(values), 2)} if values else None

def summarize(rows):
    node = [r["node_pct"] for r in rows if r.get("node_pct") is not None]
    names = sorted({k for r in rows for k in r["containers"]})
    return {"nodeCpuPercent": stat(node),
            "containersCpuPercent": {n: stat([r["containers"].get(n) for r in rows if n in r["containers"]]) for n in names}}

summary = {"sampleCount": len(samples), "wholeRun": summarize(samples), "scenarios": {}}
for f in sorted(glob.glob(f"{out}/steady*/summary.json")):
    d = json.load(open(f))
    if not d.get("steadyFrom") or not d.get("steadyUntil"):
        continue
    a = datetime.datetime.fromisoformat(d["steadyFrom"].replace("Z", "+00:00"))
    b = datetime.datetime.fromisoformat(d["steadyUntil"].replace("Z", "+00:00"))
    summary["scenarios"][d.get("scenario", os.path.basename(os.path.dirname(f)))] = summarize([s for s in samples if a <= s["t"] <= b])
json.dump(summary, open(f"{out}/logs/cpu-summary.json", "w"), indent=2)
with open(f"{out}/logs/cpu-summary.txt", "w") as w:
    w.write("CPU samples every ~10 s: container CPU% from crictl stats summed per container name (two alcifra pods are summed; 100% = one core), node CPU% from /proc/stat over the 12 vCPUs\n")
    blocks = [("whole run", summary["wholeRun"])] + list(summary["scenarios"].items())
    for label, block in blocks:
        w.write(f"\n== {label}\n")
        node = block["nodeCpuPercent"]
        if node:
            w.write(f"node cpu %: avg {node['avg']:.1f}, max {node['max']:.1f} (n={node['n']})\n")
        for name, v in sorted(block["containersCpuPercent"].items(), key=lambda kv: -(kv[1]["avg"] if kv[1] else 0)):
            if v:
                w.write(f"{name:24s} avg {v['avg']:6.1f}%  max {v['max']:6.1f}%  (n={v['n']})\n")
PY
say "stage done: logs ($(ls "$out/logs" | wc -l | tr -d ' ') files)"

scenarios_json="$(printf '%s\n' "${staged[@]}" | python3 -c 'import json,sys; print(json.dumps([l.strip() for l in sys.stdin if l.strip()]))')"
best_effort_json="$(printf '%s\n' "${best_effort[@]+"${best_effort[@]}"}" | python3 -c 'import json,sys; print(json.dumps([l.strip() for l in sys.stdin if l.strip()]))')"
python3 - "$out" "$label" "$target" "$version" "$scenarios_json" "$best_effort_json" <<'PY'
import json, sys
from datetime import datetime, timezone
out, label, target, version, scenarios, best_effort = sys.argv[1:7]
json.dump({"label": label, "target": target, "cell": "nuc-k3s-helm", "serverVersion": version,
           "scenarios": json.loads(scenarios),
           "bestEffortScenarios": json.loads(best_effort),
           "bestEffortNote": "Best-effort probes (steady120): their verdicts are recorded and never gate the night.",
           "mix": {"browser": "one quarter", "desktop": "one quarter", "mobile": "one quarter", "webdav": "one quarter"},
           "publishedAt": datetime.now(timezone.utc).isoformat(timespec="seconds"),
           "note": "isolated k3s + Helm cell on the NUC (docs/deploy/bench-vm.md; ADR 1289); the nightly benchmark runs here",
           "installation": {
               "hardware": "12 vCPU \u00b7 48 GiB RAM \u00b7 80 GiB disk (Proxmox VM on the NUC)",
               "runtime": "Rocky Linux 10.3 \u00b7 k3s v1.35.7+k3s1 \u00b7 Helm chart; the Alcifra image with two application instances",
               "services": "PostgreSQL, OpenSearch, S3-compatible object storage, Gotenberg, Tika, OCR, Valkey, OpenBao",
           }},
          open(f"{out}/run.json", "w"), indent=2)
PY

say "== cell $label done: worst rc=$worst; records in $out"
exit "$worst"
