"""Sample a running Android app via adb. No root, APK changes or input injection."""

import argparse
import json
import re
import subprocess
import sys
import time


class ProcessChanged(RuntimeError):
    """The process selected at the start of this run is no longer running."""


def field(pattern, output):
    match = re.search(pattern, output, re.MULTILINE | re.IGNORECASE)
    return int(match[1]) if match else None


def read_exit_records(shell, package):
    """Project only the main process exit fields. Never copy descriptions, traces or logs."""
    api = field(r"^(\d+)$", shell("getprop ro.build.version.sdk"))
    if api is None or api < 30:
        raise RuntimeError("Exit history requires Android 11 (API 30) or later")
    output = shell("dumpsys activity exit-info " + package)
    entries = []
    for record in re.split(r"(?m)^[ \t]*ApplicationExitInfo\s+#?\d+:", output)[1:]:
        summary = re.split(r"\sdescription=", record, maxsplit=1)[0]
        process = re.search(r"\bprocess=(\S+)", summary)
        if not process or process[1] != package:
            continue
        stamp = re.search(r"\btimestamp=([\d./: -]+?)\s+pid=", summary)
        # Android 11 wraps labels such as APP CRASH(NATIVE) in another
        # pair of parentheses. Stop before the next field on the same line.
        reason = re.search(r"\breason=(\d+)(?:[ \t]+\(([^()\r\n]*(?:\([^()\r\n]*\)[^()\r\n]*)*)\))?", summary)
        if not reason:
            continue
        entries.append({
            "timestamp_device": stamp[1] if stamp else None,
            "pid": field(r"\bpid=(\d+)", summary),
            "reason_code": int(reason[1]),
            "reason": reason[2],
            "subreason_code": field(r"\bsubreason=(\d+)", summary),
            "status": field(r"\bstatus=(-?\d+)", summary),
        })
    if not entries and "ACTIVITY MANAGER PROCESS EXIT INFO" not in output:
        raise RuntimeError("No readable exit records for the main process")
    entries.sort(key=lambda row: row["timestamp_device"] or "", reverse=True)
    return api, entries


def exit_history(shell, package):
    api, entries = read_exit_records(shell, package)
    if not entries:
        raise RuntimeError("No readable exit records for the main process")
    return {"package": package, "api": api, "recent_exits": entries[:5]}


def exit_snapshot(shell, package):
    # An unreadable history must not interrupt a CPU/temperature sample.
    try:
        return read_exit_records(shell, package)[1]
    except (RuntimeError, OSError, subprocess.TimeoutExpired):
        return None


def matching_exit(shell, package, pid, before):
    """Only associate newly reported exits for the process we were sampling."""
    if before is None:
        return None
    known = {(row["pid"], row["timestamp_device"]) for row in before}
    # ActivityManager may publish the exit slightly after pidof loses the process.
    for delay in (0, 0.5, 1):
        if delay:
            time.sleep(delay)
        records = exit_snapshot(shell, package)
        if records is None:
            break
        for row in records:
            stamp = row["timestamp_device"]
            if row["pid"] == int(pid) and stamp and (row["pid"], stamp) not in known:
                return row
    return None


def clock_ticks(shell):
    hz = field(r"^(\d+)$", shell("getconf CLK_TCK 2>/dev/null"))
    if hz:
        return hz, "getconf"
    # Older Android versions may omit getconf. Field 22 of a newly
    # launched cat is its start time in clock ticks since boot. Accept
    # only an unambiguous integral rate consistent with /proc/uptime.
    # Android 7's shell can run cat as a builtin. Use the external command so
    # /proc/self/stat describes a process that started at this sample.
    data = shell("/system/bin/cat /proc/uptime /proc/self/stat 2>/dev/null").splitlines()
    if len(data) == 2 and " (cat) " in data[1]:
        uptime = re.match(r"^(\d+(?:\.\d+)?)\s", data[0])
        fields = data[1].rsplit(")", 1)[-1].split()
        if uptime and len(fields) >= 20 and fields[19].isdigit():
            seconds = float(uptime[1])
            ticks = int(fields[19])
            if seconds >= 10:
                hz = round(ticks / seconds)
                if hz > 0 and abs(ticks / seconds - hz) < 0.1 and abs(ticks / hz - seconds) < 0.05:
                    return hz, "proc_estimate"
    return None, None


def read_cpu(shell, pid, hz):
    # Read the process (all threads), not only the UI thread. The comm field
    # may contain spaces or parentheses. Field 3 follows the last ')'.
    data = shell(f"cat /proc/uptime /proc/{pid}/stat 2>/dev/null").splitlines()
    uptime = re.match(r"^(\d+(?:\.\d+)?)\s", data[0]) if data else None
    if uptime:
        stamp = float(uptime[1])
        if hz and len(data) >= 2 and data[1].startswith(pid + " ("):
            fields = data[1].rsplit(")", 1)[-1].split()
            if len(fields) >= 20 and all(fields[i].isdigit() for i in (11, 12, 19)):
                return stamp, (int(fields[11]) + int(fields[12])) / hz, fields[19], 1 / hz
    else:
        stamp = time.monotonic()
    # Some phones restrict /proc or lack getconf. Show this lower precision
    # explicitly instead of assuming a tick frequency or reporting false zeros.
    clock = shell(f"ps -o TIME -p {pid}")
    match = re.search(r"^\s*(\d+):(\d\d):(\d\d)\s*$", clock, re.MULTILINE)
    if match:
        h, m, s = map(int, match.groups())
        return stamp, 3600 * h + 60 * m + s, None, 1
    return stamp, None, None, None


def collect(shell, pid, hz, previous):
    memory = shell(f"dumpsys meminfo --local -s {pid}")
    thermal = shell("dumpsys thermalservice 2>/dev/null")
    battery = shell("dumpsys battery")
    low_power = shell("settings get global low_power 2>/dev/null").strip()
    temperature = field(r"^\s*temperature:\s*(-?\d+)", battery)
    current = read_cpu(shell, pid, hz)
    stamp, cpu, started, precision = current
    interval = percent = None
    if previous:
        if started and previous[2] and started != previous[2]:
            raise ProcessChanged("Process start time changed")
        interval = round(stamp - previous[0], 3)
        if (interval > 0 and cpu is not None and previous[1] is not None
                and cpu >= previous[1] and precision == previous[3]):
            percent = round(100 * (cpu - previous[1]) / interval, 2)
    return current, {
        "pid": int(pid),
        "interval_s": interval,
        "cpu_percent_one_core": percent,
        "cpu_clock_resolution_s": precision,
        "pss_kib": field(r"^\s*TOTAL(?: PSS)?:\s*(\d+)", memory),
        "thermal_status": field(r"^\s*Thermal Status:\s*(\d+)", thermal),
        "low_power_setting": int(low_power) if low_power in ("0", "1") else None,
        "battery_c": temperature / 10 if temperature is not None else None,
        "battery_status": field(r"^\s*status:\s*(\d+)", battery),
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("serial", help="Serial from adb devices")
    parser.add_argument("package", help="Application ID of the main process")
    parser.add_argument("--interval", type=int, default=10, help="Seconds between samples")
    parser.add_argument("--count", type=int, default=6, help="Intervals after the initial sample")
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--exit-history", action="store_true",
                      help="Print up to five recent main process exits instead of sampling (Android 11+)")
    mode.add_argument("--capture-exit", action="store_true",
                      help="If the sampled process disappears, include a new matching exit record when available")
    args = parser.parse_args()
    if not re.fullmatch(r"[A-Za-z]\w*(?:\.[A-Za-z]\w*)+", args.package, re.ASCII):
        parser.error("Invalid Android application ID")
    if args.interval < 1 or args.count < 1:
        parser.error("Interval and count must be positive")

    def shell(command):
        result = subprocess.run(
            ["adb", "-s", args.serial, "shell", command],
            capture_output=True, text=True, errors="replace", timeout=20,
        )
        if result.returncode and result.stderr.startswith("adb:"):
            raise RuntimeError(result.stderr.strip())
        return result.stdout.strip()

    if args.exit_history:
        print(json.dumps(exit_history(shell, args.package)))
        return

    before = exit_snapshot(shell, args.package) if args.capture_exit else None
    lookup = "pidof " + args.package
    pid = shell(lookup)
    if not re.fullmatch(r"[0-9]+", pid):
        raise RuntimeError("Expected exactly one running main process. Open the app first.")
    try:
        sample_process(shell, args, lookup, pid)
    except ProcessChanged:
        if args.capture_exit:
            print(json.dumps({
                "event": "process_changed",
                "package": args.package,
                "pid": int(pid),
                "exit": matching_exit(shell, args.package, pid, before),
            }), flush=True)
        raise


def sample_process(shell, args, lookup, pid):
    hz, source = clock_ticks(shell)
    previous = None
    for index in range(args.count + 1):
        if index:
            time.sleep(args.interval)
        if shell(lookup) != pid:
            raise ProcessChanged("App process ended or restarted")
        previous, row = collect(shell, pid, hz, previous)
        if shell(lookup) != pid:
            raise ProcessChanged("App process changed during sampling")
        resolution = row["cpu_clock_resolution_s"]
        row["cpu_clock_source"] = ("ps" if resolution == 1 else source) if resolution else None
        print(json.dumps(row), flush=True)


if __name__ == "__main__":
    try:
        main()
    except (RuntimeError, OSError, subprocess.TimeoutExpired) as error:
        sys.exit(str(error))
