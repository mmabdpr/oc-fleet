#!/usr/bin/env bash
# Publish Release artifacts, seed a real demo SQLite board, and measure native
# startup, idle and 1 Hz refresh memory/CPU, and artifact/runtime footprint.
# The measurement launches the real native window, so it is only valid inside
# the disposable VM runner; the isolation guard refuses a host invocation
# before any publish or UI process starts.
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
APP_DIR="$(cd "$SCRIPT_DIR/.." && pwd)"
REPO_ROOT="$(cd "$APP_DIR/../.." && pwd)"

python3 "$SCRIPT_DIR/isolation_guard.py" --surface "measure.sh"

OUTPUT="${1:-$APP_DIR/artifacts/measurements.json}"
ARTIFACTS_DIR="${BOARD_PROTOTYPE_ARTIFACTS:-$APP_DIR/artifacts}"
PUBLISH_FD="$ARTIFACTS_DIR/publish-framework-dependent"
PUBLISH_SC="$ARTIFACTS_DIR/publish-self-contained"

case "$(uname -s)-$(uname -m)" in
    Darwin-arm64) RID="osx-arm64" ;;
    Darwin-x86_64) RID="osx-x64" ;;
    Linux-x86_64) RID="linux-x64" ;;
    Linux-aarch64) RID="linux-arm64" ;;
    *)
        echo "unsupported host for this measurement script: $(uname -s) $(uname -m)" >&2
        exit 2
        ;;
esac

TEMP_ROOT="$(mktemp -d "${TMPDIR:-/tmp}/board-prototype-measure.XXXXXX")"
cleanup() {
    rm -rf "$TEMP_ROOT"
}
trap cleanup EXIT

mkdir -p "$ARTIFACTS_DIR"
rm -rf "$PUBLISH_FD" "$PUBLISH_SC"

# RID-specific publish restores add runtime-specific transitive entries to the
# lock file. Direct that generated lock file into each project's ignored obj/
# directory so the tracked portable lock files stay unchanged.
RID_LOCK_PROP="-p:NuGetLockFilePath=obj/packages.lock.json"

echo "Publishing framework-dependent Release artifact ($RID)"
dotnet publish "$APP_DIR/BoardPrototype.Avalonia/BoardPrototype.Avalonia.csproj" \
    -c Release -r "$RID" --self-contained false -o "$PUBLISH_FD" --nologo \
    "$RID_LOCK_PROP" >/dev/null

echo "Publishing self-contained Release artifact ($RID)"
dotnet publish "$APP_DIR/BoardPrototype.Avalonia/BoardPrototype.Avalonia.csproj" \
    -c Release -r "$RID" --self-contained true -o "$PUBLISH_SC" --nologo \
    "$RID_LOCK_PROP" >/dev/null

echo "Building fixture tool and seeding demo board"
dotnet build "$APP_DIR/BoardPrototype.Fixture/BoardPrototype.Fixture.csproj" -c Release --nologo >/dev/null
ROOT="$TEMP_ROOT/oc-fleet-demo"
mkdir -p "$ROOT"
dotnet "$APP_DIR/BoardPrototype.Fixture/bin/Release/net11.0/BoardFixture.dll" --root "$ROOT"

mkdir -p "$(dirname "$OUTPUT")"
python3 "$APP_DIR/scripts/measure.py" \
    --app "$PUBLISH_FD/BoardPrototype" \
    --root "$ROOT" \
    --publish-dir "$PUBLISH_FD" \
    --self-contained-dir "$PUBLISH_SC" \
    --output "$OUTPUT"
echo "measurements written to $OUTPUT"
