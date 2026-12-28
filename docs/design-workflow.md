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

The portable, cross-project principles and the concrete review checklist and
question set live in [docs/UI-DESIGN-PRINCIPLES.md](UI-DESIGN-PRINCIPLES.md).
Before implementation starts, the reviewed token, grid, type, color, target, and
state artifacts must exist and be approved. Implementation follows the UI design
principles; update the reviewed artifacts before changing product UI code.

Editable design sources and their rendered previews live together under
`docs/design/`:

- `docs/design/workflow-sample.fig`: synthetic sample source that verifies the
  local workflow. It is not an approved product screen or a product redesign.
- `docs/design/workflow-sample.png`: PNG preview exported from that source.

The reviewed Fleet product designs live under `docs/design/` and are indexed in
[`docs/design/README.md`](design/README.md): the Fleet board for the OpenCode
Desktop host and in-host GUI, the Fleet terminal TUI, and the read-only
standalone board app. The HTML and script mockups in that directory are
read-only reference inputs, never runtime code or build inputs. When a reviewed
artifact is rebuilt from a reference mockup, map the mockup's raw type, control,
radius, weight, spacing, and color values onto the reviewed tokens instead of
copying them, keep supported layouts such as the Archived lane, omit retired
layouts, and regenerate the matching previews from the edited source.

Add or update both files together in the same change. A design change for a
product interface should include:

- design tokens for color, typography, spacing, radii, and the spatial grid,
  defined as OpenPencil variables or documented on a token page;
- a component and variant catalog;
- layouts for every currently supported layout, excluding retired layouts;
- interaction and edge states such as hover, focus, disabled, empty, loading,
  and error;
- target sizes, navigation limits, and accessibility and contrast notes,
  including keyboard focus order and WCAG AA contrast for text and controls.

Review the committed `.fig` source and exported preview before implementation
starts. Reviewers approve the versioned design tokens, components and variants,
current layouts, interaction states, target sizes, and accessibility notes.
Implementation changes derive from the reviewed artifacts. When a visual change
is needed, update the design source and preview first, review them, and then
change product UI code in a separate implementation change.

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
openpencil tree docs/design/workflow-sample.fig --depth 2

# List variables/tokens, or print them as CSS custom properties
openpencil variables docs/design/workflow-sample.fig
openpencil tokens docs/design/workflow-sample.fig

# Check naming, layout, and accessibility contrast
openpencil lint docs/design/workflow-sample.fig
```

For scripted edits, `openpencil eval` runs JavaScript against the document
using the Figma Plugin API. Pass `--write` to save changes back to the source.
This example resizes the `screen` frame and changes the disabled button label
from `#64748B` to `#475569` so its contrast against the `#E2E8F0` button
background passes WCAG AA:

```sh
openpencil eval docs/design/workflow-sample.fig \
  -c 'const screen = figma.currentPage.findOne(n => n.name === "screen"); screen.resize(1072, 620); const label = figma.currentPage.findOne(n => n.name === "button disabled").findOne(n => n.type === "TEXT"); label.fills = [{ type: "SOLID", color: { r: 71 / 255, g: 85 / 255, b: 105 / 255 } }]; return { screen: { width: screen.width, height: screen.height }, label: label.characters, color: label.fills[0].color };' \
  -w --json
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
   accessibility/contrast notes, and that the reviewed token, grid, type, color,
   target, and state artifacts are present and approved.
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

- Turn off the daily ping and optional usage stats in **Settings → Privacy**,
  or start the desktop app with `OPENPENCIL_TELEMETRY=0` or
  `DO_NOT_TRACK=1`. In the desktop app these environment variables disable the
  daily ping and usage stats only; they do not stop update checks.
- Update checks are a separate opt-out. Upstream documents the setting as
  **Settings → General**; the 0.19.0 preference is under
  **Settings → General → Updates → Check for updates on startup** (on by
  default). **Help → Check for Updates…** still checks when selected manually.
  When no outbound traffic is permitted, deny network access at the OS or
  process level as well; do not rely on the telemetry variables or the update
  preference alone.
- Decline usage stats sharing when asked.
- Do not configure cloud storage, collaboration, AI providers, or MCP for the
  repository design workflow; they are optional and unnecessary locally.
- Prefer locally installed fonts and `--no-icon-names` for imports so previews
  do not fetch fonts or icon metadata. Without network access, import may log
  failed optional font-metadata lookups and continue; the sample import below
  did so with exit 0.
- CLI commands that take a `.fig` path operate on local files and do not
  require the desktop app or an account. Commands that use live-app control
  target a running desktop app through its optional local RPC/MCP integration:
  the live-app commands `documents`, `selection`, `settings`, `tool`, `undo`,
  and `redo`, and commands invoked without a file path to connect to the
  running app (for example `eval` without a file). None of these are needed
  for this workflow; when that optional component was absent,
  `openpencil documents list --json` reported
  `Could not read MCP discovery file.` with exit 1. Standalone commands such
  as `--help` and `--version` print usage or version information and do not
  control the desktop app.

On macOS, local commands can be verified with network access denied for the
process by prefixing
`sandbox-exec -p '(version 1)(allow default)(deny network*)'`; this does not
change system network settings. The CLI smoke check below applies that prefix
to every `openpencil` command.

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

The sample is synthetic and safe to version. To reproduce it without touching
your working copy, run the check in a fresh scratch directory outside the
repository and save this HTML/CSS draft as `workflow-sample.html` in that
directory:

```sh
scratch="$(mktemp -d)"
cd "$scratch"
```

The recipe writes `workflow-sample.fig` and `workflow-sample.png` only in the
scratch directory. It never overwrites the tracked files under `docs/design/`,
so running it cannot destroy uncommitted design work or leave the committed
source and preview out of sync. To update the tracked artifacts, copy the
verified outputs into `docs/design/` deliberately and commit both together.

The draft is input for reproducing the sample, not a committed artifact:

```html
<!doctype html>
<html lang="en">
<head>
  <meta charset="utf-8">
  <title>Design workflow sample</title>
  <style>
    body { margin: 0; background: #F8FAFC; font-family: Arial, Helvetica, sans-serif; }
    .screen { width: 960px; height: 600px; background: #F8FAFC; padding: 56px; }
    .eyebrow { color: #2563EB; font-size: 13px; line-height: 18px; font-weight: 700; }
    .title { margin-top: 12px; color: #0F172A; font-size: 42px; line-height: 50px; font-weight: 700; }
    .subtitle { margin-top: 14px; width: 680px; color: #475569; font-size: 18px; line-height: 28px; }
    .row { display: flex; margin-top: 40px; }
    .card { width: 276px; height: 196px; margin-right: 24px; padding: 24px; background: #FFFFFF; border: 1px solid #E2E8F0; border-radius: 12px; }
    .card-title { color: #0F172A; font-size: 16px; line-height: 22px; font-weight: 700; }
    .swatch-row { display: flex; margin-top: 20px; }
    .swatch-group { margin-right: 24px; }
    .swatch { width: 52px; height: 52px; border-radius: 8px; border: 1px solid #CBD5E1; }
    .swatch-label { margin-top: 8px; color: #334155; font-size: 12px; line-height: 16px; }
    .button { display: inline-block; margin-top: 14px; padding: 10px 18px; border-radius: 8px; font-size: 14px; line-height: 20px; font-weight: 700; }
    .primary { background: #2563EB; color: #FFFFFF; }
    .secondary { background: #FFFFFF; color: #1E293B; border: 1px solid #CBD5E1; }
    .disabled { background: #E2E8F0; color: #64748B; }
    .footer { margin-top: 34px; color: #64748B; font-size: 13px; line-height: 20px; }
  </style>
</head>
<body>
  <div class="screen">
    <div class="eyebrow">OPENPENCIL WORKFLOW SAMPLE</div>
    <div class="title">Design locally. Review first.</div>
    <div class="subtitle">A synthetic screen that verifies editing, saving, and PNG export without an account or hosted editor.</div>
    <div class="row">
      <div class="card">
        <div class="card-title">Color tokens</div>
        <div class="swatch-row">
          <div class="swatch-group">
            <div class="swatch" style="background: #2563EB;"></div>
            <div class="swatch-label">Primary</div>
          </div>
          <div class="swatch-group">
            <div class="swatch" style="background: #0F172A;"></div>
            <div class="swatch-label">Text</div>
          </div>
          <div class="swatch-group">
            <div class="swatch" style="background: #F8FAFC;"></div>
            <div class="swatch-label">Surface</div>
          </div>
        </div>
      </div>
      <div class="card">
        <div class="card-title">Button states</div>
        <div class="button primary">Primary action</div>
        <div class="button secondary">Secondary action</div>
        <div class="button disabled">Disabled action</div>
      </div>
      <div class="card">
        <div class="card-title">Workflow checks</div>
        <div class="swatch-label" style="margin-top: 16px; font-size: 14px; line-height: 22px; color: #334155;">1. Edit the source file</div>
        <div class="swatch-label" style="margin-top: 6px; font-size: 14px; line-height: 22px; color: #334155;">2. Review the rendered preview</div>
        <div class="swatch-label" style="margin-top: 6px; font-size: 14px; line-height: 22px; color: #334155;">3. Commit both files together</div>
      </div>
    </div>
    <div class="footer">Synthetic sample for a local design workflow. No account, cloud storage, or network connection is required.</div>
  </div>
</body>
</html>
```

The draft CSS declares `font-family: Arial, Helvetica, sans-serif`, but that
font choice did not carry through to the preview: `openpencil import` resolved
the text to Inter, which is what `openpencil info` reports (`Fonts: Inter`) and
what the exported PNG renders. Set fonts explicitly in OpenPencil when a design
needs a specific typeface.

From the scratch directory, with the network-denial prefix applied to each
`openpencil` command:

- Import the draft:

  ```sh
  sandbox-exec -p '(version 1)(allow default)(deny network*)' openpencil import workflow-sample.html --no-icon-names -o workflow-sample.fig
  ```

  Exit 0. The summary reported `pages: 1`, `rootElements: 1`, and wrote
  `workflow-sample.fig` in the scratch directory (about 113 KB;
  113,629–113,630 bytes across runs, with the `.fig` container size varying
  slightly between runs). Optional font-metadata provider lookups failed with
  `ENOTFOUND`/`getaddrinfo` while the network was denied and were harmless.

- Lint the freshly imported draft:

  ```sh
  sandbox-exec -p '(version 1)(allow default)(deny network*)' openpencil lint workflow-sample.fig
  ```

  Exit 1: `Lint issues: 1 errors, 0 warnings, 19 info`. The error was
  `color-contrast` for
  `workflow-sample / screen / row / card / button disabled / Disabled action`:
  `Contrast ratio 3.86:1 is below WCAG AA`.

- Apply the edit example above with network denied:

  ```sh
  sandbox-exec -p '(version 1)(allow default)(deny network*)' openpencil eval workflow-sample.fig \
    -c 'const screen = figma.currentPage.findOne(n => n.name === "screen"); screen.resize(1072, 620); const label = figma.currentPage.findOne(n => n.name === "button disabled").findOne(n => n.type === "TEXT"); label.fills = [{ type: "SOLID", color: { r: 71 / 255, g: 85 / 255, b: 105 / 255 } }]; return { screen: { width: screen.width, height: screen.height }, label: label.characters, color: label.fills[0].color };' \
    -w --json
  ```

  Exit 0. JSON output was:

  ```json
  {
    "screen": {
      "width": 1072,
      "height": 620
    },
    "label": "Disabled action",
    "color": {
      "r": 0.2784313725490196,
      "g": 0.3333333333333333,
      "b": 0.4117647058823529
    }
  }
  ```

  followed by `Written to workflow-sample.fig`. The normalized color channels
  are `71/255`, `85/255`, and `105/255`, or `#475569`.

- Lint the saved source again:

  ```sh
  sandbox-exec -p '(version 1)(allow default)(deny network*)' openpencil lint workflow-sample.fig
  ```

  Exit 0: `Lint issues: 0 errors, 0 warnings, 19 info`.

- Inspect the saved source:

  ```sh
  sandbox-exec -p '(version 1)(allow default)(deny network*)' openpencil info workflow-sample.fig
  sandbox-exec -p '(version 1)(allow default)(deny network*)' openpencil tree workflow-sample.fig --depth 2
  ```

  `info` exited 0 with `1 pages, 44 nodes`, `28 FRAME, 16 TEXT`, and
  `Fonts: Inter`. `tree --depth 2` exited 0 and listed the `workflow-sample`
  page, the `screen` frame, and its five direct children: `eyebrow`, `title`,
  `subtitle`, `row`, and `footer`. Deeper card layers are omitted by the depth
  limit.

- Reopen the saved file and read the frame dimensions:

  ```sh
  sandbox-exec -p '(version 1)(allow default)(deny network*)' openpencil eval workflow-sample.fig \
    -c 'const screen = figma.currentPage.findOne(n => n.name === "screen"); return { width: screen.width, height: screen.height };' \
    --json
  ```

  Exit 0, with output:

  ```json
  {
    "width": 1072,
    "height": 620
  }
  ```

- Export and check the preview:

  ```sh
  sandbox-exec -p '(version 1)(allow default)(deny network*)' openpencil export workflow-sample.fig -f png -o workflow-sample.png
  sandbox-exec -p '(version 1)(allow default)(deny network*)' file workflow-sample.png
  ```

  Export exited 0, reported `Target: first page`, and wrote
  `workflow-sample.png` in the scratch directory (72.7 KB; 74,461 bytes). `file`
  exited 0 and reported
  `workflow-sample.png: PNG image data, 1072 x 620, 8-bit/color RGBA, non-interlaced`.
  The PNG is nonempty and its 1072×620 dimensions match the saved `screen`
  frame.

- Return to the previous directory and remove the scratch directory:

  ```sh
  cd - && rm -rf "$scratch"
  ```

### Desktop app check

GUI actions are recorded separately because they have no shell exit codes. The
installed OpenPencil 0.19.0 desktop app was launched with
`docs/design/workflow-sample.fig` as its file argument under the same
`sandbox-exec` network-denial profile, with `OPENPENCIL_TELEMETRY=0` and
`DO_NOT_TRACK=1`. The process stayed running with empty output, and `lsof`
showed no TCP or UDP sockets. Inspecting the app's menus showed a document tab
with **Save**, **Export Selection**, and **Close Tab** available; **Edit →
Select All** and **Edit → Duplicate** changed menu state as expected.

The GUI open/save/reopen comparison could not be completed on this host because
the macOS console session was locked. The observed blocker was:

- `ioreg -n Root -d1 | grep CGSSessionScreenIsLocked` reported
  `"CGSSessionScreenIsLocked" = Yes`, Window Server listed a display shield, and
  `loginwindow` remained the frontmost process. The app could not be activated
  (activating it returned success but its `isActive` state stayed false, and
  the accessibility frontmost attribute stayed false).
- Accessibility exposed only the application element rather than a window
  (`AXWindows` returned the application and window attributes were
  unsupported), and window capture failed with
  `could not create image from window`. No screenshot or interactive design
  window was available.
- **File → Save** did not write the file: the `.fig` modification time and size
  stayed unchanged after more than a minute, and the file still reported 44
  nodes through the CLI. No Save dialog or error window appeared. No exit code
  exists for these GUI menu actions.

The CLI workflow above (import, edit, lint, save, reopen, export, and `file`
dimensions) is therefore the verified offline open/save/export evidence for
this change. Re-run the desktop GUI comparison of the reopened window against
`docs/design/workflow-sample.png` on an unlocked macOS console.

Live-app control through the CLI was not part of this check. The optional local
RPC/MCP component was absent: `openpencil documents list --json` exited 1 with
`Could not read MCP discovery file.`, reflecting that optional integration
rather than a requirement for file-based editing or export.

## Limitations and re-verification

- The desktop cask and npm CLI are versioned separately. This guide records the
  verified pair, 0.19.0 for both; after upgrading either one, re-run the smoke
  check and update this guide if commands or behavior change.
- Offline rendering depends on available fonts. The CLI exported the sample's
  Inter text offline in this check, but a font missing from the machine may
  trigger a network font lookup or a fallback; install design fonts locally
  when a preview must match offline.
- Format support and CLI flags are release-specific. Confirm them with the
  installed `openpencil --help` output and upstream documentation.
- Interactive desktop open/save/reopen comparison was blocked by the locked
  macOS session described above; repeat that comparison on an unlocked console.
- The sample is synthetic and small. It verifies local open/save/edit/export
  behavior; it does not cover every design token, component, or layout needed
  for a product design review.
