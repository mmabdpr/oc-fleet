#!/usr/bin/env bash
# Build the prototype, seed a real demo SQLite board, launch the native window,
# and verify the ready signal and rendered screenshot. This is the documented
# true external-boundary integration check for the native host adapter.
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
APP_DIR="$(cd "$SCRIPT_DIR/.." && pwd)"
REPO_ROOT="$(cd "$APP_DIR/../.." && pwd)"
EVIDENCE_DIR=""

while [ "$#" -gt 0 ]; do
    case "$1" in
        --evidence-dir)
            EVIDENCE_DIR="$2"
            shift 2
            ;;
        *)
            echo "usage: launch-check.sh [--evidence-dir <dir>]" >&2
            exit 2
            ;;
    esac
done

TEMP_ROOT="$(mktemp -d "${TMPDIR:-/tmp}/board-prototype-launch.XXXXXX")"
cleanup() {
    rm -rf "$TEMP_ROOT"
}
trap cleanup EXIT

echo "Building prototype and fixture tool"
dotnet build "$APP_DIR/BoardPrototype.slnx" -c Release --nologo

ROOT="$TEMP_ROOT/oc-fleet-demo"
mkdir -p "$ROOT"
dotnet "$APP_DIR/BoardPrototype.Fixture/bin/Release/net11.0/BoardFixture.dll" --root "$ROOT"

APP="$APP_DIR/BoardPrototype.Avalonia/bin/Release/net11.0/BoardPrototype"
if [ ! -x "$APP" ]; then
    echo "native host executable was not produced at $APP" >&2
    exit 1
fi

RUN_DIR="$TEMP_ROOT/run"
mkdir -p "$RUN_DIR"
READY_FILE="$RUN_DIR/ready.json"
SCREENSHOT="$RUN_DIR/board.png"

"$APP" \
    --root "$ROOT" \
    --ready-file "$READY_FILE" \
    --screenshot "$SCREENSHOT" \
    --exit-after-ms 900 \
    >"$RUN_DIR/stdout.txt" 2>"$RUN_DIR/stderr.txt" &
PID=$!

READY=0
for _ in $(seq 1 300); do
    if [ -s "$READY_FILE" ]; then
        READY=1
        break
    fi
    if ! kill -0 "$PID" 2>/dev/null; then
        break
    fi
    sleep 0.05
done

if [ "$READY" -ne 1 ]; then
    echo "native window did not signal ready within 15 seconds" >&2
    cat "$RUN_DIR/stderr.txt" >&2 || true
    wait "$PID" || true
    exit 1
fi

if ! kill -0 "$PID" 2>/dev/null; then
    echo "native process exited before the window stayed open" >&2
    cat "$RUN_DIR/stderr.txt" >&2 || true
    exit 1
fi

set +e
wait "$PID"
EXIT_CODE=$?
set -e
if [ "$EXIT_CODE" -ne 0 ]; then
    echo "native host exited with status $EXIT_CODE" >&2
    cat "$RUN_DIR/stderr.txt" >&2 || true
    exit "$EXIT_CODE"
fi

python3 - "$READY_FILE" "$SCREENSHOT" <<'PY'
import datetime
import json
import pathlib
import sys

ready_path = pathlib.Path(sys.argv[1])
screenshot = pathlib.Path(sys.argv[2])
payload = json.loads(ready_path.read_text())
if payload.get("board") != "oc-fleet-demo":
    raise SystemExit(f"unexpected board name: {payload.get('board')!r}")
if payload.get("columns") != 6 or payload.get("cards") != 10:
    raise SystemExit(f"unexpected board shape: {payload}")
pid = payload.get("pid")
if isinstance(pid, bool) or not isinstance(pid, int) or pid <= 0:
    raise SystemExit(f"ready signal does not include a positive process id: {pid!r}")
ready_at = payload.get("readyAt")
try:
    datetime.datetime.fromisoformat(ready_at.replace("Z", "+00:00"))
except (AttributeError, TypeError, ValueError) as error:
    raise SystemExit(f"ready signal does not include a valid timestamp: {ready_at!r}") from error
data = screenshot.read_bytes()
if len(data) < 1024 or not data.startswith(b"\x89PNG\r\n\x1a\n"):
    raise SystemExit("screenshot is not a valid PNG artifact")
print(
    f"launch check passed: {payload['columns']} columns, {payload['cards']} cards, "
    f"{len(data)} byte screenshot, process exited cleanly"
)
PY

if [ -n "$EVIDENCE_DIR" ]; then
    mkdir -p "$EVIDENCE_DIR"
    cp "$SCREENSHOT" "$EVIDENCE_DIR/board-prototype.png"
    python3 - "$EVIDENCE_DIR/ready.json" <<'PY'
import json
import pathlib
import sys

evidence = {
    "board": "oc-fleet-demo",
    "cards": 10,
    "columns": 6,
    "screenshot": "board-prototype.png",
}
pathlib.Path(sys.argv[1]).write_text(
    json.dumps(evidence, sort_keys=True, separators=(",", ":")) + "\n"
)
PY
    echo "evidence copied to $EVIDENCE_DIR"
fi
