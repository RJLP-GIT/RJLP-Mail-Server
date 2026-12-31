# Changes

Each release takes its notes from its own section here, so add one before tagging a new version.

## 2.0.2

### New: RJLP-Mail Emergency Recovery

A separate program for getting mail back when the server cannot be used. It needs no installation and no running
server: one file for Windows, Linux or Linux on ARM, downloaded apart from the server.

- **Opens** the mail database (`mail.db`), or a full or differential backup (`.zip` or `.zip.enc`).
- **Unlocks** with the backup password, the recovery key, or a key file from the server's `keys` folder.
- **Browses** every mailbox and folder, with search, and shows messages as plain text. Can check the database for damage.
- **Downloads** whole mailboxes, folders or single items as an unencrypted zip (mail as `.eml`, contacts as `.vcf`,
  calendars and tasks as `.ics`, notes as `.txt`). What cannot be read in a damaged database is listed in
  `NOT-RECOVERED.txt` and the rest is still recovered.
- **Recovers to a server** you name, signing in as its administrator (two-step codes and several sites work). Each
  mailbox can go to a different address, missing mailboxes can be made, and what is already there is skipped.
- Works on a private copy, which is removed when the program closes, and answers only on the computer it runs on.

See [docs/emergency-recovery.md](docs/emergency-recovery.md).

### Added: progress

- *Server → Backups* shows a progress bar with the current step (copying the database, compressing, encrypting,
  checking, copying elsewhere) while a backup runs, including one already running when the page is opened.
- The Windows installer shows a progress bar and numbered steps in its PowerShell window, with a second bar while a
  database from 1.x is encrypted. The Linux installer shows a bar for each step.
- Upgrades started from the web pages have no window on the server; the same steps appear in the upgrade log.
- *Server → Updates* shows a progress bar while a package file uploads. Once a package is uploaded or downloaded, its
  **Install** box appears at the top of the page, ready for your password.

### Changed: backup folders for sites

- A site can now keep its backups in another folder on the server, or copy them to any folder or share, under
  *Server → Backups* for that site. Before, it was refused.
- In a folder, share, FTP server or cloud bucket you set, a site's backups go into a folder named after its domain,
  so several sites can share one place without seeing, overwriting or deleting each other's. The first site's
  backups stay where they are.
- Copies a site already sent to FTP or cloud storage stay where they were; new ones go into its domain folder.
- A folder the server may not write to is now reported when you save, not as a server error.

### Changed: telling sites apart

- *Access → Sites* has a **Rename** button for every site, the first included. Only the name changes, not the domain,
  server name or data.
- The first site is marked **(Admin)** in the list and in the selector at the top of the pages, since upgrades,
  modules, network ports and sites are changed only there. The selector now shows site names; the first site's is its
  domain until you rename it.

### Changed: adding addresses

- *New mailbox* and *New shared mailbox* show the site's domain after the address box, so only the part before the
  `@` needs typing. A server with several domains offers a list of them.
- A whole address typed in the box is used as it is.
- A mailbox's *Add alias* box and a group's *List address* work the same way. A group's existing address is shown
  as the part before the `@` with its domain beside it; leaving the box empty still means no list address.
- *Import several mailboxes* adds the domain to a line that gives only the name before the `@`.

## 2.0.1

Several mail domains on one server, each kept completely apart, with encrypted databases, more colour and a
reliable upgrade from 1.x. Replaces 2.0.0.

**Confirmed working:** upgrading from 1.x, upgrading a Docker installation, and new installations.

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

### If a 2.0.0 upgrade failed for you

Nothing needs cleaning up first. Run the 2.0.1 installer. A `mail.db.encrypting` file left in the data folder is
replaced during the upgrade.


Several mail domains on one server, each kept completely apart, with encrypted databases.

## 2.0.0

Withdrawn: upgrading from 1.x could fail. Use 2.0.1, which includes everything that was in this version.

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
