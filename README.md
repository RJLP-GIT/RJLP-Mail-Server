# RJLP-Mail Server: user guide

Your own mail, calendar and contacts server. Phones connect with **Exchange ActiveSync**, Outlook and other
programs connect too, and everything is also available in a web browser. It runs on Windows and Linux.

**Version 2.1.0.** This guide is for the people who use the server and those who look after it. Installation,
configuration and everything technical is in the [technical reference](TECHNICAL.md).

## Contents

**Using your mail**

- [Signing in for the first time](#signing-in-for-the-first-time)
- [Phones](#phones), [Outlook](#outlook) and [other programs](#other-programs)
- [Webmail](#webmail): [reading](#reading-and-organising), [writing](#writing), [calendar and contacts](#calendar-contacts-tasks-and-notes), [shared mailboxes](#shared-mailboxes-and-folders), [settings](#your-settings)
- [When something is wrong](#when-something-is-wrong)

**Looking after the server**

- [Getting started](#getting-started)
- [People and mailboxes](#people-and-mailboxes)
- [Mail flow](#mail-flow)
- [Backups and recovery](#backups-and-recovery)
- [Keeping it healthy](#keeping-it-healthy)

---

# Using your mail

Your administrator gives you three things: your **email address**, a **password** and the **server name** (for
example `mail.example.com`).

## Signing in for the first time

1. Open `https://mail.example.com/mail` in a browser.
2. Enter your email address and password.
3. Set up **two-factor sign-in**, which webmail asks for: scan the QR code with Authy, Google
   Authenticator, Microsoft Authenticator or a similar app, then type the code it shows.
4. Save the ten **recovery codes** somewhere safe. Each one replaces a code once, if you lose your phone.

You can press **Skip for now**, but only a few times (five unless your administrator has changed it); after that
your administrator has to reset your account before you can sign in. Set it up soon. If you lose both your phone and your recovery codes, ask your administrator for the same reset.

**Passkeys** let you skip the password and code. Under *Settings*, add a passkey (Windows Hello, your phone or a
security key), then choose *Sign in with a passkey* next time.

If your administrator has set up **single sign-on**, the sign-in page also has a button for it, and you sign in the
way you do for your work or Google account.

## Phones

**Android:** add an account of type *Exchange*, then enter your email address and password. If asked, the server
is your server name and the user name is your full email address. Mail, calendar, contacts and, where the phone
supports them, tasks and notes stay in step both ways.

**iPhone and iPad:** open `https://mail.example.com/setup` in Safari, download the profile, install it under
*Settings → Profile Downloaded* and enter your password.

Your administrator can also print or send you a **setup sheet** with your settings and a QR code.

## Outlook

This is for classic Outlook for Windows. The newer "new Outlook" cannot add an Exchange or ActiveSync account on
your own server.

- **As an Exchange account** (mail, calendar and contacts), if your administrator has switched it on: add the
  account and choose **Exchange 2013 or earlier**. You need to make that selection; other Exchange choices do not connect.
  If your administrator offers an offline address book, Outlook downloads the address list by itself.
  Outlook's own *Delegate Access* window does not work here; ask your administrator to set up a delegate.
- **As an IMAP account** (mail only): incoming server port 993 with SSL/TLS, outgoing port 587 with STARTTLS,
  and your full email address as the user name.

## Other programs

| For | Use | Settings |
|---|---|---|
| Mail (Thunderbird, Apple Mail and others) | IMAP | Port 993 SSL/TLS to receive, port 587 STARTTLS to send |
| Mail in programs or equipment that only collect it | POP3, if your administrator switched it on | Port 995 SSL/TLS (Inbox only) |
| Calendar and tasks | CalDAV | Server name; if asked for an address, `https://mail.example.com/dav/` |
| Contacts | CardDAV | The same |

The user name is always your full email address. These programs sign in with a password only, so it is best to
give each one its own **app password**: *Settings → App passwords*. You can remove one without changing your
main password, which is useful when a device is lost.

Do not connect the same calendar or contacts to one device twice (for example ActiveSync and CalDAV), or
everything appears double.

## Webmail

Mail, Calendar, People, Tasks and Notes are down the left and commands run along the top. In mail you then see
your folders, the list of messages and the reading pane. When the window is too narrow for every command, the rest are
under **More**.

- **Search** at the top looks through mail, calendar, contacts, tasks and notes, including what is shared with you.
- **Right-click** almost anything to see what you can do with it.
- The button at the top switches between **light and dark**.
- **Make it look how you like:** *Settings → Appearance* starts in the style of Outlook for Windows (your company may have
  set another) and also offers a standard one and ones in the manner of Roundcube and Firefox, each light or dark, and lets you pick your own colour for buttons, the top bar
  and the side bar. The choice stays in that browser. Administrators find the same under *My account*.
- **Install app** at the top (or *Add to Home screen* on a phone) gives webmail its own window and keeps you
  signed in. Only do this on your own device.
- In a browser you are signed out after 30 minutes without use.

### Reading and organising

- **Sort and filter** by date, sender, subject or size, or show only unread, flagged or with attachments.
- **Formatted mail:** messages open as plain text. *Show formatted version* shows colours and layout. Pictures on
  the internet are never loaded, which also stops senders tracking you.
- **Folders:** make, rename, move and delete them from the header or by right-clicking. Use the star to keep
  favourites.
- **Several at once:** tick messages, or use Ctrl-click and Shift-click, then delete, move or flag them, or drag
  them to a folder.
- **Search** also looks inside attached Word, Excel, PowerPoint, text and most PDF files. Scanned pages and
  password-protected files cannot be searched.
- **Send from another of your addresses:** if you have aliases, choose one under *From*. A reply to mail sent to
  an alias uses it.
- **Contact groups:** *People → Contact groups* makes a list such as *Family*. Type its name in *To* to add
  everyone in it. Groups are used in webmail only.
- **Snooze** hides a message until a time you choose. It waits in the *Snoozed* folder and comes back unread.
- **Follow up** reminds you about a message. For one you sent, you are reminded only if nobody has replied.
- **Junk / Not junk, Block sender, Add contact** are above each message.
- **Colour categories:** right-click a message and choose a colour, then filter the list by it. Mail colours are
  seen in webmail only; appointment categories also reach your phone.
- **Junk summary:** if your administrator has turned it on, a daily email lists what went to Junk Email, with a
  link to release each message.
- **Save, print** or **Download all** attachments. Pictures and PDFs can be viewed without downloading.
- The reading pane can be on the right, at the bottom or off, and *Conversations* groups messages with the same
  subject.

| Key | Does |
|---|---|
| N | New message |
| R / A / F | Reply / reply all / forward |
| U / S | Read or unread / flag |
| Delete | Delete |
| Arrow keys | Move through the list |
| / | Search this folder |
| Ctrl+Enter | Send |
| Esc | Close |

### Writing

- Start typing in *To*, *Cc* or *Bcc* and your contacts and colleagues are suggested.
- Format with fonts, colours, lists, links, pictures and tables, or write in plain text.
- **Attach** files by choosing them or dropping them on the message. A large file (over 15 MB) is sent as a
  download link that works for 14 days. Anyone who has the link can download it; remove links under *Settings*.
- **Undo send:** you have 30 seconds to take a message back (change this under *Settings → Sending*).
- **Send later:** pick a date and time. It waits in your **Outbox**, and goes even if the browser is closed.
- **Drafts** are saved as you write and appear on your phone too.
- **Keep in corner** or **Open in new window** lets you write while reading other mail.
- **Signatures and templates** are under *Settings*. Your company may give you a signature already.
- Tick *Ask for a read receipt* to request one, or *Ask for a delivery receipt* to be told when it arrives.

### Calendar, contacts, tasks and notes

- **Calendar:** day, week and month views. Double-click an empty time to add an appointment.
- **Meetings:** add people under *Meeting*, and use *Check when they are free* for colleagues. Invitations and
  changes are sent when you save. Accept or decline invitations from the message.
- **Reminders** appear while webmail is open.
- **Import** contacts (`.vcf`, `.csv`) or appointments and tasks (`.ics`) with the button above the folder.
- **More calendars and contact folders:** create, rename and delete them from the header or by right-clicking.
- **Calendars from elsewhere:** *Calendar links* adds a holiday or sports calendar by its web address. It reaches
  your phone like your own calendars, is read again every few hours, and any changes you make to it are lost.
- **Share a calendar by link:** *Calendar links → Make a link* gives a read-only address. Anyone who has it can
  read the calendar, so choose *Show only when I am busy* if that is all they need. *Stop sharing* ends it.
- **Booking notices:** each new booking arrives in your Inbox with **Send calendar invite**, which emails the person
  the invitation again and puts the appointment back on your calendar if it is gone. The page shows your logo and
  company name when an administrator has set them.
- **Booking page:** *Booking page* lets people outside pick a free time. Choose your days, hours and length, tick
  *The page is open* and give them the address. They are sent an invitation and you are sent an email.

### Shared mailboxes and folders

Mailboxes shared with you, such as `support@`, are listed under your own folders by their address. Open one to
see its mail, calendar, contacts, tasks or notes. Folders marked *read only* cannot be changed. If you have been allowed to,
you can send mail as that address by choosing it as the sender. If you were allowed to send *on behalf of*
someone, the reader also sees your name. If you were made their delegate for invitations, you get a note with
the invitation attached; change the meeting in their calendar.

Attachments called `winmail.dat`, which some people's Outlook sends, are unpacked into ordinary files.

On a phone, shared folders appear beside your own, for example *Inbox (Support)*. Choose which ones to sync.

### Your settings

**Settings** has four tabs: *General*, *Mail*, *Sign-in and devices*, and *Files and import*. There you can:

| Task | Notes |
|---|---|
| Set an **out-of-office** reply | Each sender gets at most one reply a day |
| Make **rules** | Move, copy, flag, delete or forward new mail automatically. Some mail programs can edit them too (ask for the settings) |
| Edit **signatures and templates** | |
| Manage **blocked and trusted senders** | |
| **Recover deleted items** | Kept for 14 days by default |
| **Import mail** | `.eml`, `.zip` or Outlook `.pst` files (export `.ost` to `.pst` in Outlook first) |
| Change your **password**, add **app passwords** or **passkeys** | |
| Check **recent sign-ins** | Tell your administrator about any you do not recognise |
| Turn on **desktop notifications** | For new mail and reminders, even when webmail is closed |
| See **storage** used | You are warned when you are nearly full |

You also get an email when your account is signed in to from somewhere new, and when an administrator resets your
password or two-factor sign-in.

**A new phone that will not connect:** your administrator may require new phones to be allowed first. You get an
email when one tries. Under *Settings → Devices*, choose **Allow**, or change your password if it is not yours.

**Forgotten password:** if your administrator offers it, give a *Recovery address* under *Settings* now. Later,
*Forgot your password?* on the sign-in page sends a link there. You still need your authenticator code.

## When something is wrong

| Problem | Try |
|---|---|
| Sign-in is refused | Check the address and password. After several wrong tries, wait 15 minutes |
| The code is not accepted | Set your phone's clock to automatic; each code works once |
| Phone says it cannot verify the server | Tell your administrator: this is about the server's certificate |
| New mail is slow on the phone | Set the folder to *push* in the phone's mail settings |
| A shared folder is missing | Wait for the next folder sync, or remove and add the account |
| Something was deleted by mistake | Look in *Deleted Items*, then *Settings → Recover deleted items*, then ask your administrator to restore it from a backup |

---

# Looking after the server

## Getting started

Install from a release package as described in
[Installing as a service](TECHNICAL.md#installing-as-a-service), then follow
[Going live](TECHNICAL.md#going-live) for DNS, certificate and ports.

The administration page is at `https://localhost:8443` on the server itself. On the first visit enter the setup
code from the file `admin-setup-token.txt` in the data folder
(`C:\ProgramData\RJLP-Mail-Server` on Windows) and choose a name and password. Turn on two-factor sign-in under
*My account*. Keep port 8443 off the internet unless you have to reach it from outside; see below.

**Upgrading:** make a backup, then either run the install script from the new release, or use
*Server → Updates*:

1. **From GitHub:** *Check now*, then download the new release.
2. **From a file:** upload the release `.zip` (Windows) or `.tar.gz` (Linux) for your computer.
3. Press install and enter your password. The server stops, upgrades and starts again. If the new version does
   not answer, the previous one is put back.

The first upgrade to 1.4 has to be done with the install script, which adds the helper that does later ones.
Only install packages you trust: what is in them runs with full control of the computer. To do without the
feature, install with `-NoWebUpgrade` (Windows) or `--no-web-upgrade` (Linux).

Changes to people, sharing, groups and certificates apply at once. Changes on the *Settings* page need a restart.

## Sites

A **site** is a further mail domain that is kept completely apart: its own database, certificate, settings, branding,
backups, logs and administrators. Your existing mail is the first site, and its full administrators are the **super
administrators**.

**Add a site** under *Access → Sites*. You give it a name, the mail domain, the server name (such as
`mail.example.com`) and its first administrator. Point that name, and `autodiscover` for the domain, at the server,
and set the domain's MX record to it. Then open the site to get its certificate and DNS records, under *Settings*
and *Mail flow* as usual. All sites use the same ports, so nothing changes on the firewall.

**Who can do what**
- A site administrator signs in at the site's own server name and sees only that site. Roles work as usual, per site.
- The super administrator picks a site from the list at the top of the administration pages.
- **Manage only**, chosen when a site is made or later, leaves the super administrator with certificates, DNS,
  running backups and removing the site, and no way into its mail. It cannot be turned back on. It is a rule of the
  software: whoever administers the computer itself can still reach the data, and passwords you set earlier keep
  working until the site changes them.

People sign in to webmail at their site's server name. Removing a site stops its mail at once; its data is set aside
in `removed-sites` in the data folder, not erased.

## People and mailboxes

- **Add a mailbox:** *Mailboxes → New mailbox*, or *Import* for many from a CSV file.
- **Manage one:** open it to change its profile and storage limit, sign-in methods, aliases, groups, devices,
  sharing, mail, calendar and contacts.
- **Shared mailbox** (nobody signs in to it): *Mailboxes → New shared mailbox*, choose the members and whether
  they may change things and send as it.
- **Sharing a person's mailbox:** its *Sharing* page, with *Read only* or *Read and change*, separately for mail,
  calendar, contacts, task lists and notes.
- **Delegates (an assistant):** on the manager's *Sharing* page give the assistant *Read and change* on
  Calendar, then tick *May send on behalf* and, if wanted, *Is told of meeting invitations*.
- **Groups and distribution lists:** the *Groups* page. A group with a list address receives mail; choose who may
  send to it.
- **Rooms and equipment:** set *This mailbox is* on the Profile tab. It accepts meetings when free.
- **Phone setup:** *Setup sheet* on the Profile tab.
- **Lost phone:** *Devices → Wipe*.
- **New phones:** with *Settings → Security → New phones wait* on, a phone that has not connected before is held
  until the owner or you choose *Allow*. It applies to ActiveSync, not Outlook, IMAP or CalDAV.
- **Extra addresses:** `name+anything@` reaches `name@`. *Settings → General* can also send mail for unknown
  addresses to a catch-all mailbox.
- **Forgotten password or lost authenticator:** set a new password, or *Sign-in and access → Reset webmail
  two-factor*. Addresses locked out by failed sign-ins are under *Blocked and lockouts*.
- **Staying logged in:** both sign-in pages offer 30 minutes to 30 days.
- **Countries:** *Settings → Country filtering* allows (whitelist only) or blocks sign-ins and junks mail by country, with MaxMind's free GeoLite2 database.
- **Administration from outside:** change the listen address under *Network and ports*; on Windows the firewall
  port is opened for you, and a warning asks you to acknowledge it.
- **Leaver:** untick *Allowed to sign in*; mail still arrives. Export the mailbox before deleting it.
- **Helpdesk and other staff:** on *Access → Administrators* give them a role instead of full rights.
  *Helpdesk* can reset sign-ins and edit contact details. On *Access → Roles* make your own by ticking what it
  may do, such as only groups, only mail flow, or only backups. Someone who can reset a sign-in can use it, so
  give that only to people you trust with the mail.
- **Single sign-on:** let people use their Microsoft, Google or other account on the web pages; see
  [Single sign-on](TECHNICAL.md#single-sign-on).
- **Scripts:** *Access → API tokens* gives a script limited access; see [API tokens](TECHNICAL.md#api-tokens).
- **The look everyone starts with:** *Settings → Customization → Default appearance*.
- **Company branding and signatures:** *Settings → Customization*.
- **Moving mail from your old server:** create the mailboxes, then *People → Move mail in*. Enter the old server
  and one line for each mailbox. Mail and folders are copied over IMAP; running it again picks up only new mail.

Full administrators can read every mailbox and send as its owner. Reading other people's mail may need their
consent or a legal basis where you are.

## Mail flow

| Task | Where |
|---|---|
| Records to publish in DNS, with ✓ or ✗ beside each | *Mail flow → DNS* |
| Find out what happened to a message | *Message trace*: search by sender, recipient, subject, date and more |
| See mail that has not gone yet | *Mail queue* |
| Block or always allow a sender or address | *Blocked and lockouts* |
| See who sends mail as your domain | *Mail reports* (choose a mailbox for the reports first) |
| Add virus and spam scanning | *Settings → Modules* |
| Cut spam at the door | *Settings → Mail delivery*: DNS blocklists and greylisting |
| Send everyone a daily list of their junk | *Settings → Mail delivery* |
| Add a disclaimer to outgoing mail | *Settings → Mail delivery* |
| Keep a copy of all mail (journaling) | *Settings → Mail delivery → Journal mailbox* |
| Put the server behind a load balancer | *Settings → Security → Load balancer* |
| Let simple programs collect mail by POP3 | *Settings → Network and ports* (off until you give a port) |
| Send through your provider | *Settings → Mail delivery* (smart host), needed if port 25 is blocked |

## Backups and recovery

Set this up before anyone relies on the server, on the *Server → Backups* page:

1. Choose what to include (keep all three), a **passphrase** and a schedule of full and differential backups.
2. Put backups on another disk or machine: a second folder or network share, FTP or SFTP, or cloud storage.
3. Write the passphrase down somewhere else. Without it a backup cannot be read.

With a passphrase a backup holds everything a restore needs, on this server or a new one. Without one, stored backups
restore only on this server, and *Download* asks you for a password and puts everything needed into the file.

**Restore one message or mailbox:** *Backups → Find and restore mail*. Pick a time on the timeline, search, then
read, download or restore what you find. Nothing else is disturbed.

**Restore the whole server:** *Restore* beside a backup. This replaces what is there.
See [Backup and restore](TECHNICAL.md#backup-and-restore).

**If the server cannot be used at all:** download **RJLP-Mail Emergency Recovery** from the releases page. It opens a
backup or the database on any computer, lets you look through the mailboxes, and saves them as a zip or puts them back
on a server. See [Emergency recovery](docs/emergency-recovery.md).

**Retention and legal hold:** under *Settings → Mail delivery*, or on a mailbox's Profile tab. A retention period
**deletes mail** older than the number of days you set, so it is off until you choose one. A legal hold stops
anything in a mailbox being removed for good.

## Keeping it healthy

- **Health** shows pass or fail for DNS, certificate, ports, disk space, the clock, the last backup and the scanners.
- **Time zones:** set the default for everyone on *Server → Date and time*, and one mailbox's on its Profile page.
  People set their own under *Settings → General* in webmail. Booking pages, reminders and emails from the server
  use it.
- **Date and time:** *Server → Date and time* shows the server's time and zone and whether the clock is right. A
  clock more than 30 seconds out breaks authenticator codes; you are warned on the Home page and by alert.
- **Updates:** the Home page tells you when a newer release is out.
- **Vulnerabilities:** *Server → Vulnerabilities* checks daily for published security faults in everything the
  server uses, including the official CVE list from cve.org (a one-time download of about 700 MB), updates the virus and spam scanners when their makers fix one, and can update a library, SQLite or the .NET runtime once a fixed package exists.
- **Uptime monitoring:** point your monitor at `https://your-server/healthz`. For graphs, set a monitoring
  token and read `/metrics`.
- **Alerts:** enter an address to be emailed about an expiring certificate, a full disk, stuck mail or a failed
  backup.
- **Certificate:** use automatic Let's Encrypt where you can; phones refuse self-signed certificates.
- **Logs:** filter, search and download. Set *What to record* to Debug while chasing a problem, then set it back.
  They can also be sent to a log server (syslog).
- **A standby server:** *Server → High availability* keeps a second computer up to date and ready to take over.
  No message is accepted until both have it. See [High availability](docs/high-availability.md).
- **Outlook problems:** open the mailbox, *Devices → Outlook trace*, record, try again and download the file.

More in [Troubleshooting](TECHNICAL.md#troubleshooting).

---

Copyright (C) 2026 Ryan L. Free software under the GNU General Public License, version 2 or (at your option) any
later version, without any warranty; see `LICENSE.txt`. Libraries in the packages are listed in
`THIRD-PARTY-NOTICES.txt`. Exchange ActiveSync is a Microsoft technology; this project is
independent and not endorsed by Microsoft. See [License and legal](TECHNICAL.md#license-and-legal).
