#!/usr/bin/env bash
# Optional module: Spam Scanner (https://github.com/spamscanner/spamscanner), as its own service.
#
#   sudo ./spamscanner-linux.sh                        install, or update to the version this script names
#   sudo ./spamscanner-linux.sh --cloudflare-lookups   also ask Cloudflare's filtering DNS about names in links
#   sudo ./spamscanner-linux.sh --latest               install or update to the newest release, checked against
#                                                      the SHA-256 GitHub publishes for it
#   sudo ./spamscanner-linux.sh --remove               switch it off and uninstall
#   --no-server leaves the mail server's settings alone (used when it is run from the administration pages).
#
# Spam Scanner is not part of this project and is under the Business Source License 1.1: you may use it, but
# not to offer spam detection to others as a commercial service. Read its licence before installing.
set -euo pipefail
fail() { echo "$*" >&2; exit 1; }
[ "$(id -u)" -eq 0 ] || fail "Run as root (sudo)."

version=7.0.32
folder=/opt/rjlp-mail-modules/spamscanner
program="$folder/spamscanner"
service=rjlp-mail-spamscanner
unit_file="/etc/systemd/system/$service.service"
port=7832
mail_unit=/etc/systemd/system/rjlp-mail-server.service
# What it has learned, and the secret the mail server must show it.
model=/var/lib/$service/model.json
state=/var/lib/rjlp-mail-modules

# Tells the mail server to use the module or not, as its own user so the settings file keeps its owner.
server_module() {
  [ -z "$no_server" ] || return 0
  local line
  line="$(sed -n 's/^ExecStart=\(.*\) --config \(.*\) serve$/\1 \2/p' "$mail_unit" 2>/dev/null | head -n 1)"
  if [ -z "$line" ]; then
    echo "The mail server is not installed as a service here. Run: rjlp-mail-server module $1 spamscanner" >&2
    return 0
  fi
  runuser -u rjlp-mail -- "${line%% *}" --config "${line##* }" module "$1" spamscanner >/dev/null ||
    fail "Could not $1 the module in the mail server. A newer version of the mail server is needed."
  systemctl try-restart rjlp-mail-server
}
answers() { curl -fs --max-time 3 "http://127.0.0.1:$port/health" >/dev/null 2>&1; }

cloudflare=--no-cloudflare
latest="" remove="" no_server=""
# Lookups that were asked for before stay on.
if [ -f "$unit_file" ] && ! grep -q -- --no-cloudflare "$unit_file"; then cloudflare=""; fi
for option in "$@"; do
  case "$option" in
    --cloudflare-lookups) cloudflare="" ;;
    --latest) latest=1 ;;
    --no-server) no_server=1 ;;
    --remove) remove=1 ;;
    *) fail "The options are --cloudflare-lookups, --latest, --no-server and --remove." ;;
  esac
done
if [ -n "$remove" ]; then
  server_module disable
  if [ -f "$unit_file" ]; then
    systemctl disable --now "$service" 2>/dev/null || true
    rm -f "$unit_file" "$state/spamscanner.token" "$state/spamscanner.env"
    rm -rf "$folder" "/var/lib/$service" "/var/lib/private/$service"
    systemctl daemon-reload
    echo "Spam Scanner has been removed and switched off."
  else
    echo "Spam filtering is switched off. Spam Scanner was not installed by this script, so it is left in place."
  fi
  exit 0
fi

command -v curl >/dev/null || fail "Install curl first."
# One installed some other way is used as it is.
if [ ! -f "$unit_file" ] && answers; then
  echo "Spam Scanner already answers on port $port; leaving it as it is and switching it on."
  server_module enable
  exit 0
fi

case "$(uname -m)" in
  x86_64) arch=x64 sha256=2b3f178313e70706d0177347cd137c255193e74e10aea668c227591a28cabb11 ;;
  aarch64) arch=arm64 sha256=302aaec68d3cdf4f18c8eb7141ebcdf0603058ad85e051121a7551bf99721fee ;;
  *) fail "Unsupported architecture $(uname -m)" ;;
esac

if [ -n "$latest" ]; then
  release="$(curl -fsSL https://api.github.com/repos/spamscanner/spamscanner/releases/latest)"
  version="$(printf '%s' "$release" | tr ',{}' '\n\n\n' | awk -F'"' '$2=="tag_name"{sub(/^v/,"",$4); print $4; exit}')"
  sha256="$(printf '%s' "$release" | tr ',{}' '\n\n\n' |
    awk -F'"' -v want="spamscanner-linux-$arch" '$2=="name"{n=$4} $2=="digest" && n==want {sub(/^sha256:/,"",$4); print $4; exit}')"
  [[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ && "$sha256" =~ ^[0-9a-f]{64}$ ]] || fail "The latest release has no checksummed download."
fi

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
echo "Downloading Spam Scanner $version (about 130 MB)..."
curl -fsSL -o "$work/spamscanner" "https://github.com/spamscanner/spamscanner/releases/download/v$version/spamscanner-linux-$arch"
echo "$sha256  $work/spamscanner" | sha256sum -c --status || fail "The download does not match the expected checksum."
systemctl stop "$service" 2>/dev/null || true
install -d -m 0755 "$folder"
install -m 0755 "$work/spamscanner" "$program"
# The first lesson makes a copy of the model that comes with the program.
printf 'Subject: hello\r\n\r\nhello\r\n' > "$folder/seed.eml"
chmod 0644 "$folder/seed.eml"

install -d -m 0755 "$state"
[ -s "$state/spamscanner.token" ] || (umask 077; head -c 24 /dev/urandom | od -An -tx1 | tr -d ' \n' > "$state/spamscanner.token")
(umask 077; echo "SPAMSCANNER_TOKEN=$(cat "$state/spamscanner.token")" > "$state/spamscanner.env")
if getent group rjlp-mail >/dev/null; then
  chgrp rjlp-mail "$state/spamscanner.token"
  chmod 0640 "$state/spamscanner.token"
fi

# It listens only on this computer. 200 MB covers the largest message the server can be set to accept.
cat > "$unit_file" <<UNIT
[Unit]
Description=Spam Scanner for RJLP-Mail Server
After=network.target

[Service]
EnvironmentFile=$state/spamscanner.env
StateDirectory=$service
ExecStartPre=/bin/sh -c 'test -f $model || $program learn ham $folder/seed.eml --model $model'
ExecStart=$program http --port $port --max-size 209715200 --model $model --out $model $cloudflare
DynamicUser=yes
WorkingDirectory=/tmp
Restart=always
RestartSec=5
NoNewPrivileges=true
ProtectSystem=strict
ProtectHome=true
PrivateTmp=true
PrivateDevices=true

[Install]
WantedBy=multi-user.target
UNIT
systemctl daemon-reload
systemctl enable "$service"
systemctl restart "$service"

for _ in $(seq 60); do answers && break; sleep 2; done
answers || fail "Spam Scanner did not start answering. See: journalctl -u $service"

server_module enable
echo "Spam Scanner $version is running and incoming mail is now filtered. Check the Health page."
