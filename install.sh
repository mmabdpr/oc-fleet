#!/usr/bin/env bash
set -euo pipefail

repo="$(cd -P "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
config_dir="${OPENCODE_CONFIG_DIR:-${XDG_CONFIG_HOME:-$HOME/.config}/opencode}"
release_root="$repo/artifacts/releases"

if ! command -v dotnet >/dev/null 2>&1; then
  echo "install: dotnet is required" >&2
  exit 1
fi

if ! command -v npm >/dev/null 2>&1; then
  echo "install: npm is required to build the OpenCode plugin GUI" >&2
  exit 1
fi

if ! command -v node >/dev/null 2>&1; then
  echo "install: node is required to read the plugin version" >&2
  exit 1
fi

version="$(cd "$repo/plugin" && node -p "JSON.parse(require('node:fs').readFileSync('package.json','utf8')).version")"
release_dir="$release_root/oc-fleet-$version"
plugin_install_dir="$config_dir/plugins/oc-fleet"
data_install_dir="$HOME/.local/share/oc-fleet"
engine_install_dir="$data_install_dir/engine"
agents_install_dir="$data_install_dir/agents"

replace_dir() {
  local src="$1"
  local dest="$2"
  local parent staging
  parent="$(dirname "$dest")"
  mkdir -p "$parent"
  staging="$(mktemp -d "$parent/.oc-fleet-install.XXXXXX")"
  cp -R "$src/." "$staging/"
  chmod 755 "$staging"
  rm -rf "$dest"
  mv "$staging" "$dest"
}

echo "publishing the oc-fleet engine…"
dotnet publish "$repo/src/OcFleet.Engine/OcFleet.Engine.csproj" -c Release -o "$repo/artifacts/engine" --nologo

echo "building the OpenCode plugin…"
(cd "$repo/plugin" && npm ci --no-audit --no-fund && npm run build:gui)

echo "packaging local release oc-fleet-${version}…"
rm -rf "$release_dir"
mkdir -p "$release_dir/plugin" "$release_dir/engine" "$release_dir/agents"
cp "$repo/plugin/package.json" "$repo/plugin/package-lock.json" "$release_dir/plugin/"
cp -R "$repo/plugin/src" "$release_dir/plugin/src"
cp -R "$repo/plugin/dist" "$release_dir/plugin/dist"
(cd "$release_dir/plugin" && npm ci --omit=dev --no-audit --no-fund)
if [ -d "$repo/artifacts/engine" ]; then
  cp -R "$repo/artifacts/engine/." "$release_dir/engine/"
fi
cp "$repo"/agents/*.md "$release_dir/agents/"
cat > "$release_dir/RELEASE.json" <<EOF
{
  "name": "oc-fleet",
  "version": "$version"
}
EOF
tar -czf "$release_root/oc-fleet-$version.tar.gz" -C "$release_root" "oc-fleet-$version"
mkdir -p "$data_install_dir/releases"
cp "$release_root/oc-fleet-$version.tar.gz" "$data_install_dir/releases/oc-fleet-$version.tar.gz"

echo "installing the OpenCode plugin…"
replace_dir "$release_dir/plugin" "$plugin_install_dir"

engine_installed=0
if [ -f "$release_dir/engine/oc-fleet-engine.dll" ]; then
  echo "installing the oc-fleet engine…"
  replace_dir "$release_dir/engine" "$engine_install_dir"
  engine_installed=1
fi

mkdir -p "$config_dir/agents"
for agent in "$release_dir"/agents/*.md; do
  target="$config_dir/agents/$(basename "$agent")"
  if [ -e "$target" ] && [ ! -L "$target" ]; then
    echo "install: refusing to overwrite non-symlink $target" >&2
    exit 1
  fi
done

echo "installing the oc-fleet agents…"
replace_dir "$release_dir/agents" "$agents_install_dir"
for agent in "$agents_install_dir"/*.md; do
  target="$config_dir/agents/$(basename "$agent")"
  ln -sfn "$agent" "$target"
done

# Remove old CLI symlinks from earlier installations. The plugin does not use them.
for binary in fleetctl fleetd; do
  target="${FLEET_BIN_DIR:-$HOME/.local/bin}/$binary"
  if [ -L "$target" ]; then
    rm -f "$target"
  fi
done

echo
echo "installed oc-fleet $version"
echo "  plugin: $plugin_install_dir"
if [ "$engine_installed" -eq 1 ]; then
  echo "  engine: $engine_install_dir"
fi
echo "  agents: $agents_install_dir (linked into $config_dir/agents)"
echo "  release: $data_install_dir/releases/oc-fleet-$version.tar.gz"
echo
echo "Keep the installed plugin in your global opencode.json(c) by its installed path:"
echo
echo "  \"plugins\": ["
echo "    { \"package\": \"./plugins/oc-fleet\" }"
echo "  ]"
echo
echo "The package path is relative to the OpenCode config directory; do not point it at a repository checkout."
echo "Then reload OpenCode (/reload) or restart the OpenCode service."
