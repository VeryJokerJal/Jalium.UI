"""Exercise screen-off surface loss on an unlocked emulator with the lifetime probe APK."""

import argparse
import re
import subprocess
import time


PACKAGE = "com.jalium.ui.nugettest"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("serial", help="ADB serial of a dedicated emulator, e.g. emulator-5554")
    parser.add_argument("--cycles", type=int, default=4)
    args = parser.parse_args()
    if args.cycles < 2:
        parser.error("The Android 9 failure starts on the second wake. Use at least two cycles.")

    def adb(*cmd):
        return subprocess.check_output(["adb", "-s", args.serial, *cmd],
                                       text=True, timeout=30).strip()

    def shell(*cmd):
        return adb("shell", *cmd)

    def awake():
        return "mWakefulness=Awake" in shell("dumpsys", "power")

    def wake():
        shell("input", "keyevent", "KEYCODE_WAKEUP")
        shell("wm", "dismiss-keyguard")

    if shell("getprop", "ro.kernel.qemu") != "1" or not awake():
        parser.error("Use a dedicated, awake Android emulator with no secure screen lock.")

    api = int(shell("getprop", "ro.build.version.sdk"))
    activity = shell("cmd", "package", "resolve-activity", "--brief",
                     "-c", "android.intent.category.LAUNCHER", PACKAGE).splitlines()
    if not activity or not activity[-1].startswith(PACKAGE + "/"):
        parser.error("Install the NuGetTest APK built with JaliumAndroidLifetimeProbe=true.")
    shell("am", "start", "-S", "-W", "-a", "android.intent.action.MAIN",
          "-c", "android.intent.category.LAUNCHER", "-n", activity[-1])
    pid = shell("pidof", PACKAGE)
    if not pid.isdigit():
        raise RuntimeError("Test app did not start")

    def wait_until(condition, message, seconds=10):
        deadline = time.monotonic() + seconds
        while time.monotonic() < deadline:
            if shell("pidof", PACKAGE) != pid:
                raise RuntimeError("Test process restarted")
            if condition():
                return
            time.sleep(0.25)
        raise RuntimeError(message)

    def surface_layers():
        layers = shell("dumpsys", "SurfaceFlinger", "--list")
        return {line for line in layers.splitlines()
                if PACKAGE in line and "SurfaceView" in line and "Background for" not in line}

    def ready_count():
        logs = adb("logcat", "-d", "--pid=" + pid, "-s", "JaliumLifetime:I")
        return len(re.findall(r"\bready=1\b", logs))

    def check(cycle, retained=()):
        def has_new_surface():
            layers = surface_layers()
            return bool(layers) and layers.isdisjoint(retained)

        wait_until(lambda: awake() and has_new_surface(),
                   f"Missing SurfaceView after wake {cycle}", 30 if cycle == 0 else 10)
        start = None

        def responsive():
            nonlocal start
            if not any(PACKAGE in line and "mCurrentFocus=" in line
                       for line in shell("dumpsys", "window").splitlines()):
                return False
            if start is None:
                start = ready_count()
            elif ready_count() > start and has_new_surface():
                return True
            shell("input", "keyevent", "KEYCODE_F10")
            return False

        wait_until(responsive, f"No response from the lifetime probe after wake {cycle}")
        print(f"PASS cycle={cycle} pid={pid} surface and UI dispatcher ready", flush=True)

    check(0)
    for cycle in range(1, args.cycles + 1):
        retained = set()
        try:
            shell("input", "keyevent", "KEYCODE_SLEEP")
            if api == 27:
                # Android 8.1 can keep the old layer listed until replacement
                # on wake. Require the display to turn off and that layer to go.
                wait_until(lambda: not awake() and "Display Power: state=OFF" in shell("dumpsys", "power"),
                           "The emulator display did not turn off")
                time.sleep(1)
                retained = surface_layers()
            else:
                wait_until(lambda: not awake() and not surface_layers(),
                           "The emulator did not release the app's SurfaceView during sleep")
                time.sleep(1)
        finally:
            wake()
        check(cycle, retained)
        if retained:
            print(f"Replaced {len(retained)} layer(s) retained during sleep", flush=True)


if __name__ == "__main__":
    main()
