#!/usr/bin/env bash
# Lets the administration pages manage the scanner modules. The mail server has no administrator rights: it
# leaves a request in a folder of its own, and this script, started by systemd as root, carries out the few
# things it knows. Nothing from the request is ever run or passed on.
#
#   sudo ./module-helper-linux.sh --install <data folder>   set it up (the install script does this)
#   sudo ./module-helper-linux.sh --uninstall               take it away
set -euo pipefail
fail() { echo "$*" >&2; exit 1; }
[ "$(id -u)" -eq 0 ] || fail "Run as root (sudo)."

home=/opt/rjlp-mail-modules/helper
state=/var/lib/rjlp-mail-modules
units=/etc/systemd/system

if [ "${1:-}" = "--uninstall" ]; then
  systemctl disable --now rjlp-mail-modules.path 2>/dev/null || true
  rm -f "$units/rjlp-mail-modules.path" "$units/rjlp-mail-modules.service"
  rm -rf "$home" "$state/state.txt" "$state/job.txt" "$state/job.log"
  systemctl daemon-reload
  exit 0
fi

if [ "${1:-}" = "--install" ]; then
  data="${2:-}"
  [[ "$data" =~ ^/[A-Za-z0-9._/@+-]+$ ]] || fail "The data folder must be a full path without spaces."
  source="$(cd "$(dirname "$0")" && pwd)"
  install -d -m 0755 /opt/rjlp-mail-modules "$home" "$state"
  if [ "$source" != "$home" ]; then
    install -m 0755 "$source/module-helper-linux.sh" "$source/clamav-linux.sh" "$source/spamscanner-linux.sh" "$home/"
  fi
  cat > "$units/rjlp-mail-modules.path" <<UNIT
[Unit]
Description=Requests to manage the RJLP-Mail Server modules

[Path]
PathExists=$data/module-requests/request

[Install]
WantedBy=multi-user.target
UNIT
  cat > "$units/rjlp-mail-modules.service" <<UNIT
[Unit]
Description=Manages the RJLP-Mail Server modules

[Service]
Type=oneshot
ExecStart=$home/module-helper-linux.sh --run $data/module-requests/request
TimeoutStartSec=45min
UNIT
  systemctl daemon-reload
  systemctl enable rjlp-mail-modules.path
  systemctl restart rjlp-mail-modules.path
  "$home/module-helper-linux.sh" --state
  exit 0
fi

clam_service() { if command -v apt-get >/dev/null; then echo clamav-daemon; else echo clamd@scan; fi; }
spam_unit="$units/rjlp-mail-spamscanner.service"
yes_no() { if "$@" >/dev/null 2>&1; then echo yes; else echo no; fi; }

write_state() {
  install -d -m 0755 "$state"
  {
    echo "helper=1"
    if [ -f /etc/rjlp-mail-server/module-clamav ]; then echo "clamav.installed=yes"
    elif command -v clamd >/dev/null; then echo "clamav.installed=external"
    else echo "clamav.installed=no"; fi
    echo "clamav.running=$(yes_no systemctl is-active --quiet "$(clam_service)")"
    if [ -f "$spam_unit" ]; then
      echo "spamscanner.installed=yes"
      if grep -q -- --no-cloudflare "$spam_unit"; then echo "spamscanner.cloudflare=no"; else echo "spamscanner.cloudflare=yes"; fi
    else echo "spamscanner.installed=no"; fi
    echo "spamscanner.running=$(yes_no systemctl is-active --quiet rjlp-mail-spamscanner)"
  } > "$state/state.new"
  chmod 0644 "$state/state.new"
  mv -f "$state/state.new" "$state/state.txt"
}

if [ "${1:-}" = "--state" ]; then write_state; exit 0; fi
[ "${1:-}" = "--run" ] && [ -n "${2:-}" ] || fail "See the top of this script for its options."

request="$2"
line=""
if [ -f "$request" ] && [ ! -L "$request" ]; then line="$(timeout 5 head -c 200 -- "$request" | head -n 1 || true)"; fi
rm -f -- "$request"
pattern='^([0-9a-f]{32}) (clamav|spamscanner) (status|start|stop|restart|install|update|remove|signatures|logs|cloudflare-on|cloudflare-off)$'
[[ "$line" =~ $pattern ]] || fail "Ignored a request that is not understood."
id="${BASH_REMATCH[1]}" module="${BASH_REMATCH[2]}" verb="${BASH_REMATCH[3]}"

job() {
  echo "$id $module $verb $1" > "$state/job.new"
  chmod 0644 "$state/job.new"
  mv -f "$state/job.new" "$state/job.txt"
}

control() { # start|stop|restart
  local services
  if [ "$module" = clamav ]; then
    [ -f /etc/rjlp-mail-server/module-clamav ] || fail "ClamAV was not installed as a module here."
    services="$(clam_service) clamav-freshclam"
    if systemctl cat clamav-daemon.socket >/dev/null 2>&1; then services="clamav-daemon.socket $services"; fi
  else
    [ -f "$spam_unit" ] || fail "Spam Scanner was not installed as a module here."
    services=rjlp-mail-spamscanner
  fi
  # shellcheck disable=SC2086
  case "$1" in
    start) systemctl enable $services; systemctl start $services ;;
    stop) systemctl disable $services; systemctl stop $services ;;
    restart) systemctl restart $services ;;
  esac
  echo "Done."
}

run() {
  local script="$home/$module-linux.sh"
  case "$verb" in
    status) ;;
    start|stop|restart) control "$verb" ;;
    install) "$script" --no-server ;;
    update) if [ "$module" = spamscanner ]; then "$script" --no-server --latest; else "$script" --no-server; fi ;;
    remove) "$script" --no-server --remove ;;
    signatures)
      [ "$module" = clamav ] || fail "Only ClamAV has virus signatures."
      systemctl stop clamav-freshclam 2>/dev/null || true
      freshclam
      systemctl start clamav-freshclam ;;
    logs)
      if [ "$module" = clamav ]; then journalctl --no-pager -n 200 -u "$(clam_service)" -u clamav-freshclam
      else journalctl --no-pager -n 200 -u rjlp-mail-spamscanner; fi ;;
    cloudflare-on|cloudflare-off)
      [ "$module" = spamscanner ] && [ -f "$spam_unit" ] || fail "Spam Scanner was not installed as a module here."
      sed -i 's/ --no-cloudflare//' "$spam_unit"
      [ "$verb" = cloudflare-on ] || sed -i '/^ExecStart=/ s/$/ --no-cloudflare/' "$spam_unit"
      systemctl daemon-reload
      systemctl try-restart rjlp-mail-spamscanner
      echo "Done." ;;
  esac
}

install -d -m 0755 "$state"
if [ "$verb" != status ]; then
  job running
  : > "$state/job.log"
  chmod 0644 "$state/job.log"
  # A separate shell, so that any failure inside is noticed.
  set +e
  (set -e; run) >> "$state/job.log" 2>&1
  result=$?
  set -e
  write_state
  if [ "$result" = 0 ]; then job ok; else job failed; fi
else
  write_state
fi
