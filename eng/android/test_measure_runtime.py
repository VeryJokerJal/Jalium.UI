"""Host-only regression tests for the Android diagnostic sampler."""

import runpy
import unittest
from pathlib import Path
from unittest.mock import patch


sampler = runpy.run_path(str(Path(__file__).with_name("measure-runtime.py")))


def sample(stamp, ticks=None, previous=None, start=246, ps="", memory="", battery="", thermal="", low_power=""):
    def shell(cmd):
        if "meminfo" in cmd:
            return memory
        if "thermalservice" in cmd:
            return thermal
        if "battery" in cmd:
            return battery
        if cmd.startswith("settings get global low_power"):
            return low_power
        if "uptime" in cmd:
            stat = "" if ticks is None else (
                f"45 (app ) test) S 141 141 0 0 -1 1012 304 0 0 0 {ticks} 14 0 0 10 -10 28 0 {start} 0"
            )
            return f"{stamp} 12.95\n{stat}"
        if cmd.startswith("ps "):
            return ps
        raise AssertionError(cmd)

    return sampler["collect"](shell, "45", 100, previous)


class RuntimeTests(unittest.TestCase):
    def test_power_save_setting_keeps_unreadable_values_distinct_from_off(self):
        for value, expected in (("1\n", 1), ("0", 0), ("null", None), ("", None),
                                ("Permission denial: 1", None), ("2", None)):
            with self.subTest(value=value):
                _, row = sample(20, 125, low_power=value)
                self.assertEqual(row["low_power_setting"], expected)

    def test_legacy_shell_builtin_does_not_supply_its_own_start_time(self):
        def shell(cmd):
            if cmd.startswith("getconf"):
                return ""
            name = "cat" if cmd.startswith("/system/bin/cat ") else "sh"
            return f"181.82 333.07\n4062 ({name}) R 3930 4062 4062 0 -1 4194304 556 0 0 0 0 0 0 0 20 0 1 0 18181"

        self.assertEqual(sampler["clock_ticks"](shell), (100, "proc_estimate"))

    def test_old_device_clock_fallback_requires_consistent_start_time(self):
        data = "460.72 1719.46\n7085 (cat) R 7083 7083 7083 0 -1 4194304 472 0 0 0 0 0 0 0 20 0 1 0 46072"

        def clock(hz, body):
            return sampler["clock_ticks"](lambda cmd: hz if cmd.startswith("getconf") else body)

        self.assertEqual(clock("100", ""), (100, "getconf"))
        self.assertEqual(clock("", data), (100, "proc_estimate"))
        for body in ("", data.replace("46072", "45900"), data.replace("460.72", "1.00"),
                     data.replace("(cat)", "(app)")):
            self.assertEqual(clock("", body), (None, None))

    def test_process_ticks_memory_formats_and_restarts(self):
        first, initial = sample(40, 144, memory="  TOTAL:   201987")
        self.assertIsNone(initial["cpu_percent_one_core"])
        self.assertEqual(initial["pss_kib"], 201987)
        second, row = sample(50, 1344, first, memory=" TOTAL PSS: 12345 TOTAL RSS: 456789",
                             battery="temperature: -36", thermal="Thermal Status: 3")
        self.assertEqual(row["cpu_percent_one_core"], 120)
        self.assertEqual(row["pss_kib"], 12345)
        self.assertEqual(row["battery_c"], -3.6)
        self.assertEqual(row["thermal_status"], 3)
        with self.assertRaisesRegex(RuntimeError, "start time changed"):
            sample(60, 1644, second, start=321)

    def test_restricted_counters_never_turn_into_zero_cpu(self):
        first, _ = sample(30, 1500)
        second, row = sample(40, "denied", first, ps="TIME\n 00:01:50")
        self.assertIsNone(row["cpu_percent_one_core"])
        self.assertEqual(row["cpu_clock_resolution_s"], 1)
        third, row = sample(50, previous=second, ps="TIME\n 00:02:00")
        self.assertEqual(row["cpu_percent_one_core"], 100)
        _, unavailable = sample(60, previous=third)
        for key in ("cpu_percent_one_core", "cpu_clock_resolution_s", "pss_kib", "thermal_status", "battery_c"):
            self.assertIsNone(unavailable[key])

    def test_exits_filter_other_processes_and_omit_free_text(self):
        package = "com.example.ui"
        data = "".join(
            f"  ApplicationExitInfo #{i}:\n    timestamp=2026-12-12 05:06:0{i}.123 pid={i} realUid=10002\n"
            f"    process={process} reason=5 (CRASH NATIVE) subreason=0 (UNKNOWN) status=11\n"
            "    importance=100 pss=1024 description=private text trace=/private\n"
            for i, process in enumerate([package] * 6 + [package + ":child", package + ".other"])
        )
        commands = {"getprop ro.build.version.sdk": "36", "dumpsys activity exit-info " + package: data}
        result = sampler["exit_history"](commands.__getitem__, package)
        rows = result["recent_exits"]
        self.assertEqual([r["pid"] for r in rows], [5, 4, 3, 2, 1])
        self.assertEqual(rows[0]["reason"], "CRASH NATIVE")
        self.assertEqual(rows[0]["status"], 11)
        self.assertNotIn("private", str(result))

    def test_native_crash_label_keeps_android_11_parentheses(self):
        package = "com.example.ui"
        record = ("ApplicationExitInfo #0:\n  timestamp=2026-12-14 18:11:35.567 pid=2626\n"
                  "  process=com.example.ui reason=5 (APP CRASH(NATIVE)) subreason=0 (UNKNOWN)"
                  " status=11 description=private")
        history = sampler["exit_history"](lambda cmd: "30" if "getprop" in cmd else record, package)
        row, = history["recent_exits"]
        self.assertEqual(row["reason"], "APP CRASH(NATIVE)")
        self.assertEqual((row["reason_code"], row["subreason_code"], row["status"]), (5, 0, 11))
        self.assertNotIn("private", str(history))

    def test_exit_description_cannot_supply_missing_fields(self):
        record = ("ApplicationExitInfo #0: pid=31 process=com.example.ui reason=4\n"
                  "description=private status=87 subreason=8")
        history = sampler["exit_history"](lambda cmd: "30" if "getprop" in cmd else record,
                                          "com.example.ui")
        row, = history["recent_exits"]
        self.assertEqual(row["reason_code"], 4)
        self.assertIsNone(row["reason"])
        self.assertIsNone(row["status"])
        self.assertIsNone(row["subreason_code"])

    def test_unavailable_exit_history_is_not_a_clean_result(self):
        with self.assertRaisesRegex(RuntimeError, "API 30"):
            sampler["exit_history"](lambda cmd: "28", "com.example.ui")
        with self.assertRaisesRegex(RuntimeError, "No readable"):
            sampler["exit_history"](lambda cmd: "36" if "getprop" in cmd else "Permission denied", "com.example.ui")

    def test_exit_snapshot_distinguishes_empty_from_unreadable(self):
        package = "com.example.ui"
        for output, expected in [("ACTIVITY MANAGER PROCESS EXIT INFO", []), ("Permission denied", None)]:
            def shell(command):
                return "36" if "getprop" in command else output

            self.assertEqual(sampler["exit_snapshot"](shell, package), expected)
            with self.assertRaisesRegex(RuntimeError, "No readable"):
                sampler["exit_history"](shell, package)
        self.assertIsNone(sampler["exit_snapshot"](lambda _: "28", package))

    @patch("time.sleep")
    def test_delayed_exit_must_be_new_and_match_process_and_pid(self, sleep):
        package = "com.example.ui"

        def record(process, pid, second):
            return (f"  ApplicationExitInfo #0:\n    timestamp=2026-12-12 05:06:{second:02}.123 pid={pid}\n"
                    f"    process={process} reason=10 (USER REQUESTED) status=0 description=private\n")

        # An older matching PID may fall outside the five entries printed by --exit-history.
        old_data = "".join(record(package, i, i) for i in range(1, 9))
        before = sampler["exit_snapshot"](lambda cmd: "36" if "getprop" in cmd else old_data, package)
        other = record(package + ":child", 1, 10) + record(package, 22, 11)
        new = record(package, 1, 12)
        outputs = iter([other + old_data, other + old_data + new])
        result = sampler["matching_exit"](
            lambda cmd: "36" if "getprop" in cmd else next(outputs), package, "1", before)
        self.assertEqual(result["timestamp_device"], "2026-12-12 05:06:12.123")
        self.assertEqual(result["reason"], "USER REQUESTED")
        self.assertNotIn("private", str(result))
        sleep.assert_called_once()

    @patch("time.sleep")
    def test_missing_exit_timestamp_cannot_identify_a_new_record(self, sleep):
        def shell(command):
            if command.startswith("getprop"):
                return "36"
            return "ApplicationExitInfo #1:\n    pid=10 process=com.example.ui reason=4 (CRASH)"

        self.assertIsNone(sampler["matching_exit"](shell, "com.example.ui", "10", []))
        self.assertEqual(sleep.call_count, 2)
        self.assertIsNone(sampler["matching_exit"](self.fail, "com.example.ui", "10", None))

    def test_pid_change_during_read_does_not_publish_a_mixed_sample(self):
        from argparse import Namespace
        pids = iter(["111", "222"])

        def shell(command):
            if command == "lookup":
                return next(pids)
            if command.startswith("getconf"):
                return "100"
            return ""

        with patch("builtins.print") as output:
            with self.assertRaises(sampler["ProcessChanged"]):
                sampler["sample_process"](shell, Namespace(count=1, interval=1), "lookup", "111")
            output.assert_not_called()


if __name__ == "__main__":
    unittest.main()
