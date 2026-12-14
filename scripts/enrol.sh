#!/bin/bash
set -euo pipefail
stage="$(cd "$(dirname "$0")" && pwd)"
[ -f "$stage/winblip.pub" ] && [ -f "$stage/bridge/install.sh" ] || exit 1
if ! python3 -c 'import sqlite3, subprocess' >/dev/null 2>&1; then
  echo "Install Xcode Command Line Tools on the Mac with xcode-select --install, then retry." >&2
  exit 1
fi
if [ ! -f "$HOME/.blip/bin/blip-dispatch" ] || [ "${1:-}" = "--upgrade" ]; then
  perl -pi -e 's/\r$//' "$stage"/bridge/*        # in case the checkout came from Windows
  bash "$stage/bridge/install.sh" --no-check
  if [ -f "$stage/bridge/LICENSE" ]; then
    cp "$stage/bridge/LICENSE" "$HOME/.blip/Blip-LICENSE.txt"
  fi
else
  echo "A Blip bridge is already installed in ~/.blip/bin; left as it is."
fi
mkdir -p "$HOME/.ssh" && chmod 700 "$HOME/.ssh"
keys="$HOME/.ssh/authorized_keys"
[ -f "$keys" ] || (umask 077 && : > "$keys")
pub="$(tr -d '\r\n' < "$stage/winblip.pub")"
body="$(printf '%s' "$pub" | awk '{print $2}')"
if [ -z "$body" ]; then echo "winblip.pub is not a public key" >&2; exit 1; fi
if grep -qF "$body" "$keys"; then
  echo "This PC's key is already in authorized_keys."
else
  [ -e "$keys.before-winblip" ] || cp -p "$keys" "$keys.before-winblip"
  [ ! -s "$keys" ] || [ -z "$(tail -c1 "$keys")" ] || printf '\n' >> "$keys"
  printf 'restrict,command="$HOME/.blip/bin/blip-dispatch" %s\n' "$pub" >> "$keys"
  echo "Added this PC's key to authorized_keys, restricted to the Blip tools."
fi
