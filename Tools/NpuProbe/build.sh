#!/bin/bash
# Builds out/npuprobe.apk with the plain SDK tools (no Gradle).
#
# The first build downloads ONNX Runtime's Qualcomm package (and the Qualcomm runtime it
# names) from Maven Central into deps/, about 100 MB. Without it the APK only holds the
# device checks, which hint at the answer but cannot settle it.
#
# Env: ORT_VERSION (1.22.0) picks the package; NPU_PROBE_OFFLINE=1 skips the download.
set -euo pipefail
cd "$(dirname "$0")"

SDK="${ANDROID_HOME:-$HOME/Library/Android/sdk}"
BUILD_TOOLS="$SDK/build-tools/$(ls "$SDK/build-tools" | sort -V | tail -1)"
ANDROID_JAR="$SDK/platforms/android-34/android.jar"
KEYSTORE="$HOME/.android/debug.keystore"
MAVEN=https://repo1.maven.org/maven2
ORT_VERSION="${ORT_VERSION:-1.22.0}"
ORT_ARTIFACT=onnxruntime-android-qnn
ORT_URL="$MAVEN/com/microsoft/onnxruntime/$ORT_ARTIFACT"
XFEAT_MODEL=../../Assets/Anaglyph/XR/VisualLocalization/Resources/XFeat/xfeat_dense.onnx
ABI=arm64-v8a

fetch() {
    local url=$1 file=$2
    [ -f "$file" ] && return 0
    echo "downloading $url"
    curl -fL --connect-timeout 10 -o "$file.part" "$url" && mv "$file.part" "$file"
}

unpack() {
    local aar=$1 into="deps/unpacked/$(basename "$1" .aar)"
    [ -d "$into" ] || { mkdir -p "$into" && unzip -q -o "$aar" -d "$into"; }
}

fetch_onnx_runtime() {
    mkdir -p deps
    local aar="deps/$ORT_ARTIFACT-$ORT_VERSION.aar" pom="deps/$ORT_ARTIFACT-$ORT_VERSION.pom"
    if ! fetch "$ORT_URL/$ORT_VERSION/$ORT_ARTIFACT-$ORT_VERSION.aar" "$aar" || ! fetch "$ORT_URL/$ORT_VERSION/$ORT_ARTIFACT-$ORT_VERSION.pom" "$pom"; then
        echo "could not download $ORT_ARTIFACT $ORT_VERSION; versions on Maven Central:"
        curl -fsL --connect-timeout 10 "$ORT_URL/maven-metadata.xml" | grep -o "<version>[^<]*" | sed 's/<version>/  /' || echo "  (Maven Central unreachable)"
        return 1
    fi
    unpack "$aar"

    # newer packages leave Qualcomm's libraries to a package of their own
    local qualcomm_version
    qualcomm_version=$(tr -d '\n' < "$pom" | sed -n 's/.*<artifactId>qnn-runtime<\/artifactId>[^<]*<version>\[*\([^]<]*\).*/\1/p')
    if [ -n "$qualcomm_version" ]; then
        local qualcomm_aar="deps/qnn-runtime-$qualcomm_version.aar"
        fetch "$MAVEN/com/qualcomm/qti/qnn-runtime/$qualcomm_version/qnn-runtime-$qualcomm_version.aar" "$qualcomm_aar" || return 1
        unpack "$qualcomm_aar"
    fi
}

with_network_stage=true
if [ "${NPU_PROBE_OFFLINE:-0}" = 1 ] || ! fetch_onnx_runtime; then
    with_network_stage=false
    echo "building WITHOUT the network stage: device checks only"
fi

rm -rf out && mkdir -p out/classes out/assets "out/apk/lib/$ABI"
python3 make_tiny_model.py out/assets/tiny_conv.onnx
cp "$XFEAT_MODEL" out/assets/

sources=$(find src -name '*.java')
classpath="$ANDROID_JAR"
library_jars=()
if $with_network_stage; then
    sources="$sources $(find src-ort -name '*.java')"
    for jar in deps/unpacked/*/classes.jar; do
        unzip -l "$jar" | grep -q '\.class$' || continue
        library_jars+=("$jar")
        classpath="$classpath:$jar"
    done
    cp deps/unpacked/*/jni/$ABI/*.so "out/apk/lib/$ABI/"
    if ! ls "out/apk/lib/$ABI" | grep -q "^libQnnHtp.so$"; then
        echo "the downloaded packages hold no libQnnHtp.so: try another ORT_VERSION"
        exit 1
    fi
fi

javac --release 11 -classpath "$classpath" -d out/classes $sources
"$BUILD_TOOLS/d8" --min-api 29 --lib "$ANDROID_JAR" --output out/apk $(find out/classes -name '*.class') ${library_jars[@]+"${library_jars[@]}"}
"$BUILD_TOOLS/aapt2" link -o out/unsigned.apk -I "$ANDROID_JAR" --manifest AndroidManifest.xml -A out/assets
(cd out/apk && zip -q -r ../unsigned.apk .)
"$BUILD_TOOLS/zipalign" -f 4 out/unsigned.apk out/aligned.apk
"$BUILD_TOOLS/apksigner" sign --ks "$KEYSTORE" --ks-pass pass:android --out out/npuprobe.apk out/aligned.apk
echo "built $(pwd)/out/npuprobe.apk ($(du -h out/npuprobe.apk | cut -f1))"
