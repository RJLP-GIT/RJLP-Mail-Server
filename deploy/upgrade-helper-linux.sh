#!/usr/bin/env bash
# Lets the administration pages upgrade the server. The mail server has no administrator rights: it leaves a
# release package and its checksum in a folder of its own, and this script, started by systemd as root, unpacks it
# and runs the install script inside. That script puts the old version back if the new one does not answer.
#
# Whoever can use the administration pages as a full administrator can therefore run any program on this computer.
# Leave this out with install-linux.sh --no-web-upgrade.
#
#   sudo ./upgrade-helper-linux.sh --install <data folder>   set it up (the install script does this)
#   sudo ./upgrade-helper-linux.sh --uninstall               take it away
set -euo pipefail
fail() { echo "$*" >&2; exit 1; }
[ "$(id -u)" -eq 0 ] || fail "Run as root (sudo)."

home=/opt/rjlp-mail-upgrade
base=/var/lib/rjlp-mail-upgrade
state="$base/state"
units=/etc/systemd/system

if [ "${1:-}" = "--uninstall" ]; then
  systemctl disable --now rjlp-mail-upgrade.path 2>/dev/null || true
  rm -f "$units/rjlp-mail-upgrade.path" "$units/rjlp-mail-upgrade.service"
  rm -rf "$home" "$state"
  systemctl daemon-reload
  exit 0
fi

if [ "${1:-}" = "--install" ]; then
  data="${2:-}"
  [[ "$data" =~ ^/[A-Za-z0-9._/@+-]+$ ]] || fail "The data folder must be a full path without spaces."
  install -d -m 0755 "$home" "$base" "$state"
  # install replaces the file rather than writing into it, so a running copy is not disturbed.
  [ "$(cd "$(dirname "$0")" && pwd)" = "$home" ] || install -m 0755 "$0" "$home/upgrade-helper-linux.sh"
  cat > "$units/rjlp-mail-upgrade.path" <<UNIT
[Unit]
Description=Requests to upgrade RJLP-Mail Server

[Path]
PathExists=$data/upgrade/request

[Install]
WantedBy=multi-user.target
UNIT
  cat > "$units/rjlp-mail-upgrade.service" <<UNIT
[Unit]
Description=Upgrades RJLP-Mail Server

[Service]
Type=oneshot
ExecStart=$home/upgrade-helper-linux.sh --run $data/upgrade
TimeoutStartSec=45min
UNIT
  systemctl daemon-reload
  systemctl enable rjlp-mail-upgrade.path
  systemctl restart rjlp-mail-upgrade.path
  echo "helper=1" > "$state/helper.txt"
  chmod 0644 "$state/helper.txt"
  exit 0
fi

[ "${1:-}" = "--run" ] && [ -n "${2:-}" ] || fail "See the top of this script for its options."
folder="$2"
request="$folder/request"
line=""
if [ -f "$request" ] && [ ! -L "$request" ]; then line="$(timeout 5 head -c 200 -- "$request" | head -n 1 || true)"; fi
rm -f -- "$request"
pattern='^([0-9a-f]{32}) ([0-9a-f]{64}) ([0-9]+\.[0-9]+\.[0-9]+)$'
[[ "$line" =~ $pattern ]] || fail "Ignored a request that is not understood."
sha="${BASH_REMATCH[2]}" version="${BASH_REMATCH[3]}"

job() {
  echo "$1 $version" > "$state/upgrade.new"
  chmod 0644 "$state/upgrade.new"
  mv -f "$state/upgrade.new" "$state/upgrade.txt"
}

run() {
  local work="$base/work"
  rm -rf "$work"
  install -d -m 0700 "$work" "$work/package"
  # Copied first and then checked, so what is run is what was checked.
  cp -- "$folder/package.tar.gz" "$work/package.tar.gz"
  echo "$sha  $work/package.tar.gz" | sha256sum -c --quiet - || fail "The package changed after it was chosen."
  tar -xzf "$work/package.tar.gz" -C "$work/package" --no-same-owner
  bash "$work/package/rjlp-mail-server-$version-"*/deploy/install-linux.sh
}

job running
echo "Upgrading to $version" > "$state/upgrade.log"
chmod 0644 "$state/upgrade.log"
set +e
(set -e; run) >> "$state/upgrade.log" 2>&1
result=$?
set -e
rm -rf "$base/work"
rm -f -- "$folder/package.tar.gz"
if [ "$result" = 0 ]; then job ok; else job failed; fi
