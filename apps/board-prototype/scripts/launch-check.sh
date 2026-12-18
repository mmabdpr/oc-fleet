#!/usr/bin/env bash
# Build the read-only board app, seed a real demo SQLite board, launch the
# native window in default and filtered/detail states, and verify the ready
# signals plus decoded screenshot pixels. This is the documented true
# external-boundary integration check for the native host adapter.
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

echo "Building board app and fixture tool"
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

launch_and_wait() {
    local name="$1"
    local ready_file="$2"
    local screenshot="$3"
    shift 3
    "$APP" \
        --root "$ROOT" \
        --ready-file "$ready_file" \
        --screenshot "$screenshot" \
        --exit-after-ms 900 \
        "$@" \
        >"$RUN_DIR/$name.stdout.txt" 2>"$RUN_DIR/$name.stderr.txt" &
    local pid=$!

    local ready=0
    for _ in $(seq 1 300); do
        if [ -s "$ready_file" ]; then
            ready=1
            break
        fi
        if ! kill -0 "$pid" 2>/dev/null; then
            break
        fi
        sleep 0.05
    done

    if [ "$ready" -ne 1 ]; then
        echo "$name: native window did not signal ready within 15 seconds" >&2
        cat "$RUN_DIR/$name.stderr.txt" >&2 || true
        wait "$pid" || true
        exit 1
    fi

    if ! kill -0 "$pid" 2>/dev/null; then
        echo "$name: native process exited before the window stayed open" >&2
        cat "$RUN_DIR/$name.stderr.txt" >&2 || true
        exit 1
    fi

    local status=0
    wait "$pid" || status=$?
    if [ "$status" -ne 0 ]; then
        echo "$name: native host exited with status $status" >&2
        cat "$RUN_DIR/$name.stderr.txt" >&2 || true
        exit "$status"
    fi
}

READY_FILE="$RUN_DIR/ready.json"
SCREENSHOT="$RUN_DIR/board.png"
launch_and_wait default "$READY_FILE" "$SCREENSHOT"

DETAIL_READY="$RUN_DIR/ready-detail.json"
DETAIL_SCREENSHOT="$RUN_DIR/board-detail.png"
launch_and_wait detail "$DETAIL_READY" "$DETAIL_SCREENSHOT" \
    --filter example-task-05 \
    --detail example-task-05 \
    --sort title \
    --sort-direction asc

python3 - "$READY_FILE" "$SCREENSHOT" "$DETAIL_READY" "$DETAIL_SCREENSHOT" <<'PY'
import datetime
import json
import pathlib
import struct
import sys
import zlib

BACKGROUND = (17, 19, 26)
PANEL = (26, 29, 39)
CARD = (34, 38, 52)
LINE = (43, 48, 64)
TEXT = (230, 232, 239)
MUTED = (152, 160, 179)
ACCENTS = {
    "doing": (122, 162, 247),
    "ready": (158, 206, 106),
    "review": (187, 154, 247),
    "blocked": (247, 118, 142),
    "backlog": (125, 207, 255),
    "done": (154, 165, 206),
}
WARNING = (224, 175, 104)


def check_ready(path: pathlib.Path, expected: dict) -> dict:
    payload = json.loads(path.read_text())
    for key, value in expected.items():
        if payload.get(key) != value:
            raise SystemExit(f"unexpected {key} in {path.name}: {payload.get(key)!r}; want {value!r}")
    pid = payload.get("pid")
    if isinstance(pid, bool) or not isinstance(pid, int) or pid <= 0:
        raise SystemExit(f"ready signal does not include a positive process id: {pid!r}")
    ready_at = payload.get("readyAt")
    try:
        datetime.datetime.fromisoformat(ready_at.replace("Z", "+00:00"))
    except (AttributeError, TypeError, ValueError) as error:
        raise SystemExit(f"ready signal does not include a valid timestamp: {ready_at!r}") from error
    return payload


def decode_png(path: pathlib.Path) -> tuple[int, int, bytes, int]:
    data = path.read_bytes()
    if len(data) < 1024 or not data.startswith(b"\x89PNG\r\n\x1a\n"):
        raise SystemExit(f"{path.name} is not a valid PNG artifact")
    offset = 8
    width = height = 0
    bit_depth = color_type = 0
    idat = bytearray()
    while offset < len(data):
        length = struct.unpack(">I", data[offset:offset + 4])[0]
        chunk_type = data[offset + 4:offset + 8]
        chunk = data[offset + 8:offset + 8 + length]
        offset += 12 + length
        if chunk_type == b"IHDR":
            width, height, bit_depth, color_type = struct.unpack(">IIBB", chunk[:10])
            if chunk[12] != 0:
                raise SystemExit("interlaced PNG is not expected")
        elif chunk_type == b"IDAT":
            idat.extend(chunk)
        elif chunk_type == b"IEND":
            break
    if width == 0 or height == 0 or bit_depth != 8 or color_type not in (2, 6):
        raise SystemExit(
            f"unexpected PNG format: {width}x{height}, depth {bit_depth}, color type {color_type}")
    channels = 4 if color_type == 6 else 3
    raw = zlib.decompress(bytes(idat))
    stride = width * channels
    previous = bytearray(stride)
    pixels = bytearray()
    cursor = 0
    for _ in range(height):
        filter_type = raw[cursor]
        cursor += 1
        row = bytearray(raw[cursor:cursor + stride])
        cursor += stride
        for index in range(stride):
            left = row[index - channels] if index >= channels else 0
            up = previous[index]
            upper_left = previous[index - channels] if index >= channels else 0
            if filter_type == 1:
                row[index] = (row[index] + left) & 255
            elif filter_type == 2:
                row[index] = (row[index] + up) & 255
            elif filter_type == 3:
                row[index] = (row[index] + ((left + up) // 2)) & 255
            elif filter_type == 4:
                pa = abs(up - upper_left)
                pb = abs(left - upper_left)
                pc = abs(left + up - 2 * upper_left)
                predictor = left if pa <= pb and pa <= pc else (up if pb <= pc else upper_left)
                row[index] = (row[index] + predictor) & 255
            elif filter_type != 0:
                raise SystemExit(f"unsupported PNG filter {filter_type}")
        pixels.extend(row)
        previous = row
    return width, height, bytes(pixels), channels


def verify_render(
    path: pathlib.Path,
    *,
    require_warning: bool,
    require_all_accents: bool,
) -> tuple[int, int, int]:
    width, height, pixels, channels = decode_png(path)
    if width < 1200 or height < 800:
        raise SystemExit(f"{path.name} rendered too small: {width}x{height}")
    required_accents = list(ACCENTS.values()) if require_all_accents else [ACCENTS["review"]]
    counts = {color: 0 for color in [BACKGROUND, PANEL, CARD, LINE, TEXT, MUTED, *ACCENTS.values(), WARNING]}
    distinct = set()
    total = width * height
    for offset in range(0, len(pixels), channels):
        color = (pixels[offset], pixels[offset + 1], pixels[offset + 2])
        distinct.add(color)
        if color in counts:
            counts[color] += 1
    minimums = {
        BACKGROUND: int(total * 0.25),
        PANEL: 1000,
        CARD: 1000,
        LINE: 100,
        TEXT: 500,
        MUTED: 200,
        **{color: 100 for color in required_accents},
    }
    for color, minimum in minimums.items():
        if counts[color] < minimum:
            raise SystemExit(
                f"{path.name} palette {color} present {counts[color]} pixels, expected >= {minimum}")
    if require_warning and counts[WARNING] < 20:
        raise SystemExit(
            f"{path.name} warning palette present {counts[WARNING]} pixels, expected >= 20")
    if len(distinct) < 500:
        raise SystemExit(f"{path.name} rendered too few antialiased colors: {len(distinct)}")
    return (width, height, len(distinct))


ready_path = pathlib.Path(sys.argv[1])
screenshot = pathlib.Path(sys.argv[2])
detail_ready_path = pathlib.Path(sys.argv[3])
detail_screenshot = pathlib.Path(sys.argv[4])

default_payload = check_ready(
    ready_path,
    {
        "board": "oc-fleet-demo",
        "columns": 6,
        "cards": 10,
        "filter": None,
        "detail": None,
        "sync": True,
        "error": None,
    },
)
detail_payload = check_ready(
    detail_ready_path,
    {
        "board": "oc-fleet-demo",
        "columns": 6,
        "cards": 1,
        "filter": "example-task-05",
        "detail": "example-task-05",
        "sync": True,
        "error": None,
    },
)
default_size = verify_render(screenshot, require_warning=True, require_all_accents=True)
detail_size = verify_render(detail_screenshot, require_warning=False, require_all_accents=False)
if screenshot.read_bytes() == detail_screenshot.read_bytes():
    raise SystemExit("filtered/detail screenshot unexpectedly matches the default screenshot")
print(
    f"launch check passed: {default_payload['columns']} columns, "
    f"{default_payload['cards']} cards, {default_size[0]}x{default_size[1]} screenshot "
    f"with {default_size[2]} colors; filtered detail {detail_payload['cards']} card, "
    f"{detail_size[0]}x{detail_size[1]} screenshot"
)
PY

if [ -n "$EVIDENCE_DIR" ]; then
    mkdir -p "$EVIDENCE_DIR"
    cp "$SCREENSHOT" "$EVIDENCE_DIR/board-prototype.png"
    cp "$DETAIL_SCREENSHOT" "$EVIDENCE_DIR/board-prototype-detail.png"
    python3 - "$EVIDENCE_DIR/ready.json" <<'PY'
import json
import pathlib
import sys

evidence = {
    "board": "oc-fleet-demo",
    "cards": 10,
    "columns": 6,
    "detail": "example-task-05",
    "detailCards": 1,
    "detailScreenshot": "board-prototype-detail.png",
    "screenshot": "board-prototype.png",
    "sync": True,
}
pathlib.Path(sys.argv[1]).write_text(
    json.dumps(evidence, sort_keys=True, separators=(",", ":")) + "\n"
)
PY
    echo "evidence copied to $EVIDENCE_DIR"
fi
