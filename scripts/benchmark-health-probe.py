#!/usr/bin/env python3
"""Probe the target's /health/live every half second during a benchmark night (#2916 T1 follow-up, 2026-12-22).

The API log alone cannot tell an API-side stall from a host/VM pause or a network gap: a gap appears in both.
This probe runs on the runner, outside the kiosk, and records one line per probe with the wall timestamp, the
HTTP status (blank on a transport failure) and the elapsed milliseconds. A run of seconds-long probes in the
same window as the API stall says the target's edge/host stopped answering; fast probes while API requests
stalled say the host was fine and the delay is inside the application.

Usage: benchmark-health-probe.py <out.csv> [interval-seconds=0.5] [url=https://demo.alcifra.dev/health/live]
Exits cleanly on SIGTERM/SIGINT, leaving the samples already written.
"""

import csv
import datetime
import signal
import sys
import time
import urllib.error
import urllib.request


def main() -> int:
    if len(sys.argv) < 2:
        print("usage: benchmark-health-probe.py <out.csv> [interval-seconds] [url]", file=sys.stderr)
        return 2

    out = sys.argv[1]
    interval = float(sys.argv[2]) if len(sys.argv) > 2 else 0.5
    url = sys.argv[3] if len(sys.argv) > 3 else "https://demo.alcifra.dev/health/live"
    running = True

    def stop(_signum, _frame):
        nonlocal running
        running = False

    signal.signal(signal.SIGTERM, stop)
    signal.signal(signal.SIGINT, stop)

    with open(out, "w", newline="", encoding="utf-8") as handle:
        writer = csv.writer(handle)
        writer.writerow(["timestamp", "status", "elapsed_ms", "error"])
        handle.flush()

        while running:
            started = time.monotonic()
            timestamp = datetime.datetime.now(datetime.timezone.utc).isoformat(timespec="milliseconds")
            status = ""
            error = ""
            try:
                with urllib.request.urlopen(url, timeout=5) as response:
                    status = str(response.status)
                    response.read(1)
            except urllib.error.HTTPError as exception:
                status = str(exception.code)
                error = "http"
            except Exception as exception:  # noqa: BLE001 — any transport failure is a sample, not a crash
                error = type(exception).__name__

            elapsed_ms = (time.monotonic() - started) * 1000.0
            writer.writerow([timestamp, status, f"{elapsed_ms:.1f}", error])
            handle.flush()

            deadline = time.monotonic() + interval
            while running and time.monotonic() < deadline:
                time.sleep(min(0.05, max(0.0, deadline - time.monotonic())))

    return 0


if __name__ == "__main__":
    sys.exit(main())
