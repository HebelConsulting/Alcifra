#!/usr/bin/env bash
#
# benchmark-sampler.sh — sample the kiosk's host and shared dependencies DURING a benchmark run (#2916 T3, #2990).
#
# The 2026-12-19 night showed 451 API requests >1 s clustered in minutes and 987 slow database commands
# (single-table SELECTs taking 3 s) across both API instances, with no slow database connection — the database
# itself stalled, and nothing collected said why. This samples host CPU/iowait/memory/disk, container CPU/memory,
# Postgres active waits/top long queries/locks/connections/xact and I/O counters/checkpoints, and saves them as
# kiosk-logs/samples-system.csv beside the night's API logs. Together with the kiosk DB's slow-statement,
# lock-wait and autovacuum logs (tools/kiosk/docker-compose.yml) and the API's Slow database command warnings it
# answers *where* a DB stall is (wait event, lock, IO, host pressure, checkpoint or a specific query).
#
# Usage:
#   scripts/benchmark-sampler.sh <out.csv> [options]
#
# Options:
#   --interval <seconds>        normal cadence between sample starts (default: 2, or BENCHMARK_SAMPLER_INTERVAL)
#   --burst-interval <seconds>  cadence while a burst is active (default: 0.5, or BENCHMARK_SAMPLER_BURST_INTERVAL)
#   --burst-window <seconds>    keep burst cadence this long after the last trigger (default: 15)
#   --burst-load <load1>        load1 at or above which a sample triggers burst capture (default: 4)
#   --burst-psi <avg10>         PSI some avg10 at or above which a sample triggers burst capture (default: 10)
#   --no-burst                  disable burst capture (same as BENCHMARK_SAMPLER_BURST=0)
#   --help                      show this help
#   A legacy bare second positional argument is accepted as --interval.
#
# Environment:
#   KIOSK_SSH                       ssh destination (default: kiosk)
#   BENCHMARK_SAMPLER_INTERVAL      default --interval
#   BENCHMARK_SAMPLER_BURST         set to 0 to disable burst capture
#   BENCHMARK_SAMPLER_BURST_INTERVAL / _BURST_WINDOW / _BURST_LOAD / _BURST_PSI
#
# Cadence: one SSH client process per sample reuses a per-run multiplexed master connection (ControlMaster=auto,
# ControlPath in a private temp folder, ControlPersist=60 s); the next sample starts interval seconds after the
# previous sample STARTED, so probe time no longer stretches the cadence. A sample whose Postgres active waits or
# waiting locks are non-zero, whose blocked processes are non-zero, whose load1 is at or above the threshold,
# whose PSI some avg10 is at or above the threshold, or which itself took longer than interval+1 s switches to
# burst cadence for --burst-window seconds. The CSV header and columns are unchanged. TERM/INT stops promptly,
# kills an in-flight ssh child and closes the master; the temp folder is removed on exit.
#
# One CSV row per sample; the first row is the header. Only the header is written until the kiosk answers; exits
# cleanly on TERM/INT so the benchmark step can stop it. Field reference and cadence details:
# docs/benchmark/sampler.md. No secrets are read or written here.
set -uo pipefail

usage() {
  cat <<'USAGE'
usage: benchmark-sampler.sh <out.csv> [options]

  --interval <seconds>        normal cadence between sample starts (default: 2)
  --burst-interval <seconds>  cadence while a burst is active (default: 0.5)
  --burst-window <seconds>    keep burst cadence this long after the last trigger (default: 15)
  --burst-load <load1>        load1 at or above which a sample triggers burst capture (default: 4)
  --burst-psi <avg10>         PSI some avg10 at or above which a sample triggers burst capture (default: 10)
  --no-burst                  disable burst capture
  --help                      show this help

Environment: KIOSK_SSH (default: kiosk), BENCHMARK_SAMPLER_INTERVAL, BENCHMARK_SAMPLER_BURST=0,
BENCHMARK_SAMPLER_BURST_INTERVAL, BENCHMARK_SAMPLER_BURST_WINDOW, BENCHMARK_SAMPLER_BURST_LOAD,
BENCHMARK_SAMPLER_BURST_PSI. A legacy second positional argument is accepted as --interval.
USAGE
}

out=""
interval="${BENCHMARK_SAMPLER_INTERVAL:-2}"
burst_interval="${BENCHMARK_SAMPLER_BURST_INTERVAL:-0.5}"
burst_window="${BENCHMARK_SAMPLER_BURST_WINDOW:-15}"
burst_load="${BENCHMARK_SAMPLER_BURST_LOAD:-4}"
burst_psi="${BENCHMARK_SAMPLER_BURST_PSI:-10}"
burst_enabled="${BENCHMARK_SAMPLER_BURST:-1}"
legacy_interval_seen=0

while [ $# -gt 0 ]; do
  case "$1" in
    --interval)
      [ $# -ge 2 ] || { echo "benchmark-sampler: --interval needs a value" >&2; exit 2; }
      interval="$2"; shift 2 ;;
    --burst-interval)
      [ $# -ge 2 ] || { echo "benchmark-sampler: --burst-interval needs a value" >&2; exit 2; }
      burst_interval="$2"; shift 2 ;;
    --burst-window)
      [ $# -ge 2 ] || { echo "benchmark-sampler: --burst-window needs a value" >&2; exit 2; }
      burst_window="$2"; shift 2 ;;
    --burst-load)
      [ $# -ge 2 ] || { echo "benchmark-sampler: --burst-load needs a value" >&2; exit 2; }
      burst_load="$2"; shift 2 ;;
    --burst-psi)
      [ $# -ge 2 ] || { echo "benchmark-sampler: --burst-psi needs a value" >&2; exit 2; }
      burst_psi="$2"; shift 2 ;;
    --no-burst)
      burst_enabled=0; shift ;;
    -h|--help)
      usage; exit 0 ;;
    --)
      shift
      while [ $# -gt 0 ]; do
        if [ -z "$out" ]; then out="$1"
        elif [ "$legacy_interval_seen" = 0 ]; then interval="$1"; legacy_interval_seen=1
        else echo "benchmark-sampler: unexpected argument: $1" >&2; exit 2
        fi
        shift
      done ;;
    -*)
      echo "benchmark-sampler: unknown option: $1" >&2; usage >&2; exit 2 ;;
    *)
      if [ -z "$out" ]; then
        out="$1"
      elif [ "$legacy_interval_seen" = 0 ]; then
        interval="$1"; legacy_interval_seen=1
      else
        echo "benchmark-sampler: unexpected argument: $1" >&2; usage >&2; exit 2
      fi
      shift ;;
  esac
done

if [ -z "$out" ]; then
  usage >&2
  exit 2
fi

require_positive() {
  if ! awk -v v="$2" 'BEGIN { exit !(v ~ /^[0-9]+(\.[0-9]+)?$/ && v > 0) }'; then
    echo "benchmark-sampler: $1 must be a positive number (got '$2')" >&2
    exit 2
  fi
}
require_positive "--interval" "$interval"
require_positive "--burst-interval" "$burst_interval"
require_positive "--burst-window" "$burst_window"
require_positive "--burst-load" "$burst_load"
require_positive "--burst-psi" "$burst_psi"
case "$burst_enabled" in
  0|false|no|off) burst_enabled=0 ;;
  *) burst_enabled=1 ;;
esac

kiosk_ssh="${KIOSK_SSH:-kiosk}"

mkdir -p "$(dirname "$out")"
# CPU columns are /proc/stat's own fields in its own order (user nice system idle iowait irq softirq steal;
# steal is host preemption and was missing before the 2026-12-20 morning analysis). `pg_wait` counts every session with
# a wait event, idle ClientRead included; `pg_active_waits` counts active sessions waiting; `pg_locks` is the
# top locktype/mode/status counts. All text cells are sanitized of commas/quotes/newlines, so every line is CSV.
printf '%s\n' 'timestamp,load1,load5,load15,procs_running,procs_blocked,cpu_user,cpu_nice,cpu_system,cpu_idle,cpu_iowait,cpu_irq,cpu_softirq,cpu_steal,cpu_total,psi_cpu_avg10,psi_io_avg10,psi_mem_avg10,mem_used_mb,mem_total_mb,swap_used_mb,disk_sectors_read,disk_sectors_written,pg_active,pg_active_waits,pg_wait,pg_locks_waiting,pg_connections,pg_max_connections,pg_xact_commit,pg_xact_rollback,pg_checkpoints_timed,pg_checkpoints_req,pg_wait_events,pg_top_queries,pg_locks,pg_blks_read,pg_blks_hit,pg_blk_read_ms,pg_blk_write_ms,pg_temp_bytes,pg_deadlocks,pg_ckpt_write_ms,pg_ckpt_sync_ms,pg_buffers_backend,pg_buffers_backend_fsync,containers,cpus,virt,pgbouncer_cl_active,pgbouncer_cl_waiting,pgbouncer_sv_active,pgbouncer_sv_idle,pgbouncer_sv_used,pgbouncer_sv_tested,pgbouncer_sv_login,pgbouncer_maxwait_ms' > "$out"

work_dir="$(mktemp -d "${TMPDIR:-/tmp}/alcifra-sampler.XXXXXX")" || {
  echo "benchmark-sampler: cannot create a temp directory" >&2
  exit 2
}
control_path="$work_dir/c"
remote_script="$work_dir/remote.sh"
sample_out="$work_dir/sample.out"

stopping=0
# shellcheck disable=SC2329  # invoked indirectly by the EXIT trap
cleanup() {
  if [ -n "${control_path:-}" ]; then
    ssh -S "$control_path" -O exit -o BatchMode=yes "$kiosk_ssh" </dev/null >/dev/null 2>&1 || true
  fi
  if [ -n "${work_dir:-}" ] && [ -d "$work_dir" ]; then
    rm -rf "$work_dir"
  fi
}
trap cleanup EXIT
trap 'stopping=1' TERM INT

# One SSH call per sample; the master connection is opened once and reused (ControlPersist bounds a master left
# behind by a hard kill; cleanup closes it cleanly on TERM/INT).
ssh_opts=(
  -o BatchMode=yes
  -o ConnectTimeout=8
  -o ControlMaster=auto
  -o "ControlPath=$control_path"
  -o ControlPersist=60
)

cat > "$remote_script" <<'REMOTE'
set +e
read -r l1 l5 l15 _ < /proc/loadavg
# The load average is only interpretable beside the CPU count, and on a container-virtualised host (OpenVZ) it
# is the host's queue, not this machine's: record both so the next analysis does not have to guess (#2990 follow-up).
cpus=$(nproc 2>/dev/null); [ -n "$cpus" ] || cpus=na
virt=$(systemd-detect-virt 2>/dev/null); [ -n "$virt" ] || virt=na
pr=$(awk '/^procs_running/{print $2}' /proc/stat); pb=$(awk '/^procs_blocked/{print $2}' /proc/stat)
# /proc/stat cpu fields: user nice system idle iowait irq softirq steal (guest/guest_nice are already in user/nice).
cpu=$(awk '/^cpu /{u=$2;n=$3;s=$4;i=$5;w=$6;q=$7;sq=$8;st=$9; print u"/"n"/"s"/"i"/"w"/"q"/"sq"/"st"/"(u+n+s+i+w+q+sq+st)}' /proc/stat)
psi_cpu=na; psi_io=na; psi_mem=na
[ -r /proc/pressure/cpu ] && psi_cpu=$(awk '/^some/{sub("avg10=","",$2); print $2}' /proc/pressure/cpu)
[ -r /proc/pressure/io ] && psi_io=$(awk '/^some/{sub("avg10=","",$2); print $2}' /proc/pressure/io)
[ -r /proc/pressure/memory ] && psi_mem=$(awk '/^some/{sub("avg10=","",$2); print $2}' /proc/pressure/memory)
mem_used=$(awk '/^MemTotal:/{t=$2} /^MemAvailable:/{a=$2} END{printf "%.0f", (t-a)/1024}' /proc/meminfo 2>/dev/null)
mem_total=$(awk '/^MemTotal:/{printf "%.0f", $2/1024}' /proc/meminfo 2>/dev/null)
swap_used=$(awk '/^SwapTotal:/{t=$2} /^SwapFree:/{f=$2} END{printf "%.0f", (t-f)/1024}' /proc/meminfo 2>/dev/null)
[ -n "$mem_used" ] || mem_used=na; [ -n "$mem_total" ] || mem_total=na; [ -n "$swap_used" ] || swap_used=na
disk=$(awk '$3 !~ /^(loop|ram|fd)/ {r+=$6; w+=$10} END{print r"/"w}' /proc/diskstats 2>/dev/null)
[ -n "$disk" ] || disk="na/na"
# One psql/docker exec for every Postgres probe: the session startup dominated the old sample loop, so five
# sequential execs stretched the cadence to ~9 s and missed short stall bursts.
pgraw=$(docker exec -i alcifra-db-1 sh 2>/dev/null <<'SH'
psql -X -U postgres -d alcifra -At -F'|' 2>/dev/null <<'SQL'
\echo @@META
SELECT (SELECT count(*) FROM pg_stat_activity WHERE state='active'), (SELECT count(*) FROM pg_stat_activity WHERE state='active' AND wait_event IS NOT NULL), (SELECT count(*) FROM pg_stat_activity WHERE wait_event IS NOT NULL), (SELECT count(*) FROM pg_locks WHERE NOT granted), (SELECT count(*) FROM pg_stat_activity), current_setting('max_connections')::int, (SELECT coalesce(sum(xact_commit),0) FROM pg_stat_database), (SELECT coalesce(sum(xact_rollback),0) FROM pg_stat_database), (SELECT coalesce(sum(checkpoints_timed),0) FROM pg_stat_bgwriter), (SELECT coalesce(sum(checkpoints_req),0) FROM pg_stat_bgwriter);
\echo @@WAITS
SELECT coalesce(string_agg(coalesce(wait_event_type,'-')||'/'||coalesce(wait_event,'-')||'='||c, ';'),'-') FROM (SELECT wait_event_type, wait_event, count(*) c FROM pg_stat_activity WHERE state='active' AND wait_event IS NOT NULL GROUP BY 1,2 ORDER BY 3 DESC LIMIT 5) w;
\echo @@TOP
SELECT coalesce(string_agg(pid||':'||coalesce(wait_event_type,'-')||'/'||coalesce(wait_event,'-')||':'||round(extract(epoch from now()-query_start)*1000)||'ms:'||replace(left(regexp_replace(query,'\s+',' ','g'),140),',',';'),' ~ '),'-') FROM (SELECT pid, wait_event_type, wait_event, query_start, query FROM pg_stat_activity WHERE state='active' AND query_start IS NOT NULL AND query NOT LIKE '%pg_stat_activity%' ORDER BY query_start LIMIT 3) q;
\echo @@LOCKS
SELECT coalesce(string_agg(locktype||'/'||mode||'/'||CASE WHEN granted THEN 'granted' ELSE 'waiting' END||'='||c, ';' ORDER BY c DESC),'-') FROM (SELECT locktype, mode, granted, count(*) c FROM pg_locks GROUP BY 1,2,3 ORDER BY 4 DESC LIMIT 12) l;
\echo @@DB
SELECT coalesce(blks_read,0), coalesce(blks_hit,0), coalesce(blk_read_time,0)::bigint, coalesce(blk_write_time,0)::bigint, coalesce(temp_bytes,0), coalesce(deadlocks,0) FROM pg_stat_database WHERE datname='alcifra';
\echo @@BG
SELECT coalesce(checkpoint_write_time,0), coalesce(checkpoint_sync_time,0), coalesce(buffers_backend,0), coalesce(buffers_backend_fsync,0) FROM pg_stat_bgwriter;
SQL
printf '@@PGB\n'
PGPASSWORD="$POSTGRES_PASSWORD" psql -X -h pgbouncer -p 6432 -U postgres -d pgbouncer -A -F'|' -P footer=off -c "SHOW POOLS;" 2>/dev/null
SH
)
# One section of the marked psql output, whatever internal newlines the value carries.
section() { printf '%s\n' "$pgraw" | awk -v marker="$1" '$0==marker{on=1; next} /^@@/{on=0} on'; }
meta=$(section @@META | head -1)
[ -n "$meta" ] || meta='na|na|na|na|na|na|na|na|na|na'
IFS='|' read -r pg_active pg_active_waits pg_wait pg_locks_waiting pg_connections pg_max_connections pg_xact_commit pg_xact_rollback pg_checkpoints_timed pg_checkpoints_req <<< "$meta"
pg_waits=$(section @@WAITS | head -1); [ -n "$pg_waits" ] || pg_waits=na
pg_top=$(section @@TOP | head -1); [ -n "$pg_top" ] || pg_top=na
pg_locks=$(section @@LOCKS | head -1); [ -n "$pg_locks" ] || pg_locks=na
pg_db=$(section @@DB | head -1); [ -n "$pg_db" ] || pg_db='na|na|na|na|na|na'
pg_bg=$(section @@BG | head -1); [ -n "$pg_bg" ] || pg_bg='na|na|na|na'
# PgBouncer's SHOW POOLS (optional profile, ADR 1260): summed client/server counts across pools and the
# longest current client wait as milliseconds. Columns are matched by header name; when the pooler is not
# running or its columns are unexpected every field is `na` (row shape stays fixed).
pgb_metrics=$(section @@PGB | awk -F'|' '
  NR == 1 {
    for (i = 1; i <= NF; i++) col[$i] = i;
    named = ("cl_active" in col) && ("cl_waiting" in col) && ("sv_active" in col) && ("sv_idle" in col) && ("sv_used" in col) && ("sv_tested" in col) && ("sv_login" in col) && ("maxwait" in col) && ("maxwait_us" in col);
    next
  }
  NF > 1 && named {
    cl_active += $(col["cl_active"]); cl_waiting += $(col["cl_waiting"]);
    sv_active += $(col["sv_active"]); sv_idle += $(col["sv_idle"]);
    sv_used += $(col["sv_used"]); sv_tested += $(col["sv_tested"]); sv_login += $(col["sv_login"]);
    mw = $(col["maxwait"]) * 1000 + int($(col["maxwait_us"]) / 1000);
    if (mw > maxwait) maxwait = mw;
    rows++;
  }
  END {
    if (rows == 0) print "na|na|na|na|na|na|na|na";
    else printf "%d|%d|%d|%d|%d|%d|%d|%d\n", cl_active, cl_waiting, sv_active, sv_idle, sv_used, sv_tested, sv_login, maxwait;
  }' 2>/dev/null)
if [ -z "$pgb_metrics" ] || [ "$(printf '%s' "$pgb_metrics" | awk -F'|' '{ print NF }')" != 8 ]; then
  pgb_metrics='na|na|na|na|na|na|na|na'
fi
containers=$(docker stats --no-stream --format '{{.Name}}={{.CPUPerc}}/{{.MemUsage}}' 2>/dev/null | tr '\n' ';' | sed 's/ /_/g; s/;$//' | tr ',' ';')
ts=$(date -u +%FT%TZ)
# Sanitize text cells: no commas/quotes/newlines, so every field joins as a plain CSV cell.
pg_waits=$(printf '%s' "$pg_waits" | tr '\n\t' '  ' | tr ',' ';' | tr '"' "'")
pg_top=$(printf '%s' "$pg_top" | tr '\n\t' '  ' | tr ',' ';' | tr '"' "'")
pg_locks=$(printf '%s' "$pg_locks" | tr '\n\t' '  ' | tr ',' ';' | tr '"' "'")
virt=$(printf '%s' "$virt" | tr ',' ';' | tr '"' "'")
row=("$ts" "$l1" "$l5" "$l15" "$pr" "$pb" "$(printf '%s' "$cpu" | tr '/' ',')" \
  "$psi_cpu" "$psi_io" "$psi_mem" "$mem_used" "$mem_total" "$swap_used" \
  "$(printf '%s' "$disk" | tr '/' ',')" \
  "$pg_active" "$pg_active_waits" "$pg_wait" "$pg_locks_waiting" "$pg_connections" "$pg_max_connections" \
  "$pg_xact_commit" "$pg_xact_rollback" "$pg_checkpoints_timed" "$pg_checkpoints_req" \
  "$pg_waits" "$pg_top" "$pg_locks" \
  "$(printf '%s' "$pg_db" | tr '|' ',')" \
  "$(printf '%s' "$pg_bg" | tr '|' ',')" \
  "$containers" "$cpus" "$virt" \
  "$(printf '%s' "$pgb_metrics" | tr '|' ',')")
(IFS=,; printf '%s\n' "${row[*]}")
REMOTE

now() {
  if [ -n "${EPOCHREALTIME:-}" ]; then
    _now="${EPOCHREALTIME/,/.}"
    printf '%s\n' "$_now"
  elif command -v perl >/dev/null 2>&1; then
    perl -MTime::HiRes=time -e 'printf "%.6f\n", time'
  elif command -v python3 >/dev/null 2>&1; then
    python3 -c 'import time; print("%.6f" % time.time())'
  else
    date +%s
  fi
}

in_burst() { awk -v n="$1" -v u="$2" 'BEGIN { exit !(n < u) }'; }

sleep_until() {
  remaining="$1"
  while [ "$stopping" = 0 ]; do
    positive="$(awk -v r="$remaining" 'BEGIN { print (r > 0) ? 1 : 0 }')"
    [ "$positive" = 1 ] || break
    step="$(awk -v r="$remaining" 'BEGIN { printf "%.3f", (r > 0.25 ? 0.25 : (r < 0.001 ? 0.001 : r)) }')"
    sleep "$step"
    remaining="$(awk -v r="$remaining" -v s="$step" 'BEGIN { printf "%.3f", r - s }')"
  done
}

burst_until=0
while [ "$stopping" = 0 ]; do
  started="$(now)"
  : > "$sample_out"
  ssh "${ssh_opts[@]}" "$kiosk_ssh" 'bash -s' < "$remote_script" > "$sample_out" 2>/dev/null &
  ssh_pid=$!
  # Wait in a way a TERM/INT interrupts: bash returns from wait when a trapped signal arrives, then the child is
  # killed so a stalled host does not delay shutdown until ConnectTimeout expires.
  while :; do
    wait "$ssh_pid" 2>/dev/null
    wait_rc=$?
    if [ "$stopping" != 0 ]; then
      kill "$ssh_pid" 2>/dev/null || true
      wait "$ssh_pid" 2>/dev/null || true
      break
    fi
    if kill -0 "$ssh_pid" 2>/dev/null && [ "$wait_rc" -gt 128 ]; then
      continue
    fi
    break
  done
  [ "$stopping" = 0 ] || break

  line=""
  IFS= read -r line < "$sample_out" || true
  if [ -n "$line" ]; then
    printf '%s\n' "$line" >> "$out"
  fi
  finished="$(now)"

  if [ "$burst_enabled" != 0 ] && [ -n "$line" ]; then
    trigger="$(printf '%s\n' "$line" | awk -F, -v load_th="$burst_load" -v psi_th="$burst_psi" '{ if (($2 + 0) >= load_th || ($6 + 0) > 0 || ($16 + 0) >= psi_th || ($17 + 0) >= psi_th || ($25 + 0) > 0 || ($27 + 0) > 0) print 1; else print 0; }')"
    if [ "$trigger" = "1" ] || awk -v s="$started" -v f="$finished" -v i="$interval" 'BEGIN { exit !((f - s) > (i + 1)) }'; then
      burst_until="$(awk -v f="$finished" -v w="$burst_window" 'BEGIN { printf "%.3f", f + w }')"
    fi
  fi

  after="$(now)"
  if [ "$burst_enabled" != 0 ] && in_burst "$after" "$burst_until"; then
    target="$burst_interval"
  else
    target="$interval"
  fi
  wait_for="$(awk -v s="$started" -v a="$after" -v t="$target" 'BEGIN { d = t - (a - s); if (d < 0) d = 0; printf "%.3f", d }')"
  sleep_until "$wait_for"
done
exit 0
