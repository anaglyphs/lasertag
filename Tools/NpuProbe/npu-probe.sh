#!/bin/bash
# Tells whether an ordinary app can run a network on a connected Quest's NPU, and how fast
# XFeat runs there against the headset's CPU.
#
#   npu-probe.sh
#
# Builds and installs the probe (see build.sh for what it downloads), runs it, and prints
# its findings ending in a VERDICT line. The full logcat is kept beside them.
#
# Env: ANDROID_SERIAL picks the headset; TIMEOUT_SECONDS (300).
set -uo pipefail
cd "$(dirname "$0")"

PKG=com.anaglyph.npuprobe
TIMEOUT_SECONDS=${TIMEOUT_SECONDS:-300}
RUN_DIR="$(pwd)/out-runs/$(date +%Y%m%d-%H%M%S)"
DSP_LINES="avc: +denied.*npuprobe|adsprpc|fastrpc|cdsprpc|QnnDsp|QnnHtp|onnxruntime"

adb get-state >/dev/null || exit 1
./build.sh || exit 1
adb install -r out/npuprobe.apk >/dev/null || exit 1

# Unworn headsets sleep and stop running the panel.
adb shell am broadcast -a com.oculus.vrpowermanager.prox_close >/dev/null
trap 'adb shell am broadcast -a com.oculus.vrpowermanager.automation_disable >/dev/null' EXIT

mkdir -p "$RUN_DIR"
adb shell am force-stop $PKG
adb logcat -c
adb logcat > "$RUN_DIR/logcat.txt" &
logcat_pid=$!
adb shell am start -W -n $PKG/.ProbeActivity >/dev/null

finished=false
for second in $(seq 1 "$TIMEOUT_SECONDS"); do
    sleep 1
    if grep -q "NpuProbe: DONE" "$RUN_DIR/logcat.txt"; then finished=true; break; fi
    if [ "$second" -gt 5 ] && [ -z "$(adb shell pidof $PKG)" ]; then break; fi
done
sleep 1
kill $logcat_pid 2>/dev/null; wait $logcat_pid 2>/dev/null
adb shell am force-stop $PKG

echo "headset: $(adb shell getprop ro.product.model) Horizon OS $(adb shell getprop ro.vros.build.version), $(adb shell getprop ro.build.version.incremental)" | tee "$RUN_DIR/report.txt"
grep "NpuProbe: " "$RUN_DIR/logcat.txt" | sed 's/.*NpuProbe: //' | grep -v "^DONE$" | tee -a "$RUN_DIR/report.txt"
$finished || echo "the probe stopped before finishing (a crash inside a native library, or the timeout): the last lines above are where" | tee -a "$RUN_DIR/report.txt"

grep -E "$DSP_LINES" "$RUN_DIR/logcat.txt" > "$RUN_DIR/dsp-lines.txt"
echo "system log lines about the DSP: $(wc -l < "$RUN_DIR/dsp-lines.txt" | tr -d ' ') in $RUN_DIR/dsp-lines.txt"
grep -E "avc: +denied.*npuprobe" "$RUN_DIR/logcat.txt" | head -5
echo "logs: $RUN_DIR"
