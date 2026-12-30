#!/usr/bin/env bash
# Moves a server installed as ActiveSync-Server over to RJLP-Mail Server, once. Settings and mail are copied, not
# moved: the old folders are left as they were and the old service is only switched off.
#   sudo deploy/migrate-from-activesync.sh
set -euo pipefail

fail() { echo "$*" >&2; exit 1; }
[ "$(id -u)" -eq 0 ] || fail "Run as root (sudo)."
repo="$(cd "$(dirname "$0")/.." && pwd)"

old_unit=/etc/systemd/system/activesync-server.service
app=/etc/rjlp-mail-server/app
config_dir=/etc/rjlp-mail-server/config
data=/var/lib/rjlp-mail-server
config="$config_dir/rjlp-mail-server.json"

[ -f "$old_unit" ] || fail "ActiveSync-Server is not installed as a service here. Use install-linux.sh."
[ ! -f /etc/systemd/system/rjlp-mail-server.service ] || fail "RJLP-Mail Server is already installed here."
line="$(sed -n 's/^ExecStart=\(.*\) --config \(.*\) serve$/\1 \2/p' "$old_unit" | head -n 1)"
[ -n "$line" ] || fail "Cannot tell where the settings are from $old_unit."
old_config="${line##* }"
[ -f "$old_config" ] || fail "There are no settings at $old_config."
# The scanner modules are registered under the old names, so they are removed first and added again afterwards.
if [ -f /etc/activesync-server/module-clamav ] || [ -f /etc/systemd/system/activesync-spamscanner.service ]; then
  fail "Remove ClamAV and Spam Scanner first (old administration pages, Settings, Modules), then run this again."
fi
[ -f "$repo/app/rjlp-mail-server" ] || fail "Run this from an unpacked release package."
for f in "$app" "$config_dir" "$data"; do
  [ ! -e "$f" ] || [ -z "$(ls -A "$f")" ] || fail "The folder $f is not empty."
done

was_running=0
systemctl is-active --quiet activesync-server && was_running=1
back() {
  code=$?
  trap - EXIT
  if [ "$code" -ne 0 ]; then
    set +e
    systemctl disable --now rjlp-mail-server 2>/dev/null
    rm -f /etc/systemd/system/rjlp-mail-server.service
    systemctl daemon-reload
    systemctl enable activesync-server 2>/dev/null
    [ "$was_running" = 0 ] || systemctl start activesync-server
    echo "The old server has been left in charge. Empty $app, $config_dir and $data before trying again." >&2
  fi
  exit "$code"
}
trap back EXIT
systemctl stop activesync-server

install -d -m 0755 "$app"
cp -R "$repo/app/." "$app/"
chmod 0755 "$app/rjlp-mail-server"
"$app/rjlp-mail-server" --config "$old_config" move "$config_dir" "$data"
mv "$config_dir/$(basename "$old_config")" "$config"
sed -i 's#RJLP-GIT/ActiveSync-Server#RJLP-GIT/RJLP-Mail-Server#g' "$config"

bash "$repo/deploy/install-linux.sh" --config-dir "$config_dir" --data-dir "$data"
systemctl disable activesync-server
systemctl disable --now activesync-modules.path activesync-upgrade.path 2>/dev/null || true
if [ "$was_running" = 1 ]; then
  systemctl enable --now rjlp-mail-server
  "$app/rjlp-mail-server" --config "$config" health
fi
trap - EXIT

cat <<MSG

Moved to RJLP-Mail Server. The old service is disabled and its folders are untouched.
Once you are satisfied, delete $old_unit and the old activesync folders.
Take a new full backup now, and add ClamAV or Spam Scanner again under Settings, Modules.
MSG
