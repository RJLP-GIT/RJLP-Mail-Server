# Classic Outlook for Windows

## Setting it up

MAPI over HTTP is in the server, **off by default**. In classic Outlook, set the account up as **Exchange 2013 or
earlier**. In the administration page, under *Settings → Network and ports*, switch on **Offer MAPI over HTTP to
Outlook** (or set `"Mapi": { "Enabled": true }` in `rjlp-mail-server.json`), restart, and add the account in Outlook.
While it is on, any Outlook that asks Autodiscover for settings is offered Exchange instead of IMAP. Accounts
already set up are not changed.

| Stage | State |
|---|---|
| 1. Find and sign in | Built |
| 2. Open the mailbox: folders, lists, properties | Built |
| 3. Reading and keeping in step | Built: reading, notification of changes, and synchronisation for Cached Exchange Mode (download and upload) |
| 4. Change and send | Built: send, drafts, attachments, read marks, move, copy, delete, folders |
| 5. The rest | Built: address book, calendar (with repeats), contacts, tasks, notes, meeting invitations, free/busy and out-of-office |

Also built:

- Invitations that arrive have **Accept**, **Tentative** and **Decline**, and answers are tallied.
- A single occurrence of a repeating appointment can be opened and changed, with its own notes.
- Deleted appointments, contacts, tasks and notes show in **Deleted Items** and can be moved back. The webmail and
  phones do not list them there.
- Contact pictures, categories on appointments, contacts and tasks, repeating tasks, and attached messages.
- Outlook's view settings are kept.
- Searching on the server, for when Cached Exchange Mode is off.
- **Shared mailboxes**: a mailbox shared with someone in the administration page is offered to their Outlook when
  the account is set up, with only the folders and the rights that were shared. Sending as it needs *Send as*.
- **Rules** and **folder permissions** dialogs, within the limits below.

### Limits

- Rules can look for words or phrases in the subject, sender, recipients or message text (all of several conditions,
  or any one), and can move, copy, delete, mark read, flag or forward to one address. Anything else is refused.
- Sharing is per mailbox and kind of data, not per folder. Permissions can be changed on the **Calendar** folder (all
  calendars), the **Contacts** folder (all contacts) and the top of the mailbox (all mail), to Reviewer or Editor.
  Other levels are rounded down, and there is no access for "everyone".
- A shared mailbox has no tasks, notes, drafts, view settings, rules, permissions or out-of-office, and its deleted
  appointments and contacts are not shown.
- Categories on **mail** are not kept.
- Search folders last until Outlook is closed.
- Dragging between different kinds of folder is refused.
- The mailbox's IMAP switch also controls MAPI, and like IMAP it takes a password or app password, without
  two-factor.

Upgrading adds database tables, so take a backup first.

In the log, `MAPI operation 0x.. is not supported` or `EWS operation .. is not supported` names something Outlook
wanted that is missing. If synchronisation misbehaves, switching *Use Cached Exchange Mode* off in Outlook avoids it.

## If setup fails

- Outlook may ask Microsoft 365 before it asks your server. For an account that is not in Microsoft 365, set the DWORD
  `ExcludeExplicitO365Endpoint` to 1 under `HKCU\Software\Microsoft\Office\16.0\Outlook\AutoDiscover` and restart
  Outlook.
- Ctrl + right-click the Outlook icon in the notification area and choose *Test E-mail AutoConfiguration* to see
  which addresses it tries and what each answers.
- Set the server's log to Debug while setting up, and keep the log.
