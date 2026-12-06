#!/bin/bash
# Runs the .NET SDK wherever it is installed: on PATH or as Homebrew's keg-only dotnet@10.
#   ./windows/scripts/dotnet.sh run --project windows/src/RecorderSelfTest
set -euo pipefail
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
if command -v dotnet >/dev/null 2>&1; then
  exec dotnet "$@"
fi
for prefix in /opt/homebrew/opt/dotnet@10 /usr/local/opt/dotnet@10; do
  if [[ -x "$prefix/bin/dotnet" ]]; then
    export DOTNET_ROOT="$prefix/libexec"
    exec "$prefix/bin/dotnet" "$@"
  fi
done
echo "Не найден .NET SDK 10. Установите: brew install dotnet@10" >&2
exit 1
