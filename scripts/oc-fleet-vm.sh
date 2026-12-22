#!/usr/bin/env bash
# Thin entry point for the C# VM runner and guard tool.
set -euo pipefail
REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$REPO_ROOT"
exec dotnet run --project src/OcFleet.VmRunner/OcFleet.VmRunner.csproj -c Release -- "$@"
