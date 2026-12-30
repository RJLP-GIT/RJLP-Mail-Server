#!/usr/bin/env bash
# Optional module: the ClamAV virus scanner from the distribution's packages, as its own services.
#
#   sudo ./clamav-linux.sh            install and switch scanning on
#   sudo ./clamav-linux.sh --remove   switch scanning off and remove what this script installed
#   --no-server leaves the mail server's settings alone (used when it is run from the administration pages).
#
# ClamAV needs about 3 GB of memory for its signatures.
set -euo pipefail
fail() { echo "$*" >&2; exit 1; }
[ "$(id -u)" -eq 0 ] || fail "Run as root (sudo)."

marker=/etc/rjlp-mail-server/module-clamav
dropin=/etc/systemd/system/clamav-daemon.socket.d/rjlp-mail.conf
unit=/etc/systemd/system/rjlp-mail-server.service

# Tells the mail server to use the module or not, as its own user so the settings file keeps its owner.
server_module() {
  [ -z "$no_server" ] || return 0
  local line
  line="$(sed -n 's/^ExecStart=\(.*\) --config \(.*\) serve$/\1 \2/p' "$unit" 2>/dev/null | head -n 1)"
  if [ -z "$line" ]; then
    echo "The mail server is not installed as a service here. Run: rjlp-mail-server module $1 clamav" >&2
    return 0
  fi
  runuser -u rjlp-mail -- "${line%% *}" --config "${line##* }" module "$1" clamav >/dev/null ||
    fail "Could not $1 the module in the mail server. A newer version of the mail server is needed."
  systemctl try-restart rjlp-mail-server
}
no_server=""
if [ "${1:-}" = "--no-server" ]; then no_server=1; shift; fi
answers() { (exec 3<>/dev/tcp/127.0.0.1/3310) 2>/dev/null; }

if command -v apt-get >/dev/null; then
  packages="clamav-daemon clamav-freshclam" service=clamav-daemon conf=/etc/clamav/clamd.conf
elif command -v dnf >/dev/null; then
  packages="clamav clamd clamav-update" service=clamd@scan conf=/etc/clamd.d/scan.conf
else
  fail "Only apt and dnf systems are handled. Install ClamAV, have clamd listen on 127.0.0.1:3310, and switch it on in Settings."
fi

if [ "${1:-}" = "--remove" ]; then
  # The server stops asking first, so that no mail is turned away while the scanner goes.
  server_module disable
  if [ -f "$marker" ]; then
    systemctl disable --now "$service" clamav-freshclam 2>/dev/null || true
    rm -f "$dropin" "$marker"
    systemctl daemon-reload
    # shellcheck disable=SC2086
    if command -v apt-get >/dev/null; then apt-get remove -y $packages; else dnf remove -y $packages; fi
    echo "ClamAV has been removed and virus scanning switched off."
  else
    echo "Virus scanning is switched off. ClamAV was not installed by this script, so it is left in place."
  fi
  exit 0
fi
[ $# -eq 0 ] || fail "The options are --remove and --no-server."

# Remember whether ClamAV is ours to remove later.
if command -v clamd >/dev/null; then installed_before=1; else installed_before=0; fi
if command -v apt-get >/dev/null; then
  apt-get update
  # shellcheck disable=SC2086
  apt-get install -y $packages
else
  rpm -q epel-release >/dev/null 2>&1 || dnf install -y epel-release || true
  # shellcheck disable=SC2086
  dnf install -y $packages
fi
[ "$installed_before" = 1 ] || { mkdir -p "$(dirname "$marker")"; touch "$marker"; }

# Listen on this computer only, and take messages as large as the server can be set to accept.
sed -i '/^Example/d; /^\(TCPSocket\|TCPAddr\|StreamMaxLength\)[[:space:]]/d' "$conf"
printf 'TCPSocket 3310\nTCPAddr 127.0.0.1\nStreamMaxLength 210M\n' >> "$conf"
grep -q '^LocalSocket ' "$conf" || echo 'LocalSocket /run/clamd.scan/clamd.sock' >> "$conf"

echo "Downloading virus signatures (a few hundred MB)..."
systemctl stop clamav-freshclam 2>/dev/null || true
freshclam || fail "The signatures could not be downloaded. Run this script again later."
systemctl enable --now clamav-freshclam

# Debian and Ubuntu start clamd from a socket unit, which decides where it listens.
if systemctl list-unit-files clamav-daemon.socket >/dev/null 2>&1 && systemctl cat clamav-daemon.socket >/dev/null 2>&1; then
  mkdir -p "$(dirname "$dropin")"
  printf '[Socket]\nListenStream=127.0.0.1:3310\n' > "$dropin"
  systemctl daemon-reload
  systemctl stop "$service" clamav-daemon.socket
  systemctl enable --now clamav-daemon.socket
fi
systemctl enable "$service"
systemctl restart "$service"

echo "Starting the scanner; loading the signatures takes a minute or two..."
for _ in $(seq 72); do answers && break; sleep 5; done
answers || fail "The scanner did not start answering. See: journalctl -u $service. Is there enough memory?"
# The socket unit listens before clamd is ready, so wait for a reply too.
for _ in $(seq 72); do
  reply="$( (exec 3<>/dev/tcp/127.0.0.1/3310; printf 'zPING\0' >&3; timeout 5 cat <&3 | tr -d '\0') 2>/dev/null || true)"
  [ "$reply" = PONG ] && break
  sleep 5
done
[ "$reply" = PONG ] || fail "The scanner did not start answering. See: journalctl -u $service. Is there enough memory?"

server_module enable
echo "ClamAV is running and mail is now scanned. Check the Health page."
