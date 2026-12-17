"""Create a local, read-only diagnostic report for a short Android reproduction."""

import argparse
import json
from pathlib import Path
import re
import runpy
import shlex
import subprocess
import sys
import time


sampler = runpy.run_path(str(Path(__file__).with_name("measure-runtime.py")))
APPS = {"gallery": "jalium.ui.gallery.android", "demo": "com.jalium.ui.androiddemo"}
PHASES = (
    ("idle", 1, "保持当前页面静止"),
    ("interaction", 2, "重复容易发烫或闪退的操作"),
    ("settle", 1, "停止操作，在当前页面静置"),
)


def device_shell(serial):
    def adb(*args):
        proc = subprocess.run(["adb", *args], capture_output=True, text=True,
                              errors="replace", timeout=20)
        # Remote pidof returns 1 on normal process exit. Some older devices
        # also lack getconf or thermalservice. Preserve their empty output.
        if proc.returncode and (args[0] == "devices" or "adb:" in proc.stderr
                                or "error: device" in proc.stderr):
            raise RuntimeError("无法读取设备，请检查 adb 连接和调试授权。")
        return proc.stdout.strip()

    if not serial:
        devices = [line.split() for line in adb("devices").splitlines()[1:] if line.strip()]
        if len(devices) != 1 or devices[0][1:2] != ["device"]:
            raise RuntimeError("请连接一台已授权的设备。连接多台时请加 --serial 指定。")
        serial = devices[0][0]
    return lambda command: adb("-s", serial, "shell", command)


def system_memory(shell):
    """These are system-wide counters, not a measure of the target app's allocations."""
    output = shell("grep -E '^(MemTotal|MemAvailable):' /proc/meminfo 2>/dev/null")
    total = sampler["field"](r"^MemTotal:\s+(\d+)\s+kB\s*$", output)
    available = sampler["field"](r"^MemAvailable:\s+(\d+)\s+kB\s*$", output)
    if not total:
        return None, None
    return total, available if available is not None and available <= total else None


def device_info(shell, package):
    def prop(name):
        value = shell("getprop " + name)
        return value if 0 < len(value) <= 80 and value.isprintable() else None

    # Project only version identifiers. Package dumps can contain paths or account information.
    version = shell("dumpsys package " + package)
    name = re.search(r"(?m)^\s*versionName=([A-Za-z0-9.+_-]{1,64})\s*$", version)
    total, available = system_memory(shell)
    return {
        "mem_total_kib": total,
        "mem_available_kib": available,
        "model": prop("ro.product.model"),
        "android_release": prop("ro.build.version.release"),
        "api": sampler["field"](r"^(\d+)$", shell("getprop ro.build.version.sdk")),
        "version_code": sampler["field"](r"^\s*versionCode=(\d+)\b", version),
        "version_name": name[1] if name else None,
    }


def phase_summary(samples):
    results = {}
    for label, _, _ in PHASES:
        rows = [row for row in samples if row["phase"] == label]
        if not rows:
            continue
        usable = [r for r in rows if r["cpu_percent_one_core"] is not None]
        seconds = sum(r["interval_s"] for r in usable)
        weighted = sum(r["interval_s"] * r["cpu_percent_one_core"] for r in usable)
        memory = [r["pss_kib"] for r in rows if r["pss_kib"] is not None]
        results[label] = {
            "intervals": len(rows),
            "cpu_intervals": len(usable),
            "cpu_percent_one_core": round(weighted / seconds, 2) if seconds else None,
            "peak_pss_kib": max(memory, default=None),
        }
    return results


def validate_package(package):
    if not re.fullmatch(r"[A-Za-z]\w*(?:\.[A-Za-z]\w*)+", package, re.ASCII):
        raise ValueError("无效的 Android 包名。")


def base_apk_hash(shell, package):
    # pm path lists the base APK first, followed by any configuration splits.
    paths = shell("pm path " + package).splitlines()
    if not paths or not paths[0].startswith("package:/") or not paths[0].endswith(".apk"):
        return None
    path = shlex.quote(paths[0][len("package:"):])
    # Some Android 7 builds only have sha1sum. This is a build ID, not a
    # check of the signer or of split APKs.
    for algorithm, length in (("sha256", 64), ("sha1", 40)):
        digest = shell(f"{algorithm}sum < {path} 2>/dev/null").split()
        if digest and len(digest[0]) == length and re.fullmatch(r"[A-Fa-f0-9]+", digest[0]):
            return {"algorithm": algorithm, "digest": digest[0].lower()}
    return None


def problem_events(shell, package):
    # Filter on the device and discard the message before it crosses adb.
    # The integer fields in am_crash and am_anr are not reliable app PIDs.
    marker = "JALIUM_EVENTS_END"
    name = re.escape(package)
    output = shell(
        "(logcat -b events -t 4096 -v threadtime -s am_crash:I am_anr:I 2>/dev/null "
        f"&& echo {marker}) | cut -d, -f1-3 "
        f"| grep -E ',{name}$|^{marker}$' | tail -n 6"
    ).splitlines()
    if not output or output[-1] != marker:
        return None
    pattern = re.compile(
        r"((?:\d{4}-)?\d\d-\d\d \d\d:\d\d:\d\d\.\d+)\s+\d+\s+\d+\s+[A-Z]\s+"
        r"(am_crash|am_anr)\s*:\s*\[-?\d+,-?\d+," + re.escape(package), re.ASCII)
    events = []
    for line in output[:-1]:
        match = pattern.fullmatch(line)
        if match:
            events.append({"device_time": match[1], "event": match[2]})
    return events[-5:]


def _read_event_fields(shell, marker, selectors):
    # Project only selected fields on the device. Keep component names,
    # task IDs and free-form reasons out of the report.
    prefix = r"^\([0-9.-]* [0-9:.]*\)[ 0-9]*[A-Z]  *"
    filters = [
        rf"-e 's@{prefix}{tag} *: *\[{fields}$@\1 {event}@p'"
        for tag, (fields, event) in selectors.items()
    ]
    tags = " ".join(tag + ":I" for tag in selectors)
    output = shell(
        f"(logcat -b events -t 4096 -v threadtime -s {tags} 2>/dev/null && echo {marker}) "
        f"| sed -n {' '.join(filters)} -e '/^{marker}$/p' | tail -n 6"
    ).splitlines()
    if not output or output[-1] != marker:
        return None
    return output[:-1]


def activity_events(shell, package):
    # A foreground activity may close while the same process stays alive.
    # Keep these hints separate so launches cannot evict process lifetimes
    # needed to match Mono errors. An app-request can be a normal Back.
    number = "[-0-9][-0-9]*,"
    component = re.escape(package) + r"/[^,][^,]*,"
    # Older systems can append a second, cumulative time. Report just the
    # activity duration. It does not measure the first Jalium frame.
    launch = number * 2 + component + r"\([0-9][0-9]*\)\(,[0-9][0-9]*\)\{0,1\}\]"
    finish = number * 3 + component + r"app-request\]"
    lines = _read_event_fields(shell, "JALIUM_ACTIVITY_EVENTS_END", {
        "am_activity_launch_time": (launch, r"activity_launch \2"),
        "wm_activity_launch_time": (launch, r"activity_launch \2"),
        "am_finish_activity": (finish, "finish_requested"),
        "wm_finish_activity": (finish, "finish_requested"),
    })
    if lines is None:
        return None
    pattern = re.compile(
        r"((?:\d{4}-)?\d\d-\d\d \d\d:\d\d:\d\d\.\d+) "
        r"(?:activity_launch (\d{1,9})|finish_requested)", re.ASCII)
    events = []
    for line in lines:
        match = pattern.fullmatch(line)
        if match and match[2] is not None:
            events.append({"device_time": match[1], "event": "activity_launch", "duration_ms": int(match[2])})
        elif match:
            events.append({"device_time": match[1], "event": "finish_requested"})
    return events[-5:]


def process_events(shell, package):
    # On older systems an app can lose its task before onSaveInstanceState.
    # Do not infer the cause of a death, nor combine it with another PID's exit.
    name = re.escape(package)
    number = "[-0-9][-0-9]*,"
    pid = r"\([1-9][0-9]*\),"
    lines = _read_event_fields(shell, "JALIUM_PROCESS_EVENTS_END", {
        "am_proc_start": (number + pid + number + name + ",.*", r"am_proc_start \2"),
        "am_proc_died": (number + pid + name + "[],].*", r"am_proc_died \2"),
        "am_kill": (number * 2 + name + ",.*", "am_kill"),
        "am_finish_activity": (number * 3 + name + r"/[^,]*,proc died without state saved\]", "state_not_saved"),
    })
    if lines is None:
        return None
    pattern = re.compile(
        r"((?:\d{4}-)?\d\d-\d\d \d\d:\d\d:\d\d\.\d+) "
        r"(am_proc_start|am_proc_died|am_kill|state_not_saved)(?: ([1-9]\d{0,8}))?", re.ASCII)
    events = []
    for line in lines:
        match = pattern.fullmatch(line)
        if match:
            entry = {"device_time": match[1], "event": match[2]}
            if match[3] and match[2] in ("am_proc_start", "am_proc_died"):
                entry["pid"] = match[3]
            events.append(entry)
    return events[-5:]


def managed_events(shell, processes):
    # A Mono fatal error can end a process without an am_crash event. Match
    # only within a complete main-process lifetime. A PID by itself is reused.
    starts = {}
    intervals = []
    for entry in processes or ():
        pid = entry.get("pid")
        when = entry["device_time"]
        if not pid:
            continue
        if entry["event"] == "am_proc_start":
            starts[pid] = when
        elif entry["event"] == "am_proc_died":
            start = starts.pop(pid, None)
            if start and len(start) == len(when) and start <= when:
                intervals.append((pid, start, when))
    if not intervals:
        return None

    marker = "JALIUM_MANAGED_EVENTS_END"
    filters = []
    # sed replaces the entire line on-device. Never return exception text,
    # stack frames or application-defined type names, even for matched PIDs.
    for pid in sorted({pid for pid, _, _ in intervals}):
        prefix = (rf"^\([0-9.-]* [0-9:.]*\)  *{pid}  *[0-9][0-9]*  *F  *mono-rt *: *"
                  r"\[ERROR\] FATAL UNHANDLED EXCEPTION: ")
        for match, label in ((r"System\.TimeoutException:", "mono_timeout"),
                             (r"System\.OutOfMemoryException:", "mono_out_of_memory"),
                             ("", "mono_unhandled")):
            filters.append(rf"-e 's@{prefix}{match}.*$@\1 {pid} {label}@p'")
    output = shell(
        f"(logcat -b main -t 4096 -v threadtime -s mono-rt:F 2>/dev/null && echo {marker}) "
        f"| sed -n {' '.join(filters)} -e '/^{marker}$/p' | tail -n 6"
    ).splitlines()
    if not output or output[-1] != marker:
        return None
    pattern = re.compile(
        r"((?:\d{4}-)?\d\d-\d\d \d\d:\d\d:\d\d\.\d+) ([1-9]\d{0,8}) "
        r"(mono_timeout|mono_out_of_memory|mono_unhandled)", re.ASCII)
    events = []
    for line in output[:-1]:
        match = pattern.fullmatch(line)
        if match and any(match[2] == pid and len(match[1]) == len(start) and start <= match[1] <= end
                         for pid, start, end in intervals):
            events.append({"device_time": match[1], "event": match[3]})
    return events[-5:]


def add_event_history(report, shell, package):
    def optional(read, arg):
        try:
            return read(shell, arg)
        except (RuntimeError, OSError, subprocess.TimeoutExpired):
            return None

    report["recent_problem_events"] = optional(problem_events, package)
    processes = optional(process_events, package)
    report["recent_managed_events"] = optional(managed_events, processes)
    # PIDs are transient correlation data only.
    if processes:
        for entry in processes:
            entry.pop("pid", None)
    report["recent_process_events"] = processes
    report["recent_activity_events"] = optional(activity_events, package)


def startup_snapshot(shell, package):
    validate_package(package)
    report = {"format": 1, "status": "startup_snapshot", "package": package,
              "device": device_info(shell, package)}
    exits = sampler["exit_snapshot"](shell, package)
    report["recent_exits_before"] = exits[:5] if exits is not None else None
    add_event_history(report, shell, package)
    try:
        report["base_apk_hash"] = base_apk_hash(shell, package)
    except (RuntimeError, OSError, subprocess.TimeoutExpired):
        report["base_apk_hash"] = None
    return report


def capture(shell, package, interval, steps, notify=print):
    validate_package(package)
    lookup = "pidof " + package
    before = sampler["exit_snapshot"](shell, package)
    report = {
        "format": 1,
        "package": package,
        "device": device_info(shell, package),
        "recent_exits_before": before[:5] if before is not None else None,
        "matching_exit": None,
        "samples": [],
        "summary": {},
    }
    pid = shell(lookup)
    if not re.fullmatch(r"[0-9]+", pid):
        report["status"] = "no_single_process"
        add_event_history(report, shell, package)
        return report

    hz, source = sampler["clock_ticks"](shell)
    previous = None

    def sample(phase):
        nonlocal previous
        if shell(lookup) != pid:
            raise sampler["ProcessChanged"]()
        previous, row = sampler["collect"](shell, pid, hz, previous)
        row["mem_available_kib"] = system_memory(shell)[1]
        if shell(lookup) != pid:
            raise sampler["ProcessChanged"]()
        precision = row["cpu_clock_resolution_s"]
        row["cpu_clock_source"] = ("ps" if precision == 1 else source) if precision else None
        row["phase"] = phase
        report["samples"].append(row)

    try:
        sample("start")
        for label, multiplier, instruction in PHASES:
            count = steps * multiplier
            notify(f"{instruction}，约 {count * interval} 秒。")
            for _ in range(count):
                time.sleep(interval)
                sample(label)
        report["status"] = "completed"
    except sampler["ProcessChanged"]:
        report["status"] = "process_changed"
        report["matching_exit"] = sampler["matching_exit"](shell, package, pid, before)
        add_event_history(report, shell, package)
    except KeyboardInterrupt:
        report["status"] = "interrupted"
    except (RuntimeError, OSError, subprocess.TimeoutExpired):
        # Retain the observations without attaching raw adb errors or device identifiers.
        report["status"] = "device_unavailable"
    report["summary"] = phase_summary(report["samples"])
    return report


def main():
    parser = argparse.ArgumentParser(description="只读采集 Android 应用的负载和退出信息，保存到本机。")
    parser.add_argument("app", help="gallery、demo 或应用包名")
    parser.add_argument("--serial", help="多台设备时，指定 adb devices 中的序列号")
    parser.add_argument("--startup", action="store_true",
                        help="只检查当前安装包摘要和近期系统事件，适用于一打开就退出的应用")
    parser.add_argument("--output", type=Path, help="JSON 保存路径，已有文件不会被覆盖")
    parser.add_argument("--interval", type=int, default=5, help="采样间隔秒数，默认 5")
    parser.add_argument("--steps", type=int, default=3, help="每段静置的采样次数，操作段加倍")
    args = parser.parse_args()
    if args.interval < 1 or args.steps < 1:
        parser.error("--interval 和 --steps 必须为正数")
    package = APPS.get(args.app, args.app)
    output = args.output or Path(time.strftime("jalium-android-%Y%m%d-%H%M%S.json"))
    if output.exists():
        parser.error("输出文件已存在，请另选文件名。")
    shell = device_shell(args.serial)
    if args.startup:
        print("只读检查机型、版本、内存、基础 APK 摘要、退出记录和该应用的近期系统事件。")
        report = startup_snapshot(shell, package)
    else:
        print("本地报告包含机型、系统与应用版本、内存、负载、温度读数和可用的进程及退出信息。")
        report = capture(shell, package, args.interval, args.steps,
                         lambda message: print(message, flush=True))
    with output.open("x", encoding="utf-8") as stream:
        json.dump(report, stream, ensure_ascii=False, indent=2)
        stream.write("\n")
    messages = {
        "startup_snapshot": "启动检查已完成。历史事件不一定来自当前安装包，请核对发生时间。",
        "completed": "三段采样已完成。",
        "no_single_process": "找不到唯一的运行中主进程，已保留可用的版本和历史信息。",
        "process_changed": "原进程已退出或重启。请查看 matching_exit，空值表示未能关联原因。近期事件需按时间核对。",
        "device_unavailable": "设备读取中断，已保留已完成的样本。",
        "interrupted": "采样提前结束，已保留已完成的样本。",
    }
    print(messages[report["status"]], f"文件保存在 {output}")
    return 0 if report["status"] in ("completed", "startup_snapshot") else 1


if __name__ == "__main__":
    try:
        sys.exit(main())
    except (RuntimeError, OSError, ValueError, subprocess.TimeoutExpired) as error:
        sys.exit(str(error))
