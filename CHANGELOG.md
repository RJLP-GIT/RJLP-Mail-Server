# Changes

Each release takes its notes from its own section here, so add one before tagging a new version.

## 2.0.1

Fixes for upgrading from 1.x, and more colour. Use this instead of 2.0.0.

**Upgrading from 1.x encrypts your mail database.** Make a backup first. Afterwards save the recovery key (*Access →
Sites → Recovery key*) and, once you are satisfied, delete `mail.db.before-encryption` and the installer's
`before-upgrade` copy. Sites, encryption and backups are described under 2.0.0.

### Fixed

- **Upgrade from 1.x could fail with "Cannot start service".** The server encrypted the database while starting, and
  Windows allows a service only about 30 seconds to start, so a larger database did not finish in time. The
  installers (Windows and Linux, including upgrades from the web pages) now encrypt it in a step of their own before
  the service starts, with no time limit, showing its size and any error.
- **A rolled-back upgrade could leave a database the old version cannot read.** If the installer puts the previous
  version back after the database was encrypted, it now also puts the unencrypted database back. The encrypted one is
  kept as `mail.db.failed-<date>`; delete it once you are satisfied.
- **Startup failures of the service left no trace.** They are now written to `logs/startup-error.log` in the data
  folder, and the Windows installer shows what was reported when an upgrade fails.
- On Linux the service may now take up to 15 minutes to start, for upgrades made by copying files by hand.

### Changed: colour and the new message window

- The **New** button (New Email, New Appointment, New mailbox and the like) is now a filled button in the theme's
  colour, in webmail and in the administration pages.
- Command icons have their own colours: delete and block in red, refresh and mark read in green, flag and junk in
  orange, forward and print in teal, contacts and calendar in purple. They follow light and dark mode.
- The new message window has a header in the theme's colour with the subject as its title and *Keep in corner*,
  *Open in new window* and close on the right.
- *Ask for a read receipt* is a pill that lights up when ticked, and check boxes use the theme's colour.
- *Send* has an arrow, *Save draft* is outlined in blue and *Discard* in red.

### Added

- Command `prepare`: encrypts a database from 1.x while the server is stopped. The installers run it for you.

### If a 2.0.0 upgrade failed for you

Nothing needs cleaning up first. Run the 2.0.1 installer. A `mail.db.encrypting` file left in the data folder is
replaced during the upgrade.


Several mail domains on one server, each kept completely apart, with encrypted databases.

### Before you upgrade

**The upgrade encrypts your mail database.**

1. Make a backup first.
2. At its first start the server encrypts the database and leaves an unencrypted copy beside it,
   `mail.db.before-encryption`, in the data folder. Once you are satisfied, delete that copy, and the unencrypted
   copy the installer keeps of the data from before the upgrade (`before-upgrade`, or the backup folder you chose).
3. Get the recovery key, from *Access → Sites → Recovery key* or with `rjlp-mail-server sites keys`, and keep it
   somewhere away from the server.

**Going back to 1.x:** version 1.x cannot read an encrypted database. Stop the server, copy
`mail.db.before-encryption` over `mail.db`, delete `mail.db-wal` and `mail.db-shm`, then install the old version.
Do the same if the installer puts the old version back after a failed upgrade and it does not start. Mail received
after the upgrade is not in that copy.

**Scripts that download backups:** `GET /backups/{name}` now refuses a backup without a passphrase (see Backups).

### Sites: several domains on one server

- *Access → Sites* adds a further mail domain with its own server name and first administrator.
- Each site has its own encrypted database, certificate, settings, branding, mailboxes, administrators and roles,
  logs and backups, in its own folder. All sites use the same ports, so the firewall does not change.
- Web pages are routed by host name, certificates by the name the program asks for, incoming mail by recipient, and
  IMAP, SMTP submission and ManageSieve by the address signing in.
- A message addressed to two sites is accepted for one; the sending server is asked to send the other separately.
- For each site, point its server name and `autodiscover` at the server, set the domain's MX record, and get its
  certificate and DNS records under that site.
- Removing a site stops its mail at once and moves its data to `removed-sites`; nothing is erased.

### Administrators

- The first site's full administrators are **super administrators**, with a site selector at the top of the pages.
- A site's administrators sign in at that site's own server name and see only that site.
- **Manage only** (per site, optional, and permanent) leaves the super administrator with certificates, DNS, DKIM,
  running backups and removing the site, with no way into its mail, accounts, settings changes or logs. It is a rule
  of the software: whoever administers the computer itself can still reach the data, and passwords set for that site
  earlier keep working until the site changes them.

### Encryption

- Every database is encrypted (SQLite3 Multiple Ciphers) with its own random 256-bit key.
- Keys are in `keys` beside the settings file: tied to the computer on Windows, readable only by the service account
  on Linux.
- New commands: `sites list`, `sites keys`, `sites set-key <main|id> <recovery key>`. On Linux run them, and
  `backup restore`, as the service account (`sudo -u rjlp-mail ...`).
- Only databases are encrypted. Certificates, logs and settings are protected by file permissions.

### Backups

- Backups now include the files behind large-file download links, which were left out before.
- A backup with a passphrase also holds the database key, so it restores on any computer.
- A backup without a passphrase holds no key and restores only on its own server, or with the recovery key.
- Downloading a backup without a passphrase asks for a password (at least 10 characters) and puts an encrypted copy,
  with the key, in the download. For a differential backup, download its full one with the same password.
- Moving to a new server: `backup restore <file>` with the first site's backup, then with each site's. A site's
  backup adds the site again. A backup of the first site does not contain the other sites, so schedule backups in
  each of them.
- A site keeps its backups in its own folder; further copies can go only to another computer (share, FTP, SFTP or
  cloud storage).

### Dashboard

- *This server* now shows processor load, total memory, memory in use, memory used by the mail server, the public
  (WAN) and local IP addresses (one line when they are the same), and the data and program folders. Only the first
  site shows these.
- To learn the public address the server asks `https://api.ipify.org`. Change or switch that off under
  *Settings → Monitoring*.
- **Fixed:** the note saying the server does not filter spam or check SPF, DKIM or DMARC was always shown and was
  wrong. It now appears only when Spam Scanner is not set up, says what is still checked, and opens *Modules*.
- Further sites use the server's Spam Scanner. Junk reports from their users do not train it.

### Third-party software

- Added SQLite3 Multiple Ciphers (MIT) and System.Security.Cryptography.ProtectedData (MIT); see
  `THIRD-PARTY-NOTICES.txt`.

### Not yet tested

- Sites and encryption have been tested on Windows. On Linux and Docker the release build only checks that the
  server starts and the image builds; try the upgrade on a spare machine first.

## 1.1.4
- The booking page has a new look: your logo, company name and colours, a month to pick the day from, and light
  and dark versions.
- Booking notices have a **Send calendar invite** button, which emails the person who booked and puts the
  appointment back on your calendar if it is gone.
- In webmail a new appointment, from a double-click in any calendar view or the New Appointment button, opens in a
  window in the middle of the page, and can be moved to a window of its own.
- The update page and guides no longer say an access token is needed: the repository is public.

## 1.1.3
- Release notes now say what changed, and the Updates page shows them.
- New HTTP API document, `docs/api.md`.
- API tokens that may make changes can now remove aliases.
- Saving a calendar entry, contact, task or note with no data, a message with an empty attachment, or an empty rule is
  refused with a message instead of a server error. So is asking for the scheduled mail of a mailbox that is not there.
- The signature template editor no longer shows "false" when there are no mailboxes.

## 1.1.2
- Licensed as GPL version 2 or later, with a copyright line.
- The packages include the licences of the libraries they ship.

## 1.1.1
- ActiveSync 16 and MAPI over HTTP are on by default. A server whose settings were saved earlier keeps its own choice.
- A mailbox's Devices tab no longer shows "false" under Outlook trace.

## 1.1.0
- Date and time page, with a check of the server's clock against a time server.
- A time zone for each mailbox, and a default for everyone.
- The earlier product name and the migration scripts were removed.

## 1.0.1
- The Docker package is published with each release.

## 1.0.0
- First release as RJLP-Mail Server.
