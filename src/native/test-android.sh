#!/usr/bin/env bash
# Build the same dual-ABI payload as the apps, then run the matching tests
# on a named device. No root access, APK installation or device settings needed.
set -euo pipefail

here="$(cd "$(dirname "$0")" && pwd)"
serial="${1:-${ANDROID_SERIAL:-}}"
if [[ -z "$serial" ]]; then
    echo "Usage: bash src/native/test-android.sh <adb-serial>" >&2
    exit 2
fi
device() { MSYS_NO_PATHCONV=1 adb -s "$serial" "$@"; }
abi="$(device shell getprop ro.product.cpu.abi | tr -d '\r')"
case "$abi" in
    arm64-v8a) rid=android-arm64 ;;
    x86_64) rid=android-x64 ;;
    *) echo "Unsupported Android test ABI: $abi" >&2; exit 1 ;;
esac

JALIUM_ANDROID_BUILD_TESTS=ON bash "$here/build-android.sh" all
tests=(jalium.native.platform.android.tests jalium.native.android.capabilities.tests
       jalium.native.vulkan.android-frame.tests jalium.native.vulkan.text-cache.tests
       jalium.native.software.android.tests)
cmake --build "$here/out/android/${JALIUM_ANDROID_NDK_VERSION:-27.2.12479018}/$abi" \
    --config Release --target "${tests[@]}" --parallel "${JALIUM_ANDROID_BUILD_JOBS:-4}"

remote="$(device shell mktemp -d /data/local/tmp/jalium.XXXXXXXX | tr -d '\r')"
[[ "$remote" =~ ^/data/local/tmp/jalium\.[a-zA-Z0-9]+$ ]] || exit 1
trap 'device shell "rm -rf $remote"' EXIT
device push "$here/out/android-package/$abi/"*.so "$remote/"
for name in "${tests[@]}"; do
    device push "$here/bin/native/$rid/Release/$name" "$remote/"
done

# Opt in only on a test device already exposing the Khronos layer. This also
# exercises Android handle wrapping, which shader validation cannot check.
if [[ "${JALIUM_ENABLE_GPU_VALIDATION:-0}" == 1 ]]; then
    result=0
    output="$(device shell "cd $remote && chmod +x jalium.native.vulkan.android-frame.tests &&
        export LD_LIBRARY_PATH=\$PWD JALIUM_ENABLE_GPU_VALIDATION=1 &&
        ./jalium.native.vulkan.android-frame.tests" 2>&1)" || result=$?
    printf '%s\n' "$output"
    if (( result != 0 )); then exit "$result"; fi
    if [[ "$output" != *"[Vulkan][validation] Android messenger installed"* ]]; then
        echo "Requested Vulkan validation layer was unavailable on $serial" >&2
        exit 1
    fi
    if [[ "$output" == *"[Vulkan][validation][ERROR]"* ]]; then exit 1; fi
    echo "PASS Android Vulkan validation layer"
fi

device shell "cd $remote && chmod +x *.tests && export LD_LIBRARY_PATH=\$PWD &&
    ./jalium.native.platform.android.tests &&
    ./jalium.native.vulkan.android-frame.tests &&
    ./jalium.native.vulkan.text-cache.tests &&
    ./jalium.native.software.android.tests &&
    ./jalium.native.android.capabilities.tests &&
    ./jalium.native.android.capabilities.tests --vulkan-first &&
    ./jalium.native.android.capabilities.tests --core-first"
