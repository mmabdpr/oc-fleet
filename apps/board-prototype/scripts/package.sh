#!/usr/bin/env bash
# Package, verify, and smoke-launch board artifacts through the C# VM tool.
set -euo pipefail
REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../../.." && pwd -P)"
cd "$REPO_ROOT"
exec dotnet run --project src/OcFleet.VmRunner/OcFleet.VmRunner.csproj -c Release -- board package "$@"
