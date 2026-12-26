#!/usr/bin/env python3
"""Build and run the bounded macOS/Metal frame-pacing hardware probe."""
from __future__ import annotations

import argparse
import json
import os
from pathlib import Path
import platform
import signal
import subprocess
import sys


def run(command: list[str], *, cwd: Path, log: Path, timeout: int,
        environment: dict[str, str] | None = None) -> None:
    with log.open("w", encoding="utf-8") as stream:
        process = subprocess.Popen(command, cwd=cwd, env=environment,
                                   stdout=stream, stderr=subprocess.STDOUT,
                                   start_new_session=True)
        try:
            code = process.wait(timeout=timeout)
        except subprocess.TimeoutExpired:
            os.killpg(process.pid, signal.SIGTERM)
            try:
                process.wait(timeout=5)
            except subprocess.TimeoutExpired:
                os.killpg(process.pid, signal.SIGKILL)
                process.wait()
            raise RuntimeError(f"Timed out after {timeout}s; see {log}") from None
    if code:
        raise RuntimeError(f"Command exited {code}; see {log}")


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--no-build", action="store_true", help="Reuse this checkout's existing probe build")
    parser.add_argument("--build-only", action="store_true", help="Build the host and bridge without opening the probe window")
    parser.add_argument("--allow-newer-xcode", action="store_true",
                        help="Use the documented local experiment override for this build only; not strict release qualification")
    parser.add_argument("--max-fps", type=int, help="Optional process-local power-policy cap for a comparison run")
    parser.add_argument("--output", type=Path, help="Result JSON; default artifacts/high-refresh-validation/frame-pacing-auto.json")
    options = parser.parse_args()
    if sys.platform != "darwin":
        parser.error("The presentation probe needs a macOS desktop session and Metal.")
    if options.max_fps is not None and not 10 <= options.max_fps <= 1000:
        parser.error("--max-fps must be between 10 and 1000")

    root = Path(__file__).resolve().parents[2]
    result_root = root / "artifacts/high-refresh-validation"
    result_root.mkdir(parents=True, exist_ok=True)
    build_root = root / "artifacts/high-refresh-probe-build"
    bridge = result_root / "libjalium_frame_pacing_probe.dylib"
    suffix = "auto" if options.max_fps is None else str(options.max_fps)
    output = (options.output or result_root / f"frame-pacing-{suffix}.json").resolve()
    output.parent.mkdir(parents=True, exist_ok=True)
    host = root / "tests/Jalium.UI.MacOS.HostSmoke"
    rid = "osx-arm64" if platform.machine() == "arm64" else "osx-x64"

    if not options.no_build:
        run(["xcrun", "--sdk", "macosx", "clang++", "-std=c++20", "-fobjc-arc",
             "-dynamiclib", str(host / "FramePacingPresentationProbe.mm"),
             "-framework", "AppKit", "-framework", "Metal", "-framework", "QuartzCore",
             "-o", str(bridge)], cwd=root, log=result_root / "frame-pacing-bridge-build.log", timeout=60)
        build = ["dotnet", "build", str(host / "Jalium.UI.MacOS.HostSmoke.csproj"),
             "-c", "Release", "-r", rid, f"-p:JaliumBuildRoot={build_root}",
             "-p:BuildJaliumNativeProjects=false", "-p:BuildJaliumNativeStaticProjects=false",
             "-p:UseSharedCompilation=false", "-m:1", "--disable-build-servers"]
        if options.allow_newer_xcode:
            build.append("-p:ValidateXcodeVersion=false")
        build_log = "frame-pacing-managed-build-experiment.log" if options.allow_newer_xcode else "frame-pacing-managed-build.log"
        run(build, cwd=root, log=result_root / build_log, timeout=600)
        (result_root / "frame-pacing-build-mode.json").write_text(json.dumps({
            "configuration": "Release", "allowNewerXcode": options.allow_newer_xcode,
            "strictXcodeValidation": not options.allow_newer_xcode,
        }), encoding="utf-8")

    candidates = list((build_root / "bin/Jalium.UI.MacOS.HostSmoke/Release").glob(
        "**/Jalium.UI.MacOS.HostSmoke.app/Contents/MacOS/Jalium.UI.MacOS.HostSmoke"))
    if len(candidates) != 1 or not bridge.is_file():
        raise RuntimeError("Build the probe first; exactly one app bundle and the instrumentation dylib are required.")
    if options.build_only:
        print(json.dumps({"app": str(candidates[0]), "bridge": str(bridge)}))
        return 0
    environment = os.environ.copy()
    inherited_vsync_override = environment.pop("JALIUM_DISABLE_VSYNC", None)
    inherited_async_present_override = environment.pop("JALIUM_MACOS_ASYNC_PRESENT", None)
    environment["JALIUM_FRAME_PACING_OUTPUT"] = str(output)
    environment["JALIUM_FRAME_PACING_BRIDGE"] = str(bridge)
    environment.pop("JALIUM_FRAME_PACING_MAX_FPS", None)
    if options.max_fps is not None:
        environment["JALIUM_FRAME_PACING_MAX_FPS"] = str(options.max_fps)
    output.unlink(missing_ok=True)
    run([str(candidates[0]), "--frame-pacing"], cwd=root,
        log=result_root / f"frame-pacing-{suffix}.log", timeout=60, environment=environment)
    report = json.loads(output.read_text(encoding="utf-8"))
    phase_vsync = [line.removeprefix("JALIUM_FRAME_PACING_VSYNC ") == "1"
                   for line in (result_root / f"frame-pacing-{suffix}.log").read_text(encoding="utf-8").splitlines()
                   if line.startswith("JALIUM_FRAME_PACING_VSYNC ")]
    report["executionConditions"] = {
        "sceneSize": {"width": 900, "height": 560},
        "renderingEngine": "Impeller",
        "maximumFpsPolicy": options.max_fps,
        "comparison": "Same current binary and scene; optional process-local FPS cap, not a previous source revision",
        "JALIUM_DISABLE_VSYNC": None,
        "inheritedDisableVsyncOverrideRemoved": inherited_vsync_override,
        "JALIUM_MACOS_ASYNC_PRESENT": None,
        "inheritedAsyncPresentOverrideRemoved": inherited_async_present_override,
        "nativeDisplaySyncEnabledByPhase": phase_vsync,
        "build": json.loads((result_root / "frame-pacing-build-mode.json").read_text(encoding="utf-8")),
    }
    if len(phase_vsync) != len(report["Phases"]) or not all(phase_vsync):
        report["succeeded"] = False
        report["executionConditionError"] = "Every phase must report CAMetalLayer.displaySyncEnabled=true."
    output.write_text(json.dumps(report, indent=2, ensure_ascii=False), encoding="utf-8")
    print(json.dumps({"output": str(output), "succeeded": report["succeeded"],
                      "backend": report["backend"], "phases": report["Phases"]},
                     indent=2, ensure_ascii=False))
    return 0 if report["succeeded"] else 1


if __name__ == "__main__":
    try:
        raise SystemExit(main())
    except (OSError, RuntimeError) as error:
        print(str(error), file=sys.stderr)
        raise SystemExit(1)
