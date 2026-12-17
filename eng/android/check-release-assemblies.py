"""Check mapped .NET assemblies in the Gallery and AndroidDemo Release APKs."""

import argparse
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import tempfile
import zipfile


def find_readelf():
    for key in ("ANDROID_NDK_ROOT", "ANDROID_NDK_HOME"):
        if os.environ.get(key):
            root = Path(os.environ[key]) / "toolchains/llvm/prebuilt"
            name = "llvm-readelf.exe" if os.name == "nt" else "llvm-readelf"
            for tool in root.glob("*/bin/" + name):
                if tool.is_file():
                    return str(tool.resolve())
    return shutil.which("llvm-readelf")


def inspect(apk, names, tool):
    # Short, generated names keep the command line small, including on Windows.
    with tempfile.TemporaryDirectory() as directory:
        files = {f"{i}.so": name for i, name in enumerate(names)}
        for filename, name in files.items():
            with apk.open(name) as src, (Path(directory) / filename).open("wb") as dest:
                shutil.copyfileobj(src, dest)
        result = subprocess.check_output(
            [tool, "--elf-output-style=JSON", "--sections", "--dyn-syms", *files],
            cwd=directory)
        entries = {files[item["FileSummary"]["File"]]: item for item in json.loads(result)}
        if entries.keys() != set(names):
            raise ValueError("Incomplete ELF metadata")
        return entries


def compression_symbol(entry):
    for item in entry["DynamicSymbols"]:
        symbol = item["Symbol"]
        if symbol["Name"]["Name"] == "compressed_assembly_count":
            return "defined" if symbol["Section"]["Value"] else "undefined"
    return None


def check_abi(apk, prefix, tool):
    names = [name for name in apk.namelist() if name.startswith(prefix)]
    if len(set(names)) != len(names):
        raise ValueError(f"{prefix} contains duplicate entries")
    assemblies = [name for name in names if re.fullmatch(r"lib(?:-[\w-]+)?_.+\.dll\.so", Path(name).name)]
    runtime, config = prefix + "libmonodroid.so", prefix + "libxamarin-app.so"
    entries = inspect(apk, [runtime, config, *assemblies], tool)
    if compression_symbol(entries[runtime]) == "undefined" and compression_symbol(entries[config]) != "defined":
        raise ValueError(f"{config} must export compressed_assembly_count for this runtime")
    if prefix + "libassembly-store.so" in names:
        raise ValueError(f"{prefix} uses a combined assembly store")
    for required in ("Jalium.UI.Android", "System.Private.CoreLib"):
        if prefix + "lib_" + required + ".dll.so" not in entries:
            raise ValueError(f"{prefix} missing mapped assembly {required}")
    for name in assemblies:
        sections = [item["Section"] for item in entries[name]["Sections"]
                    if item["Section"]["Name"]["Name"] == "payload"]
        if len(sections) != 1:
            raise ValueError(f"{name} must contain one payload")
        offset = sections[0]["Offset"]
        size = sections[0]["Size"]
        alignment = sections[0]["AddressAlignment"]
        if offset < 0 or size < 2 or offset + size > apk.getinfo(name).file_size:
            raise ValueError(f"{name} has an invalid payload range")
        if offset % 16384 or alignment < 16384 or alignment % 16384:
            raise ValueError(f"{name} payload is not 16 KiB aligned")
        with apk.open(name) as file:
            file.seek(offset)
            if file.read(2) != b"MZ":
                raise ValueError(f"{name} does not contain a directly readable PE image")
    return len(assemblies)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("apk", nargs="+", type=Path)
    parser.add_argument("--readelf", default=find_readelf(), help="Path to the Android NDK llvm-readelf")
    args = parser.parse_args()
    if not args.readelf:
        parser.error("Set ANDROID_NDK_ROOT or supply --readelf")
    tool = shutil.which(args.readelf) or str(Path(args.readelf).resolve())
    for path in args.apk:
        try:
            with zipfile.ZipFile(path) as apk:
                abis = sorted({name.split("/")[1] for name in apk.namelist()
                               if name.startswith("lib/") and name.endswith(".so")})
                if not abis:
                    raise ValueError("No native libraries")
                for abi in abis:
                    count = check_abi(apk, "lib/" + abi + "/", tool)
                    print(f"{path.name} {abi} OK ({count} mapped assemblies)")
        except (KeyError, ValueError, OSError, zipfile.BadZipFile, subprocess.CalledProcessError) as error:
            parser.error(f"{path}: {error}")


if __name__ == "__main__":
    main()
