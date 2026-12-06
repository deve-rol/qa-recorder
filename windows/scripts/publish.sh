#!/bin/bash
# Builds the two programs for Windows into build/QA Recorder/:
#   QARecorder.exe       the application
#   QARecorderCheck.exe  the check tool: run it first on a new computer
# Each is one file that needs no .NET installed; 64-bit Windows 10 (2004+) or 11.
# Works on macOS and on Windows (Git Bash). For a zip to hand out use build-release.sh.
#
#   ./scripts/publish.sh
#   VERSION=0.4.0 ./scripts/publish.sh
set -euo pipefail
cd "$(dirname "$0")/.."

out="build/QA Recorder"
version=()
if [[ -n "${VERSION:-}" ]]; then version=("-p:Version=$VERSION"); fi
rm -rf build
for project in QARecorder RecorderCheck; do
    ./scripts/dotnet.sh publish "src/$project" -c Release -r win-x64 --self-contained true \
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
        -p:EnableCompressionInSingleFile=true -p:DebugType=embedded \
        ${version[@]+"${version[@]}"} -o "$out" --nologo -v quiet
done

ls -lh "$out"
