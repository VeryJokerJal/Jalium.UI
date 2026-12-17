"""Check an installed NuGetTest APK built with -p:JaliumAndroidLifetimeProbe=true."""

import argparse
import re
import subprocess
import time


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("serial", help="ADB serial of an unlocked Android test device")
    parser.add_argument("--rotations", type=int, default=24)
    parser.add_argument("--restarts", type=int, default=4,
                        help="close and relaunch the hosted app in the same process")
    args = parser.parse_args()
    if args.rotations < 2:
        parser.error("use at least two rotations")
    if args.restarts < 0:
        parser.error("restarts cannot be negative")

    def adb(*command):
        return subprocess.check_output(
            ["adb", "-s", args.serial, *command], text=True, timeout=45
        ).strip()

    package = "com.jalium.ui.nugettest"
    launcher = adb("shell", "cmd", "package", "resolve-activity", "--brief",
                   "-c", "android.intent.category.LAUNCHER", package).splitlines()
    if not launcher or not launcher[-1].startswith(package + "/"):
        raise RuntimeError("Install the NuGetTest Android APK before running this test")
    rotation = adb("shell", "wm", "user-rotation").split()
    if not (rotation == ["free"] or
            (len(rotation) == 2 and rotation[0] == "lock" and rotation[1] in ("0", "1", "2", "3"))):
        raise RuntimeError("Cannot read the device rotation setting")

    def start():
        adb("shell", "am", "start", "-W", "-a", "android.intent.action.MAIN",
            "-c", "android.intent.category.LAUNCHER", "-n", launcher[-1])

    def wait_for(pattern, probe_ready=False, occurrence=1):
        deadline = time.monotonic() + 30
        while time.monotonic() < deadline:
            if adb("shell", "pidof", package) != pid:
                raise RuntimeError("Test process restarted")
            logs = adb("logcat", "-d", "--pid=" + pid, "-s", "JaliumLifetime:I")
            matches = list(re.finditer(pattern, logs))
            if len(matches) >= occurrence:
                return matches[occurrence - 1]
            if probe_ready:
                adb("shell", "input", "keyevent", "KEYCODE_F10")
            time.sleep(0.25)
        raise TimeoutError(f"Missing log entry {pattern}. Check that the lifetime probe was enabled.")

    def check_survivors(total, windows):
        adb("shell", "input", "keyevent", "KEYCODE_F9")
        result = wait_for(rf"Retired IME connections passed activity={total}\b")
        print(f"PASS pid={pid} {result[0]}", flush=True)
        pattern = rf"total={total} live=(\d+) watchers=(\d+) windows=(\d+)/(\d+)"
        for attempt in (1, 2):
            adb("shell", "input", "keyevent", "KEYCODE_F12")
            result = wait_for(pattern, occurrence=attempt)
            live, watchers, current, created = map(int, result.groups())
            if (live, watchers, current, created) == (1, 0, 1, windows):
                print(f"PASS pid={pid} {result[0]}", flush=True)
                return
            # Android can still own the outgoing Activity for the end of a
            # transition. Keep the first observation and require a *new*
            # collection result. Never retry a wrong creation count, a file
            # watcher, or more than one retiring Activity/window.
            if (attempt == 1 and watchers == 0 and created == windows
                    and 1 <= live <= 2 and 1 <= current <= 2):
                print(f"PENDING pid={pid} {result[0]}", flush=True)
                continue
            raise RuntimeError(f"Unexpected retained resources: {result[0]}")

    try:
        adb("shell", "wm", "user-rotation", "lock", "0")
        adb("shell", "am", "force-stop", package)
        start()
        pid = adb("shell", "pidof", package)
        wait_for(r"created=1\b")
        wait_for(r"ready=1\b", probe_ready=True)
        for index in range(args.rotations):
            adb("shell", "wm", "user-rotation", "lock", str((index + 1) % 2))
            wait_for(rf"created={index + 2}\b")
        total = args.rotations + 1
        wait_for(rf"ready={total}\b", probe_ready=True)
        check_survivors(total, 1)
        for _ in range(args.restarts):
            adb("shell", "input", "keyevent", "KEYCODE_F11")
            wait_for(rf"finished={total}\b")
            start()
            total += 1
            wait_for(rf"created={total}\b")
            wait_for(rf"ready={total}\b", probe_ready=True)
        if args.restarts:
            check_survivors(total, 1 + args.restarts)
    finally:
        adb("shell", "wm", "user-rotation", *rotation)


if __name__ == "__main__":
    main()
