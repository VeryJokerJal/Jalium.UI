"""Exercise the Android Release checks with in-memory APKs and recorded ELF field shapes."""

import io
from pathlib import Path
import runpy
import unittest
from unittest.mock import patch
import zipfile


check_abi = runpy.run_path(str(Path(__file__).with_name("check-release-assemblies.py")))["check_abi"]
prefix = "lib/arm64-v8a/"


def runtime(section):
    return {"DynamicSymbols": [{"Symbol": {
        "Name": {"Name": "compressed_assembly_count"}, "Section": {"Value": section}
    }}]}


class AssemblyLayoutTests(unittest.TestCase):
    def setUp(self):
        self.section = {"Name": {"Name": "payload"}, "Offset": 16384, "AddressAlignment": 16384, "Size": 2}
        self.images = {
            "libmonodroid.so": runtime(0),
            "libxamarin-app.so": runtime(7),
            "libjalium.native.so": {},
            "libaot-_Generated.dll.so": {"Sections": []},
            "lib_Jalium.UI.Android.dll.so": None,
            "lib_System.Private.CoreLib.dll.so": None,
            "lib-zh-Hans_App.resources.dll.so": None,
        }

    def check(self, payload=b"MZ"):
        def metadata(_, names, tool):
            return {name: self.images[name[len(prefix):]] or {"Sections": [{"Section": self.section}]}
                    for name in names}

        with zipfile.ZipFile(io.BytesIO(), "w") as apk:
            for name in self.images:
                apk.writestr(prefix + name, bytes(16384) + (payload if name.startswith("lib-") else b"MZ"))
            with patch.dict(check_abi.__globals__, inspect=metadata):
                return check_abi(apk, prefix, "unused")

    def test_counts_mapped_framework_and_satellite_images_only(self):
        self.assertEqual(3, self.check())

    def test_required_compression_descriptor_missing(self):
        self.images["libxamarin-app.so"] = {"DynamicSymbols": []}
        with self.assertRaisesRegex(ValueError, "compressed_assembly_count"):
            self.check()

    def test_combined_store_is_not_the_intended_layout(self):
        self.images["libassembly-store.so"] = {}
        with self.assertRaisesRegex(ValueError, "combined assembly store"):
            self.check()

    def test_missing_framework_image(self):
        del self.images["lib_System.Private.CoreLib.dll.so"]
        with self.assertRaisesRegex(ValueError, "System.Private.CoreLib"):
            self.check()

    def test_unaligned_file_or_section(self):
        for key in ("Offset", "AddressAlignment"):
            with self.subTest(key=key), patch.dict(self.section, {key: 4096}):
                with self.assertRaisesRegex(ValueError, "16 KiB"):
                    self.check()

    def test_payload_must_fit_in_the_library(self):
        for key, value in [("Size", 1), ("Size", 3), ("Offset", -16384)]:
            with self.subTest(key=key, value=value), patch.dict(self.section, {key: value}):
                with self.assertRaisesRegex(ValueError, "invalid payload range"):
                    self.check()

    def test_missing_and_duplicate_payloads(self):
        name = "lib_Jalium.UI.Android.dll.so"
        for count in [0, 2]:
            self.images[name] = {"Sections": [{"Section": self.section}] * count}
            with self.subTest(count=count), self.assertRaisesRegex(ValueError, "one payload"):
                self.check()

    def test_compressed_satellite_is_detected(self):
        with self.assertRaisesRegex(ValueError, "readable PE"):
            self.check(payload=b"XALZ")


if __name__ == "__main__":
    unittest.main()
