#!/usr/bin/env bash
# Publish and measure the native board host inside the selected VM using the
# C# VM runner's guarded measure command.
set -euo pipefail
REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../../.." && pwd)"
cd "$REPO_ROOT"
exec dotnet run --project src/OcFleet.VmRunner/OcFleet.VmRunner.csproj -c Release -- board measure "$@"
