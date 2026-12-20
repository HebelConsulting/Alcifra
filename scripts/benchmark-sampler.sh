#!/usr/bin/env bash
#
# benchmark-sampler.sh — sample the kiosk's host and shared dependencies DURING a benchmark run (#2916 T3).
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
#   scripts/benchmark-sampler.sh <out.csv> [interval-seconds=5]
#
# One CSV row per sample; the first row is the header. Writes nothing until the kiosk answers; exits cleanly on
# TERM/INT so the benchmark step can stop it. No secrets are read or written here.
set -uo pipefail

out="${1:?usage: benchmark-sampler.sh <out.csv> [interval-seconds]}"
interval="${2:-5}"
kiosk_ssh="${KIOSK_SSH:-kiosk}"

mkdir -p "$(dirname "$out")"
# CPU columns are /proc/stat's own fields in its own order (user nice system idle iowait irq softirq steal;
# steal is host preemption and was missing before the 2026-12-20 morning analysis). `pg_wait` counts every session with
# a wait event, idle ClientRead included; `pg_active_waits` counts active sessions waiting; `pg_locks` is the
# top locktype/mode/status counts. All text cells are sanitized of commas/quotes/newlines, so every line is CSV.
printf '%s\n' 'timestamp,load1,load5,load15,procs_running,procs_blocked,cpu_user,cpu_nice,cpu_system,cpu_idle,cpu_iowait,cpu_irq,cpu_softirq,cpu_steal,cpu_total,psi_cpu_avg10,psi_io_avg10,psi_mem_avg10,mem_used_mb,mem_total_mb,swap_used_mb,disk_sectors_read,disk_sectors_written,pg_active,pg_active_waits,pg_wait,pg_locks_waiting,pg_connections,pg_max_connections,pg_xact_commit,pg_xact_rollback,pg_checkpoints_timed,pg_checkpoints_req,pg_wait_events,pg_top_queries,pg_locks,pg_blks_read,pg_blks_hit,pg_blk_read_ms,pg_blk_write_ms,pg_temp_bytes,pg_deadlocks,pg_ckpt_write_ms,pg_ckpt_sync_ms,pg_buffers_backend,pg_buffers_backend_fsync,containers' > "$out"

stopping=0
trap 'stopping=1' TERM INT
while [ "$stopping" = 0 ]; do
  # One ssh call per sample, all values in ONE line; any failed probe becomes "na" rather than losing the sample.
  line="$(ssh -o BatchMode=yes -o ConnectTimeout=8 "$kiosk_ssh" 'bash -s' 2>/dev/null <<'REMOTE'
set +e
read -r l1 l5 l15 _ < /proc/loadavg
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
pgraw=$(docker exec -i alcifra-db-1 psql -X -U postgres -d alcifra -At -F'|' 2>/dev/null <<'SQL'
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
containers=$(docker stats --no-stream --format '{{.Name}}={{.CPUPerc}}/{{.MemUsage}}' 2>/dev/null | tr '\n' ';' | sed 's/ /_/g; s/;$//')
ts=$(date -u +%FT%TZ)
# Sanitize text cells: no commas/quotes/newlines, so every field joins as a plain CSV cell.
pg_waits=$(printf '%s' "$pg_waits" | tr '\n\t' '  ' | tr ',' ';' | tr '"' "'")
pg_top=$(printf '%s' "$pg_top" | tr '\n\t' '  ' | tr ',' ';' | tr '"' "'")
pg_locks=$(printf '%s' "$pg_locks" | tr '\n\t' '  ' | tr ',' ';' | tr '"' "'")
row=("$ts" "$l1" "$l5" "$l15" "$pr" "$pb" "$(printf '%s' "$cpu" | tr '/' ',')" \
  "$psi_cpu" "$psi_io" "$psi_mem" "$mem_used" "$mem_total" "$swap_used" \
  "$(printf '%s' "$disk" | tr '/' ',')" \
  "$pg_active" "$pg_active_waits" "$pg_wait" "$pg_locks_waiting" "$pg_connections" "$pg_max_connections" \
  "$pg_xact_commit" "$pg_xact_rollback" "$pg_checkpoints_timed" "$pg_checkpoints_req" \
  "$pg_waits" "$pg_top" "$pg_locks" \
  "$(printf '%s' "$pg_db" | tr '|' ',')" \
  "$(printf '%s' "$pg_bg" | tr '|' ',')" \
  "$containers")
(IFS=,; printf '%s\n' "${row[*]}")
REMOTE
)"
  [ -n "$line" ] && printf '%s\n' "$line" >> "$out"
  # Sleep in short slices so a TERM stops promptly.
  for _ in 1 2 3 4 5; do
    [ "$stopping" != 0 ] && break
    sleep "$(awk -v i="$interval" 'BEGIN{printf "%.1f", i/5}')"
  done
done
exit 0
