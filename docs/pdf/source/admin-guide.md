# Installing and going live

This guide is for the person who looks after the server. It goes in the order you will need it: install, put it on
the internet, add people, then keep it running. Details of the inner workings are in the *Server technical
document*. The pictures show a demonstration server with invented people.

## What you need

| | |
|---|---|
| Computer | Windows 10 / Server 2019 or newer, or a current Linux distribution (Docker also works) |
| On Linux | `libsqlite3-0` (Debian, Ubuntu) or `sqlite-libs` (Fedora, RHEL) |
| To go live | A domain whose DNS you control, a public IP address, and ports 25, 80, 443 and 587 |
| Optional | 143 and 993 for IMAP, 110 and 995 for POP3, 8460 on a standby server |

## Install

Download the package for your system from the *Releases* page of the project and unpack it. No .NET installation is
needed. `SHA256SUMS` on the same page lets you check the download.

**Windows** (PowerShell run as administrator, inside the unpacked folder):

```
powershell -ExecutionPolicy Bypass -File deploy\install-windows.ps1
Start-Service RJLPMailServer
```

**Linux:**

```
tar -xzf rjlp-mail-server-*-linux-x64.tar.gz
sudo rjlp-mail-server-*-linux-x64/deploy/install-linux.sh
sudo systemctl enable --now rjlp-mail-server
```

| | Program | Configuration | Mail, keys, logs |
|---|---|---|---|
| Windows | `C:\Program Files\RJLP-Mail-Server` | `C:\ProgramData\RJLP-Mail-Server` | same folder |
| Linux | `/etc/rjlp-mail-server/app` | `/etc/rjlp-mail-server/config` | `/var/lib/rjlp-mail-server` |

To choose other folders, add `-InstallDir`, `-ConfigDir`, `-DataDir` or `-BackupDir` (Windows), or `--install-dir`,
`--config-dir`, `--data-dir` or `--backup-dir` (Linux). To move an existing installation, run the install script
with `-Move` or `--move` and the new folders.

## First sign-in

On the server itself, open `https://localhost:8443` and accept the warning about the self-signed certificate. On the
first visit, enter the setup code from the file `admin-setup-token.txt` in the data folder and choose a name and
password.

![The administration sign-in page](images/admin-login.png){75%}

**Stay logged in for** offers 30 minutes (signed out after 30 minutes without use) up to 30 days from signing in.
Choose a long time only on your own computer. *Settings → Security* limits what may be chosen, separately for
administrators and webmail; on a hosted server, consider a day or less for administrators.

Then open *Access → My account* and turn on **two-factor sign-in** or add a passkey.

![My account](images/admin-account.png)

> Administrators can read every mailbox, so keep these pages on this computer where you can.

## Reaching the administration pages from outside

Set the **Listen address** under *Settings → Network and ports → This administration page* (for example
`0.0.0.0`), save and restart. On Windows the server's firewall rule is given the port within a minute. Then:

1. List the **networks** (*Settings → Security*) or **countries** (*Settings → Country filtering*) that may use the
   pages.
2. Give every administrator two-factor sign-in or a passkey.
3. Press **Dismiss** on the warning once you have read it. *Server → Health* records who did and when.

A router or provider firewall in front of the server still has to be opened by you.

## Finding your way around

The rail on the left holds the groups **Home**, **People**, **Access**, **Mail flow**, **Settings** and **Server**.
The Home page is a control panel with the counts, anything needing attention and a box to find any page or setting.

![The control panel](images/admin-home.png)

> Changes to people, sharing, groups and certificates apply at once. Changes on the *Settings* pages need a restart.

## Step 1: server name and domains

Open *Settings → General*. Set **Server name** (for example `mail.example.com`) and **Mail domains**
(`example.com`), save, and restart the service.

![General settings](images/admin-settings.png)

## Step 2: DNS

*Mail flow → DNS* lists the records to create at your DNS provider and marks each one ✓ or ✗ according to what your
DNS server answers.

![DNS records](images/admin-dns.png)

| Name | Type | Value |
|---|---|---|
| `mail.example.com` | A / AAAA | your server's address |
| `example.com` | MX | `10 mail.example.com.` |
| `autodiscover.example.com` | CNAME | `mail.example.com.` |
| `autoconfig.example.com` | CNAME | `mail.example.com.` (optional) |
| `example.com` | TXT | `v=spf1 mx -all` |
| `mail._domainkey.example.com` | TXT | shown after you generate a DKIM key |
| `_dmarc.example.com` | TXT | `v=DMARC1; p=quarantine` |

Also ask your hosting provider to set **reverse DNS** for your address to the server name.

## Step 3: certificate

Phones refuse self-signed certificates. On *Settings → Certificate*, use **Let's Encrypt (free)** where you can: it
needs every name pointing at the server and port 80 reachable from outside. **Install from files** takes a
certificate you bought, and **Request or self-signed** makes a signing request.

![The certificate page](images/admin-certificate.png)

## Step 4: ports

Allow inbound **25**, **80**, **443** and **587**, and 143/993 if people use IMAP. The ports are set on *Settings →
Network and ports*.

![Network and ports](images/admin-network.png)

If your provider blocks outgoing port 25, enter their relay as the **Smart host** under *Settings → Mail delivery*.

## Step 5: check

*Server → Health* checks DNS, certificate, ports, disk space, the clock, the last backup and the scanners, and says
what to do about each failure. It cannot see a firewall or router in front of the server, so also try sending mail
in from outside.

![Health](images/admin-health.png)

# People and mailboxes

## Adding and managing mailboxes

*People → Mailboxes*. **New mailbox** adds one; **Import** adds many from a CSV file. The buttons along the top act
on the ticked mailboxes: allow or disable sign-in, reset two-factor, set a storage limit.

![Mailboxes](images/admin-users.png)

Open a mailbox to change everything about it. The tabs are Profile, Sign-in and access, Addresses and groups,
Devices, Sharing, Mail, Calendar and contacts, and Rules and recovery.

![A mailbox: Profile](images/admin-mailbox.png)

- **Storage limit** is in MB; 0 means unlimited.
- **This mailbox is** a person, a room or equipment. Rooms accept meetings when they are free.
- **Setup sheet** prints the person's phone settings with a QR code. Passwords are never included.
- **Retention and legal hold:** see *Backups and recovery* below.

## Sign-in and access

Choose the ways this mailbox may sign in (phones, IMAP, POP3, webmail, sending, calendar and contacts), ask for a
new password at the next webmail sign-in, or reset two-factor sign-in.

![A mailbox: Sign-in and access](images/admin-mailbox-signin.png)

**Forgotten password or lost authenticator:** set a new password on the Profile tab, or use *Reset webmail
two-factor* here. Addresses locked out by failed sign-ins are listed under *Mail flow → Blocked and lockouts*.

## Phones and devices

The Devices tab lists connected phones. **Wipe** erases a lost one. With *Settings → Security → New phones wait* on,
a phone that has not connected before is held until the owner or you choose **Allow** (ActiveSync only).
**Outlook trace** records what Outlook sends and receives, for finding problems.

![A mailbox: Devices](images/admin-mailbox-devices.png)

## Sharing and delegates

On the owner's **Sharing** tab, choose a person or group and give *Read only* or *Read and change* separately for
mail, calendar, contacts, task lists and notes.

![A mailbox: Sharing](images/admin-mailbox-sharing.png)

- **Delegate (an assistant):** on the manager's Sharing tab give the assistant *Read and change* on Calendar, then
  tick **May send on behalf** and, if wanted, **Is told of meeting invitations**.
- **Shared mailbox** such as `support@`, which nobody signs in to: *People → Mailboxes → New shared mailbox*, then
  choose the members and whether they may change things and send as it.

## Groups and distribution lists

*People → Groups*. A group can be used for sharing; give it a list address and it also receives mail. Choose who may
send to it.

![Groups](images/admin-groups.png)

## Moving mail from your old server

Create the mailboxes first, then open *People → Move mail in*. Enter the old server and one line for each mailbox.
Mail and folders are copied over IMAP and nothing changes on the old server. Run it again just before and after you
move the MX record to pick up new mail.

![Move mail in](images/admin-migrate.png)

## People who leave

Untick **Allowed to sign in**; mail still arrives. Export the mailbox before deleting it.

# Administrators, sites and scripts

## Administrators and roles

*Access → Administrators* adds staff who can use these pages. Give them a role instead of full rights.

![Administrators](images/admin-admins.png)

*Access → Roles* lets you make your own role by ticking what it may do. **Helpdesk** is built in and can reset
sign-ins and edit contact details.

![Roles](images/admin-roles.png)

> Someone who can reset a sign-in can then use it. Give that only to people you trust with the mail. Reading other
> people's mail may need their consent or a legal basis where you are.

## Sites: more than one mail domain, kept apart

A **site** is a further mail domain with its own database, certificate, settings, branding, backups, logs and
administrators. Your first mail is the first site, marked *(Admin)*; its full administrators are the **super
administrators**. Upgrades, modules, network ports and the sites themselves are managed only there.

![Sites](images/admin-sites.png)

1. Under *Access → Sites*, give a name, the mail domain, the server name and the first administrator.
2. Point that server name, and `autodiscover` for the domain, at this server, and set the domain's MX record to it.
3. Open the site to get its certificate and DNS records.

All sites use the same ports, so nothing changes on the firewall. **Manage only** leaves the super administrator
with certificates, DNS, backups and removal but no way into the site's mail, and cannot be turned back on. Whoever
administers the computer itself can still reach the data. Removing a site stops its mail at once; its data is set
aside in `removed-sites`, not erased.

## API tokens

*Access → API tokens* gives a script limited access. See the API document in the project for the calls.

![API tokens](images/admin-tokens.png)

# Mail flow, security and filtering

## Finding out what happened to a message

*Mail flow → Message trace* covers the last 30 days. Search by sender, recipient, subject, attachment, date and
more; `*` stands for any characters and `?` for one. **History** shows every step for a message, and the results can
be exported to CSV.

![Message trace](images/admin-trace.png)

## The mail queue

Mail waiting to leave is listed here with the reason it has not gone.

![Mail queue](images/admin-queue.png)

## Blocking and allowing

*Blocked and lockouts* lists recent failed sign-ins and your block and allow rules, for a sender, a domain or a
network address.

![Blocked and lockouts](images/admin-blocked.png)

## Reports from other providers

Choose a mailbox on *Mail reports*, publish the DMARC and TLS report records on the DNS page, and providers tell you
about once a day who sends mail as your domain.

![Mail reports](images/admin-reports.png)

## Mail delivery

*Settings → Mail delivery* holds the smart host, DKIM selector, company disclaimer, sender checks (SPF, DKIM,
DMARC), DNS blocklists, greylisting, the daily junk summary, journaling and default retention.

![Mail delivery](images/admin-delivery.png)

## Security

*Settings → Security* controls device provisioning, lockout after failed sign-ins, password reset by recovery
address, which networks may use the web pages, and use behind a load balancer. Limits by country have a page of
their own, below.

**The sign-in pages are protected** without anything to set up: an address is locked out after too many failures and
is limited to 30 tries a minute, and an account guessed at from many addresses accepts web sign-ins only from places
it has been used from before.

### Country filtering

1. Create a free account at maxmind.com and make a licence key.
2. Under *Settings → Country filtering → Country database*, enter the account ID and key, **save**, then
   **Download now**.
3. Fill in the lists you want, as two-letter country codes, then save and restart.

Each kind of sign-in has two lists:

- **Allowed countries are a whitelist only.** Once you name a country, every country not on the list is refused.
- **Blocked countries** refuse only the ones named.

Most people need one or the other. A country on both is refused, and your listed networks and this computer are
always allowed.

Signing in and incoming mail are filtered separately:

| Panel | List | What it does |
|---|---|---|
| Sign-in: administration pages | Allowed (whitelist) or blocked | Who may open them |
| Sign-in: webmail and password reset | Allowed (whitelist) or blocked | Who may open them |
| Sign-in: phones and mail programs | Allowed (whitelist) or blocked | Who may sign in |
| Incoming mail | Countries whose mail goes to Junk Email | Mail is filed as junk, never refused |

The database is updated by itself. Addresses on your own network are still allowed when only countries are listed,
and this computer always is. Check a code list before saving: phones of people travelling abroad stop signing in.

![Country filtering](images/admin-geo.png)

![Security](images/admin-security.png)

## Single sign-on and directory sign-in

*Settings → Sign-in services* sets up sign-in with Microsoft, Google or another OpenID Connect provider, and lets
mailboxes use their Active Directory or LDAP password.

![Sign-in services](images/admin-signin.png)

## Virus and spam scanning

*Settings → Modules* connects ClamAV (viruses) and Spam Scanner (spam), and installs, updates, starts and stops them.
Spam Scanner is under the Business Source License 1.1; check that it suits your use.

![Modules](images/admin-modules.png)

## Branding

*Settings → Customization* sets the site and company name, logo, signature templates and the look everyone starts
with.

![Customization](images/admin-customization.png)

# Backups and recovery

**Set this up before anyone relies on the server**, on *Server → Backups*.

![Backups](images/admin-backups.png)

1. Under **Schedule and settings**, choose what to include (keep all three), set a **passphrase** and a schedule of
   full and differential backups.
2. Put backups on another disk or machine as well: a second folder or network share, FTP or SFTP, or cloud storage.
3. Write the passphrase down somewhere else. Without it a backup cannot be read.

A **full** backup holds everything chosen. A **differential** one is much smaller and needs the last full backup to
restore. With a passphrase a backup holds everything a restore needs, on this server or a new one. Without one,
stored backups restore only on this server, and **Download** asks for a password and puts everything needed into the
file.

## Restoring

- **One message or mailbox:** *Find and restore mail*. Pick a time on the timeline, search, then read, download or
  restore what you find. Nothing else is disturbed.
- **The whole server:** **Restore** beside a backup. This replaces what is there.
- **The server cannot be used at all:** download **RJLP-Mail Emergency Recovery** from the releases page. It opens a
  backup or the database on any computer, lets you look through the mailboxes, and saves them as a zip or puts them
  back on a server.

> Each site has its own database, key and backups. Schedule backups in every site; the first site's backup does not
> contain the others.

## Retention and legal hold

Set under *Settings → Mail delivery*, or on a mailbox's Profile tab. A retention period **deletes mail** older than
the number of days you set, so it is off until you choose one. A legal hold stops anything in a mailbox being
removed for good.

# A standby server (high availability)

A second server keeps a complete copy of the first and can take its place. The main server does all the work; the
standby takes no mail until you tell it to.

**What you can rely on**

- A message is not accepted until both computers have it.
- If the standby cannot be reached, mail is not taken: senders keep it and try again. You can choose **Carry on
  without the standby**; mail accepted from then until it returns exists on one computer only.
- Mailboxes, calendars, contacts, settings, sites, certificates, keys and large-file links are all copied.

**What it does not do:** it does not take over by itself, and it is not a backup (a deleted message is deleted on
both).

## Setting up

You need two computers with the same version, and the main server able to reach one TCP port on the standby (8460
unless you choose another). A local network or the open internet both work: the link is encrypted and both ends
prove who they are, so no VPN is needed. Where you can, limit that port in the standby's firewall to the main
server's address. The Windows installer opens 8460; on Linux open it yourself.

1. Install the server on the second computer and create its administrator.
2. On its *Server → High availability* page choose **Make this server the standby**. Give a takeover password of at
   least 12 characters and keep it safe. Whatever that computer held is put aside, not deleted.
3. Copy the pairing code it shows.
4. On the main server, under *Add a standby server*, enter the standby's address and the code.
5. Wait for **The standby has everything**. The first copy of a large server takes a while; mail is accepted as usual
   during it.

![Adding a standby](images/admin-ha.png)

![The pair is in step](images/admin-ha-insync.png)

## Taking over

1. Make sure the main server really is down, or disconnect it.
2. Open the standby's page, enter the takeover password and press **Take over now**.
3. Send people to the new server: on the same network, move the IP address or change the router's forwarding; in
   another location, change the DNS record of the server name (give it a 300 second time to live beforehand, and
   check SPF and reverse DNS for the new address).

![The standby's page](images/standby-page.png){85%}

A script named `takeover.ps1` or `takeover.sh` in the `replication` folder of the standby's data folder is run during
the takeover, so the address change can be automatic. People sign in to the web pages again, and a little mail may
be sent twice; none is lost.

## The old server

If it comes back and can reach the new one, it is told it has been replaced and takes and sends no mail. Do not just
remove its pairing and carry on, or mail would be split between two servers: make it the standby of the new one
instead. If it failed while running without the standby, keep it off the network until you have checked it.

## Upgrading and removing

Upgrade the standby first, then the main server. To remove a standby, choose **Remove the standby** on the main
server. Run `rjlp-mail-server ha off` on the standby only if the main server is retired.

# Keeping it healthy

## Health, clock and time zones

- **Health** is the first place to look.
- **Date and time** shows whether the clock is right. A clock more than 30 seconds out breaks authenticator codes.
  Set the default time zone for mailboxes here.

![Date and time](images/admin-clock.png)

## Alerts

Enter an address to be emailed about an expiring certificate, a full disk, stuck mail or a failed backup. Use an
address outside this server too.

![Alerts](images/admin-alerts.png)

## Logs

Filter, search and download them. Set **What to record** to Debug while chasing a problem, then set it back. Lines
can also be sent to a log server (syslog).

![Logs](images/admin-logs.png)

For monitoring, point your monitor at `https://your-server/healthz`. For graphs, set a monitoring token and read
`/metrics`.

## Vulnerabilities and patching

*Server → Vulnerabilities* checks every day whether anything the server is built from has a published security
fault: its libraries, the .NET runtime, SQLite, ClamAV and Spam Scanner. Findings also show on the Home page and in
alert emails. **Check now** looks straight away.

![Vulnerabilities](images/admin-cve.png)

Findings are a tree: open a component, then a severity, to see them. **Acknowledge** one, or all of a component's,
once you have read it. It stops the Home page warning and alert emails for that finding, but does not fix it. It stays
under *Acknowledged* with who and when, and **Undo** brings it back. A fault published later warns again.

- **ClamAV and Spam Scanner** are updated by themselves when a fault is known and their maker has a newer release.
  You can choose every new release, or never.
- **Libraries, the runtime and SQLite** can be updated on their own once their maker has released a newer package:
  enter your password and press **Update … now** under the finding. The server restarts. If it does not answer, the
  old files are put back. Where there is no newer package yet, the page says so.
- **The official CVE list (cve.org)** is searched too. The first time, the server downloads the whole list (about
  700 MB, needing 3 GB of free disk space for a while) in the background; the page says when it is read. After that
  it fetches only each day's changes. Untick *Also search the official CVE list* to leave it out.
- A source that cannot be reached shows as *could not be checked*; that is not the same as nothing found.

## Upgrading

Make a backup first. Then either run the install script from the new release, or use *Server → Updates*:

1. **From GitHub:** **Check now**, then download the new release. Or **From a file:** upload the `.zip` (Windows) or
   `.tar.gz` (Linux) for your computer.
2. Press install and enter your password. The server stops, upgrades and starts again. If the new version does not
   answer, the previous one is put back.

![Updates](images/admin-updates.png)

Only install packages you trust: what is in them runs with full control of the computer. To do without upgrading from
the web page, install with `-NoWebUpgrade` or `--no-web-upgrade`.

## Troubleshooting

| Symptom | Check |
|---|---|
| Cannot find the setup code | It is in the data folder, and exists only until the first administrator is created |
| Server will not start | Another program uses a port (often IIS on 443 or 80) |
| A phone says it cannot verify the server | Untrusted or wrong-name certificate |
| Let's Encrypt fails | DNS for every name, port 80 reachable from outside; see the message on the Certificate page |
| Outgoing mail stays queued | *Mail queue* shows the error; port 25 is probably blocked, so use a smart host |
| Incoming mail does not arrive | MX record, port 25 open, the Logs page |
| A phone does not get new mail promptly | Folder set to push; no proxy cutting long requests (up to 1 hour) |
| `429 Too Many Requests` | Lockout after failed sign-ins; wait, or restart the server |
| Outlook will not set up | Open the mailbox, *Devices → Outlook trace*, record, try again, download the file |
| Mail is refused while a standby is set up | The standby cannot be reached; restore it, or choose **Carry on without the standby** |
