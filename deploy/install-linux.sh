#!/usr/bin/env bash
# Installs or upgrades the server as a systemd service. A release package brings the built program in app/;
# in a source checkout it is built first.
set -euo pipefail

usage() {
  cat <<'HELP'
sudo deploy/install-linux.sh [options]

Without options: install, or upgrade where it already is.

  --install-dir DIR   program files            (default /etc/rjlp-mail-server/app)
  --config-dir DIR    rjlp-mail-server.json          (default /etc/rjlp-mail-server/config)
  --data-dir DIR      mail, keys and logs      (default /var/lib/rjlp-mail-server)
  --backup-dir DIR    copies kept while upgrading; remembered. "" for the default places
                      (app.previous beside the program, before-upgrade in the data folder)
  --move              allow an existing installation to change folders
  --remove-old        after a move that answers, delete the old folders
  --no-module-control do not let the administration pages manage the scanner modules
                      (remembered; --module-control allows it again)
  --no-web-upgrade    do not let the administration pages upgrade the server
                      (remembered; --web-upgrade allows it again)
HELP
}

install_dir="" config_dir="" data_dir="" backup_dir="" backup_given=0 move=0 remove_old=0 module_control="" web_upgrade=""
while [ $# -gt 0 ]; do
  case "$1" in
    --install-dir|--config-dir|--data-dir|--backup-dir)
      [ $# -ge 2 ] || { echo "$1 needs a folder." >&2; exit 2; }
      case "$1" in
        --install-dir) install_dir="$2" ;;
        --config-dir) config_dir="$2" ;;
        --data-dir) data_dir="$2" ;;
        --backup-dir) backup_dir="$2"; backup_given=1 ;;
      esac
      shift 2 ;;
    --move) move=1; shift ;;
    --remove-old) remove_old=1; shift ;;
    --no-module-control) module_control=no; shift ;;
    --module-control) module_control=yes; shift ;;
    --no-web-upgrade) web_upgrade=no; shift ;;
    --web-upgrade) web_upgrade=yes; shift ;;
    -h|--help) usage; exit 0 ;;
    *) echo "Unknown option $1" >&2; usage >&2; exit 2 ;;
  esac
done

fail() { echo "$*" >&2; exit 1; }
# A bar for each step, as lines of their own so that a log reads the same.
steps=6
step() {
  local filled=$(($1 * 24 / steps)) bar
  bar="$(printf '%*s' "$filled" '' | tr ' ' '#')"
  printf '[%-24s] %d/%d %s\n' "$bar" "$1" "$steps" "$2"
}
[ "$(id -u)" -eq 0 ] || fail "Run as root (sudo)."
repo="$(cd "$(dirname "$0")/.." && pwd)"

base=/etc/rjlp-mail-server                        # settings of the installation itself are kept here
unit=/etc/systemd/system/rjlp-mail-server.service
default_data=/var/lib/rjlp-mail-server

# A folder given as an option: a plain full path the service can reach. Prints it without a trailing slash.
folder() {
  local path
  path="$(realpath -m -- "$1")"
  [[ "$1" == /* && "$path" =~ ^/[A-Za-z0-9._/@+-]+$ ]] || fail "Use a full path without spaces or special characters: $1"
  case "$path/" in
    /home/*|/root/*|/tmp/*|/var/tmp/*|/run/user/*) fail "The service is not allowed into $path. Use a folder such as /srv or /opt." ;;
  esac
  echo "$path"
}
inside() { case "$1" in "$2"/*) return 0 ;; *) return 1 ;; esac; }
# Ownership is changed and folders cleared later, so a new one must be empty or already hold this program's files.
usable() {
  [ ! -e "$1" ] || [ -e "$1/$2" ] || [ -z "$(ls -A "$1")" ] || fail "The $3 folder $1 holds other files. Choose an empty or new folder."
}
# The data folder a configuration names; relative ones are beside the file.
data_of() {
  local named
  named="$(sed -n 's/^[^/]*"DataDirectory"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' "$1" | head -n 1)"
  [ -n "$named" ] || named=data
  [[ "$named" == /* ]] || named="$(dirname "$1")/$named"
  realpath -m -- "$named"
}

# ---- where things are now ----

[ -z "$install_dir" ] || install_dir="$(folder "$install_dir")"
[ -z "$config_dir" ] || config_dir="$(folder "$config_dir")"
[ -z "$data_dir" ] || data_dir="$(folder "$data_dir")"

old_app="$base/app"
old_config="$base/config/rjlp-mail-server.json"
installed=0
if [ -f "$unit" ]; then
  line="$(sed -n 's/^ExecStart=\(.*\) --config \(.*\) serve$/\1 \2/p' "$unit" | head -n 1)"
  if [ -n "$line" ]; then
    old_app="$(dirname "${line%% *}")"
    old_config="${line##* }"
    installed=1
  fi
fi
# Without a service there is nothing to move: settings are wherever this run says they are.
if [ "$installed" = 0 ] && [ -n "$config_dir" ]; then old_config="$config_dir/rjlp-mail-server.json"; fi
old_config_dir="$(dirname "$old_config")"
configured=0
old_data="$default_data"
if [ -f "$old_config" ]; then configured=1; old_data="$(data_of "$old_config")"
 fi

upgrade=0
[ -x "$old_app/rjlp-mail-server" ] && upgrade=1
was_running=0
systemctl is-active --quiet rjlp-mail-server 2>/dev/null && was_running=1

# ---- where they are to be ----

app="${install_dir:-$([ "$upgrade" = 1 ] && echo "$old_app" || echo "$base/app")}"
if [ "$configured" = 1 ] && [ "$old_config_dir" = "$old_data" ]; then
  # Settings and data that share a folder move together unless told otherwise.
  data="${data_dir:-${config_dir:-$old_data}}"
  config_dir="${config_dir:-${data_dir:-$old_config_dir}}"
else
  data="${data_dir:-$old_data}"
  config_dir="${config_dir:-$old_config_dir}"
fi
config="$config_dir/$(basename "$old_config")"

moves_app=0 moves_config=0 moves_data=0
[ "$upgrade" = 1 ] && [ "$app" != "$old_app" ] && moves_app=1
[ "$configured" = 1 ] && [ "$config_dir" != "$old_config_dir" ] && moves_config=1
[ "$configured" = 1 ] && [ "$data" != "$old_data" ] && moves_data=1
moving=$((moves_app + moves_config + moves_data))
if [ "$moving" -gt 0 ] && [ "$move" = 0 ]; then
  fail "The server is installed in $old_app with settings in $old_config_dir and data in $old_data. Add --move to move it."
fi
[ "$move" = 0 ] || [ "$moving" -gt 0 ] || fail "Nothing to move: give --install-dir, --config-dir or --data-dir with a new folder, where the server is installed."
[ "$remove_old" = 0 ] || [ "$move" = 1 ] || fail "--remove-old goes with --move."

# The backup folder: as given now, or as given at an earlier upgrade.
if [ "$backup_given" = 0 ] && [ -f "$base/install.conf" ]; then
  backup_dir="$(sed -n 's/^backup_dir=//p' "$base/install.conf" | head -n 1)"
fi
[ -z "$backup_dir" ] || backup_dir="$(folder "$backup_dir")"
if [ -n "$backup_dir" ]; then
  previous="$backup_dir/program"
  keep="$backup_dir/data"
else
  previous="$app.previous"
  keep="$old_data/before-upgrade"
fi
failed="$app.failed"

# Everything that can be checked is checked before anything is stopped or changed.
for f in "$config_dir" "$data" ${backup_dir:+"$backup_dir"}; do
  if [ "$f" = "$app" ] || inside "$f" "$app" || { [ "$upgrade" = 1 ] && inside "$f" "$old_app"; }; then
    fail "Settings, data and backups cannot be inside the program folder: $f"
  fi
done
if inside "$app" "$data" || inside "$app" "$config_dir"; then fail "The program folder cannot be inside the settings or data folder."; fi
if [ "$moves_app" = 1 ] || { [ "$upgrade" = 0 ] && [ "$app" != "$base/app" ]; }; then usable "$app" rjlp-mail-server program; fi
[ "$config_dir" = "$base/config" ] || [ "$config_dir" = "$old_config_dir" ] || [ "$config_dir" = "$old_data" ] ||
  usable "$config_dir" rjlp-mail-server.json configuration
[ "$data" = "$default_data" ] || [ "$data" = "$old_data" ] || [ "$data" = "$old_config_dir" ] || [ "$data" = "$config_dir" ] ||
  usable "$data" mail.db data
if [ -n "$backup_dir" ]; then
  if [ "$keep" = "$config_dir" ] || [ "$keep" = "$data" ]; then fail "Choose another backup folder; $keep is in use."; fi
  [ -e "$keep/rjlp-mail-server.json" ] || usable "$keep" mail.db "data backup"
  usable "$previous" rjlp-mail-server "program backup"
fi
if [ "$upgrade" = 1 ] && [ -d "$old_data" ]; then
  # The copy of the data needs room.
  needed=$(find "$old_data" -maxdepth 1 -type f -printf '%s\n' | awk '{ s += $1 } END { printf "%d", s / 1024 }')
  onto="${backup_dir:-$old_data}"
  while [ ! -d "$onto" ]; do onto="$(dirname "$onto")"; done
  free=$(df -Pk "$onto" | awk 'NR == 2 { print $4 }')
  [ "$free" -gt $((needed + 204800)) ] || fail "Not enough free space to keep a copy of the data before upgrading."
fi

prebuilt=""
[ -f "$repo/app/rjlp-mail-server" ] && prebuilt="$repo/app"

# Dependencies: SQLite and ICU at run time, and the .NET 9 SDK only when building.
if command -v apt-get >/dev/null; then
  apt-get update
  apt-get install -y libsqlite3-0
  ldconfig -p | grep -q libicuuc || apt-get install -y libicu-dev
  [ -n "$prebuilt" ] || command -v dotnet >/dev/null || apt-get install -y dotnet-sdk-9.0 ||
    fail "Install the .NET 9 SDK (https://learn.microsoft.com/dotnet/core/install/linux) and rerun."
elif command -v dnf >/dev/null; then
  dnf install -y sqlite-libs libicu
  [ -n "$prebuilt" ] || command -v dotnet >/dev/null || dnf install -y dotnet-sdk-9.0
else
  [ -n "$prebuilt" ] || command -v dotnet >/dev/null || fail "Install the .NET 9 SDK and SQLite, then rerun."
fi

step 1 "Checking this computer"
id rjlp-mail >/dev/null 2>&1 || useradd --system --no-create-home --shell /usr/sbin/nologin rjlp-mail

case "$(uname -m)" in
  x86_64) rid=linux-x64 ;;
  aarch64) rid=linux-arm64 ;;
  *) fail "Unsupported architecture $(uname -m)" ;;
esac

# ---- keep what is there ----

step 2 "Stopping the service and keeping a copy of the program and data"
# Stop a running service so that its files can be replaced.
systemctl stop rjlp-mail-server 2>/dev/null || true

old_unit=""
# A move that keeps the settings folder rewrites the file where it is, so it is remembered as it was.
old_settings=""
# Puts back what was running, if the new version or place cannot be used.
restore_previous() {
  code=$?
  trap - EXIT
  if [ "$code" -ne 0 ]; then
    set +e
    systemctl stop rjlp-mail-server 2>/dev/null
    stamp=$(date +%Y%m%d%H%M%S)
    if [ -d "$app" ]; then rm -rf "$failed"; mv "$app" "$failed"; fi
    # A program that stayed where it was is copied back; one that was moving was never touched.
    [ "$moves_app" = 1 ] || cp -a "$previous" "$app"
    # Half-made copies of settings and data are set aside, so that the move can be tried again.
    for f in "$config_dir" "$data"; do
      if [ "$f" != "$old_config_dir" ] && [ "$f" != "$old_data" ] && [ -d "$f" ]; then mv "$f" "$f.failed-$stamp"; fi
    done
    # Copied over the existing file, which keeps its owner.
    if [ -n "$old_settings" ]; then cp "$old_settings" "$old_config"; fi
    if [ -n "$old_unit" ]; then printf '%s\n' "$old_unit" > "$unit"; systemctl daemon-reload; fi
    ln -sfn "$old_app/rjlp-mail-server" /usr/local/bin/rjlp-mail-server
    [ "$old_data" = "$base/data" ] || [ ! -L "$base/data" ] || ln -sfn "$old_data" "$base/data"
    # A database the new version encrypted cannot be read by the one before, so the copy from before goes back.
    restored=0
    plain() { [ "$(head -c 15 "$1" 2>/dev/null)" = "SQLite format 3" ]; }
    if [ -f "$keep/mail.db" ] && [ -f "$old_data/mail.db" ] && plain "$keep/mail.db" && ! plain "$old_data/mail.db"; then
      for name in mail.db mail.db-wal mail.db-shm; do
        if [ -f "$old_data/$name" ]; then mv "$old_data/$name" "$old_data/$name.failed-$stamp"; fi
        if [ -f "$keep/$name" ]; then cp -p "$keep/$name" "$old_data/$name"; chown rjlp-mail:rjlp-mail "$old_data/$name"; fi
      done
      restored=1
    fi
    [ "$was_running" = 0 ] || systemctl start rjlp-mail-server
    echo "The previous version has been put back, in $old_app." >&2
    if [ "$restored" = 1 ]; then
      echo "The mail database from before the upgrade was put back. The encrypted one is kept as $old_data/mail.db.failed-$stamp." >&2
    else
      echo "Your data was not rolled back; a copy from before is in $keep." >&2
    fi
  fi
  [ -z "$old_settings" ] || rm -f "$old_settings"
  exit "$code"
}

if [ "$upgrade" = 1 ]; then
  [ "$installed" = 0 ] || old_unit="$(cat "$unit")"
  rm -rf "$previous"
  mkdir -p "$(dirname "$previous")"
  cp -a "$old_app" "$previous"
  if [ "$moves_data" = 1 ] && [ "$moves_config" = 0 ]; then old_settings="$(mktemp)"; cp "$old_config" "$old_settings"; fi
  trap restore_previous EXIT
  if [ -d "$old_data" ]; then
    # The database, settings and keys as they were. Logs, backups and shared files are left where they are.
    rm -rf "$keep"
    mkdir -p "$(dirname "$keep")"
    install -d -m 0700 "$keep"
    [ -n "$backup_dir" ] || chown rjlp-mail:rjlp-mail "$keep"
    find "$old_data" -maxdepth 1 -type f -exec cp -p {} "$keep/" \;
    [ ! -f "$old_config" ] || cp -p "$old_config" "$keep/"
  fi
fi

# ---- install ----

step 3 "Copying the program files"
install -d -m 0755 -o root -g root "$base"
# The program belongs to root so that the service cannot change it.
if [ -n "$prebuilt" ]; then
  install -d -m 0755 "$app"
  cp -R "$prebuilt/." "$app/"
else
  dotnet publish "$repo/src/RJLP.MailServer" -c Release -r "$rid" --self-contained -o "$app"
fi
chown -R root:root "$app"
chmod -R u=rwX,go=rX "$app"
chmod 0755 "$app/rjlp-mail-server"

if [ "$moves_config" = 1 ] || [ "$moves_data" = 1 ]; then
  # The program does the copying, and rewrites the paths named in the settings.
  "$app/rjlp-mail-server" --config "$old_config" move "$config_dir" "$data"
fi

step 4 "Setting up the service and permissions"
# The web administration interface saves settings, so the service owns the configuration folder.
install -d -m 0750 -o rjlp-mail -g rjlp-mail "$config_dir"
if [ ! -f "$config" ]; then
  sed "s#\"DataDirectory\": \"data\"#\"DataDirectory\": \"$data\"#" "$repo/rjlp-mail-server.example.json" > "$config"
  chmod 0640 "$config"
fi
install -d -m 0700 -o rjlp-mail -g rjlp-mail "$data"
chown -R rjlp-mail:rjlp-mail "$data"
chown -R rjlp-mail:rjlp-mail "$config_dir"
[ "$data" = "$base/data" ] || { [ -e "$base/data" ] && [ ! -L "$base/data" ]; } || ln -sfn "$data" "$base/data"
# Lets the command line find the configuration without --config.
echo "$config" > "$app/config-location.txt"
ln -sfn "$app/rjlp-mail-server" /usr/local/bin/rjlp-mail-server

# A folder above may be closed to the service; better to hear of it now than at the next start.
if command -v runuser >/dev/null; then
  runuser -u rjlp-mail -- test -x "$app/rjlp-mail-server" || fail "The service account cannot reach $app."
  runuser -u rjlp-mail -- test -r "$config" || fail "The service account cannot reach $config."
  runuser -u rjlp-mail -- test -w "$data" || fail "The service account cannot write to $data."
fi

# SELinux does not let services run programs labelled as configuration files.
if command -v getenforce >/dev/null && [ "$(getenforce)" != Disabled ]; then
  if command -v semanage >/dev/null; then
    semanage fcontext -a -t bin_t "$app(/.*)?" 2>/dev/null || semanage fcontext -m -t bin_t "$app(/.*)?"
    restorecon -R "$app"
  else
    chcon -R -t bin_t "$app"
  fi
fi

# The unit file is written for the default folders; put the chosen ones in.
state=(-e 's/^StateDirectory=/StateDirectory=/')
[ "$data" = "$default_data" ] || state=(-e '/^StateDirectory=/d')
sed -e "s#^ExecStart=.*#ExecStart=$app/rjlp-mail-server --config $config serve#" \
    -e "s#^ReadWritePaths=.*#ReadWritePaths=$data $config_dir#" \
    "${state[@]}" "$repo/deploy/rjlp-mail-server.service" > "$unit"
chmod 0644 "$unit"
systemctl daemon-reload

step 5 "Preparing the database"
# A database from 1.x is encrypted here, as the service's account, where errors can be seen.
if command -v runuser >/dev/null; then
  runuser -u rjlp-mail -- "$app/rjlp-mail-server" --config "$config" prepare
fi

step 6 "Starting the server and finishing"
if [ "$was_running" = 1 ]; then
  # It was in use, so start the new version and make sure it answers.
  systemctl start rjlp-mail-server
  "$app/rjlp-mail-server" --config "$config" health
fi
trap - EXIT
[ -z "$old_settings" ] || rm -f "$old_settings"

if [ "$backup_given" = 1 ]; then echo "backup_dir=$backup_dir" > "$base/install.conf"; fi
# Shown on the health page. Empty means the usual places.
echo "$backup_dir" > "$app/backup-location.txt"
chmod 0644 "$app/backup-location.txt"

# Managing the scanner modules from the administration pages.
case "$module_control" in
  no) touch "$base/no-module-control" ;;
  yes) rm -f "$base/no-module-control" ;;
esac
helper="$repo/deploy/modules/module-helper-linux.sh"
if [ -f "$helper" ]; then
  if [ -e "$base/no-module-control" ]; then bash "$helper" --uninstall
  else
    bash "$helper" --install "$data" ||
      echo "The module helper could not be set up, so modules cannot be managed from the web pages." >&2
  fi
fi

# Upgrading the server from the administration pages.
case "$web_upgrade" in
  no) touch "$base/no-web-upgrade" ;;
  yes) rm -f "$base/no-web-upgrade" ;;
esac
upgrader="$repo/deploy/upgrade-helper-linux.sh"
if [ -f "$upgrader" ]; then
  if [ -e "$base/no-web-upgrade" ]; then bash "$upgrader" --uninstall
  else
    bash "$upgrader" --install "$data" ||
      echo "The upgrade helper could not be set up, so the server cannot be upgraded from the web pages." >&2
  fi
fi

if [ "$moving" -gt 0 ]; then
  old=""
  [ "$moves_app" = 0 ] || old="$old $old_app"
  [ "$moves_config" = 0 ] || old="$old $old_config_dir"
  [ "$moves_data" = 0 ] || old="$old $old_data"
  if [ "$remove_old" = 0 ]; then
    echo "Moved. The originals are still in:$old. Delete them once you are satisfied."
  elif [ "$was_running" = 0 ]; then
    echo "The service was not running, so the originals are kept in:$old." >&2
  else
    if [ "$moves_config" = 1 ] || [ "$moves_data" = 1 ]; then
      "$app/rjlp-mail-server" --config "$config" move-cleanup "$old_config" "$old_data"
    fi
    if [ "$moves_app" = 1 ] && ! inside "$config_dir" "$old_app" && ! inside "$data" "$old_app" && [ -x "$old_app/rjlp-mail-server" ]; then
      rm -rf "$old_app"
    fi
    echo "Moved, and the originals removed."
  fi
fi

cat <<MSG

  Program:  $app
  Settings: $config
  Data:     $data
MSG

if [ "$was_running" = 1 ]; then
  [ "$upgrade" = 0 ] || echo "Upgraded and running. The previous program is kept in $previous."
  exit 0
fi

cat <<MSG

Next:
  1. sudo systemctl enable --now rjlp-mail-server
  2. Open https://localhost:8443 (from another computer: ssh -L 8443:localhost:8443 you@server)
     Setup code (first install): sudo cat $data/admin-setup-token.txt
  3. In the web page, set the server name and domains, install a certificate and add mailboxes.
  4. Open TCP ports 25, 443 and 587 in your firewall (143 and 993 for IMAP, 110 and 995 for POP3 if you switch it on, 80 for Let's Encrypt).
     Keep 8443 closed.
MSG
