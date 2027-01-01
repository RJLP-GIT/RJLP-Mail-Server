# RJLP-Mail Server: technical reference

For installing, configuring and developing the server. For everyday use and administration see the
[user guide](README.md).

An open-source mail, calendar and contacts server that phones connect to with **Exchange ActiveSync**,
for Windows and Linux, with webmail, IMAP, CalDAV and CardDAV for everything else. Written in C# on .NET 9, stored in SQLite, managed from a web page.

> **Version 2.1.0.** Classic Outlook for Windows connects when set up as **Exchange 2013 or earlier**.

## Contents

- [Features](#features), [limitations](#limitations) and [requirements](#requirements)
- [Quick start](#quick-start-on-your-own-computer), [installing as a service](#installing-as-a-service), [upgrades](#upgrades)
- [Going live](#going-live), [certificates](#certificates), [sending mail](#sending-mail), [MTA-STS and mail reports](#mta-sts-and-mail-reports)
- [Web administration](#web-administration), [webmail](#webmail), [mailboxes](#mailboxes), [sharing](#sharing-mailboxes), [groups](#groups-and-distribution-lists)
- Clients: [phones](#setting-up-phones), [Outlook](#outlook-on-windows), [IMAP](#imap), [CalDAV and CardDAV](#caldav-and-carddav)
- Sign-in: [passkeys and limits](#signing-in), [single sign-on](#single-sign-on), [API tokens](#api-tokens), [two-factor](#two-factor-sign-in), [app passwords, LDAP](#app-passwords-and-access)
- Mail handling: [checks and scanners](#incoming-mail-checks), [protection](#protection-and-alerts), [retention and hold](#retention-and-legal-hold)
- [Backup and restore](#backup-and-restore), [export](#exporting-a-mailbox), [import](#importing-mail), [logs](#logs)
- [Configuration reference](#configuration-reference), [command line](#command-line)
- [Security](#security), [troubleshooting](#troubleshooting), [development](#development), [license](#license-and-legal)
- [HTTP API](docs/api.md): the administration and webmail APIs, API tokens and public endpoints

## Features

| Area | Details |
|---|---|
| ActiveSync 12.1, 14.0, 14.1 (16.0 and 16.1 optional) | Folder, mail, contact, calendar, task and note sync both ways; push (Ping and hanging Sync); send, reply, forward; move, delete, flags; attachments; server search; address lookup; meeting responses; out-of-office; free/busy and S/MIME certificate lookup; provisioning and remote wipe |
| Webmail | Mail, calendar, contacts, tasks, notes and out-of-office in a browser, with two-factor sign-in |
| IMAP | For mail programs without ActiveSync, with fast resynchronisation (CONDSTORE, QRESYNC) |
| POP3 | Inbox only, off by default |
| High availability | A warm standby that holds every accepted message and takes over at the press of a button |
| CalDAV, CardDAV | Calendars, tasks and contacts for Apple, Thunderbird, DAVx5 and others |
| Automatic setup | Phones (Autodiscover), Thunderbird and Outlook over IMAP; a setup sheet with a QR code and an iPhone/iPad profile |
| Rooms and equipment | Mailboxes that accept or decline invitations according to whether they are free |
| Large files | Webmail sends them as download links that expire |
| Viruses | Every message received or sent checked by ClamAV, when you add it |
| Incoming mail | SPF, DKIM and DMARC checks; spam filtering through Spam Scanner; per-mailbox rules and forwarding |
| Housekeeping | Old Deleted Items and Junk emptied after a number of days; retention periods and legal hold |
| Sign-in | Passkeys for webmail and administration, alerts for sign-ins from somewhere new, limits by network or country |
| Accounts | App passwords, per-mailbox protocol switches, Active Directory / LDAP sign-in, recovery of deleted items |
| Moving in | Copies mail and folders from another server over IMAP |
| Calendars | Follow calendars by web address, share one by link, a booking page for people outside |
| Updates | Notice of new releases; upgrade from administration using GitHub or a package file |
| Load balancers | PROXY protocol versions 1 and 2 from addresses you name |
| Logs | Filtered in the web pages, kept in files, and sent to a syslog collector |
| Outlook on Windows | IMAP, or an Exchange account over MAPI over HTTP |
| SMTP | Inbound on port 25, authenticated submission on 587 with STARTTLS |
| Single sign-on and API | OpenID Connect for webmail and administration; access tokens for scripts |
| Rules from mail programs | ManageSieve (off by default) |
| Outgoing mail | Direct by MX or through a smart host, retries with back-off, standard bounce messages and delivery receipts (DSN), DKIM signing, ARC seals on passed-on mail, optional DANE and TLS reports |
| Collaboration | Shared mailboxes, calendars, contacts, task lists and notes with read or write access and send-as; groups; distribution lists |
| Certificates | Automatic Let's Encrypt with renewal, PFX or PEM upload, signing requests, self-signed for testing |
| Administration | Web interface with two-factor sign-in, mailbox viewer and calendar; a health page; command line |
| Protection | Sending limits, block and allow lists, lockout management, message trace, email alerts, MTA-STS, DMARC and TLS report viewer |
| Backup | Scheduled full and differential backups, optionally encrypted, checked and copied to a share, SFTP or FTP server or S3 storage; restore of everything or of single messages; per-mailbox export; import from `.eml`, `.zip` and Outlook `.pst` |

## Limitations

- Good spam filtering needs [Spam Scanner](#scanner-modules) and [virus scanning](#virus-scanning) needs ClamAV, both
  installed separately. SPF, DKIM and DMARC checks are built in.
- POP3 collects the Inbox only. IMAP carries mail only: no contacts, calendars, tasks or notes (use CalDAV and CardDAV).
- IMAP, SMTP, ActiveSync, CalDAV and CardDAV accept a password alone. Two-factor sign-in protects the web
  pages only; use [app passwords](#app-passwords-and-access) for the rest.
- CalDAV does not send invitations for you (the program does that by mail), and calendars cannot be created
  or deleted over CalDAV; use the web pages or a phone.
- S/MIME: the server hands out public certificates that owners upload; it does not sign or encrypt mail itself.
- The web pages edit the common fields. Other fields set on a phone are kept, not shown.
- No rights management (IRM). Outlook's Delegate Access window is not supported: delegates are set on the
  *Sharing* page.
- The offline address book has no differential files or photos.
- One active server with an SQLite database per site: a standby can take over, but load is not shared. Suited to a household or small organisation, not to thousands of users.

## Requirements

| | |
|---|---|
| Operating system | Windows 10 / Server 2019 or newer, or a current Linux distribution |
| To build | .NET 9 SDK (the install scripts fetch it) |
| SQLite | Part of Windows. On Linux, `libsqlite3-0` (Debian, Ubuntu) or `sqlite-libs` (Fedora, RHEL) |
| To go live | A domain whose DNS you control, a public IP address, and ports 25, 80, 443 and 587 (143 and 993 for IMAP) |

## Quick start on your own computer

```
cp rjlp-mail-server.example.json rjlp-mail-server.json
```

Edit `rjlp-mail-server.json`: set `Domains`, and use high ports (for example HTTPS 8444, SMTP 2525 and 5870) so
nothing else on your computer conflicts. Then:

```
dotnet run --project src/RJLP.MailServer -c Release -- --config rjlp-mail-server.json serve
```

Open <https://localhost:8443>, accept the browser warning about the self-signed certificate, and enter the
setup code (see [Web administration](#web-administration)).

> **Where is my data?** `DataDirectory` is relative to `rjlp-mail-server.json`. **Without** a configuration file
> (for example pressing F5 in Visual Studio) everything goes next to the built program, such as
> `src/RJLP.MailServer/bin/Debug/net9.0/data`, where a clean build can delete it. Create a configuration
> file before storing anything you care about.

## Installing as a service

**From a release package** (no .NET needed): download the file for your system from the repository's
*Releases* page and unpack it.

```
Windows, in an elevated PowerShell, inside the unpacked folder:
  powershell -ExecutionPolicy Bypass -File deploy\install-windows.ps1
  Start-Service RJLPMailServer

Linux:
  tar -xzf rjlp-mail-server-*-linux-x64.tar.gz
  sudo rjlp-mail-server-*-linux-x64/deploy/install-linux.sh
  sudo systemctl enable --now rjlp-mail-server
```

`SHA256SUMS` on the same page lets you check the download. The same scripts in a source checkout build the
program first:

| Platform | Command | Program | Configuration | Data |
|---|---|---|---|---|
| Windows (elevated PowerShell) | `.\deploy\install-windows.ps1` | `C:\Program Files\RJLP-Mail-Server` | `C:\ProgramData\RJLP-Mail-Server` | same folder |
| Linux with systemd | `sudo deploy/install-linux.sh` | `/etc/rjlp-mail-server/app` | `/etc/rjlp-mail-server/config` | `/var/lib/rjlp-mail-server`, linked as `/etc/rjlp-mail-server/data` |
| Docker | `docker build -t rjlp-mail-server .` | in the image | the volume mounted at `/data` | same volume |

The Windows script runs the service as the restricted account `NT SERVICE\RJLPMailServer` and opens the
firewall. Settings and mail are kept under `ProgramData` because Windows does not let services write inside
`Program Files`; `config-location.txt` next to the program names the configuration file.

The Linux script creates an unprivileged `rjlp-mail` user. Everything is reachable from
`/etc/rjlp-mail-server`. (Programs do not usually live in `/etc`; the script keeps them owned by root and
labels them for SELinux. Mail stays in `/var/lib`.) On Linux run commands that change data as the service
user: `sudo -u rjlp-mail rjlp-mail-server user list`.

### Choosing the folders

| What | Windows | Linux | Default (Windows / Linux) |
|---|---|---|---|
| Program files | `-InstallDir` | `--install-dir` | `Program Files\RJLP-Mail-Server` / `/etc/rjlp-mail-server/app` |
| Configuration | `-ConfigDir` | `--config-dir` | `ProgramData\RJLP-Mail-Server` / `/etc/rjlp-mail-server/config` |
| Mail, keys, logs | `-DataDir` | `--data-dir` | with the configuration / `/var/lib/rjlp-mail-server` |
| Copies kept while upgrading | `-BackupDir` | `--backup-dir` | `RJLP-Mail-Server.previous` and `before-upgrade` / `app.previous` and `before-upgrade` |

```
.\deploy\install-windows.ps1 -InstallDir D:\Mail\app -ConfigDir D:\Mail\config -DataDir D:\Mail\data -BackupDir E:\MailUpgrades
sudo deploy/install-linux.sh --install-dir /opt/mail/app --data-dir /srv/mail/data --backup-dir /srv/mail/upgrades
```

Upgrades find the installation where it is, so the folders are only named once. The backup folder is remembered
too; give `""` to go back to the default. It receives `program` and `data`, and only these are cleared at the
next upgrade. A new folder must be empty (or already hold this server's files), because the script restricts who
may open it. On Linux use paths without spaces, outside `/home`, `/root` and `/tmp`, which the service may not enter.
Ordinary [backups](#backup-and-restore) have their own folder, set on the Backups page.

The scripts also set up the helper that lets the administration pages [manage the scanner modules](#scanner-modules).
Leave it out with `-NoModuleControl` / `--no-module-control`; the choice is remembered, and `-ModuleControl` /
`--module-control` allows it again.

### Moving an installation

Run the install script from a release package (or a source checkout) with `-Move` / `--move` and the new folders:

```
.\deploy\install-windows.ps1 -Move -DataDir D:\MailData
sudo deploy/install-linux.sh --move --install-dir /opt/mail/app --config-dir /srv/mail/config --data-dir /srv/mail/data
```

This also installs the package's version. The service is stopped, settings and data are **copied**, paths named in
the configuration (certificate, DKIM key, backup folder) are updated, and the service is pointed at the new place.
If the server was running it is started and checked; if it does not answer, the old installation is put back and
the unfinished copies are renamed to `.failed`. The originals stay until you delete them, or add `-RemoveOld` /
`--remove-old` to delete them after the server has answered from the new place (files it did not make are left).
Where settings and data share a folder, as they do on Windows by default, naming either one moves both. A backup
folder you had placed outside these folders stays where it is.

A new installation starts empty. To move data from a trial run, make a backup there and
[restore](#backup-and-restore) it into the installed server. Settings from the earlier folder names
(`RJLPMailServer`, or files directly in `/etc/rjlp-mail-server`) are copied over by the scripts.

For Docker, create `rjlp-mail-server.json` in the data volume with `"DataDirectory": "/data"` and
`"Admin": { "Address": "0.0.0.0" }`, then publish the admin port to the host only:

```
docker run -d --restart unless-stopped -v rjlp-mail:/data \
  -p 25:25 -p 80:80 -p 443:443 -p 587:587 -p 127.0.0.1:8443:8443 rjlp-mail-server
```

## Going live

1. **Server name and domains.** On the Settings page set *Server name* (for example `mail.example.com`) and
   *Mail domains* (`example.com`), then restart.
2. **DNS.** The DNS page lists the records for your domains, each marked ✓ (published) or ✗ (missing, or not as
   expected, with what was found) as your DNS server reports them; ? means it did not answer:

   | Name | Type | Value |
   |---|---|---|
   | `mail.example.com` | A / AAAA | your server's address |
   | `example.com` | MX | `10 mail.example.com.` |
   | `autodiscover.example.com` | CNAME | `mail.example.com.` |
   | `autoconfig.example.com` | CNAME | `mail.example.com.` (optional, Thunderbird) |
   | `_imaps._tcp`, `_submission._tcp`, `_caldavs._tcp`, `_carddavs._tcp` | SRV | listed on the DNS page (optional) |
   | `example.com` | TXT | `v=spf1 mx -all` |
   | `mail._domainkey.example.com` | TXT | shown after you generate a DKIM key |
   | `_dmarc.example.com` | TXT | `v=DMARC1; p=quarantine` |

   With [MTA-STS or mail reports](#mta-sts-and-mail-reports) switched on, the page lists their records too.

   Ask your hosting provider to set **reverse DNS** for your address to the server name.
3. **Certificate.** See [Certificates](#certificates). Phones refuse self-signed ones.
4. **Ports.** Allow inbound 25, 80 (Let's Encrypt), 443 and 587. Never expose 8443.
5. **Phone.** Add an account of type *Exchange*, enter the email address and password. If asked, the server
   is your server name and the username is the full address. See [Setting up phones](#setting-up-phones).

## Setting up phones

Open a mailbox in administration and choose **Setup sheet**: its settings on one page with a QR code, to print,
or send the steps to an address the person can already read. Passwords are never included.

The code leads to `https://<server>/setup`, a public page with instructions. On an **iPhone or iPad** it offers
a configuration profile: open the page in Safari, tap the button, then install it under *Settings → Profile
Downloaded* and enter the password. The profile adds mail, contacts and calendar over ActiveSync. It is signed
with the server's certificate, holds the address and server name and nothing secret, and is offered for any
address in your mail domains, so it says nothing about which mailboxes exist.

iPhones accept only a certificate they trust, so use [Let's Encrypt](#certificates) or another authority.
iOS support follows Apple's and Microsoft's published formats.

## Web administration

Open **https://localhost:8443** on the server. From another computer use an SSH tunnel
(`ssh -L 8443:localhost:8443 you@server`) or remote desktop.

**First visit:** enter the setup code from `admin-setup-token.txt` in the data directory, then choose an
administrator name and password. The file is deleted afterwards.

```
Windows:  Get-Content C:\ProgramData\RJLP-Mail-Server\admin-setup-token.txt
Linux:    sudo cat /etc/rjlp-mail-server/data/admin-setup-token.txt
```

**Home** is a control panel: every page you may open as an icon, in groups, with a box that finds a page or
setting, the figures for the server and its recommendations. The same groups are down the side.

| Group | Pages |
|---|---|
| People | **Mailboxes**: find and filter; create one or import many from CSV; change several at once (sign-in, storage limit, webmail two-factor reset). Open a mailbox for its profile, ways to sign in, aliases and group membership, devices, sharing, mail, calendar and contacts, rules and recovery. **Groups**: groups and distribution lists. **Move mail in**: copy from another server |
| Access | **Administrators** (add, remove, choose a role), **Roles**, **API tokens**, **My account** (password, two-factor, passkeys, look) |
| Mail flow | **Mail queue**; **Message trace** (the last 30 days); **Blocked and lockouts** (see [Protection](#protection-and-alerts)); **DNS** records and DKIM keys; **Mail reports** (DMARC and TLS) |
| Settings | **General**, **Network and ports**, **Mail delivery**, **Security**, **Country filtering**, **Sign-in services**, **Modules** (ClamAV and Spam Scanner), **Certificate** and **Customization** |
| Server | **Health** (DNS, certificate, ports, disk space, last backup, scanners, storage locations); **Backups**; **Alerts** (email warnings); **Logs** (see [Logs](#logs)); **Updates** |

The search box at the top finds mailboxes, groups, settings and pages, and the mail, calendar, contacts, tasks and
notes of the mailbox you have open. It can also search inside every mailbox, after you confirm; each mailbox
searched is written to the log.

Changes to mailboxes, sharing, groups, certificates, customization and DKIM apply immediately. Changes on the other Settings pages
apply after a restart; if the new settings stop the server from starting, the previous ones are restored.

## Webmail

People open **https://your.host/mail** and sign in with their address and mailbox password. **Two-factor
sign-in is asked for.** At the first sign-in they scan a QR code with Authy, Google Authenticator, Microsoft
Authenticator or any TOTP app, confirm with the code, and get ten single-use recovery codes.

- Setup can be put off with **Skip for now**. Each sign-in that shows the QR code but does not finish uses one of
  **5 chances** (`Webmail.SetupChances`). Until it is set up, the password alone protects that mailbox's webmail,
  and the installed app does not stay signed in. When the chances are used up, an administrator must choose *Mailboxes → (the mailbox) → Sign-in and access → Reset webmail two-factor* (or run
  `rjlp-mail-server user totp-reset <email>`). The same reset is the way back for a lost phone with no
  recovery codes.
- Until someone has finished setting up, anyone who knows their password could set it up with their own app.
  Ask people to do it soon after you give them the account.
- Wrong codes lock webmail for that mailbox for the lockout period.
- **Stay logged in for** (30 minutes to 30 days) on both sign-in pages. 30 minutes is an idle timeout kept in
  memory. Longer times run from sign-in and are kept in the database as token hashes (`web_sessions`), so they
  survive restarts; a password change ends them. After *Skip for now* the most is one day.
  `Security.MaxStayAdminMinutes` and `MaxStayWebmailMinutes` cap the choice for every site.
- **Guarding:** besides the per-address lockout, sign-in calls are limited to 30 a minute per address (loopback
  excepted), and after `3 × Security.MaxAuthFailures` failed web sign-ins to one account it accepts web sign-ins
  only from networks it has signed in from before, for `LockoutMinutes`. HTTPS answers carry HSTS.
- The layout follows Outlook: Mail, Calendar, People, Tasks and Notes down the left, commands
  along the top, then folders, the list and the reading pane.
- **Light and dark:** the button at the top switches; *Settings → Appearance* can follow the device instead. The
  choice is remembered in that browser.
- **Folder tree by address:** your mailbox and each one [shared](#sharing-mailboxes) with you, each opening to
  show its folders. Folders you may not change are marked *read only*; you see and do only what was granted.
  With write access to a shared mailbox's mail you can also make, rename, move and delete its folders, from the
  header or by right-clicking a folder. A deleted folder goes to that mailbox's Deleted Items.
- **Search** at the top covers mail, calendar, contacts, tasks and notes, in your mailbox and in what is shared
  with you. It shows up to 50 matches of each kind.
- **Calendar:** day, week and month views; click an empty time to add an appointment. Under *Meeting*, invite
  people and *Check when they are free* (times only, for mailboxes on this server). Invitations, changes and
  cancellations are sent when you save or delete. Only the organizer can change who is invited.
- **Import** contacts from `.vcf` or `.csv` (Outlook and Google exports), and appointments or tasks from `.ics`,
  with the button above the folder. Entries already there are skipped.
- **Junk, block, add contact:** buttons above a message. *Not junk* also trusts the sender. The lists are under
  *Settings → Blocked and trusted senders*.
- **Reminders** for appointments and tasks due today appear while webmail is open, with *Again in 5 minutes*.
- **Formatted view:** mail opens as plain text; *Show formatted version* keeps colours, fonts and layout.
  Nothing is fetched from the internet, so remote pictures stay out.
- *Settings* holds signatures and templates, out-of-office, rules, app passwords, the password, S/MIME certificate upload, recovery of
  deleted items and storage use.
- **Calendars and contact folders:** make, rename and delete your own, and those shared with you with write
  access, from the header or by right-clicking. The built-in Calendar and Contacts folders stay.
- It is served on the phone listener (HTTPS). Switch it off with `Webmail.Enabled`.

### Site, company and signatures

*Settings → Customization* takes effect as soon as it is saved.

- **Site name** appears in page titles, on the sign-in pages and as the name of the installed webmail app (an app
  already installed may keep its old name until reinstalled).
- **Company name, website, phone and address** can be used in signatures; the name also shows on the sign-in pages.
- **Signature templates** are written once and filled in for each mailbox. *Insert a field* adds places such as
  `{FullName}`, `{JobTitle}`, `{Phone}` or `{CompanyAddress}`, taken from the mailbox's *Contact details* (on its
  *Profile* tab) and the company details. A line whose fields are all empty is left out. *Preview* shows the result
  for a chosen mailbox. To link a web address, type it into the link itself; a field cannot be a link's target
  unless the link begins with `mailto:` or `https://`.
- **Who is given which:** assign a template to everyone, a group or one mailbox, on new messages only or on replies
  too. A mailbox's own assignment wins over a group's, and a group's over everyone's. *No company signature*
  makes an exception.
- A person who has chosen a signature of their own keeps it, and can pick another for any message.
- **Phones, Outlook and other programs** get the company signature only if you tick *Also add it on the server*.
  It is then added as the message is sent (the writer does not see it first), below what was written and above
  what is quoted. Signed and encrypted mail, meeting invitations, receipts and automatic replies are left alone.
  Where the message's quoting cannot be recognised, it goes at the end. Signatures set on a device still appear,
  so ask people to remove them. The copy a mail program files in its own Sent folder may not show it.
- **Logo:** a PNG, JPEG, GIF or WebP picture up to 200 KB, shown at the top of the pages and on sign-in.

### Contact details and who may change them

*Customization → What people may do with their own details* sets whether people see their contact details in
webmail (*Settings → My details*), and which fields they may change. One mailbox can differ, under
*Permissions* on its *Sign-in and access* tab. Job title, department, phones and company name also appear in the
address book offered to phones and Outlook, and job title and department in webmail's recipient suggestions.

To fill them in for many mailboxes, import a CSV whose first line names the columns, for example
`email,firstName,lastName,jobTitle,department,phone`. Rows for existing mailboxes update their details; empty
cells change nothing.

### Administrator roles and passwords

- **Full** administrators can do everything, including reading mail. Everyone else has a **role**, chosen on
  *Administrators*. A role is a set of the permissions below; *Helpdesk* (sign-in help and contact details) is
  built in, and full administrators make others on *Roles*. A change to a role counts at once. Pages and buttons
  a role does not cover are hidden, and the server refuses the calls behind them.

  | Permission | Covers |
  |---|---|
  | Mailboxes | Add, change and delete mailboxes, aliases, shared mailboxes and devices, including their passwords |
  | Sign-in help | Reset passwords and webmail two-factor sign-in, lift lockouts |
  | Contact details | Names, job titles, phone numbers and addresses |
  | Mail and data | Open any mailbox, share, export, import, move mail in, restore mail from backups (with *Backups*) |
  | Groups and lists | Groups and distribution lists |
  | Mail flow | Queue, message trace, block and allow lists, DNS and DKIM, mail reports |
  | Monitoring | Health, logs, alerts, server figures |
  | Server settings | Settings, password rules, certificate, starting and stopping the scanner modules, restart |
  | Customization | Site name, logo, default appearance, signatures |
  | Backups | See the backups and run one |

  Only full administrators can manage administrators, roles and API tokens, upgrade, install or remove modules,
  download or restore backups or change where they go, download private keys, and change the settings for single
  sign-on, directory sign-in, journaling, updates and who may reach the administration pages.

  Permissions are not walls between people you do not trust. Whoever may set or reset a password can then sign in
  as that person; groups can give their members access to shared mailboxes; signatures are added to people's mail;
  and server settings decide where mail is relayed. Give each only to people you would trust with what it leads to.
  Every change is logged with the administrator's name.
- **Password rules** (*Settings → Security*) set the shortest length, and optionally require three
  kinds of character. They apply to passwords set from then on, not to the command line.
- **Require a new password** at the next webmail sign-in, when creating a mailbox or on its *Sign-in and access*
  tab. Only webmail asks: phones and mail programs keep working with the old password until it is changed.
  Mailboxes that use a directory password are not asked.

How to use webmail is in the [user guide](README.md#webmail).

### Installing it as an app

In Edge or Chrome choose **Install app** at the top of webmail (or the browser menu; on a phone, *Add to Home
screen*). It opens in its own window and stays signed in without the 30 minute limit.

- The server needs a certificate the browser **trusts**; with a self-signed one the browser will not install it.
- Signing in to the app still needs the password and second factor. It stays signed in until you sign out, or for
  30 days without being used. Changing the password or resetting two-factor also ends it.
- The app shares cookies with the browser it was installed from, so a tab of that browser is signed in too. Install
  it only on a device that is yours.
- *Settings → Install as an app* lists signed-in apps and can sign each out, for example after losing a laptop.
- To turn this off for everyone: *Settings → Sign-in services* on the administration pages
  (`Webmail.AllowAppSignIn`).
- To start it with Windows, open `edge://apps`, choose the app's details and turn on *Auto-start on device login*.

### Notifications when webmail is closed

Once a person turns on desktop notifications, the server also sends them while webmail is closed (Web Push).

- They pass through the browser maker's service (Microsoft, Google, Mozilla or Apple). The sender and subject are
  encrypted for that browser, so the service cannot read them; it does see that a notification was sent, and when.
- The server needs outgoing HTTPS to that service, and a certificate the browser trusts.
- The browser must be allowed to run in the background (in Edge: *Settings → System and performance*; on a phone the
  installed app is enough). Otherwise they arrive when the browser next starts.
- They show the sender and subject even when the 30 minute sign-in has ended, so turn them on only on your own
  device. Signing out, changing the password, resetting two-factor or signing out an installed app stops them, as do
  60 days without opening webmail.
- On iPhone and iPad they work only for the app added to the home screen.
- To switch this off for everyone, use *Settings → Sign-in services* (`Webmail.AllowPush`).

**Appearance.** *webmail → Settings* and *administration → My account* offer the styles in `themes.css` (Standard,
and ones after Roundcube, Firefox and Outlook for Windows), light or dark, and a person's own colours. Outlook is the
default; *Settings → Customization → Default appearance* sets another style and site colours. A person's choice is
kept in the browser, so it is made on each device, and separately for webmail and administration. The styles are
this project's own CSS; no artwork or code of those programs is used.

**Right-click** works on every page of webmail and administration: it offers what belongs to the thing under the
pointer and the page's own commands. Text boxes, links and selected text keep the browser's menu, as does
Shift+right-click. In the calendar, **double-click** an empty time or day to add an appointment.

## Signing in

### Passkeys

A passkey (Windows Hello, a phone, a security key) signs in to webmail or the administration page without a
password or code. Add one under *webmail → Settings* or *My account*, with your password, then use *Sign in with
a passkey*. The device always asks for its PIN or biometric. Browsers only allow passkeys on a name with a
trusted certificate (or `localhost`). Resetting two-factor sign-in, or a password set by an administrator,
removes a mailbox's passkeys. Directory accounts cannot use them.

When an administrator or the helpdesk resets a mailbox's password, two-factor sign-in or passkeys, the owner is
told by a message in the mailbox and, if they gave one, at their recovery address.

### Sign-in alerts and history

A successful sign-in from a new network or program emails the mailbox's owner, and appears in the administrator's
[alerts](#protection-and-alerts). *webmail → Settings → Recent sign-ins* lists the last 90 days.
`Security.SignInAlerts` is `web` (webmail and administration, the default), `all` (phones and mail programs
too) or `off`.

### Single sign-on

Webmail and administration can offer a button that signs in through Microsoft, Google or another OpenID Connect
provider. Register an application with the provider, then fill in *Settings → Sign-in services* and restart:
the issuer address (for example `https://accounts.google.com` or
`https://login.microsoftonline.com/<tenant id>/v2.0`), client id, client secret and button text. Register these
redirect addresses with the provider:

- `https://mail.example.com/mail/api/oidc/callback` for webmail (your server name, with the port if it is not 443)
- `https://<address you open administration on>:8443/api/oidc/callback` for administration

The provider does not create accounts. Webmail opens the mailbox whose address the provider reports, if there is
one and it may use webmail. Administrators are listed one a line as `email=administrator name`. The provider must
say the address is verified; some do not say so at all, and *TrustUnverifiedEmail* accepts their word anyway.
Only switch that on for a provider where nobody but you can set addresses.

**This sign-in does not ask for this server's two-factor code.** Require multi-factor sign-in at the provider.

### Limiting where the web pages may be used from

*Settings → Security* takes networks (`192.168.1.0/24`) and *Settings → Country filtering* takes two-letter country
codes, separately for administration and webmail. The webmail limits cover the password reset page too. An address in a listed network is allowed whatever its country; the server itself
(loopback) is always allowed. `Security.MailCountries` does the same for sign-ins by phones and mail programs;
mail arriving from other servers is not refused by country.

Those lists (`AdminCountries`, `WebmailCountries`, `MailCountries`) are **whitelists**: once one names a country,
every other is refused, as are public addresses of unknown country. `AdminBlockedCountries`,
`WebmailBlockedCountries` and `MailBlockedCountries` refuse only the countries named and let unknown ones in. A
country in both is refused; a listed network or loopback is allowed regardless. If the database file disappears
while running, a whitelist refuses public addresses but a block list stops blocking.

`Filtering.JunkCountries`, listed apart under *Incoming
mail*, files mail from servers in those countries in Junk Email instead.

Countries are looked up in MaxMind's free **GeoLite2 Country** database, downloaded with your own account
(`Security.MaxMindAccountId`, `MaxMindLicenseKey`) into `<data>/geoip`, checked daily and copied to a standby. It
is not part of the packages. Name another `.mmdb`, or a CSV of `first address,last address,code`, in
`Security.CountryFile` to use that instead. Saving is refused if the rules would lock you out, or if there is no
database. A restart applies changed lists; a newer database is used at once.

*This product includes GeoLite2 data created by MaxMind, available from https://www.maxmind.com.*

### Administration from outside

With `Admin.Address` not a loopback address, the server writes the port to `<data>/firewall-request/admin-port`.
On Windows a task running as SYSTEM (`firewall-helper-windows.ps1`, once a minute) adds that port to the
*RJLP-Mail Server* firewall rule, and removes it when the address is set back; it reads nothing but the number.
Install with `-NoFirewallControl` to leave the firewall alone. The pages show a warning until a full administrator
dismisses it for that address and port, and *Health* records who and when.
The server must see people's real addresses, so these limits do not work behind a proxy that hides them.

## Sites and encryption

Every database is encrypted with SQLite3 Multiple Ciphers under its own random 256-bit key. Keys are in `keys`
beside the configuration file: sealed to the computer with DPAPI on Windows, readable by the service account only
elsewhere. The data folder or a backup on its own cannot be read.

| What | Where |
| --- | --- |
| List of further sites | `sites.json` beside the configuration |
| A further site's database, settings (`site.json`), certificate, logs and backups | `sites/<id>/` in the data folder |
| Keys | `keys/main.key` and `keys/<id>.key` beside the configuration |

Only the database is encrypted. Certificates, logs and the configuration are protected by file permissions, and a
backup without a passphrase holds them in the clear; such a backup asks for a password when downloaded.

A further site runs every service over its own folder and opens no ports. Web requests are routed by host name (and,
for phones set up with the first site's name, by the sign-in address), TLS certificates by the name the program asks
for, incoming mail by the recipient, and IMAP, SMTP submission and ManageSieve by the address signing in. A message
for two sites is accepted for one and the sender's server is asked to send the other separately. Mail from one site to
another goes through DNS like mail to any other domain. Upgrades, scanner modules, the clock and listener settings
belong to the server and are managed from the first site.

**Recovery keys**

    rjlp-mail-server sites keys                       print them
    rjlp-mail-server sites set-key main <key>         put one back (server stopped)

**Moving to a new computer.** A backup protected by a passphrase, or downloaded with a password, holds the database
key. Install, stop the server and run `backup restore <file>` for the first site's backup, then for each further
site's: a site's backup adds the site again. A backup stored without a passphrase holds no key: run
`sites set-key <main|id> <key>` before restoring it. A backup of the first site does not contain the further sites,
so schedule backups in each and send a copy off the server.

**What a backup holds.** The database (mail, accounts, contacts, calendars, branding), the settings file,
certificates and private keys, and the files behind large-file links. Logs, traces and the scanner modules are not
included.

## API tokens

*People → Administrators → API tokens* makes a token for scripts, sent as `Authorization: Bearer asm_…` to the
administration port. It lasts 1 to 730 days, is shown once, and only its hash is kept.

| Token | May call |
|---|---|
| Read | `GET /api/users`, `/api/users/{id}/shares` and `/profile`, `/api/groups`, `/addresses`, `/queue`, `/trace`, `/dashboard` |
| Changes allowed | The above, and adding, changing and deleting mailboxes, aliases, sharing and groups |

No token reads mail or settings. One that may make changes can set a mailbox's password, and so sign in as its
owner: keep it as carefully as an administrator password.

## Protection and alerts

- **Sending limits:** one mailbox may send to 200 recipients an hour and 1000 a day (`Security.SendLimitPerHour`,
  `Security.SendLimitPerDay`; 0 means no limit), so a stolen password cannot send without end. Give one mailbox its
  own daily limit, or none, on its *Sign-in and access* tab. Mail programs are told to try again later.
- **Block and allow lists:** *Blocked and lockouts* takes IP addresses or ranges and sender addresses or
  `@domains`. A blocked address cannot sign in or deliver; a blocked sender is refused. An allowed address is never
  locked out, and an allowed sender is never junked. Owners' own lists only file mail as junk.
- **Message trace:** see whether a message was delivered, filed as junk, deferred, sent, failed or refused.
  Nothing is listed until you search. Filter by From, To, subject, attachment name, with or without attachments,
  direction (incoming, outgoing or internal), sender IP address (or a range such as `203.0.113.0/24`), date range,
  what happened, message ID and details; every filled filter must match. `*` stands for any characters and `?` for
  one (`*@example.com`, `*.pdf`, `invoice-??.xlsx`); without them the text may appear anywhere. *History* shows
  everything recorded about one message, and results can be exported to CSV (the export is not encrypted). Entries
  are kept for 30 days; contents are never recorded.
- **What the trace encrypts:** subjects, attachment names and sender IP addresses are stored encrypted (AES-256-GCM)
  with `trace.key` in the data folder. Someone with only a copy of the database cannot read them from the trace.
  It does not protect against someone who has the whole data folder or a backup that includes certificates and keys
  without a passphrase, and the messages in mailboxes are not encrypted. Restoring the database without its key
  leaves those fields of old entries unreadable. Addresses, message IDs and details are not encrypted.
- **Alerts:** set an address on the *Alerts* page to be emailed when the certificate is about to expire, the disk is
  nearly full, mail has been waiting too long, a backup fails or a mailbox reaches its limit. Each is sent at most
  once a day. An alert cannot reach you if the server or its outgoing mail is down.

## Vulnerabilities and patching

*Server → Vulnerabilities* lists the third-party parts in use and what is published against their versions.

| Part | Looked up in | Patched by |
| --- | --- | --- |
| NuGet libraries (listed into the program when it is built) | [OSV](https://osv.dev) | Updated from the page, or a newer release |
| .NET runtime (inside the package) | Microsoft's .NET release list | Updated from the page, or a newer release |
| SQLite | US National Vulnerability Database | Updated from the page, or a newer release |
| ClamAV, if it answers | US National Vulnerability Database | The module helper |
| Spam Scanner, if it answers | OSV (npm) | The module helper |

**Acknowledging.** Findings are shown as a tree (component, severity, finding). An acknowledged one is recorded by
component name and number with who and when, is left out of the Home page warning and alerts, and stays listed.
It does not change what is patched automatically.

**Updating one component.** The newest stable package of the same major version (for the runtime, the same minor) is
downloaded from nuget.org and checked against its published SHA-512. Its files replace the installed ones of the same
name, in a copy of the program folder that is packed like a release and given to the upgrade helper, so the install
script and its put-back apply. Nothing new is added: a package needing a newer or additional dependency is refused.
A SQLite package is refused unless the library inside reports a newer version. What was replaced is recorded in
`patched-components.txt` beside the program; a later release replaces the files again. It needs the upgrade helper,
so it is not offered in Docker (pull a newer image) and each server of a standby pair is updated separately.

SQLite is the encrypted build, [SQLite3 Multiple Ciphers](https://github.com/utelle/SQLite3MultipleCiphers), so a
new SQLite release can be used only once that project has released a build of it.

**The official CVE list** (cve.org) is read as well, for every part above, from the releases of
[CVEProject/cvelistV5](https://github.com/CVEProject/cvelistV5). The list cannot be searched remotely, so:

- The first time, the day's complete archive (about 700 MB) is downloaded in the background, opened in
  `<data>/cve/work` (3 GB free needed, removed afterwards) and read once. Records naming a product in use are
  kept in `<data>/cve/index.json`.
- After that, the end-of-day change files and the latest hourly one are applied. Withdrawn records drop out.
- The whole list is read again if a new library appears after an upgrade, or after 45 days without changes.

Records are matched on product or package name and the version ranges given. Many are written loosely: one that
names no version, or only source commits, is not counted, and a product under another name is missed. That is why
the other sources stay. Switch it off with *Also search the official CVE list*. `<data>/cve` is not backed up or
copied to a standby server.

The check runs five minutes after start and then daily. Results are kept, and stay while a source cannot be
reached, marked as not checked. Only names and version numbers are sent out (nothing at all to the CVE list, which is searched here). The databases lag behind makers'
announcements by days at times, and a Linux distribution may fix ClamAV without changing its version number, so a
finding there can already be fixed.

A module is updated only if it was installed as a module here and its maker's newest release is later than what
runs: by default only when it has a finding (*Update ClamAV and Spam Scanner by themselves* changes this). One is
updated at a time, and a version that did not take is tried again after a week. Mail waits while ClamAV is
replaced, unless unchecked mail is accepted. On a standby server nothing is checked until it takes over.

## Outlook on Windows

Classic Outlook can connect in two ways. New Outlook and current versions of Outlook cannot add an ActiveSync
account on a server of your own.

### As an Exchange account (MAPI over HTTP)

Mail, calendar, contacts, tasks, notes, the address book, free/busy and out-of-office. It is
on by default; *Settings → Network and ports → Offer MAPI over HTTP to Outlook* (`Mapi.Enabled`) switches it, after a restart. While it is
on, any Outlook that asks Autodiscover for settings is offered Exchange instead of IMAP. **Note: connect by selecting Exchange 2013 or earlier** when adding the account in Outlook.
What it covers and its limits are in [docs/outlook-desktop.md](docs/outlook-desktop.md).

**Offline address book** (`Mapi.OfflineAddressBook`, off by default; restart after changing it). Autodiscover
then gives Outlook an `OABUrl` of `https://<server>/OAB/<id>/`, which serves `oab.xml`, one version 4 full
details file and an empty display template (MS-OXOAB, MS-OXWOAB), signed in with Basic authentication. The
files use the LZX container with uncompressed blocks. The sequence number goes up only when the list changes,
and Outlook then downloads the whole list again. It lists enabled mailboxes and groups with an address.

### Over IMAP

Choose *Add account*, and if the settings are not found automatically pick *IMAP* and enter: incoming
`mail.example.com`, port 993, SSL/TLS; outgoing port 587, STARTTLS; the full address as the user name. Over IMAP,
Outlook gets mail and folders but **not calendars or contacts**.

### Automatic setup and problems

- `autodiscover.example.com` must resolve to this server (see [Going live](#going-live)) and be in the certificate.
- Opening `https://autodiscover.example.com/autodiscover/autodiscover.xml` in a browser should show an XML message
  with error code 600, which means the address works. A certificate warning or no answer points at DNS, the
  certificate or the firewall.
- Ports 993 and 587 must be open. Use a certificate from a public authority: Outlook refuses a self-signed one.

**If it will not connect:** on the *Logs* page set *What to record* to Debug, try once in Outlook, then download the log.

| What the log shows | Look at |
|---|---|
| Nothing from that computer | DNS, firewall, or Outlook asking Microsoft's service and not this server (see below) |
| `Autodiscover ... asked to sign in` and nothing after | The password prompt, or Outlook rejecting the certificate |
| `Autodiscover ... sign-in refused` | The address or password; an app password rule; IMAP blocked for the mailbox |
| `TLS handshake ... failed` | The certificate or the TLS versions Windows offers |
| `IMAP ... -> NO` or `SMTP ... -> 5xx` | The reason given on that line |

Outlook's own log is turned on under *File → Options → Advanced → Enable troubleshooting logging* and written to
`%TEMP%\Outlook Logging`. To set up an account without Outlook's simplified dialog, use *Control Panel → Mail →
Show Profiles → Add* and choose manual setup, then IMAP.

## IMAP

For programs that cannot use ActiveSync.

| Setting in the program | Value |
|---|---|
| Incoming (IMAP) | Server name, port 993 with SSL/TLS, or 143 with STARTTLS |
| Outgoing (SMTP) | Server name, port 587 with STARTTLS |
| User name | The full email address |
| Password | The mailbox password, or an [app password](#app-passwords-and-access) |

Passwords are refused before TLS. IMAP has **no two-factor sign-in**, so use strong passwords, or set both
IMAP ports to 0 if you do not need it. Folders shared with you are listed too, such as *Inbox (Support)*.

Thunderbird and Outlook can fill in these settings from the email address alone. Thunderbird looks at
`autoconfig.<domain>`: add that name to the certificate (*Certificate* page) and to DNS.

## POP3

Off until you give it a port, under *Settings → Network and ports* or as `imap.pop3Port` (usually 110, with
STLS) and `imap.pop3TlsPort` (usually 995). It shares IMAP's listen address, connection limit and refusal of
passwords without TLS. A program sees the Inbox only. **What it deletes moves to Deleted Items**, so a program
set to remove mail after collecting it does not destroy the only copy. It can be switched off per mailbox, and
accepts app passwords.

## High availability

A warm standby. See [High availability](docs/high-availability.md) for setting up, taking over and limits.

The main server sends the standby the pages each transaction wrote, read from SQLite's write-ahead log (already
encrypted, as on disk), and compares every database page by page when the connection is made. The standby writes
each set to a journal before applying it, so its copy is never half changed. Mail and uploads are acknowledged
only after the standby confirms. Each further site's database and key is included.

## Rules from mail programs (ManageSieve)

Set *Settings → Network and ports → ManageSieve port* to 4190, restart and open the port. A program such as Thunderbird
with a Sieve add-on then signs in with the mailbox address and an app password over STARTTLS. There is one script,
which is the mailbox's rules: the same ones webmail shows.

Only what the rules can do is accepted: `header`, `address` and `body` tests with `:contains`, `allof` or
`anyof`, and `fileinto`, `redirect`, `discard`, `keep`, `stop`, `:copy` and the \\Seen and \\Flagged
flags. Anything else is refused with the line number. The script is written afresh from the rules, so your own
comments and layout are not kept.

## CalDAV and CardDAV

Calendars, tasks and contacts for programs without ActiveSync. Give the program the server name, the full
email address and the password (or an app password). It finds the rest; if it asks for an address, use
`https://mail.example.com/dav/`.

| Program | Where |
|---|---|
| iPhone, iPad, Mac | Add account → Other → CalDAV account / CardDAV account |
| Android | DAVx5 or a similar app, "Login with URL and user name" |
| Thunderbird | New calendar → On the network; Address book → New → CardDAV |

Do not use this *and* ActiveSync for the same data on one device, or everything appears twice. Shared calendars
and contacts appear with the access that was granted; tasks and notes are never shared, and notes are not
offered over CalDAV. What a program stores is returned exactly until someone changes the entry elsewhere
(phone or web), after which properties this server has no field for are gone.

## Meetings, tasks, out-of-office and certificates

- **Meetings:** invitations that arrive by mail are added to the calendar. Accept, tentative and decline work
  from phones and webmail. Changes and cancellations are accepted only from the organizer. Invitations to
  people elsewhere travel as ordinary iCalendar mail.
- **Tasks and notes** sync with phones that support them (notes need ActiveSync 14.0 or newer) and can be
  edited on the web. IMAP does not carry them.
- **Out-of-office:** set on the phone or in webmail. Each sender gets at most one reply a day, and mailing
  lists and automated mail get none. Mail judged to be junk gets none either.
- **Availability and S/MIME:** when composing, phones can ask for other people's free/busy times (without
  details) and public certificates.
- **ActiveSync 16.x:** on by default. *Settings → Sign-in services → Offer ActiveSync 16* (`Eas.Version16`) switches it, after a restart. After switching it off again, remove and add the account on each phone.

## App passwords and access

- **App passwords** (*webmail → Settings*, or *Mailboxes → (the mailbox) → Rules and recovery*) are generated passwords for
  one phone or program. Each works everywhere except webmail and can be removed on its own. *Phones and mail
  programs must use an app password* stops the main password working for them, so that a stolen phone or
  guessed password does not expose webmail.
- **Protocol switches:** *Mailboxes → (the mailbox) → Sign-in and access* turns ActiveSync, IMAP, webmail, SMTP sending and
  CalDAV/CardDAV on or off for each mailbox.
- **Password change:** people change their own in *webmail → Settings*.
- **Active Directory / LDAP:** fill in *Settings → Sign-in services → Directory sign-in* (`Ldap`), then tick *Password is checked
  by the directory* on each mailbox. Mailboxes are still created here. `BindName` is the name to sign in to
  the directory with: `{email}` or `{user}@corp.example.com` for Active Directory, or a template such as
  `uid={user},ou=people,dc=example,dc=com`. Keep TLS on; for a private certificate authority name the server's
  certificate in `Ldap.CertificateFile`. Such a sign-in is remembered for five minutes, so a password
  disabled in the directory can work that much longer.

## Incoming mail checks

Mail arriving on port 25 from others is checked against the sender's **SPF, DKIM and DMARC** records.
`Filtering.SenderChecks`:

| Value | Effect |
|---|---|
| `Off` | No checks |
| `Mark` (default) | Results are written into an `Authentication-Results` header; nothing else changes |
| `Enforce` | The sender domain's DMARC policy is applied: `quarantine` goes to Junk Email, `reject` is refused |

Start with `Mark` and read the headers for a while before enforcing; forwarded mail and some mailing lists
fail these checks.

**Spam filtering:** add the [Spam Scanner module](#scanner-modules), or point *Settings → Modules*
(`Filtering.SpamScannerUrl`) at one you run.
Mail Spam Scanner calls spam goes to Junk and is never refused. If it cannot be reached, mail is delivered
unfiltered and the failure is logged. Junk is never forwarded
outside, answered, or acted on by rules.

### Scanner modules

ClamAV and Spam Scanner are optional. Each runs as its own service on the same computer. Install the server first,
then manage them under **Settings → Modules**:

- **Both:** install, update, start, stop, restart, remove, show the log, start or stop using it (takes effect at
  once), see whether it answers and which version, and check for newer releases.
- **ClamAV:** download new signatures, reload them, show clamd's statistics, send the test virus.
- **Spam Scanner:** score a message and see which tests matched, teach it that a message is or is not spam, choose
  the score from which mail is junk, and allow or stop Cloudflare link lookups. Keep lists of senders that are never
  or always junk, and the languages you expect (mail in another scores 3 more). The mail server applies these
  itself, to mail from other servers, going by the envelope sender and connecting address, both of which a spammer
  can choose to some degree. They take effect after a restart.
- **Reports from webmail:** *Junk* and *Block sender* teach Spam Scanner that a message is spam, *Not junk* that it
  is not. There is one filter for everyone, so each user's reports affect everyone; switch this off with *Ignore
  Junk and Not junk in webmail*.

The mail server itself has no administrator rights. Installing, starting and stopping are done by a small **module
helper** that the install script sets up (a task running as SYSTEM on Windows; systemd units running as root on
Linux). The server can only leave it a request naming a module and one of those fixed actions; nothing from a
request is run or passed on. Anyone who can use the administration pages can therefore install, stop or remove the
scanners; install with `-NoModuleControl` / `--no-module-control` if you do not want that. Without the helper,
everything that works over the network still does.

The same can be done from a command line with the scripts in `deploy/modules`:

| Module | Windows (elevated PowerShell) | Linux |
|---|---|---|
| ClamAV virus scanner | `.\deploy\modules\clamav-windows.ps1` | `sudo deploy/modules/clamav-linux.sh` |
| [Spam Scanner](https://github.com/spamscanner/spamscanner) | `.\deploy\modules\spamscanner-windows.ps1` | `sudo deploy/modules/spamscanner-linux.sh` |

A script switches its module on in the mail server and restarts it.
Add `-Remove` (Windows) or `--remove` (Linux) to take one out again. Run a script again to update: on Windows it
fetches the latest ClamAV from its official releases and checks its SHA-256; on Linux your package manager also
updates ClamAV. A scanner you installed yourself is used as it is and never removed. **ClamAV needs about 3 GB of
memory.** The *Health* page shows whether each scanner answers. Switching a module on rewrites
`rjlp-mail-server.json` without its comments, keeping the previous file as `.bak`.

**Spam Scanner** is another project, under the
[Business Source License 1.1](https://github.com/spamscanner/spamscanner/blob/master/LICENSE), which is not an
open-source licence: you may use it, but not to offer spam detection to others as a commercial service. Nothing
of it is included here; the script downloads version 7.0.32 from its releases and checks its SHA-256, so it
changes only when this script does. *Update* on the Modules tab (`-Latest` / `--latest`) installs the newest release
instead, checked against the SHA-256 GitHub publishes for it.
The module gets a secret that the mail server must present, and keeps what it has learned in
`ProgramData\RJLP-Mail-Server-Modules\SpamScanner` / `/var/lib/rjlp-mail-spamscanner` (not part of the server's
backups; removing the module deletes it). It comes with a trained model, listens on this computer only, and needs a
few hundred MB of memory. On Windows it runs as the scheduled task *RJLP-Mail Spam Scanner*; on Linux as the
service `rjlp-mail-spamscanner`. Looking link names up at Cloudflare is off unless you add
`-CloudflareLookups` / `--cloudflare-lookups`. rspamd is no longer used.

### Virus scanning

The [ClamAV module](#scanner-modules) does all of this. To set ClamAV up by hand instead, install
[ClamAV](https://www.clamav.net/downloads), then switch it on under *Settings → Modules*
and restart.

**Windows** (the `win.x64` zip or installer; run these in an administrator PowerShell in the ClamAV folder):

1. Copy `conf_examples\freshclam.conf.sample` to `freshclam.conf` and `conf_examples\clamd.conf.sample` to
   `clamd.conf` in the ClamAV folder, and delete the line `Example` from each.
2. In `clamd.conf` keep `TCPSocket 3310`, set `TCPAddr 127.0.0.1` and add `StreamMaxLength 40M`.
3. `.\freshclam.exe` downloads the signatures (a few hundred MB).
4. `.\clamd.exe --install-service` and `.\freshclam.exe --install-service`, then start both services and set them
   to start automatically.

**Linux:** install `clamav-daemon` and `clamav-freshclam` (Debian, Ubuntu), and give `/etc/clamav/clamd.conf` the
same three settings. Some packages start clamd through a systemd socket; then set the address there instead.

- clamd needs about 1.5 GB of memory.
- `StreamMaxLength` should be larger than the server's largest message (25 MB unless changed). Larger messages
  count as not checked.
- Infected mail is refused, whether it comes from outside or is sent by one of your mailboxes (you are
  [alerted](#protection-and-alerts) about the second). It is listed in the message trace.
- If the scanner cannot be reached, senders are asked to try again, or with *Accept mail when it cannot be checked*
  it goes through. Either way an alert is raised.
- The Modules tab shows whether the scanner answers and can send it the standard harmless test file.
- Only mail being received or sent is scanned: not mail already stored, imported, or added by a mail program over
  IMAP, and not drafts.

### Rules

*Webmail → Settings → Rules*: when the sender, recipient, subject or message text contains some text, move the
message, put a copy in another folder, mark it read, flag it, delete it, or forward it. A rule can have up to ten
conditions, needing all of them or any one. Rules apply to new mail, in order. Forwarded copies carry a marker
so two mailboxes cannot bounce mail between each other. Forwarded copies are sent with the forwarding mailbox as
the envelope sender, so SPF is checked against your domain. The other side may still filter a copy whose content
it considers spam, or whose From domain publishes a strict DMARC policy and whose DKIM signature was broken.

### Emptying Deleted Items and Junk

Off unless you set it: *Settings → Mail delivery*, **Empty Deleted Items after** and **Empty Junk Email after** (days).
A mailbox's *Profile* tab can have its own number, or 0 to keep everything. The days count from when something
arrived in the folder. What was already there when the server was upgraded counts from the upgrade. Removed
things can be recovered like any other deletion.

### Rooms and equipment

Create a mailbox and set *This mailbox is* to a room or equipment. Invite it to a meeting from a phone, Outlook
or webmail: it accepts if it is free and declines if not, and the answer comes back to the organizer. Its calendar
shows the bookings, and it appears in free/busy look-ups. Only people signed in to this server can book it, and
only a meeting's organizer can move or cancel it. A repeating meeting is checked a year ahead and declined as a
whole if any occurrence clashes.

### Large files

In webmail, a file over `Links.OverMb` (15 MB) attached to a message is stored on the server and put in the text
as a link that works for `Links.Days` (14) days. **Anyone who has the link can download the file.** The owner sees
and removes links under *webmail → Settings*. Limits: `Links.MaxMb` per file and `Links.TotalMb` per mailbox;
files are checked by ClamAV when it is on. Shared files are in the `links` folder of the data directory and are
**not part of backups**. Phones and mail programs attach files as before.

### Recovery and quota warnings

Mail, contacts, events, tasks and notes that are permanently deleted are kept for
`Filtering.RecoverableDays` (14) and can be restored from *webmail → Settings* or by an administrator. Drafts
are not kept. They are in the database and in backups, and do not count towards the quota. A mailbox reaching
`Filtering.QuotaWarningPercent` (90) of its limit receives a warning, at most once a week.

## Blocklists, greylisting and the junk digest

All three are off until set, under *Settings → Mail delivery*. Blocklists and greylisting apply only to
unauthenticated senders on port 25 from public addresses.

- `Filtering.Blocklists`: DNS blocklist zones. A listed address is refused. A list that does not answer is
  ignored. Check each list's terms of use; several refuse queries from public resolvers.
- `Filtering.Greylisting`: the first attempt from a new combination of network, sender and recipient is deferred
  with a temporary error. Proper mail servers try again.
- `Filtering.JunkDigest`: between 07:00 and 12:00 server time each owner with new Junk Email is sent a list.
  The release links are signed and open a confirmation page, so a link scanner cannot release anything.

`Outbound.Disclaimer` is added to mail sent by local senders to other servers. It is not added to list mail,
signed or encrypted messages or invitations.

## Addresses, new devices, password reset and figures

- **Delivery order:** mailbox or alias, group, `name+anything` (`Addresses.PlusAddressing`), then the domain's
  catch-all (`Addresses.CatchAll`, entries `domain=mailbox`). Plus and catch-all addresses only affect delivery,
  never who a sender is trusted to be.
- **`Security.ApproveDevices`:** an ActiveSync device not seen before gets HTTP 403 until allowed. Devices already
  connected when you turn it on stay allowed. MAPI, IMAP, SMTP and DAV are not covered.
- **`Security.PasswordReset`** (restart needed): `/reset` mails a 30 minute, single use link to the recovery
  address the owner saved with their password. It does not reset two-factor sign-in, and app passwords keep
  working. Not for directory accounts. Anyone who controls the recovery mailbox can change the password, which
  also gives them phone and IMAP access, so leave it off if that is not acceptable.
- **`Monitoring.Token`:** `GET /metrics` with `Authorization: Bearer <token>` returns mailbox, device, queue, disk
  and certificate figures in the Prometheus format.
- **Attachment search:** text is read when a message is stored (older mail in the background after upgrading),
  up to 10 MB a file and 200,000 characters a message. PDF support is basic: scanned, encrypted and some
  unusually encoded files are not found.

## Calendar links and booking

Owners set these in webmail. Followed calendars (at most 10 a mailbox, 5 MB each) are read every 6 hours. Only
public addresses are fetched, so a calendar on your own network cannot be followed. Their events do not count as
busy and carry no reminders or guests.

Shared links are `https://<server>/calendars/<secret>.ics`. Anyone with the link can read; guests, reminders and
the details of private appointments are never included. The booking page is `https://<server>/book/<name>`. It
accepts 5 bookings a day from one address and 20 a day for one mailbox, and the invitation it sends contains none
of the text the visitor typed. These pages are served on the public HTTPS port.

## Moving mail from another server

*People → Move mail in* (full administrators) copies over IMAP with SSL/TLS or STARTTLS, one mailbox at a time.
Sent, Drafts, Deleted and Junk folders are matched by their IMAP attributes; "All Mail" and starred views are
skipped. What has been copied is remembered, so a second run takes only new mail. Deletions and flag changes made
on the old server after a message was copied are not carried over. Passwords are kept in memory only, and the
progress list is lost when the server restarts (running it again continues safely). Contacts and calendars are
[imported from files](#contacts-and-calendars).

## Retention and legal hold

**Retention** deletes mail received more than a number of days ago, in every folder except Drafts and Outbox.
Set it for everyone under *Settings → Mail delivery*, or for one mailbox on its *Profile* tab (0 keeps mail for
ever). It runs hourly and is off until you set it. Removed mail can be recovered like other deletions, for
`Filtering.RecoverableDays`.

**Legal hold**, on the same tab, stops anything being removed for good: deleted and changed mail, contacts and
events are kept without time limit, retention and automatic emptying stop, purging is refused and the mailbox
cannot be deleted. *Export* the mailbox to get the deleted mail, in *Recoverable Items*. A hold protects against
people using the server, not against whoever controls its files or restores an older backup, and it is not a
certified archive.

## MTA-STS and mail reports

**MTA-STS** asks other servers to deliver to you only over TLS with a certificate they can verify. Set it to
*testing* first, and to *enforce* once reports show no failures. It needs a trusted certificate that also names
`mta-sts.example.com` (Let's Encrypt names it for you), and the `mta-sts` CNAME and `_mta-sts` TXT records from
the DNS page. Change the TXT record whenever the mode or server name changes.

**Mail reports:** choose a mailbox under *Mail flow → Mail reports* and publish the DMARC and `_smtp._tls`
records. The page then shows who sends mail using your domains and whether it passed (DMARC), and whether other
servers could deliver to you over TLS.

## Two-factor sign-in

On the **My account** page choose *Set up*, scan the QR code with Authy, Google Authenticator, Microsoft
Authenticator or any TOTP app, and confirm with the code it shows. Keep the ten recovery codes: each replaces
one code if the phone is lost. A code cannot be used twice, and wrong codes count towards the lockout. If
both the app and the recovery codes are gone, run `rjlp-mail-server admin totp-reset <name>` on the server.
The server's clock must be right.

The **web administration page** and **webmail** each have their own. Phones, IMAP, SMTP, CalDAV and CardDAV
sign in with a password alone: those protocols have no way to ask for a code.

## Opening mailboxes

*Mailboxes → (the mailbox) → Mail* lists the folders of a mailbox. You can search, read, download attachments or the
`.eml`, mark, move and delete messages, and write or reply **as that mailbox** (recipients see the owner as
the sender). *Calendar and contacts* adds a month view and filtering.

Mail is shown as plain text; the formatted version appears on request in a sandbox that runs no scripts and
loads nothing from the Internet. Opening, downloading, changing and sending are written to the log. Reading
other people's mail may need their consent or a legal basis where you are.

## Mailboxes

Choosing a mailbox on the *Mailboxes* page opens it in a window over the list; × or Esc closes it. Its *Profile*
tab also holds contact details (first and last name, job title, department, phones, office and address).

Each mailbox starts with Inbox, Drafts, Deleted Items, Sent Items, Outbox, Junk Email, Calendar, Contacts, Tasks and Notes.

- **Aliases** are extra addresses delivering to the same mailbox, and may be used as the sender.
- **Storage limit:** when reached, new mail is refused (SMTP `452`) until space is freed. 0 means unlimited.
- **Disable** a mailbox ("Allowed to sign in") to block its devices while it still receives mail.
- **Wipe** erases a lost phone the next time it connects. It depends on *Require device provisioning*, and on
  the phone honouring it (some erase only the account).

## Contacts and calendars

Phones sync them like mail. In the web interface open a mailbox's **Calendar and contacts** tab to add, edit
and delete entries, and to create additional folders. Owners do the same in [webmail](#webmail).

- Events are entered in your browser's time zone, which is stored with them.
- Recurrence offered on the web: daily, weekly, monthly, yearly. More elaborate patterns created on a phone
  are preserved; choose another option only if you want to replace them.
- Some phones show only the default contact list, not additional or shared ones.

## Sharing mailboxes

Open a mailbox's **Sharing** page and grant a person or group, separately for mail, calendars, contacts, task lists
and notes:

| Level | Effect |
|---|---|
| No access | Not visible |
| Read only | Folders appear; changes made on the phone are refused and undone |
| Read and change | Full editing, including moving and deleting mail |

**May send mail as this address** lets them use it as the From address. **May send on behalf of this address**
does too, but the message also carries the writer in its `Sender` header, so readers see "Assistant on behalf
of Manager". With both ticked, *send as* wins. This applies to webmail, ActiveSync, SMTP submission and Outlook.
**Is told of meeting invitations** gives the delegate a note with the invitation attached; it is not itself an
invitation, so it cannot be accepted by mistake.

Shared folders appear in the other person's account, named for example *Inbox (Support)*. Drafts and Outbox
are never shared. On the phone, choose which folders to sync and which should push.

**Shared mailboxes:** *Mailboxes → New shared mailbox* makes an address such as `support@example.com` that nobody
signs in to, and gives its members its mail, calendar, contacts, tasks and notes in one step. Change who has access on its
*Sharing* page.

On the web, *Read and change* on calendars or contacts also allows making, renaming and deleting those folders.

## Journaling and winmail.dat

**Journaling.** *Settings → Mail delivery → Journal mailbox* (`Compliance.JournalMailbox`) names a mailbox on this
server. Every message the server routes, in, out or between mailboxes, is also put there as a report: the
envelope sender, every envelope recipient including hidden ones, and the message attached. It is stored even if
that mailbox is over its limit. The server's own notices and mail sent by the journal mailbox are left out, as is
mail refused before delivery. Give the mailbox a retention setting that matches your policy and limit who can
open it. Recording people's mail may need notice or consent where you are.

**winmail.dat** (`Filtering.UnpackWinmail`, on by default). Outlook's TNEF wrapper is replaced by the files inside
it in the copy stored in the mailbox. Signed or encrypted messages, wrappers with no files and damaged ones are
left as they arrived, and forwarded or outgoing copies are not changed.

## Groups and distribution lists

A **group** is a named set of addresses, used to share with several people at once. Give it a
**list address** and it is also a **distribution list**.

- To add members, start typing a name or address: mailboxes, aliases, other lists and the contacts of every mailbox
  are suggested. Any other address can be typed or pasted and added with Enter.
- Members can be mailboxes, aliases, other lists (nesting is followed, loops are ignored) or outside addresses.
- *Who may send to the list:*

  | Rule | Accepted from |
  |---|---|
  | Anyone | Including mail arriving from the Internet |
  | People with a mailbox here | Signed-in senders only (phone, or SMTP submission) |
  | Members only | Signed-in members |

  Restricted lists never accept port 25 mail, even if it claims to come from a member, because a From
  address is trivially forged.
- Copies for outside members are sent with `postmaster@yourdomain` as the envelope sender, so SPF passes.
- Sharing through a group applies to members who have a mailbox here, and follows membership changes.

## Certificates

### Let's Encrypt (recommended)

Requirements: every name in the certificate resolves to this server, and the authority can reach it on
**port 80**.

1. On the **Certificate** page, tick *Get and renew certificates automatically* and accept the terms.
2. Check the names (by default the server name and `autodiscover.<domain>`).
3. Choose *staging* first. It issues untrusted test certificates but has generous limits.
4. When that works, switch to *Let's Encrypt* and press *Save and request*.

The certificate is used at once, without a restart, and renewed 30 days before it expires (checked every
12 hours). A failure is shown on the Certificate page and retried at the next check. Port 80 is opened only
while a request is in progress. Only the HTTP-01 challenge is supported, so wildcard names are not.

### Your own certificate

- **Upload** a PFX, or PEM chain plus key, on the Certificate page.
- **Signing request:** create it there, send it to your authority, upload the reply.
- **Files managed by another tool** (such as certbot): set `Tls.CertificateFile` to `fullchain.pem` and
  `Tls.KeyFile` to `privkey.pem`. Renewed files are picked up within a minute. The service account must be
  able to read them.

## Sending mail

By default the server delivers directly to the recipient's mail server on port 25. Many ISPs and cloud
providers block that, and mail from home connections is usually rejected. In that case set a **smart host**
(your provider's relay) under *Outgoing mail*. Port 587 uses STARTTLS and 465 uses TLS.

Undeliverable mail is retried with growing delays for three days, then returned to the sender.

### Passed-on mail, DANE and TLS reports

- **ARC.** Mail that a list or a forwarding rule passes on from one of your domains is sealed, recording what SPF,
  DKIM and DMARC said on arrival, so the next server can allow for the checks that forwarding breaks. It happens
  when DKIM signing is set up.
- **DANE** (`Outbound.Dane`, off). Where a domain publishes certificate records in signed DNS, mail is only handed
  to a server that shows that certificate, over TLS, and waits otherwise. It needs a DNS server that validates
  DNSSEC and that you trust over the network path to it (normally one on this machine or your own network), named
  in `Outbound.DnsServer`. It applies to direct delivery, not through a smart host.
- **TLS reports** (`Outbound.TlsReports`, off). Once a day, domains that ask at `_smtp._tls` are mailed how many
  deliveries to them were protected and how many failed. Only addresses given as `mailto:` are used.

## Configuration reference

The server reads `rjlp-mail-server.json` from `--config <file>`, the current directory, or the program's directory.
Comments are allowed, unknown keys are rejected, and relative paths are relative to the file. Saving from the
web interface rewrites the file without comments and keeps the old one as `.bak`.

| Key | Default | Meaning |
|---|---|---|
| `Hostname` | `localhost` | Public DNS name |
| `Domains` | `[]` | Domains delivered locally. The first is assumed for sign-ins without `@` |
| `DataDirectory` | `data` | Database, keys, certificates |
| `MaxMessageBytes` | 26214400 | Largest message |
| `Http.Address` / `HttpsPort` / `HttpPort` | `0.0.0.0` / 443 / 0 | ActiveSync listeners (0 = off) |
| `Http.AllowInsecureAuth` | false | Accept passwords over HTTP, only behind a TLS proxy |
| `Smtp.Address` / `Port` / `SubmissionPort` | `0.0.0.0` / 25 / 587 | SMTP listeners |
| `Smtp.AllowInsecureAuth` / `MaxConnections` | false / 100 | |
| `Outbound.SmartHost` / `SmartHostPort` / `SmartHostUser` / `SmartHostPassword` | empty / 587 | Relay |
| `Outbound.DnsServer` | system | DNS server for MX lookups |
| `Outbound.DkimSelector` / `DkimKeyFile` | empty | DKIM signing and ARC seals |
| `Outbound.Dane` / `TlsReports` | false / false | See [above](#passed-on-mail-dane-and-tls-reports) |
| `Sieve.Port` | 0 | ManageSieve, normally 4190 (0 = off) |
| `Oidc.Enabled` / `Issuer` / `ClientId` / `ClientSecret` / `ButtonText` | off | [Single sign-on](#single-sign-on) |
| `Oidc.Admins` / `TrustUnverifiedEmail` | none / false | `email=administrator` entries |
| `Logging.Level` | `Information` | `Error`, `Warning`, `Information` or `Debug`; also set on the Logs page |
| `Logging.KeepDays` | 14 | Days of daily log files kept; 0 writes none |
| `Imap.Address` / `Port` / `TlsPort` | `0.0.0.0` / 143 / 993 | IMAP listeners (0 = off) |
| `Imap.AllowInsecureAuth` / `MaxConnections` | false / 200 | Also apply to POP3 |
| `Imap.Pop3Port` / `Pop3TlsPort` | 0 / 0 | [POP3](#pop3), normally 110 and 995 (0 = off) |
| `Security.TrustedProxies` | none | Load balancers that send the PROXY protocol |
| `Logging.Syslog.Host` / `Port` / `Transport` | empty / 514 / `udp` | Syslog collector; `udp`, `tcp` or `tls` |
| `Webmail.Enabled` / `SetupChances` | true / 5 | Webmail at `/mail` |
| `Filtering.SenderChecks` | `Mark` | `Off`, `Mark` or `Enforce` |
| `Filtering.SpamScannerUrl` | empty | Spam Scanner address; empty = not used |
| `Filtering.SpamThreshold` | 0 | Score from which mail is junk; 0 = Spam Scanner decides |
| `Filtering.SpamAllow` / `SpamBlock` | none | Senders never / always junk: address, domain, IP or range |
| `Filtering.SpamLanguages` | all | Two-letter codes of expected languages |
| `Filtering.IgnoreJunkReports` | false | Do not learn from Junk / Not junk in webmail |
| `Filtering.RecoverableDays` / `QuotaWarningPercent` | 14 / 90 | 0 = off |
| `Ldap.Enabled` / `Server` / `Port` / `Tls` | false / empty / 636 / true | Directory for sign-ins |
| `Ldap.BindName` / `CertificateFile` | `{email}` / empty | |
| `Mapi.Enabled` | true | MAPI over HTTP for Outlook |
| `Webmail.AllowAppSignIn` / `AllowPush` | true / true | Installed web app sign-in; notifications while webmail is closed |
| `Links.Enabled` / `OverMb` / `Days` / `MaxMb` / `TotalMb` | true / 15 / 14 / 500 / 2048 | Large files sent as links |
| `Antivirus.Enabled` / `Host` / `Port` / `AcceptUnscanned` | false / `127.0.0.1` / 3310 / false | ClamAV |
| `Security.SendLimitPerHour` / `SendLimitPerDay` | 200 / 1000 | Recipients per mailbox; 0 = no limit |
| `Eas.Version16` | true | Also offer ActiveSync 16.0 and 16.1 |
| `Security.RequireProvisioning` | true | Needed for remote wipe |
| `Security.RequireDevicePassword` | false | Ask phones to enforce a screen lock |
| `Security.MaxAuthFailures` / `LockoutMinutes` | 10 / 15 | Per source address |
| `Security.SignInAlerts` | `web` | `web`, `all` or `off` |
| `Security.AdminNetworks` / `AdminCountries` / `WebmailNetworks` / `WebmailCountries` | none | Where the web pages may be used from |
| `Updates.Check` / `Repository` / `Token` | true / `RJLP-GIT/RJLP-Mail-Server` / empty | Look for new releases; a token is needed only if `Repository` points to a private one |
| `Filtering.Blocklists` / `Greylisting` / `JunkDigest` | none / false / false | See [above](#blocklists-greylisting-and-the-junk-digest) |
| `Outbound.Disclaimer` | empty | Added to outgoing mail |
| `Addresses.PlusAddressing` / `CatchAll` | true / none | Extra addresses |
| `Security.ApproveDevices` / `PasswordReset` | false / false | New devices wait; reset by recovery address |
| `Monitoring.Token` | empty | Turns on `/metrics` |
| `Security.AdminBlockedCountries` / `WebmailBlockedCountries` / `MailBlockedCountries` | none | Countries refused sign-in |
| `Security.CountryFile` | empty | A country database of your own, in place of the downloaded one |
| `Security.MaxStayAdminMinutes` / `MaxStayWebmailMinutes` | 43200 | Longest *Stay logged in* |
| `Filtering.JunkCountries` | none | Mail from these countries goes to Junk |
| `Security.MailCountries` | none | Countries phones and mail programs may sign in from |
| `Security.MaxMindAccountId` / `MaxMindLicenseKey` | empty | For downloading GeoLite2 Country |
| `Smtp.MtaSts` | `off` | `off`, `testing` or `enforce` |
| `Filtering.DeleteMailAfterDays` | 0 | Retention period; 0 keeps mail |
| `Tls.CertificateFile` / `KeyFile` / `Password` | empty | PFX, or PEM chain and key |
| `Acme.Enabled` / `AgreeToTerms` / `Email` / `Names` | off | Automatic certificates |
| `Acme.DirectoryUrl` | Let's Encrypt | Any ACME authority |
| `Acme.HttpPort` | 80 | Local port for the challenge |
| `Acme.TrustedRootFile` | empty | Extra root for a private authority |
| `Backup.Directory` | `backups` in the data directory | Where backups go |
| `Backup.Configuration` / `Mailboxes` / `System` | true | What is backed up |
| `Backup.Passphrase` | empty | Encrypts backups |
| `Backup.Full` / `Differential` | off | `Enabled`, `Days`, `Time` (server clock) |
| `Backup.KeepFull` | 4 | Full backups kept |
| `Backup.CopyTo` / `CopyUser` / `CopyPassword` | empty | Second folder, and the sign-in for a Windows share |
| `Backup.Ftp` | off | `Host`, `Port`, `Security` (`explicit`, `implicit`, `sftp`, `none`), `User`, `Password`, `Folder`, `Fingerprint` |
| `Admin.Address` / `Port` | `127.0.0.1` / 8443 | Web administration (0 = off) |

## Command line

```
rjlp-mail-server [--config <file>] serve                  run the server (default)
rjlp-mail-server user add <email> [--name <name>]         also: passwd, delete, list
rjlp-mail-server user totp-reset <email>                  reset webmail two-factor sign-in
rjlp-mail-server alias add <alias> <email>                also: delete, list
rjlp-mail-server device list <email>                      also: wipe, unwipe, remove <email> <deviceId>
rjlp-mail-server queue list
rjlp-mail-server admin password <name>                    create an administrator or reset a forgotten password
rjlp-mail-server admin delete <name>
rjlp-mail-server admin totp-reset <name>                  turn off two-factor sign-in
rjlp-mail-server user export <email> <file.zip>
rjlp-mail-server ha status                                also: standby [port], takeover, off (server stopped)
rjlp-mail-server backup create [--differential]           also: list
rjlp-mail-server backup restore <file> [--only configuration,mailboxes,system]
rjlp-mail-server module enable|disable <name>             clamav or spamscanner; then restart
rjlp-mail-server move <config-folder> <data-folder>       copy settings and data elsewhere (server stopped)
rjlp-mail-server move-cleanup <old-config> <old-data>     afterwards, remove the originals
```

Add `--password-stdin` to pipe a password in. Commands may be run while the server is running.

## Backup and restore

On the **Backups** page choose what to include, where to put it and when to run.

| Part | Contains |
|---|---|
| Configuration | `rjlp-mail-server.json` |
| Mailboxes | The database: mail, contacts, calendars, accounts and administrators, aliases, groups, sharing, devices, unsent mail |
| Certificates and keys | Server certificate, DKIM key, Let's Encrypt account keys, certificate files named in the configuration |

- A **full** backup holds everything chosen. A **differential** one leaves out the content of messages already
  in the last full backup, so it is much smaller; it holds everything else, and **needs that full backup** to
  restore. If there is no usable full backup, or the
  passphrase has changed since it was made, a full one is made instead.
- **Schedules** are separate for each kind: days of the week and a time. A run missed while the server was off
  is made when it starts. When the newest full backups exceed the number to keep, the oldest are deleted with
  their differentials.
- Set a **passphrase** (AES-256): backups contain all mail, private keys and stored passwords. Keep a copy of
  the passphrase somewhere else; without it a backup cannot be read, and the configuration file that holds it
  is inside the backup.
- Put backups on **another disk or machine**. The service account needs write access to the folder. On
  Windows grant it to `NT SERVICE\RJLPMailServer`.
  On Linux also run `systemctl edit rjlp-mail-server` and add:

  ```
  [Service]
  ReadWritePaths=/mnt/backup
  ```

Besides the backup folder, each new backup can be copied to other places. One that cannot be reached is
reported and does not stop the others.

- **Second folder:** another disk or a network share. For a Windows share that needs signing in, enter its
  `\\server\share` path with a user name and password (`NAS\backup`). Without them the service account is used,
  which needs rights for the computer account. On Linux, mount the share and give the folder.
- **FTP server:** FTPS with TLS, asked for after connecting (port 21) or from the start (port 990). Plain FTP
  can be chosen but sends the password unencrypted. Needs a passphrase. The upload is read back and compared,
  and as many full backups are kept there as on the server. For a certificate of your own making, as on many
  NAS boxes, enter the SHA-256 fingerprint that saving reports.
- **SFTP server:** choose *SFTP (over SSH)*, normally port 22, with a user name and password (key files are not
  supported). The server's SHA-256 host key fingerprint is required, so that it cannot be impersonated; the first
  attempt reports it. Needs a passphrase.
- **Cloud storage:** anything that speaks S3. Needs a passphrase.

These passwords are kept in `rjlp-mail-server.json`, like the other stored passwords, and are never sent back to the
browser.

### Restoring single messages

**Backups → Find and restore mail** looks inside backups without restoring the server. The backups are shown
along a timeline; press one to search it alone, or choose a span. Search by mailbox, words, sender, recipient,
folder and date (`*` and `?` are wildcards), or list only what the mailbox no longer has. Each message is shown
once, however many backups hold it. It can be read, downloaded as `.eml`, or restored to its own folder or to
*Restored from backup*. With one backup chosen, *Restore the whole mailbox* puts back all mail, contacts,
calendar entries, tasks and notes that the mailbox is missing; what is there is left alone. The mailbox must
exist, so create a deleted one first.

While a backup is being searched its database is unpacked, unencrypted, into `backup-view` in the data
directory. It is removed after half an hour without use and when the server stops or starts. Searches and
restores are written to the log, and only full administrators can do them.

**Restore from the web page:** choose *Restore* beside a backup, tick the parts, and enter your password. The
server restarts. To restore a file from elsewhere, copy it (and its full backup) into the backup folder.

**Restore on the command line** (also for a new machine): stop the server, then run
`rjlp-mail-server backup restore <file>`. On Linux run it as the service user
(`sudo -u rjlp-mail rjlp-mail-server backup restore <file>`), or the server cannot open the restored files.

Restoring replaces what is there; replaced files are kept with `.before-restore` added. Phones synchronize
again from the start. Certificates are put in the data directory and the configuration is pointed at them;
the data directory of this machine is kept. Restoring mailboxes also restores the administrator passwords and
two-factor secrets of that time.

### Checking copies

Every backup is read back after it is written. Uploads to **S3-compatible storage** (Amazon S3, Backblaze B2,
Cloudflare R2, Wasabi, MinIO) are downloaded again and compared, which counts towards the provider's traffic. The
second folder and FTP or SFTP servers keep the same number of full backups; old files in cloud storage are not
deleted, so set an expiry rule there. A failed copy is shown on the page and can raise an
[alert](#protection-and-alerts); the local backup is kept.

### Emergency recovery program

`src/RJLP.MailRecovery` builds **RJLP-Mail Emergency Recovery**, which reads a database or backup without a running
server, using the server project's own storage and backup code. It serves its pages on the loopback address only, with
a key made for each run, and sends recovered data to a server through the [administration API](docs/api.md). How to use
it: [docs/emergency-recovery.md](docs/emergency-recovery.md).

## Exporting a mailbox

*Mailboxes → (the mailbox) → Profile → Export mailbox* (or `user export`) downloads a zip with an `.eml` file per message in folders, `.vcf`
contacts, `.ics` events and tasks, and notes as text, which Outlook, Thunderbird, Apple Mail and others can open or import. Simple
repeats are kept; custom repeat patterns and changes to single occurrences are not.

**There is no `.ost` export.** An OST is Outlook's private cache of one account on one computer; Outlook
cannot open or import one made elsewhere. Outlook's transfer format is PST, which this server reads
(see [Importing mail](#importing-mail)) but does not write.

## Importing mail

*Mailboxes → (the mailbox) → Profile → Import mail*, or *Settings* in webmail for your own mailbox. Choose:

| File | What happens |
|---|---|
| `.eml` (one or several) | Added to the Inbox, or to the folder you choose |
| `.zip` of `.eml` files, such as an export from this server | The folders inside the archive are kept |
| Outlook `.pst` | The folders, attachments, read state and flags are kept |

Inbox, Sent Items, Deleted Items and Drafts go to the mailbox's own folders of those names. Messages that are
already there are not added twice, so an import that was interrupted can simply be run again. The import stops if the
mailbox reaches its storage limit. A single message may be up to 150 MB and an upload up to 8 GB; the file is stored
in the data directory while it is read, so that disk needs room for it. Keep the page open until it finishes, and
note that a reverse proxy in front of the server may have its own, much lower, upload limit.

From a `.pst` file **only email is imported**, not contacts, appointments, tasks or notes, and formatted text that
exists only as Outlook rich text (RTF) is not converted. A password on the file does not encrypt it and is not asked
for. **`.ost` files are not supported**: export to `.pst` from Outlook (*File → Open & Export → Import/Export*).

## Logs

The *Logs* page separates **mailbox actions** (sign-ins, delivery, imports, changes to a mailbox) from **system**
events (listeners, certificates, backups, errors). Filter by level or search for an address, and download what is
shown. *What to record* sets the level, taking effect at once and remembered across restarts:

| Level | Records |
|---|---|
| Error | Things that failed, such as a backup |
| Warning | Also failed sign-ins, lockouts and delivery problems |
| Information (default) | Also delivery, imports and administrators' changes |
| Debug | Also every web request (including ones for addresses that do not exist), IMAP and SMTP connections with each command and reply, TLS details and failed handshakes, successful sign-ins and what people do in their own webmail |

Passwords and message contents are never logged. The page shows the latest 3000 lines of each kind since the server
started. Everything recorded is also written to one file a day, `server-YYYY-MM-DD.log` in the `logs` folder of the data
directory (times are UTC); download them from the same page. Files are kept 14 days (*Days to keep*, 0 writes none) and a
day's file stops at 100 MB. The files hold addresses, so treat them as private. They are not part of backups.

### Health

`https://<server>/healthz` answers 200 when the server is set up, its database can be read and there is more
than 100 MB free, and an error otherwise. It needs no sign-in and says nothing else, for uptime monitors.

*Health* in administration shows pass or fail for the server's and autodiscover DNS records, the MX, SPF, DKIM and
DMARC records, the certificate (names, expiry, trust), each port, disk space, the last backup, ClamAV and Spam Scanner. It runs on the server itself, so it cannot see a firewall or router
in front of it, and DNS may answer differently inside your network. The page also lists the version and where the
program, settings, data, backups and upgrade copies are, with the free space on each disk.

## Upgrades

### From the administration page

*Server → Updates* takes a release from GitHub (checked against its `SHA256SUMS`) or an uploaded package. The
server only stages the file; a separate helper with the needed rights runs the package's install script: a
scheduled task running as SYSTEM on Windows (`upgrade-helper-windows.ps1`), a systemd path unit running as root
on Linux (`upgrade-helper-linux.sh`). The install script adds it. Older versions are refused. Docker
installations are upgraded by rebuilding the image.

**This means a full administrator can run code on the server as SYSTEM or root**, because an uploaded package is
a program. Each install needs the administrator's password and is logged. Packages uploaded from a file are not
signature-checked. To leave the feature out, install with `-NoWebUpgrade` or `--no-web-upgrade`; the choice is
remembered, and `-WebUpgrade` / `--web-upgrade` turns it back on.

### With the install script

Get the new release or code and run the install script again. When there is a version installed, the script first
keeps a copy of the program (`RJLP-Mail-Server.previous`, or `app.previous` on Linux) and of the database,
settings and keys (`before-upgrade` in the data directory), or both in the
[backup folder you chose](#choosing-the-folders). If the service was running it is started again and
checked; if the new version does not answer, the previous program is put back. Data is not rolled back
automatically, so that no mail is lost; to do that, stop the service and copy the files from `before-upgrade`.
This does not replace [backups](#backup-and-restore). The database is updated on start.

## Date and time

The server compares its clock with a time server (`Time.Server`, `pool.ntp.org` unless changed) when it starts and
every hour, by SNTP over UDP port 123. More than 30 seconds out is shown on the Home page, *Health* and *Server →
Date and time*, and sent by [alert](#protection-and-alerts). The server never sets the clock itself: that is the
operating system's job. Set `Time.Server` to nothing to switch the comparison off, or to your own time server
(`name` or `name:port`).

### Time zones of mailboxes

A mailbox uses its own zone, else the default set under *Server → Date and time*. It decides the hours a booking page
offers, the times in reminders sent while webmail is closed, and the times written into invitations, notices and
alerts from the server (alerts use the default). With neither set, a booking page keeps the zone it was made in and
mail says UTC. The webmail and administration pages themselves still show times as the device in use has them.

## Security

- Passwords are stored as PBKDF2-SHA512 hashes. Sign-ins are rate-limited per source address, so people
  behind one shared address are locked out together.
- Credentials are only accepted over TLS unless you explicitly allow otherwise.
- The server never relays mail for unauthenticated senders.
- The web interface listens on loopback, uses separate accounts, `HttpOnly` `SameSite=Strict` cookies, a
  required custom header against cross-site requests, and a strict content security policy. Administrative
  changes are logged.
- **Administrators can read and change every mailbox**, send as its owner, and download all mail in an
  export or backup. Turn on [two-factor sign-in](#two-factor-sign-in) for each of them.
- The databases are encrypted (see [Sites and encryption](#sites-and-encryption)); certificates, logs and the
  configuration are not. Use disk encryption as well, and protect the data and configuration folders.
- A signed-in program may only put its own addresses, or ones shared with it for sending, in From and Sender.
- A successful sign-in forgives earlier failures with that same name only, and IPv6 addresses are counted by /64.
- The ActiveSync, CalDAV, CardDAV, Outlook and address book endpoints refuse requests carrying a web origin.
- A role without *Mail and data* is not shown mail, but some permissions can still lead to it (see Administrator roles). Give them only to trusted people.
- [Single sign-on](#single-sign-on) leaves the second factor to the provider. [API tokens](#api-tokens) that may make
  changes can set mailbox passwords.

## Troubleshooting

| Symptom | Check |
|---|---|
| Outlook will not set up | Open the mailbox, *Devices → Outlook trace*, start recording, try again, download the file. Passwords and cookies are left out; it can contain mail |
| Cannot find the setup code | It is in the data directory (see [Quick start](#quick-start-on-your-own-computer)); it exists only until the first administrator is created |
| Server will not start | Another program uses a port (often IIS on 443 or 80) |
| Phone says it cannot verify the server | Untrusted or wrong-name certificate |
| Let's Encrypt fails | DNS for *every* name, port 80 reachable from outside, try staging; see the message on the Certificate page |
| Outgoing mail stays queued | *Mail queue* shows the error; port 25 is probably blocked, so use a smart host |
| Incoming mail does not arrive | MX record, port 25 open, *Logs* page |
| Phone does not get new mail promptly | Folder is set to push on the phone; no proxy cutting long requests (up to 1 hour) |
| `429 Too Many Requests` | Lockout after failed sign-ins; wait, or restart the server |
| Shared folder missing | It is refreshed at the next folder sync; some apps need the account re-added |

## Development

To build the release packages on your own computer (Windows), into `Releases\<version>`:

```
powershell -ExecutionPolicy Bypass -File deploy\package.ps1
```

To run the tests:

```
dotnet test tests/RJLP.MailServer.Tests -c Release
```

It makes the Windows `.zip`, the Linux x64 and ARM64 `.tar.gz`, a Docker `.zip` (the source
and `Dockerfile`, with instructions) and `SHA256SUMS`.

| Path | Contents |
|---|---|
| `src/RJLP.MailServer/Wbxml` | WBXML codec. `CodePages.g.cs` is generated from the [MS-ASWBXML] tables |
| `src/RJLP.MailServer/Eas` | ActiveSync commands |
| `src/RJLP.MailServer/Smtp`, `Mail` | SMTP receiver, delivery, distribution lists, outbound queue |
| `src/RJLP.MailServer/Storage` | SQLite store, sharing and access checks. Uses the operating system's SQLite |
| `src/RJLP.MailServer/Imap`, `Pop3`, `Dav`, `Calendaring` | IMAP, POP3, CalDAV/CardDAV, meetings and repeats |
| `src/RJLP.MailServer/Replication` | The standby server |
| `src/RJLP.MailServer/Mapi` | MAPI over HTTP for Outlook |
| `src/RJLP.MailServer/Acme` | ACME client and renewal |
| `src/RJLP.MailServer/Backup` | Full and differential backups, encryption, restore, mailbox export |
| `src/RJLP.MailServer/Admin` | Web interface: API and static pages (no build step) |
| `src/RJLP.MailRecovery` | The emergency recovery program |

Design notes:

- **Every folder access goes through `MailStore.VisibleFolders` / `FindFolder`.** That is what keeps one
  user out of another's data; use it in any new command.
- Sync state is a per-device snapshot (item id to change stamp) per sync key. The previous key is kept so a
  lost response can be retried.
- Contacts and events are stored as the WBXML a phone sends, so unknown fields survive.
- The build warns (CS1591) if a public member lacks a documentation comment; keep it at zero warnings.

## License and legal

Copyright (C) 2026 Ryan L.

This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
License as published by the Free Software Foundation, either version 2 of the License, or (at your option) any later
version. It is distributed in the hope that it will be useful, but without any warranty, without even the implied
warranty of merchantability or fitness for a particular purpose. See `LICENSE.txt` for the details.

SPDX identifier: `GPL-2.0-or-later`.

The libraries shipped with it (.NET, MailKit, MimeKit, BouncyCastle, QRCoder, SSH.NET) are under MIT-style licences,
reproduced in `THIRD-PARTY-NOTICES.txt`. The
MaxMind database reader (MaxMind.Db) is under the Apache License 2.0, which goes with version 3 of the GPL but not
version 2, so packages that include it are distributed under "or any later version". That file is written by hand from the packages' own notices: update it when a
library is added or changed.

Exchange ActiveSync is a Microsoft technology. This project is independent and not endorsed by Microsoft.
Microsoft publishes the protocol specifications but holds patents on the protocol and runs a licensing
program; check whether you need a license, particularly for commercial use.
