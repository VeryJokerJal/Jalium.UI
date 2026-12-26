"""Check that a hidden AndroidDemo editor stays off screen after surface recreation."""

import argparse
import re
import shlex
import subprocess
import time

PACKAGE = "com.jalium.ui.androiddemo"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("serial", help="Dedicated, unlocked 720x1360 emulator at 280 dpi")
    args = parser.parse_args()
    adb = ["adb", "-s", args.serial]

    def shell(command):
        return subprocess.check_output(adb + ["shell", command], text=True, timeout=30).strip()

    def wait_for(condition, message):
        deadline = time.monotonic() + 12
        while time.monotonic() < deadline:
            if condition():
                return
            time.sleep(0.2)
        raise RuntimeError(message)

    def awake():
        return "mWakefulness=Awake" in shell("dumpsys power")

    def keyboard():
        return "mInputShown=true" in shell("dumpsys input_method | grep mInputShown")

    def focused():
        return PACKAGE in shell("dumpsys window | grep mCurrentFocus=")

    def layer():
        names = [line.removeprefix("RequestedLayerState{").split(" parentId=")[0].rstrip("}")
                 for line in shell("dumpsys SurfaceFlinger --list").splitlines()
                 if PACKAGE in line and "SurfaceView" in line]
        return next((name for name in names if "BLAST" in name), names[-1] if names else None)

    if shell("getprop ro.kernel.qemu") != "1" or not awake():
        parser.error("Use an awake test emulator without a secure screen lock.")
    if (shell("wm size") != "Physical size: 720x1360" or
            shell("wm density") != "Physical density: 280"):
        parser.error("These form gestures require a 720x1360 emulator at 280 dpi.")
    resolved = shell(f"cmd package resolve-activity --brief -c android.intent.category.LAUNCHER {PACKAGE}")
    activity = resolved.splitlines()[-1] if resolved else ""
    if not re.fullmatch(re.escape(PACKAGE) + r"/[\w.$]+", activity):
        parser.error("Install the AndroidDemo APK before running this test.")
    launch = f"-a android.intent.action.MAIN -c android.intent.category.LAUNCHER -n {shlex.quote(activity)}"
    shell(f"am start -S -W {launch}")
    wait_for(lambda: focused() and layer(), "AndroidDemo did not start")
    pid = shell(f"pidof {PACKAGE}")

    def sample(phase, visible):
        wait_for(lambda: focused() and layer(), "Editor surface did not return")
        # Let the swipe settle and the temporary scrollbar finish fading.
        time.sleep(6)
        name = layer()
        if not name or not pid.isdigit() or shell(f"pidof {PACKAGE}") != pid or keyboard():
            raise RuntimeError(f"{phase}: expected the same process, surface and closed keyboard")

        def latest():
            lines = shell("dumpsys SurfaceFlinger --latency " + shlex.quote(name))
            return {int(fields[1]) for line in lines.splitlines() if len(fields := line.split()) == 3
                    and fields[1].isdigit() and 0 < int(fields[1]) < 2**62}

        previous = latest()
        if not previous:
            raise RuntimeError(f"{phase}: SurfaceFlinger timestamps unavailable")
        time.sleep(5)
        presented = latest()
        if not presented or layer() != name or not focused() or shell(f"pidof {PACKAGE}") != pid:
            raise RuntimeError(f"{phase}: lost the test process or its drawing surface")
        count = sum(t > max(previous) for t in presented)
        print(f"{phase} pid={pid} frames={count}", flush=True)
        if (visible and count < 5) or (not visible and count):
            raise RuntimeError(f"{phase}: unexpected caret activity with visible={visible}")

    time.sleep(3)
    shell("input tap 293 1060")
    wait_for(keyboard, "Enable the emulator's on-screen keyboard and check the form layout")
    shell("input text 1357924; sleep 1; input keyevent KEYCODE_BACK")
    wait_for(lambda: not keyboard(), "Keyboard did not close")
    sample("focused", True)
    shell("input swipe 24 1140 24 210 427; sleep 1.5; input swipe 24 1129 24 227 511")
    sample("scrolled away", False)

    shell("input keyevent KEYCODE_HOME")
    wait_for(lambda: not focused() and not layer(), "Home did not detach the app surface")
    shell(f"am start -W {launch}")
    sample("resumed", False)
    try:
        shell("input keyevent KEYCODE_SLEEP")
        wait_for(lambda: not awake() and not layer(), "Sleep did not detach the app surface")
    finally:
        shell("input keyevent KEYCODE_WAKEUP; sleep 0.6; wm dismiss-keyguard")
    sample("woke up", False)
    shell("input swipe 24 209 24 1190 427; sleep 1.5; input swipe 24 212 24 1190 422")
    sample("visible again", True)


if __name__ == "__main__":
    main()
