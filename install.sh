#!/usr/bin/env bash
set -euo pipefail

repo="$(cd -P "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
config_dir="${OPENCODE_CONFIG_DIR:-${XDG_CONFIG_HOME:-$HOME/.config}/opencode}"
release_root="$repo/artifacts/releases"

mode="install"
if [ "$#" -gt 1 ]; then
  echo "install: unexpected argument: $2" >&2
  echo "usage: ./install.sh [--verify]" >&2
  exit 2
fi
case "${1:-}" in
  "") ;;
  --verify)
    mode="verify"
    ;;
  -h | --help)
    cat <<'EOF'
usage: ./install.sh [--verify]

With no options, build the engine, package the plugin, package a local release,
and install it into the standard local OpenCode locations.

--verify  Check that the installed plugin, engine, agents, and skills match this
          checkout and that the Psychoscript GUI package is complete, without
          changing files. Requires Node.js plus the standard diff and cmp utilities.
EOF
    exit 0
    ;;
  *)
    echo "install: unknown option: $1" >&2
    echo "usage: ./install.sh [--verify]" >&2
    exit 2
    ;;
esac

if [ "$mode" != "verify" ]; then
  if ! command -v dotnet >/dev/null 2>&1; then
    echo "install: dotnet is required" >&2
    exit 1
  fi

  if ! command -v npm >/dev/null 2>&1; then
    echo "install: npm is required to install the OpenCode plugin runtime dependencies" >&2
    exit 1
  fi
fi

if ! command -v node >/dev/null 2>&1; then
  echo "install: node is required to read the plugin version and verify the GUI package" >&2
  exit 1
fi

version="$(cd "$repo/plugin" && node -p "JSON.parse(require('node:fs').readFileSync('package.json','utf8')).version")"
# Interim installs carry the short commit hash so the loaded build is visible in
# the GUI, TUI, and startup log. It is read before any build step can touch the
# tree, and it is stamped onto the staged package only, never the tracked file.
# OC_FLEET_BUILD_STAMP overrides the suffix; outside a git checkout there is none.
short_hash() {
  if [ -n "${OC_FLEET_BUILD_STAMP-}" ]; then
    printf "%s" "$OC_FLEET_BUILD_STAMP"
    return 0
  fi
  local hash
  hash="$(git -C "$repo" rev-parse --short HEAD 2>/dev/null)" || return 0
  if [ -z "$hash" ]; then
    return 0
  fi
  if [ -n "$(git -C "$repo" status --porcelain 2>/dev/null)" ]; then
    hash="$hash-dirty"
  fi
  printf "%s" "$hash"
}

build_suffix="$(short_hash)"
stamped_version="$version"
if [ -n "$build_suffix" ]; then
  stamped_version="$version+$build_suffix"
fi

# Copy a package manifest with its version replaced by the stamped version.
stamp_package_json() {
  node -e '
    const fs = require("node:fs")
    const [source, target, stamped] = process.argv.slice(1)
    const manifest = JSON.parse(fs.readFileSync(source, "utf8"))
    manifest.version = stamped
    fs.writeFileSync(target, JSON.stringify(manifest, null, 2) + "\n")
  ' "$1" "$2" "$stamped_version"
}

release_dir="$release_root/oc-fleet-$version"
release_archive="$release_root/oc-fleet-$version.tar.gz"
plugin_install_dir="$config_dir/plugins/oc-fleet"
data_install_dir="$HOME/.local/share/oc-fleet"
engine_install_dir="$data_install_dir/engine"
agents_install_dir="$data_install_dir/agents"
skills_install_dir="$data_install_dir/skills"
installed_release_archive="$data_install_dir/releases/oc-fleet-$version.tar.gz"
build_stamp="$(date -u +%Y%m%dT%H%M%SZ)"

staging_dir=""
backup_dir=""
swap_dest=""

cleanup_install() {
  local status=$?
  set +e
  if [ -n "$staging_dir" ] && [ -e "$staging_dir" ]; then
    rm -rf "$staging_dir"
  fi
  if [ -n "$backup_dir" ] && [ -e "$backup_dir" ]; then
    if [ -e "$backup_dir/previous" ] && [ ! -e "$swap_dest" ] && [ ! -L "$swap_dest" ]; then
      mv "$backup_dir/previous" "$swap_dest"
      rmdir "$backup_dir" 2>/dev/null
    else
      rm -rf "$backup_dir"
    fi
  fi
  exit "$status"
}
trap cleanup_install EXIT

# Remove hidden staging directories left by an interrupted or older install.
# Older versions staged under plugins/, where discovery could see the remnants.
remove_stale_install_dirs() {
  local dir
  for dir in "$config_dir"/.oc-fleet-install.* \
    "$config_dir/plugins"/.oc-fleet-install.* \
    "$data_install_dir"/.oc-fleet-install.*; do
    if [ -e "$dir" ] || [ -L "$dir" ]; then
      rm -rf "$dir"
    fi
  done
}

# Prepare the new copy outside the destination and then swap it in. OpenCode
# auto-discovers packages under the plugins directory, so staging and backups
# must live in a sibling directory it does not scan. The previous copy is kept
# until the new one is renamed into place and is restored if the swap fails.
replace_dir() {
  local src="$1"
  local dest="$2"
  local staging_root="$3"
  local parent
  parent="$(dirname "$dest")"
  mkdir -p "$parent" "$staging_root"
  staging_dir="$(mktemp -d "$staging_root/.oc-fleet-install.XXXXXX")"
  if ! cp -R "$src/." "$staging_dir/"; then
    return 1
  fi
  chmod 755 "$staging_dir"
  swap_dest="$dest"
  if [ -e "$dest" ] || [ -L "$dest" ]; then
    backup_dir="$(mktemp -d "$staging_root/.oc-fleet-backup.XXXXXX")"
    mv "$dest" "$backup_dir/previous"
  fi
  mv "$staging_dir" "$dest"
  staging_dir=""
  if [ -n "$backup_dir" ]; then
    rm -rf "$backup_dir"
    backup_dir=""
  fi
  swap_dest=""
}

# Confirm a packaged or installed plugin exposes the Psychoscript GUI release:
# the package export resolves its manifest, the entry module and every GUI asset
# are present as zero-build CommonJS source, and the boundary manifest classifies
# each packaged module exactly once. The installed plugin runs from its own
# folder, so these files must travel with the package rather than resolve to a
# checkout.
verify_gui_package() {
  local plugin_dir="$1"
  if [ ! -f "$plugin_dir/gui/plugin.toml" ]; then
    echo "install: plugin package at $plugin_dir is missing gui/plugin.toml" >&2
    return 1
  fi
  if [ ! -f "$plugin_dir/boundary-manifest.json" ]; then
    echo "install: plugin package at $plugin_dir is missing boundary-manifest.json" >&2
    return 1
  fi
  node -e '
    const fs = require("node:fs")
    const path = require("node:path")
    const vm = require("node:vm")
    const { createRequire } = require("node:module")
    const root = process.argv[1]
    const gui = path.join(root, "gui")
    const allowedTopLevel = new Set([
      "package.json",
      "package-lock.json",
      "boundary-manifest.json",
      "src",
      "gui",
      "node_modules",
    ])
    for (const name of fs.readdirSync(root)) {
      if (!allowedTopLevel.has(name)) {
        throw new Error(`plugin package at ${root} contains unexpected top-level entry ${name}`)
      }
    }
    const manifest = JSON.parse(fs.readFileSync(path.join(root, "package.json"), "utf8"))
    const expected = path.join(gui, "plugin.toml")
    if (!manifest.exports || manifest.exports["./gui-experimental"] !== "./gui/plugin.toml") {
      throw new Error("package.json does not export ./gui-experimental as ./gui/plugin.toml")
    }
    for (const required of ["gui", "boundary-manifest.json"]) {
      if (!Array.isArray(manifest.files) || !manifest.files.includes(required)) {
        throw new Error(`package.json files must include ${required}`)
      }
    }
    const resolved = createRequire(path.join(root, "package.json")).resolve(
      `${manifest.name}/gui-experimental`,
    )
    if (
      !fs.existsSync(resolved) ||
      fs.realpathSync(resolved) !== fs.realpathSync(expected)
    ) {
      throw new Error(`./gui-experimental resolved to ${resolved} instead of ${expected}`)
    }
    const toml = fs.readFileSync(expected, "utf8")
    const entryMatch = /^entry\s*=\s*"([^"]+)"\s*$/m.exec(toml)
    if (!entryMatch) {
      throw new Error("gui/plugin.toml does not declare an entry module")
    }
    const entryName = entryMatch[1]
    const entryFile = path.resolve(gui, entryName)
    if (!entryFile.startsWith(gui + path.sep) || !fs.existsSync(entryFile)) {
      throw new Error(`gui/plugin.toml entry ${entryName} is missing from the package`)
    }
    const entries = fs.readdirSync(gui, { withFileTypes: true })
    const guiModules = entries
      .filter((item) => item.isFile() && item.name.endsWith(".js"))
      .map((item) => item.name)
      .sort()
    if (guiModules.length === 0 || !guiModules.includes(path.basename(entryFile))) {
      throw new Error("gui folder does not contain the entry module as a plain JS file")
    }
    for (const item of entries) {
      if (item.isSymbolicLink() || !item.isFile()) {
        throw new Error(`gui/${item.name} is not a plain file`)
      }
      if (item.name !== "plugin.toml" && !item.name.endsWith(".js")) {
        throw new Error(`unexpected gui asset ${item.name}`)
      }
    }
    for (const name of guiModules) {
      const source = fs.readFileSync(path.join(gui, name), "utf8")
      if (!source.includes("module.exports")) {
        throw new Error(`gui/${name} is not zero-build CommonJS source`)
      }
      if (/^\s*(?:import|export)\b/m.test(source)) {
        throw new Error(`gui/${name} contains ESM syntax`)
      }
      try {
        vm.compileFunction(source, ["exports", "require", "module", "__filename", "__dirname"], {
          filename: name,
        })
      } catch (error) {
        throw new Error(
          `gui/${name} does not compile as CommonJS: ${error instanceof Error ? error.message : String(error)}`,
        )
      }
    }
    const boundary = JSON.parse(fs.readFileSync(path.join(root, "boundary-manifest.json"), "utf8"))
    if (!Array.isArray(boundary.pureCore) || !Array.isArray(boundary.adapters)) {
      throw new Error("boundary-manifest.json must declare pureCore and adapters lists")
    }
    const classified = [...boundary.pureCore, ...boundary.adapters]
    if (classified.length === 0 || new Set(classified).size !== classified.length) {
      throw new Error("boundary-manifest.json must classify each module exactly once")
    }
    for (const name of classified) {
      if (!fs.existsSync(path.join(root, name))) {
        throw new Error(`boundary-manifest.json references missing module ${name}`)
      }
    }
    for (const name of guiModules) {
      if (classified.filter((item) => item === `gui/${name}`).length !== 1) {
        throw new Error(`boundary-manifest.json must classify gui/${name} exactly once`)
      }
    }
  ' "$plugin_dir"
}

# Read-only comparison of the installed plugin against this checkout. Local
# releases can be installed before a fix lands, so verifying the installed
# files against the revision being built makes a stale release visible instead
# of letting an old GUI or engine keep running.
verify_installed_plugin() {
  local stamped_manifest status=0
  stamped_manifest="$(mktemp "${TMPDIR:-/tmp}/oc-fleet-verify.XXXXXX")"
  stamp_package_json "$repo/plugin/package.json" "$stamped_manifest"
  compare_installed_plugin "$stamped_manifest" || status=$?
  rm -f "$stamped_manifest"
  return "$status"
}

# The installed package.json carries the stamped version, so it is compared
# against a stamped copy of the checkout manifest rather than the tracked file.
compare_installed_plugin() {
  local stamped_manifest="$1"
  local relative
  for relative in package.json package-lock.json boundary-manifest.json src gui; do
    local source="$repo/plugin/$relative"
    if [ "$relative" = "package.json" ]; then
      source="$stamped_manifest"
    fi
    local installed="$plugin_install_dir/$relative"
    if [ ! -e "$source" ]; then
      echo "install: checkout is missing plugin/$relative" >&2
      return 1
    fi
    if [ ! -e "$installed" ]; then
      echo "install: installed plugin is missing $relative; run ./install.sh to reinstall" >&2
      return 1
    fi
    if [ -d "$source" ]; then
      if [ ! -d "$installed" ] || ! diff -qr "$source" "$installed" >/dev/null; then
        echo "install: installed plugin $relative does not match this checkout; run ./install.sh to reinstall" >&2
        return 1
      fi
    elif [ ! -f "$installed" ] || ! cmp -s "$source" "$installed"; then
      echo "install: installed plugin $relative does not match this checkout; run ./install.sh to reinstall" >&2
      return 1
    fi
  done
  if [ ! -f "$installed_release_archive" ]; then
    echo "install: installed release archive is missing at $installed_release_archive; run ./install.sh to reinstall" >&2
    return 1
  fi
}

verify_installed_engine() {
  if [ ! -d "$repo/artifacts/engine" ]; then
    echo "install: artifacts/engine is absent; skipped installed engine comparison"
    return 0
  fi
  if [ ! -d "$engine_install_dir" ]; then
    echo "install: installed engine is missing at $engine_install_dir; run ./install.sh to reinstall" >&2
    return 1
  fi
  if ! diff -qr "$repo/artifacts/engine" "$engine_install_dir" >/dev/null; then
    echo "install: installed engine does not match artifacts/engine; run ./install.sh to reinstall" >&2
    return 1
  fi
}

# Compare the installed skill payload with the checkout and confirm each
# managed global discovery link resolves to the installed SKILL.md.
verify_installed_skills() {
  if [ ! -d "$skills_install_dir" ]; then
    echo "install: installed skills are missing at $skills_install_dir; run ./install.sh to reinstall" >&2
    return 1
  fi
  if ! diff -qr "$repo/skills" "$skills_install_dir" >/dev/null; then
    echo "install: installed skills do not match this checkout; run ./install.sh to reinstall" >&2
    return 1
  fi
  local skill expected link
  for skill in fleet-testing fleet-cqrs fleet-ui-design; do
    expected="$skills_install_dir/$skill/SKILL.md"
    link="$config_dir/skills/$skill/SKILL.md"
    if [ ! -L "$link" ] || [ "$(readlink "$link")" != "$expected" ] || [ ! -e "$link" ]; then
      echo "install: installed skill link is missing or stale at $link; run ./install.sh to reinstall" >&2
      return 1
    fi
  done
}

if [ "$mode" = "verify" ]; then
  if [ ! -d "$plugin_install_dir" ]; then
    echo "install: no installed plugin at $plugin_install_dir; run ./install.sh to install a local release" >&2
    exit 1
  fi
  if ! verify_gui_package "$plugin_install_dir"; then
    echo "install: installed plugin package is incomplete; run ./install.sh to reinstall" >&2
    exit 1
  fi
  verify_installed_plugin
  verify_installed_skills
  verify_installed_engine
  echo "installed oc-fleet $stamped_version matches this checkout"
  echo "  plugin: $plugin_install_dir"
  echo
  echo "Reload OpenCode and restart the OpenCode service or Desktop app if it was running before the install."
  exit 0
fi

# Validate required assets and preflight managed links before removing stale
# staging, building, or rotating release archives, so a missing asset or a
# non-symlink collision leaves user files and the previous release untouched.
for agent in fleet.md fleet-loop.md fleet-architect.md fleet-worker.md fleet-reviewer.md fleet-verifier.md fleet-scout.md; do
  if [ ! -f "$repo/agents/$agent" ]; then
    echo "install: missing required agent prompt: $agent" >&2
    exit 1
  fi
done
for skill in fleet-testing fleet-cqrs fleet-ui-design; do
  if [ ! -f "$repo/skills/$skill/SKILL.md" ]; then
    echo "install: missing required skill: $skill" >&2
    exit 1
  fi
done

for managed_dir in "$config_dir" "$config_dir/agents" "$config_dir/skills"; do
  if { [ -e "$managed_dir" ] || [ -L "$managed_dir" ]; } && [ ! -d "$managed_dir" ]; then
    echo "install: refusing to overwrite non-directory $managed_dir" >&2
    exit 1
  fi
done
for agent in "$repo"/agents/*.md; do
  target="$config_dir/agents/$(basename "$agent")"
  if [ -e "$target" ] && [ ! -L "$target" ]; then
    echo "install: refusing to overwrite non-symlink $target" >&2
    exit 1
  fi
done
for skill in fleet-testing fleet-cqrs fleet-ui-design; do
  skill_config_dir="$config_dir/skills/$skill"
  target="$skill_config_dir/SKILL.md"
  if [ -e "$target" ] && [ ! -L "$target" ]; then
    echo "install: refusing to overwrite non-symlink $target" >&2
    exit 1
  fi
  if [ -e "$skill_config_dir" ] && [ ! -d "$skill_config_dir" ]; then
    echo "install: refusing to overwrite non-directory $skill_config_dir" >&2
    exit 1
  fi
done

remove_stale_install_dirs

echo "publishing the oc-fleet engine…"
dotnet publish "$repo/src/OcFleet.Engine/OcFleet.Engine.csproj" -c Release -o "$repo/artifacts/engine" --nologo -warnaserror

echo "packaging local release oc-fleet-${version}…"
rm -rf "$release_dir"
mkdir -p "$release_dir/plugin" "$release_dir/engine" "$release_dir/agents" "$release_dir/skills"
mkdir -p "$data_install_dir/releases"
# Keep a superseded build for rollback when the version has not changed.
if [ -f "$release_archive" ]; then
  mv "$release_archive" "$release_root/oc-fleet-$version-$build_stamp.tar.gz"
fi
if [ -f "$installed_release_archive" ]; then
  mv "$installed_release_archive" "$data_install_dir/releases/oc-fleet-$version-$build_stamp.tar.gz"
fi
cp "$repo/plugin/package-lock.json" "$release_dir/plugin/"
stamp_package_json "$repo/plugin/package.json" "$release_dir/plugin/package.json"
cp -R "$repo/plugin/src" "$release_dir/plugin/src"
cp -R "$repo/plugin/gui" "$release_dir/plugin/gui"
cp "$repo/plugin/boundary-manifest.json" "$release_dir/plugin/"
verify_gui_package "$release_dir/plugin"
(cd "$release_dir/plugin" && npm ci --omit=dev --no-audit --no-fund)
if [ -d "$repo/artifacts/engine" ]; then
  cp -R "$repo/artifacts/engine/." "$release_dir/engine/"
fi
cp "$repo"/agents/*.md "$release_dir/agents/"
cp -R "$repo/skills/." "$release_dir/skills/"

cat > "$release_dir/RELEASE.json" <<EOF
{
  "name": "oc-fleet",
  "version": "$stamped_version"
}
EOF
# Disable macOS AppleDouble metadata and, when supported by the local tar,
# extended attribute packing so release archives stay portable.
export COPYFILE_DISABLE=1
if tar --no-xattrs -cf /dev/null --files-from /dev/null 2>/dev/null; then
  tar --no-xattrs -czf "$release_archive" -C "$release_root" "oc-fleet-$version"
else
  tar -czf "$release_archive" -C "$release_root" "oc-fleet-$version"
fi
cp "$release_archive" "$installed_release_archive"

echo "installing the OpenCode plugin…"
replace_dir "$release_dir/plugin" "$plugin_install_dir" "$config_dir"
verify_gui_package "$plugin_install_dir"

engine_installed=0
if [ -f "$release_dir/engine/oc-fleet-engine.dll" ]; then
  echo "installing the oc-fleet engine…"
  replace_dir "$release_dir/engine" "$engine_install_dir" "$data_install_dir"
  engine_installed=1
fi

mkdir -p "$config_dir/agents"
echo "installing the oc-fleet agents…"
replace_dir "$release_dir/agents" "$agents_install_dir" "$data_install_dir"
for agent in "$agents_install_dir"/*.md; do
  target="$config_dir/agents/$(basename "$agent")"
  ln -sfn "$agent" "$target"
done

# Prune links to prompts that were removed since the previous install.
for link in "$config_dir/agents"/*.md; do
  if [ -L "$link" ]; then
    target="$(readlink "$link")"
    case "$target" in
      "$agents_install_dir"/*)
        if [ ! -e "$target" ]; then
          rm -f "$link"
        fi
        ;;
    esac
  fi
done

echo "installing the oc-fleet skills…"
replace_dir "$release_dir/skills" "$skills_install_dir" "$data_install_dir"
mkdir -p "$config_dir/skills"
for skill in fleet-testing fleet-cqrs fleet-ui-design; do
  mkdir -p "$config_dir/skills/$skill"
  ln -sfn "$skills_install_dir/$skill/SKILL.md" "$config_dir/skills/$skill/SKILL.md"
done

# Prune links to skills that were removed since the previous install. Only
# links pointing into the managed skills directory are removed.
for link in "$config_dir/skills"/fleet-*/SKILL.md; do
  if [ -L "$link" ]; then
    target="$(readlink "$link")"
    case "$target" in
      "$skills_install_dir"/*)
        if [ ! -e "$target" ]; then
          rm -f "$link"
        fi
        ;;
    esac
  fi
done

# Remove old CLI symlinks from earlier installations. The plugin does not use them.
for binary in fleetctl fleetd; do
  target="${FLEET_BIN_DIR:-$HOME/.local/bin}/$binary"
  if [ -L "$target" ]; then
    rm -f "$target"
  fi
done

echo
echo "installed oc-fleet $stamped_version"
echo "  plugin: $plugin_install_dir"
if [ "$engine_installed" -eq 1 ]; then
  echo "  engine: $engine_install_dir"
fi
echo "  agents: $agents_install_dir (linked into $config_dir/agents)"
echo "  skills: $skills_install_dir (linked into $config_dir/skills)"
echo "  release: $data_install_dir/releases/oc-fleet-$version.tar.gz"
echo
echo "Keep the installed plugin in your global opencode.json(c) by its installed path:"
echo
echo "  \"plugins\": ["
echo "    { \"package\": \"./plugins/oc-fleet\" }"
echo "  ]"
echo
echo "The package path is relative to the OpenCode config directory; do not point it at a repository checkout."
echo "Then reload OpenCode (/reload) or restart the OpenCode service or Desktop app."
