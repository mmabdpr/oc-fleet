# Local UI design workflow with OpenPencil

Audience: contributors who design or change the product interface. This guide
covers installing OpenPencil locally, creating and editing designs, exporting
previews, reviewing designs before implementation, and keeping design work
private and offline-capable. Interface changes start in OpenPencil and in the
versioned design artifacts under `docs/design/`, before product UI code is
changed.

## Tool and license

The repository uses [OpenPencil](https://github.com/open-pencil/open-pencil), a
local-first design editor. Upstream describes it as an open-source Figma
alternative that opens `.fig`, `.pen`, and `.sketch` files and writes native
`.fig` files. It ships a desktop app plus a headless CLI; editing needs no
proprietary account or hosted editor. Optional features such as AI providers,
the MCP server, collaboration rooms, and cloud storage are not part of this
workflow.

OpenPencil is MIT-licensed. OpenPencil Cloud is licensed separately under
Apache-2.0. See the upstream
[LICENSE](https://github.com/open-pencil/open-pencil/blob/master/LICENSE) and
[REUSE.toml](https://github.com/open-pencil/open-pencil/blob/master/REUSE.toml)
for the path-level license map, and the upstream
[getting started](https://openpencil.dev/getting-started),
[CLI reference](https://openpencil.dev/reference/cli), and
[privacy](https://openpencil.dev/overview/privacy) pages for current details.

## Setup

### Desktop app (macOS)

Upstream requires macOS 13 or later with current Safari updates. Install the
desktop app with Homebrew:

```sh
brew install --cask openpencil
```

Confirm the installed cask version:

```sh
brew list --cask --versions openpencil
```

The Homebrew cask installs the desktop app only; it does not install the
`openpencil` command-line tool. For Windows, Linux, or manual installs, use the
upstream [releases page](https://github.com/open-pencil/open-pencil/releases).

### Command-line tool

The CLI is an npm package and needs Node.js and npm. Install it separately:

```sh
npm install -g @open-pencil/cli
openpencil --version
openpencil --help
```

Use `openpencil <command> --help` to confirm options for the installed release
before running a command, for example `openpencil export --help`.

## Repository artifacts and workflow

Editable design sources and their rendered previews live together under
`docs/design/`:

- `docs/design/workflow-sample.fig`: synthetic sample source that verifies the
  local workflow. It is not an approved product screen or a product redesign.
- `docs/design/workflow-sample.png`: PNG preview exported from that source.

Add or update both files together in the same change. A design change for a
product interface should include:

- design tokens for color, typography, spacing, and radii, defined as
  OpenPencil variables or documented on a token page;
- a component and variant catalog;
- layouts for every currently supported layout, excluding retired layouts;
- interaction and edge states such as hover, focus, disabled, empty, loading,
  and error;
- accessibility and contrast notes, including keyboard focus order and
  WCAG AA contrast for text and controls.

Review the committed `.fig` source and exported preview before implementation
starts. Reviewers approve the versioned design tokens, components and variants,
current layouts, interaction states, and accessibility notes. Implementation
changes derive from the reviewed artifacts. When a visual change is needed,
update the design source and preview first, review them, and then change product
UI code in a separate implementation change.

## Creating, editing, and exporting

Open `docs/design/workflow-sample.fig` in the desktop app with **File → Open**,
or from a terminal:

```sh
open -a OpenPencil docs/design/workflow-sample.fig
```

Use frames, text, auto layout, components, component sets, and variables to
build screens. Save the `.fig` source with **File → Save** (or `⌘S`). Disable
optional network features when working offline; see
[Privacy and offline use](#privacy-and-offline-use).

The CLI can inspect, edit, lint, and render `.fig` files without the desktop
app:

```sh
# Print document pages, node counts, and fonts
openpencil info docs/design/workflow-sample.fig

# Print the layer tree (limit depth for a compact view)
openpencil tree docs/design/workflow-sample.fig -d 2

# List variables/tokens, or print them as CSS custom properties
openpencil variables docs/design/workflow-sample.fig
openpencil tokens docs/design/workflow-sample.fig

# Check naming, layout, and accessibility contrast
openpencil lint docs/design/workflow-sample.fig
```

For scripted edits, `openpencil eval` runs JavaScript against the document
using the Figma Plugin API. Pass `--write` to save changes back to the source:

```sh
openpencil eval docs/design/workflow-sample.fig \
  -c 'const screen = figma.currentPage.findOne(n => n.name === "screen"); screen.resize(1072, 620); return { width: screen.width, height: screen.height }' \
  -w
```

To start from an HTML/CSS draft, use `openpencil import`. Pass
`--no-icon-names` to skip network icon matching:

```sh
openpencil import draft.html --no-icon-names -o docs/design/new-screen.fig
```

Render the preview from the saved source:

```sh
openpencil export docs/design/workflow-sample.fig \
  -f png -o docs/design/workflow-sample.png
```

`openpencil export --help` lists the supported formats, including `png`, `jpg`,
`webp`, `svg`, `pdf`, `fig`, and code outputs; `-f` selects the format and `-o`
the output path. After exporting, inspect the PNG and confirm it matches the
saved frame:

```sh
file docs/design/workflow-sample.png
```

Use locally installed fonts, or the default Inter font, when a preview must
render without network access. Commit the updated `.fig` source and refreshed
PNG preview together.

## Review before implementation

Design review is part of the change, not an optional step after coding:

1. Open the versioned `.fig` source in OpenPencil and compare it with the
   exported preview.
2. Confirm the change includes the required tokens, components and variants,
   layouts for every current supported layout, interaction and edge states, and
   accessibility/contrast notes.
3. Confirm the design contains no retired layouts and no real user data or
   secrets in a synthetic sample.
4. Record approval in the normal code review of the design artifacts.
5. Implement product UI changes only after the reviewed design is merged, and
   keep the artifacts updated whenever the interface changes.

`docs/design/workflow-sample.fig` exists to prove the local toolchain. It is a
small synthetic screen and does not approve any product interface redesign.

## Privacy and offline use

Upstream's [privacy page](https://openpencil.dev/overview/privacy) states that
designs, file names, layer names, text, prompts, and keys never leave the
device unless the user shares or syncs them. Official builds send one anonymous
daily ping with no identifier; usage stats are collected only if the user
agrees. The desktop app checks for updates on startup, and optional features
(fonts, icons, community libraries, AI, collaboration, and cloud storage)
contact their services only when used.

Keep design work private and offline:

- Turn off the daily ping and optional update checks in **Settings → Privacy**
  and **Settings → General**, or start the desktop app with
  `OPENPENCIL_TELEMETRY=0` or `DO_NOT_TRACK=1`.
- Decline usage stats sharing when asked.
- Do not configure cloud storage, collaboration, AI providers, or MCP for the
  repository design workflow; they are optional and unnecessary locally.
- Prefer locally installed fonts and `--no-icon-names` for imports so previews
  do not fetch fonts or icon metadata.
- CLI commands that take a `.fig` path operate on local files and do not
  require the desktop app or an account. Commands without a file path, and
  `documents`, `settings`, and `tool`, control a running desktop app through its
  optional local RPC/MCP integration and are not needed for this workflow.

On macOS, local commands can be verified with network access denied for the
process by prefixing `sandbox-exec -p '(version 1)(allow default)(deny network*)'`;
this does not change system network settings. When importing HTML this way,
optional font metadata providers may log retry messages and still complete with
exit 0; using local fonts keeps editing and PNG export fully offline.

## Verified local setup

The following observations were made with OpenPencil 0.19.0 on macOS with
Homebrew 7.0.22, Node.js v26.8.1, and npm 11.19.0. Upstream claims above are
documented behavior; the items below are local observations.

### Installation

- `brew info --cask openpencil` (exit 0): cask `openpencil` 0.19.0, requires
  macOS 13 or later, installs `OpenPencil.app`.
- `brew install --cask openpencil` (exit 0): installed cask 0.19.0.
- `brew list --cask --versions openpencil` (exit 0): `openpencil 0.19.0`.
- `which openpencil` before installing the CLI (exit 1): not found, confirming
  the cask installs the desktop app only.
- `npm view @open-pencil/cli version` (exit 0): `0.19.0`.
- `npm install -g @open-pencil/cli` (exit 0): installed the CLI.
- `openpencil --version` (exit 0): `0.19.0`.
- `openpencil --help` (exit 0): listed the CLI commands.
- `openpencil export --help` (exit 0): confirmed `-f, --format` defaults to
  `png` and `-o, --output` sets the output path.

### Offline smoke check

From the repository root, with the network-denial prefix applied to each
`openpencil` command:

- `openpencil import <draft.html> --no-icon-names -o docs/design/workflow-sample.fig`
  (exit 0): created `docs/design/workflow-sample.fig` with 1 page and 1 root
  element. Optional font metadata provider retries logged during import were
  harmless.
- `openpencil eval docs/design/workflow-sample.fig -c '<script>' -w` (exit 0):
  edited and saved the source. The screen frame was resized to 1072×620 and the
  disabled button label color was adjusted for contrast.
- `openpencil info docs/design/workflow-sample.fig` (exit 0): reported 1 page,
  44 nodes, 28 frames, 16 text nodes, and font `Inter`.
- `openpencil tree docs/design/workflow-sample.fig -d 2` (exit 0): listed the
  `workflow-sample` page and its `screen` frame with card layers.
- `openpencil lint docs/design/workflow-sample.fig` (exit 0): reported 0 errors,
  0 warnings, 19 informational notes.
- `openpencil export docs/design/workflow-sample.fig -f png -o docs/design/workflow-sample.png`
  (exit 0): rendered the first page to `docs/design/workflow-sample.png`
  (72.7 KB).
- `file docs/design/workflow-sample.png` (exit 0): PNG image data, 1072 x 620,
  8-bit/color RGBA, non-interlaced.
- `openpencil node docs/design/workflow-sample.fig --id <screen-id>` (exit 0):
  the saved `screen` frame is 1072×620, matching the rendered PNG dimensions.

### Desktop app check

GUI actions are recorded separately because they do not have shell exit codes:
the installed OpenPencil 0.19.0 desktop app was launched with
`docs/design/workflow-sample.fig` as its file argument and
`OPENPENCIL_TELEMETRY=0 DO_NOT_TRACK=1` in its environment. The process stayed
running as a foreground application with an empty output log, and was closed
afterward. Live-app control through the CLI was not part of this
check; while the app was open, `openpencil documents list --json` reported
`Could not read MCP discovery file.` (exit 1), which is the optional RPC/MCP
integration rather than a requirement for file-based editing or export.

## Limitations and re-verification

- The desktop cask and npm CLI are versioned separately. This guide records the
  verified pair, 0.19.0 for both; after upgrading either one, re-run the smoke
  check and update this guide if commands or behavior change.
- Offline rendering depends on local fonts. A font that is missing from the
  machine can trigger a network font lookup during export unless the machine is
  offline or the font is installed locally.
- Format support and CLI flags are release-specific. Confirm them with the
  installed `openpencil --help` output and upstream documentation.
- The sample is synthetic and small. It verifies local open/save/edit/export
  behavior; it does not cover every design token, component, or layout needed
  for a product design review.
