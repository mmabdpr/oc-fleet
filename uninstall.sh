#!/usr/bin/env bash
set -euo pipefail

repo="$(cd -P "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
config_dir="${OPENCODE_CONFIG_DIR:-${XDG_CONFIG_HOME:-$HOME/.config}/opencode}"
bin_dir="${FLEET_BIN_DIR:-$HOME/.local/bin}"

for agent in "$repo"/agents/*.md; do
  target="$config_dir/agents/$(basename "$agent")"
  if [ -L "$target" ] && [ "$(readlink "$target")" = "$agent" ]; then
    rm -f "$target"
  fi
done

for binary in fleetctl fleetd; do
  target="$bin_dir/$binary"
  if [ -L "$target" ] && [ "$(readlink "$target")" = "$repo/bin/$binary" ]; then
    rm -f "$target"
  fi
done

echo "removed oc-fleet agent and old CLI symlinks"
echo "Remove the oc-fleet plugin entry from opencode.json(c) to unload it."
