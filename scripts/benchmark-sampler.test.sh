#!/usr/bin/env bash
#
# benchmark-sampler.test.sh — local rehearsal of scripts/benchmark-sampler.sh with a fake ssh (#2990).
#
# Runs the sampler with a stub `ssh` earlier on PATH (KIOSK_SSH=fake-kiosk) that answers like the kiosk's remote
# script: it checks the multiplexing options, records one sample call per invocation, emits a valid 57-column row
# and handles `-O exit`. Asserts deadline-based cadence, stable CSV header/columns, burst capture, prompt TERM
# shutdown and master/temp cleanup. No Docker, no kiosk, no network.
set -uo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
sampler="$repo_root/scripts/benchmark-sampler.sh"

expected_header='timestamp,load1,load5,load15,procs_running,procs_blocked,cpu_user,cpu_nice,cpu_system,cpu_idle,cpu_iowait,cpu_irq,cpu_softirq,cpu_steal,cpu_total,psi_cpu_avg10,psi_io_avg10,psi_mem_avg10,mem_used_mb,mem_total_mb,swap_used_mb,disk_sectors_read,disk_sectors_written,pg_active,pg_active_waits,pg_wait,pg_locks_waiting,pg_connections,pg_max_connections,pg_xact_commit,pg_xact_rollback,pg_checkpoints_timed,pg_checkpoints_req,pg_wait_events,pg_top_queries,pg_locks,pg_blks_read,pg_blks_hit,pg_blk_read_ms,pg_blk_write_ms,pg_temp_bytes,pg_deadlocks,pg_ckpt_write_ms,pg_ckpt_sync_ms,pg_buffers_backend,pg_buffers_backend_fsync,containers,cpus,virt,pgbouncer_cl_active,pgbouncer_cl_waiting,pgbouncer_sv_active,pgbouncer_sv_idle,pgbouncer_sv_used,pgbouncer_sv_tested,pgbouncer_sv_login,pgbouncer_maxwait_ms'

work="$(mktemp -d "${TMPDIR:-/tmp}/benchmark-sampler-test.XXXXXX")" || exit 2
trap 'rm -rf "$work"' EXIT

fail() { echo "benchmark-sampler.test: FAIL: $*" >&2; exit 1; }
assert_eq() { [ "$1" = "$2" ] || fail "$3 (expected '$2', got '$1')"; }

fake_bin="$work/bin"
mkdir -p "$fake_bin"
cat > "$fake_bin/ssh" <<'FAKE'
#!/usr/bin/env bash
set -uo pipefail
log="${FAKE_SSH_LOG:?}"
is_exit=0
prev=""
for arg in "$@"; do
  if [ "$prev" = "-O" ] && [ "$arg" = "exit" ]; then is_exit=1; fi
  prev="$arg"
done
if [ "$is_exit" = 1 ]; then
  printf 'EXIT_ARGS %s\n' "$*" >> "$log"
  printf 'EXIT\n' >> "$log"
  exit 0
fi
printf 'ARGS %s\n' "$*" >> "$log"
printf 'SAMPLE\n' >> "$log"
cat >/dev/null
if [ -n "${FAKE_SSH_DELAY:-}" ]; then sleep "$FAKE_SSH_DELAY"; fi
printf '%s\n' "${FAKE_SSH_ROW:?}"
FAKE
chmod +x "$fake_bin/ssh"

make_row() {
  printf '%s\n' "$expected_header" | awk -F, -v load1="$1" -v waits="$2" 'NR == 1 {
    for (i = 1; i <= NF; i++) {
      v = "0"
      if (i == 1) v = "2026-12-22T00:00:00Z"
      else if (i == 2) v = load1
      else if (i == 16) v = "0.00"
      else if (i == 17) v = "0.00"
      else if (i == 25) v = waits
      else if (i == 47) v = "c=0%"
      else if (i == 48) v = "8"
      else if (i == 49) v = "openvz"
      if (i > 1) printf ","
      printf "%s", v
    }
    printf "\n"
  }'
}

normal_row="$(make_row 0.50 0)"
pg_burst_row="$(make_row 0.50 1)"
load_burst_row="$(make_row 9.00 0)"

run_for() {
  out_file="$1"; log_file="$2"; row="$3"; duration="$4"; delay="$5"; shift 5
  : > "$log_file"
  rm -f "$out_file"
  PATH="$fake_bin:$PATH" KIOSK_SSH=fake-kiosk FAKE_SSH_LOG="$log_file" FAKE_SSH_ROW="$row" FAKE_SSH_DELAY="$delay" \
    bash "$sampler" "$out_file" "$@" >"$work/sampler.out" 2>"$work/sampler.err" &
  sampler_pid=$!
  sleep "$duration"
  kill -TERM "$sampler_pid" 2>/dev/null || true
  wait "$sampler_pid"
  sampler_rc=$?
  assert_eq "$sampler_rc" 0 "sampler failed: $(cat "$work/sampler.err")"
}

csv_rows=0
assert_csv() {
  file="$1"
  [ -s "$file" ] || fail "no output at $file"
  first="$(head -n 1 "$file")"
  assert_eq "$first" "$expected_header" "CSV header changed"
  awk -F, '
    NR == 1 { expected = NF }
    NF != expected { print "line " NR " has " NF " fields, expected " expected > "/dev/stderr"; bad = 1 }
    $1 == "" { print "line " NR " has an empty timestamp" > "/dev/stderr"; bad = 1 }
    END { exit bad }
  ' "$file" || fail "CSV shape invalid in $file"
  csv_rows=$(( $(wc -l < "$file" | tr -d ' ') - 1 ))
}

sample_calls() { awk '$1 == "SAMPLE" { n++ } END { print n + 0 }' "$1"; }
exit_calls() { awk '$1 == "EXIT" { n++ } END { print n + 0 }' "$1"; }
control_path_of() {
  awk '$1 == "ARGS" { for (i = 1; i <= NF; i++) if ($i ~ /^ControlPath=/) { sub(/^ControlPath=/, "", $i); print $i; exit } }' "$1"
}

bash "$sampler" --help >/dev/null 2>&1 || fail "--help failed"

# 1. Deadline cadence, one SSH call per sample, multiplexing, CSV validity, cleanup.
#    Sample delay 0.6 s, interval 1.2 s over 8.2 s: deadline scheduling starts every ~1.2 s (~7 rows); the old
#    sleep-after-sample loop would take ~1.8 s per row (~4-5 rows). The 0.6 s sample leaves room under a loaded
#    runner for bash/awk overhead before a sample reaches the interval — with a 0.15 s sample and a 0.5 s
#    interval a busy publish runner stretched the observed cadence to 5 rows and failed the guard spuriously.
out1="$work/normal.csv"; log1="$work/normal.log"
run_for "$out1" "$log1" "$normal_row" 8.2 0.6 --interval 1.2 --no-burst
assert_csv "$out1"
[ "$csv_rows" -ge 6 ] || fail "deadline cadence too slow: $csv_rows rows in 8.2 s at 1.2 s interval with a 0.6 s sample"
sample_call_count="$(sample_calls "$log1")"
# One SSH sample call per row; a sample in flight when TERM arrives was called but wrote no row.
[ "$sample_call_count" -ge "$csv_rows" ] && [ "$sample_call_count" -le $((csv_rows + 1)) ] || \
  fail "expected one SSH sample call per CSV row (rows=$csv_rows calls=$sample_call_count)"
assert_eq "$(exit_calls "$log1")" 1 "the SSH master is asked to exit once at shutdown"
bad="$(awk '$1 == "ARGS" && $0 !~ /ControlMaster=auto/ { n++ } END { print n + 0 }' "$log1")"
assert_eq "$bad" 0 "every sample uses ControlMaster=auto"
bad="$(awk '$1 == "ARGS" && $0 !~ /ControlPath=/ { n++ } END { print n + 0 }' "$log1")"
assert_eq "$bad" 0 "every sample names a ControlPath"
bad="$(awk '$1 == "ARGS" && $0 !~ /ControlPersist=/ { n++ } END { print n + 0 }' "$log1")"
assert_eq "$bad" 0 "every sample sets ControlPersist"
paths="$(awk '$1 == "ARGS" { for (i = 1; i <= NF; i++) if ($i ~ /^ControlPath=/) { sub(/^ControlPath=/, "", $i); print $i } }' "$log1" | sort -u | wc -l | tr -d ' ')"
assert_eq "$paths" 1 "all samples share one ControlPath"
control_path="$(control_path_of "$log1")"
[ -n "$control_path" ] || fail "no ControlPath recorded"
[ ! -e "$control_path" ] || fail "control socket left behind: $control_path"
[ ! -d "$(dirname "$control_path")" ] || fail "sampler temp directory left behind: $(dirname "$control_path")"

# 2. TERM during a slow sample stops promptly and still cleans up the master.
out2="$work/term.csv"; log2="$work/term.log"
: > "$log2"
rm -f "$out2"
PATH="$fake_bin:$PATH" KIOSK_SSH=fake-kiosk FAKE_SSH_LOG="$log2" FAKE_SSH_ROW="$normal_row" FAKE_SSH_DELAY=5 \
  bash "$sampler" "$out2" --interval 4 --no-burst >"$work/term.out" 2>"$work/term.err" &
term_pid=$!
i=0
while [ "$i" -lt 60 ] && [ "$(sample_calls "$log2")" = 0 ]; do
  sleep 0.05
  i=$((i + 1))
done
[ "$(sample_calls "$log2")" -ge 1 ] || fail "sampler never started a sample"
started_secs="$(date +%s)"
kill -TERM "$term_pid"
wait "$term_pid"
term_rc=$?
elapsed=$(( $(date +%s) - started_secs ))
assert_eq "$term_rc" 0 "sampler did not exit 0 after TERM"
[ "$elapsed" -le 2 ] || fail "TERM took ${elapsed}s; an in-flight sample should be killed promptly"
assert_eq "$(exit_calls "$log2")" 1 "master exit after TERM"
term_path="$(control_path_of "$log2")"
[ -n "$term_path" ] || fail "no ControlPath recorded before TERM"
[ ! -e "$term_path" ] || fail "control socket left behind after TERM: $term_path"
[ ! -d "$(dirname "$term_path")" ] || fail "temp directory left behind after TERM: $(dirname "$term_path")"

# 3. Burst capture: a Postgres active-wait spike switches to the faster burst cadence; --no-burst does not.
out3="$work/noburst.csv"; log3="$work/noburst.log"
run_for "$out3" "$log3" "$pg_burst_row" 3.0 0.02 --interval 0.5 --no-burst
assert_csv "$out3"
no_burst_rows="$csv_rows"
out4="$work/burst.csv"; log4="$work/burst.log"
run_for "$out4" "$log4" "$pg_burst_row" 3.0 0.02 --interval 0.5 --burst-interval 0.1 --burst-window 10 --burst-load 100 --burst-psi 100
assert_csv "$out4"
burst_rows="$csv_rows"
[ "$burst_rows" -ge 8 ] || fail "burst capture produced only $burst_rows rows in 3.0 s"
[ "$burst_rows" -ge $((no_burst_rows + 3)) ] || fail "burst capture did not speed up sampling (normal=$no_burst_rows burst=$burst_rows)"

# 4. A host load spike below the Postgres wait threshold also triggers burst capture.
out5="$work/loadburst.csv"; log5="$work/loadburst.log"
run_for "$out5" "$log5" "$load_burst_row" 2.0 0.02 --interval 0.5 --burst-interval 0.1 --burst-window 10 --burst-load 4 --burst-psi 100
assert_csv "$out5"
[ "$csv_rows" -ge 5 ] || fail "load-triggered burst capture produced only $csv_rows rows in 2.0 s"

echo "benchmark-sampler.test: PASS"
exit 0
