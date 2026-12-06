#!/bin/bash
# Builds what is handed out, into build/:
#
#   QA-Recorder-Windows-<version>.zip         for colleagues: the application and the user guide
#   QA-Recorder-Windows-<version>-check.zip   for the first run on a new kind of computer: the
#                                             application, the check tool and the checklist
#
#   ./scripts/build-release.sh
#   VERSION=0.4.0 ./scripts/build-release.sh
#
# The self-check runs first; nothing is packed if it fails. Works on macOS and on Windows (Git Bash).
# The programs are not signed: Windows shows its SmartScreen warning on the first run, and the
# guide tells the user what to press.
set -euo pipefail
cd "$(dirname "$0")/.."

# The version of the build: given, or the one written in Directory.Build.props.
VERSION="${VERSION:-$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' Directory.Build.props)}"
export VERSION
APP="QA-Recorder-Windows-${VERSION}"

echo "==> Self-check"
mkdir -p build
if ! ./scripts/dotnet.sh run -c Release --project src/RecorderSelfTest > build/selftest.log 2>&1; then
    grep -E "✗|error|Провалено" build/selftest.log || tail -20 build/selftest.log
    echo "The self-check failed: nothing is packed. Full output: windows/build/selftest.log"
    exit 1
fi

echo "==> Building QA Recorder ${VERSION} for Windows"
./scripts/publish.sh > /dev/null

# A guide as one file that opens in any browser: the style sheet goes inside, the version is filled in.
guide() {
    awk -v version="$VERSION" '
        /<link rel="stylesheet" href="style.css">/ {
            print "<style>"
            while ((getline line < "docs/style.css") > 0) print line
            print "</style>"
            next
        }
        { gsub(/__VERSION__/, version); print }
    ' "docs/$1" > "$2/$1"
}

echo "==> Packing"
stage="build/stage"
user="$stage/user/QA Recorder"
check="$stage/check/QA Recorder — проверка"
mkdir -p "$user" "$check"
cp "build/QA Recorder/QARecorder.exe" "$user/"
guide "Инструкция.html" "$user"
cp "build/QA Recorder/QARecorder.exe" "build/QA Recorder/QARecorderCheck.exe" "$check/"
guide "Проверка.html" "$check"
guide "Инструкция.html" "$check"

pack() {
    ./scripts/dotnet.sh msbuild scripts/pack.proj -t:Pack -nologo -v:quiet "-p:Source=$PWD/$1" "-p:Destination=$PWD/$2"
}
pack "$stage/user" "build/${APP}.zip"
pack "$stage/check" "build/${APP}-check.zip"
rm -rf "$stage"

echo
ls -lh build/*.zip
echo
echo "Done: build/${APP}.zip          send this one to colleagues"
echo "      build/${APP}-check.zip    for the first check on Windows (see «Проверка.html» inside)"
