#!/usr/bin/env bash
set -euo pipefail

repo="$(cd -P "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
config_dir="${OPENCODE_CONFIG_DIR:-${XDG_CONFIG_HOME:-$HOME/.config}/opencode}"

if ! command -v dotnet >/dev/null 2>&1; then
  echo "install: dotnet is required" >&2
  exit 1
fi

if ! command -v npm >/dev/null 2>&1; then
  echo "install: npm is required to build the OpenCode plugin GUI" >&2
  exit 1
fi

echo "publishing the oc-fleet engine…"
dotnet publish "$repo/src/OcFleet.Engine/OcFleet.Engine.csproj" -c Release -o "$repo/artifacts/engine" --nologo

echo "building the OpenCode plugin…"
(cd "$repo/plugin" && npm install --no-audit --no-fund && npm run build:gui)

mkdir -p "$config_dir/agents"

for agent in "$repo"/agents/*.md; do
  target="$config_dir/agents/$(basename "$agent")"
  if [ -e "$target" ] && [ ! -L "$target" ]; then
    echo "install: refusing to overwrite non-symlink $target" >&2
    exit 1
  fi
  ln -sfn "$agent" "$target"
done

# Remove old CLI symlinks from earlier installations. The plugin does not use them.
for binary in fleetctl fleetd; do
  target="${FLEET_BIN_DIR:-$HOME/.local/bin}/$binary"
  if [ -L "$target" ]; then
    rm -f "$target"
  fi
done

echo "installed fleet agents in $config_dir/agents"
echo
echo "Add the plugin to your global opencode.json(c):"
echo
echo "  \"plugins\": ["
echo "    { \"package\": \"$repo/plugin\" }"
echo "  ]"
echo
echo "Then reload OpenCode. Use /fleet in a session, or the command palette."
