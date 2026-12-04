#!/usr/bin/env bash
# Build the Windows clipboard companion on any machine with a .NET 8+ SDK (cross-compiles to win-x64).
#   ./build.sh                 -> out/SunshineClipboard.exe       (small; needs the .NET 8 Desktop Runtime)
#   ./build.sh --self-contained -> out/SunshineClipboard.exe      (no runtime needed; much larger)
set -euo pipefail
cd "$(dirname "$0")"
self_contained=false
[[ "${1:-}" == "--self-contained" ]] && self_contained=true
rm -rf out
DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 dotnet publish SunshineClipboard.csproj -c Release -o out --nologo -v quiet \
  -p:SelfContained=$self_contained
ls -l out/SunshineClipboard.exe
