"""Exercise the local report without an attached device."""

import json
from pathlib import Path
import runpy
import shlex
import shutil
import subprocess
import unittest
from unittest.mock import patch


tool = runpy.run_path(str(Path(__file__).with_name("capture-session.py")))
package = "com.example.app"


class FakeDevice:
    def __init__(self, api=35):
        self.api = api
        self.pid = "31"
        self.tick = 0
        self.queries = []

    def __call__(self, command):
        self.queries.append(command)
        if command == "getprop ro.build.version.sdk":
            return str(self.api)
        if command == "getprop ro.build.version.release":
            return "15"
        if command == "getprop ro.product.model":
            return "Phone 1"
        if command == "pidof " + package:
            return self.pid
        if command == "dumpsys package " + package:
            return "private-path\n versionCode=108 minSdk=24\n versionName=7.0-rc.2\n"
        if command == "dumpsys activity exit-info " + package:
            other = "ApplicationExitInfo #0: pid=32 process=com.other.app reason=4 (CRASH)"
            old = ("ApplicationExitInfo #1: timestamp=2026-04-01 10:11:12 pid=31 "
                   "process=com.example.app reason=10 (USER REQUESTED) description=private-note")
            new = ("ApplicationExitInfo #2: timestamp=2026-04-02 10:11:12 pid=31 "
                   "process=com.example.app reason=3 (LOW MEMORY) description=private-note")
            return "\n".join([other, old] + ([new] if not self.pid else []))
        if command.startswith("getconf "):
            return "100"
        if command.startswith("cat /proc/uptime /proc/31/stat"):
            self.tick += 1
            fields = [0] * 20
            fields[11], fields[19] = self.tick * 12, 45
            return f"{100 + self.tick} 0.0\n31 (my app) " + " ".join(map(str, fields))
        if command == "dumpsys meminfo --local -s 31":
            return "TOTAL PSS: 10240"
        if command.startswith("dumpsys thermalservice"):
            return "Thermal Status: 1" if self.api >= 29 else ""
        if command == "dumpsys battery":
            return "status: 2\n temperature: 293"
        if command.startswith("settings get global low_power"):
            return "0"
        if command.startswith("grep ") and "/proc/meminfo" in command:
            return "MemTotal: 952264 kB\nMemAvailable: 235812 kB"
        if "logcat" in command:
            if "am_proc_died" in command:
                return "12-13 21:13:30.900 am_proc_died\nJALIUM_PROCESS_EVENTS_END"
            return "JALIUM_EVENTS_END"
        raise AssertionError(command)


class CaptureSessionTests(unittest.TestCase):
    @patch("time.sleep")
    def test_three_phases_share_one_process_and_omit_private_fields(self, sleep):
        prompts = []
        phone = FakeDevice()
        r = tool["capture"](phone, package, 5, 3, prompts.append)
        self.assertFalse(any("logcat" in q for q in phone.queries))
        self.assertEqual(("completed", 3, 12), (r["status"], len(prompts), sleep.call_count))
        self.assertEqual({"api": 35, "model": "Phone 1", "android_release": "15",
                          "version_code": 108, "version_name": "7.0-rc.2",
                          "mem_total_kib": 952264, "mem_available_kib": 235812}, r["device"])
        self.assertEqual(235812, r["samples"][0]["mem_available_kib"])
        self.assertEqual(235812, r["samples"][-1]["mem_available_kib"])
        self.assertEqual([3, 6, 3], [x["intervals"] for x in r["summary"].values()])
        self.assertEqual(12, r["summary"]["interaction"]["cpu_percent_one_core"])
        self.assertEqual(10240, r["summary"]["idle"]["peak_pss_kib"])
        self.assertEqual(29.3, r["samples"][-1]["battery_c"])
        self.assertIsNone(r["samples"][0]["cpu_percent_one_core"])
        self.assertIsNone(r["matching_exit"])
        self.assertNotIn("private-", json.dumps(r))
        self.assertNotIn("com.other.app", json.dumps(r))

    @patch("time.sleep")
    def test_missing_process_and_supported_history_are_separate(self, sleep):
        phone = FakeDevice()
        phone.pid = ""
        r = tool["capture"](phone, package, 1, 1)
        self.assertEqual("no_single_process", r["status"])
        self.assertEqual("am_proc_died", r["recent_process_events"][0]["event"])
        self.assertEqual([], r["samples"])
        self.assertEqual(2, len(r["recent_exits_before"]))
        self.assertIsNone(r["matching_exit"])
        sleep.assert_not_called()

    @patch("time.sleep")
    def test_device_exit_can_only_match_a_new_record_for_the_pid(self, sleep):
        phone = FakeDevice()
        def stop(_):
            phone.pid = ""
        r = tool["capture"](phone, package, 1, 1, stop)
        self.assertEqual("process_changed", r["status"])
        self.assertEqual(1, len(r["samples"]))
        self.assertEqual(3, r["matching_exit"]["reason_code"])
        self.assertEqual(10, r["recent_exits_before"][0]["reason_code"])

    @patch("time.sleep")
    def test_no_exit_api_does_not_block_older_devices(self, sleep):
        phone = FakeDevice(28)
        r = tool["capture"](phone, package, 1, 1, lambda message: None)
        self.assertEqual("completed", r["status"])
        self.assertIsNone(r["recent_exits_before"])
        self.assertIsNone(r["samples"][1]["thermal_status"])
        self.assertFalse(any("exit-info" in q for q in phone.queries))

    @patch("time.sleep")
    def test_disconnect_or_interruption_preserves_completed_samples(self, sleep):
        for error, status in ((KeyboardInterrupt(), "interrupted"),
                              (subprocess.TimeoutExpired("adb", 1), "device_unavailable")):
            sleep.side_effect = [None, error]
            r = tool["capture"](FakeDevice(), package, 1, 1, lambda message: None)
            self.assertEqual(status, r["status"])
            self.assertEqual(2, len(r["samples"]))
            self.assertEqual(["idle"], list(r["summary"]))

    def test_startup_snapshot_does_not_need_a_live_process_or_expose_log_messages(self):
        phone = FakeDevice(api=27)
        digest = "8a" * 32

        def shell(command):
            if command.startswith("pm path "):
                self.assertEqual("pm path " + package, command)
                return "package:/data/app/private-path/base.apk\npackage:/data/app/private-path/split.apk"
            if command.startswith("sha256sum "):
                self.assertEqual("sha256sum < /data/app/private-path/base.apk 2>/dev/null", command)
                return digest + "  -"
            if "logcat" in command:
                self.assertIn("-b events", command)
                if "wm_activity_launch_time" in command:
                    return ("12-13 21:13:31.500 activity_launch 15491\n"
                            "12-13 21:13:32.600 finish_requested\nJALIUM_ACTIVITY_EVENTS_END")
                if "am_proc_died" in command:
                    return phone(command)
                self.assertIn("cut -d, -f1-3", command)
                return "\n".join((
                    "12-13 21:13:30.748  1420  2845 I am_crash: [1420,0,com.example.app",
                    "12-13 21:13:30.750  1420  2846 I am_crash: [1420,0,com.example.app:private-process",
                    "12-13 21:13:30.760  1420  2847 I am_crash: [1420,0,com.other.app",
                    "12-13 21:13:30.780  1420  2848 I am_crash: [1420,0,com.example.app,private-message",
                    "12-13 21:13:30.880  1420  2849 I am_anr  : [0,3134,com.example.app",
                    "JALIUM_EVENTS_END"))
            return phone(command)

        result = tool["startup_snapshot"](shell, package)
        self.assertEqual("startup_snapshot", result["status"])
        self.assertEqual([
            {"device_time": "12-13 21:13:31.500", "event": "activity_launch", "duration_ms": 15491},
            {"device_time": "12-13 21:13:32.600", "event": "finish_requested"},
        ], result["recent_activity_events"])
        self.assertEqual("am_proc_died", result["recent_process_events"][0]["event"])
        self.assertEqual({"algorithm": "sha256", "digest": digest}, result["base_apk_hash"])
        self.assertIsNone(result["recent_exits_before"])
        self.assertEqual([{"device_time": "12-13 21:13:30.748", "event": "am_crash"},
                          {"device_time": "12-13 21:13:30.880", "event": "am_anr"}],
                         result["recent_problem_events"])
        self.assertFalse(any(q.startswith("pidof ") for q in phone.queries))
        self.assertNotIn("private-", json.dumps(result))
        self.assertNotIn("com.other.app", json.dumps(result))

    def test_startup_snapshot_is_best_effort_when_device_features_are_unavailable(self):
        phone = FakeDevice()
        phone.pid = ""

        def shell(command):
            if "logcat" in command:
                return "permission denied"
            if command.startswith("pm path "):
                raise subprocess.TimeoutExpired("private-command", 20)
            return phone(command)

        result = tool["startup_snapshot"](shell, package)
        self.assertIsNone(result["recent_problem_events"])
        self.assertIsNone(result["recent_process_events"])
        self.assertIsNone(result["recent_activity_events"])
        self.assertIsNone(result["base_apk_hash"])
        self.assertEqual(2, len(result["recent_exits_before"]))
        self.assertNotIn("private-", json.dumps(result))
        self.assertEqual([], tool["problem_events"](lambda _: "JALIUM_EVENTS_END", package))
        self.assertIsNone(tool["base_apk_hash"](lambda _: "package not found", package))

    @patch("time.sleep")
    def test_old_device_death_not_treated_as_crash_or_linked_to_historical_exit(self, sleep):
        phone = FakeDevice(api=28)

        def stop(_):
            phone.pid = "68"

        report = tool["capture"](phone, package, 1, 1, stop)
        self.assertEqual("process_changed", report["status"])
        self.assertIsNone(report["matching_exit"])
        self.assertIsNone(report["recent_exits_before"])
        self.assertEqual([], report["recent_problem_events"])
        self.assertEqual([{"device_time": "12-13 21:13:30.900", "event": "am_proc_died"}],
                         report["recent_process_events"])

    def test_memory_availability_is_optional_and_can_be_zero(self):
        memory = tool["system_memory"]
        self.assertEqual((None, None), memory(lambda _: "unavailable"))
        self.assertEqual((512, None), memory(lambda _: "MemTotal: 512 kB\nMemFree: 8 kB"))
        self.assertEqual((512, None), memory(lambda _: "MemTotal: 512 kB\nMemAvailable: 1024 kB"))
        self.assertEqual((512, 0), memory(lambda _: "MemTotal: 512 kB\nMemAvailable: 0 kB"))

    @unittest.skipUnless(shutil.which("sed"), "Tests the device-side filter with a local sed")
    def test_process_filter_returns_only_matching_events_without_details(self):
        # Replay the event layouts recorded on Android 9, including long
        # components, other packages, and an intentional user exit.
        entries = [
            "am_proc_start: [0,18,10001,com.example.app,activity,private-component]",
            "am_proc_died : [0,19,com.other.app,700,14]",
            "am_proc_died : [0,20,com.example.app:service,700,14]",
            "am_proc_died : [0,20,comZexampleZapp,700,14]",
            "am_kill     : [0,18,com.example.app,900,private-reason]",
            "am_proc_died: [0,18,com.example.app,200,2]",
            "am_finish_activity: [0,-43210,47,com.example.app/.Main,app-request]",
            "am_finish_activity: [0,43210,47,com.example.app2/.Main,proc died without state saved]",
            "am_finish_activity: [0,43210,47,com.example.app/.Main,proc died without state saved]",
            "am_proc_died: [0,21,com.example.app]",
        ]
        data = "\n".join(f"12-13 21:13:30.0{i:02}  1400  1424 I {tag}" for i, tag in enumerate(entries))

        def shell(command):
            filters = shlex.split(command.split(" | sed ", 1)[1].split(" | tail ", 1)[0])
            output = subprocess.run(["sed", *filters], input=data + "\nJALIUM_PROCESS_EVENTS_END\n",
                                    text=True, capture_output=True, check=True).stdout
            self.assertNotIn("private", output)
            self.assertNotIn("com.", output)
            return output

        events = tool["process_events"](shell, package)
        self.assertEqual(["am_proc_start", "am_kill", "am_proc_died", "state_not_saved", "am_proc_died"],
                         [event["event"] for event in events])
        self.assertEqual("12-13 21:13:30.008", events[3]["device_time"])

    @unittest.skipUnless(shutil.which("sed"), "Tests the device-side filter with a local sed")
    def test_mono_fatal_requires_the_target_main_process_lifetime(self):
        # An Android 9 launch can end with only am_proc_died in the event log.
        lifecycle = (
            "12-13 21:13:29.000  1300  1340 I am_proc_start: [0,18,10001,com.example.app,activity,x]",
            "12-13 21:13:29.100  1300  1340 I am_proc_start: [0,19,10001,com.example.app:service,service,x]",
            "12-13 21:13:31.000  1300  1340 I am_proc_died: [0,18,com.example.app,0,2]",
            "12-13 21:13:32.000  1300  1340 I am_proc_start: [0,20,10001,com.example.app,activity,x]",
            "12-13 21:13:33.000  1300  1340 I am_proc_died: [0,20,com.example.app,0,2]",
        )

        def fatal(when, pid, name):
            return (f"12-13 21:13:{when} {pid:5d}  1112 F mono-rt : "
                    f"[ERROR] FATAL UNHANDLED EXCEPTION: {name}: private-message")

        runtime = (
            fatal("28.900", 18, "System.TimeoutException"),  # before the target launch
            fatal("30.200", 19, "System.TimeoutException"),  # child process
            fatal("30.201", 118, "System.OutOfMemoryException"),
            fatal("30.202", 18, "System.OutOfMemoryException").replace(" F ", " I "),
            fatal("30.203", 18, "System.OutOfMemoryException").replace("mono-rt", "other"),
            fatal("30.204", 18, "System.TimeoutException"),
            fatal("32.100", 18, "System.OutOfMemoryException"),  # reuse while PID 20 is live
            fatal("32.200", 20, "System.OutOfMemoryException"),
        )

        def shell(command):
            if "am_crash" in command:
                return "JALIUM_EVENTS_END"
            if "wm_activity_launch_time" in command:
                return "JALIUM_ACTIVITY_EVENTS_END"
            if "am_proc_died" in command:
                lines, marker = lifecycle, "JALIUM_PROCESS_EVENTS_END"
            else:
                self.assertIn("-b main", command)
                self.assertIn("-s mono-rt:F", command)
                lines, marker = runtime, "JALIUM_MANAGED_EVENTS_END"
            filters = shlex.split(command.split(" | sed ", 1)[1].split(" | tail ", 1)[0])
            output = subprocess.run(["sed", *filters], input="\n".join((*lines, marker, "")),
                                    text=True, capture_output=True, check=True).stdout
            self.assertNotIn("private", output)
            self.assertNotIn("Exception", output)
            self.assertNotIn("com.", output)
            self.assertNotIn(" 19 ", output)
            self.assertNotIn(" 118 ", output)
            return output

        result = {}
        tool["add_event_history"](result, shell, package)
        self.assertEqual([], result["recent_problem_events"])
        self.assertEqual([{"device_time": "12-13 21:13:30.204", "event": "mono_timeout"},
                          {"device_time": "12-13 21:13:32.200", "event": "mono_out_of_memory"}],
                         result["recent_managed_events"])
        self.assertEqual(4, len(result["recent_process_events"]))
        self.assertNotIn('"pid"', json.dumps(result))
        runtime = (fatal("30.205", 18, "Private.CustomException"),)
        tool["add_event_history"](result, shell, package)
        self.assertEqual([{"device_time": "12-13 21:13:30.205", "event": "mono_unhandled"}],
                         result["recent_managed_events"])

    def test_mono_filter_skips_incomplete_or_ambiguous_lifetimes(self):
        read = tool["managed_events"]
        start = {"event": "am_proc_start", "device_time": "12-13 21:13:30.700", "pid": "42"}
        end = {"event": "am_proc_died", "device_time": "12-13 21:13:31.100", "pid": "42"}
        for rows in (None, [], [start], [end], [end, start], [start, dict(end, pid="142")],
                     [start, dict(end, device_time="12-13 21:13:30.600")]):
            self.assertIsNone(read(self.fail, rows))
        self.assertIsNone(read(lambda _: "permission denied", [start, end]))
        rows = ["12-13 21:13:30.720 42 mono_unhandled private-message",
                "12-13 21:13:30.720 42 custom_fault", "12-13 21:13:30.720 142 mono_timeout",
                "12-13 21:13:30.600 42 mono_timeout", "JALIUM_MANAGED_EVENTS_END"]
        self.assertEqual([], read(lambda _: "\n".join(rows), [start, end]))

    def test_mono_log_timeout_keeps_other_history(self):
        def shell(command):
            if "am_crash" in command:
                return "JALIUM_EVENTS_END"
            if "am_proc_died" in command:
                return ("12-13 21:13:30.700 am_proc_start 42\n"
                        "12-13 21:13:31.100 am_proc_died 42\nJALIUM_PROCESS_EVENTS_END")
            raise subprocess.TimeoutExpired("adb", 1)

        report = {}
        tool["add_event_history"](report, shell, package)
        self.assertIsNone(report["recent_managed_events"])
        self.assertIsNone(report["recent_activity_events"])
        self.assertEqual(2, len(report["recent_process_events"]))
        self.assertNotIn('"pid"', json.dumps(report))

    @unittest.skipUnless(shutil.which("sed"), "Tests the device-side filter with a local sed")
    def test_activity_filter_preserves_duration_without_component_or_exit_details(self):
        entries = [
            "am_activity_launch_time: [0,66245554,com.example.app/private.Activity,15491,15503]",
            "am_finish_activity: [0,123907727,6,com.example.app/private.Activity,app-request]",
            "wm_activity_launch_time: [10,-355,com.example.app/.private,0]",
            "wm_finish_activity: [10,-355,9,com.example.app/.private,app-request]",
            "am_finish_activity: [0,42,6,com.example.app/private,proc died without state saved]",
            "wm_finish_activity: [0,42,6,com.example.app/private,app-request-private]",
            "am_activity_launch_time: [0,4,com.example.app.extra/private,100,100]",
            "am_activity_launch_time: [0,4,comXexampleXapp/private,200,200]",
            "wm_activity_launch_time: [0,4,com.example.app/private,33,private]",
            "wm_activity_launch_time: [0,4,com.example.app/private,-44]",
            "am_finish_activity: [0,4,6,com.other.app/private,app-request]",
        ]
        lines = [f"12-15 16:38:34.{i:03d}  1686  1709 I {row}" for i, row in enumerate(entries)]

        def shell(command):
            self.assertIn("logcat -b events", command)
            for tag in ("am_activity_launch_time", "wm_activity_launch_time",
                        "am_finish_activity", "wm_finish_activity"):
                self.assertIn(tag + ":I", command)
            filters = shlex.split(command.split(" | sed ", 1)[1].split(" | tail ", 1)[0])
            output = subprocess.run(["sed", *filters], input="\n".join((*lines, "JALIUM_ACTIVITY_EVENTS_END", "")),
                                    text=True, capture_output=True, check=True).stdout
            self.assertNotIn("private", output)
            self.assertNotIn("com.", output)
            self.assertNotIn("66245554", output)
            self.assertNotIn("15503", output)
            return output

        rows = tool["activity_events"](shell, package)
        self.assertEqual(
            [("activity_launch", 15491), ("finish_requested", None),
             ("activity_launch", 0), ("finish_requested", None)],
            [(row["event"], row.get("duration_ms")) for row in rows])
        self.assertEqual("12-15 16:38:34.000", rows[0]["device_time"])
        self.assertEqual({"event", "device_time"}, set(rows[1]))

    def test_activity_values_are_optional_bounded_and_validated(self):
        read = tool["activity_events"]
        end = "JALIUM_ACTIVITY_EVENTS_END"
        self.assertIsNone(read(lambda _: "permission denied", package))
        self.assertEqual([], read(lambda _: end, package))
        stamp = "2026-12-15 16:44:54.967 "
        bad = ["activity_launch", "activity_launch -42", "activity_launch 1234567890123",
               "activity_launch 3 private", "finish_requested 4", "finish_requested private"]
        lines = [stamp + "activity_launch " + str(i) for i in range(8)]
        data = "\n".join(lines + [stamp + b for b in bad] + [end])
        self.assertEqual([3, 4, 5, 6, 7], [r["duration_ms"] for r in read(lambda _: data, package)])

    def test_process_history_is_bounded_and_unreadable_is_different_from_empty(self):
        record = tool["process_events"]
        self.assertIsNone(record(lambda _: "denied", package))
        self.assertEqual([], record(lambda _: "JALIUM_PROCESS_EVENTS_END", package))
        rows = [f"2026-12-13 21:13:30.00{i} am_proc_died" for i in range(7)]
        rows += ["12-13 21:13:35.010 am_kill private-message", "JALIUM_PROCESS_EVENTS_END"]
        events = record(lambda _: "\n".join(rows), package)
        self.assertEqual(5, len(events))
        self.assertEqual("2026-12-13 21:13:30.002", events[0]["device_time"])

    def test_startup_snapshot_recognizes_older_toolboxes(self):
        def shell(command):
            if command.startswith("pm path "):
                return "package:/data/app/example/base.apk"
            if command.startswith("sha256sum "):
                return ""
            self.assertEqual("sha1sum < /data/app/example/base.apk 2>/dev/null", command)
            return "A" * 40 + "  -"

        self.assertEqual({"algorithm": "sha1", "digest": "a" * 40},
                         tool["base_apk_hash"](shell, package))

    def test_startup_snapshot_validates_package_before_reading_anything(self):
        with self.assertRaises(ValueError):
            tool["startup_snapshot"](self.fail, "com.example app")

    def test_checks_package_before_running_commands(self):
        with self.assertRaises(ValueError):
            tool["capture"](self.fail, "com.example;echo", 1, 1)

    @patch("subprocess.run")
    def test_requires_a_unique_device_and_allows_remote_pidof_to_return_empty(self, run):
        run.return_value = subprocess.CompletedProcess([], 0, "List of devices attached\na device\nb device", "")
        with self.assertRaises(RuntimeError):
            tool["device_shell"](None)
        run.return_value = subprocess.CompletedProcess([], 0, "List of devices attached\na device\n", "")
        shell = tool["device_shell"](None)
        run.return_value = subprocess.CompletedProcess([], 1, "", "")
        self.assertEqual("", shell("pidof com.example.app"))
        run.return_value = subprocess.CompletedProcess([], 1, "", "adb: device disconnected")
        with self.assertRaises(RuntimeError):
            shell("pidof com.example.app")

    def test_summary_weights_intervals_and_does_not_replace_missing_values_with_zero(self):
        result = tool["phase_summary"]([
            {"phase": "idle", "interval_s": 2, "cpu_percent_one_core": 40, "pss_kib": 7},
            {"phase": "idle", "interval_s": 6, "cpu_percent_one_core": 0, "pss_kib": None},
            {"phase": "settle", "interval_s": 1, "cpu_percent_one_core": None, "pss_kib": None},
        ])
        self.assertEqual(10, result["idle"]["cpu_percent_one_core"])
        self.assertIsNone(result["settle"]["cpu_percent_one_core"])
        self.assertIsNone(result["settle"]["peak_pss_kib"])


if __name__ == "__main__":
    unittest.main()
