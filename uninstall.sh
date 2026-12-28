#!/usr/bin/env bash
set -euo pipefail

repo="$(cd -P "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
config_dir="${OPENCODE_CONFIG_DIR:-${XDG_CONFIG_HOME:-$HOME/.config}/opencode}"
bin_dir="${FLEET_BIN_DIR:-$HOME/.local/bin}"
data_install_dir="$HOME/.local/share/oc-fleet"
agents_install_dir="$data_install_dir/agents"
skills_install_dir="$data_install_dir/skills"

# Remove managed agent links pointing at this checkout or the installed agents
# directory; user agents, custom links, and configuration stay untouched.
for link in "$config_dir/agents"/*.md; do
  if [ -L "$link" ]; then
    target="$(readlink "$link")"
    case "$target" in
      "$repo"/agents/* | "$agents_install_dir"/*)
        rm -f "$link"
        ;;
    esac
  fi
done

# Remove only managed fleet skill links that point into the installed skills
# directory; user skills, custom links, and configuration stay untouched.
for link in "$config_dir/skills"/fleet-*/SKILL.md; do
  if [ -L "$link" ]; then
    target="$(readlink "$link")"
    case "$target" in
      "$skills_install_dir"/*)
        rm -f "$link"
        ;;
    esac
  fi
done

for binary in fleetctl fleetd; do
  target="$bin_dir/$binary"
  if [ -L "$target" ] && [ "$(readlink "$target")" = "$repo/bin/$binary" ]; then
    rm -f "$target"
  fi
done

echo "removed oc-fleet managed agent and skill links and old CLI symlinks"
echo "Remove the oc-fleet plugin entry from opencode.json(c) to unload it."
