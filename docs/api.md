# RJLP-Mail Server API

The HTTP interfaces of the server: the administration API, the webmail API, the public endpoints and the standard
protocols. Paths and fields are those of version 1.1.3.

- [Basics](#basics)
- [Signing in](#signing-in)
- [Administration API](#administration-api)
- [Webmail API](#webmail-api)
- [Public endpoints](#public-endpoints)
- [Standard protocols](#standard-protocols)

## Basics

| API | Base address | Where it listens |
|---|---|---|
| Administration | `https://<admin address>:8443/api` | The administration port only. By default it answers on the server itself (`127.0.0.1`). |
| Webmail | `https://<server>/mail/api` | The public HTTPS port, when webmail is on. |

- Requests and replies are JSON with **camelCase** names, unless a row says otherwise. Times are ISO 8601 in UTC.
- A successful change usually answers `{"ok": true}`. A refusal answers with an HTTP status and `{"error": "..."}`.
- `{id}` is a mailbox number, from `GET /api/users` (or `GET /mail/api/session`).
- The two APIs are made for the server's own pages. They can change between versions; check this file after an upgrade.

| Status | Meaning |
|---|---|
| 400 | Something in the request is missing or not valid. |
| 401 | Not signed in, or a wrong password, code or token. |
| 403 | Signed in but not allowed, or the request header below is missing. |
| 404 | No such thing. |
| 409, 410 | Already done, or expired. |
| 429 | Too many attempts; the address is locked out for a while. |

**Request header.** With cookie sign-in, every request that is not a `GET` must carry `X-Admin-Request: 1`, in both
APIs (webmail uses the same name). This stops other web sites from making requests for someone who
is signed in. Requests with an API token do not need it.

**Networks and countries.** If sign-in is limited under *Settings → Security*, both APIs answer 403 from elsewhere.

## Signing in

### API token (for scripts)

A full administrator makes tokens on the *Access → API tokens* page. A token starts with `asm_`, lasts 1 to 730 days,
is shown once, and reaches only the calls below. It never reads mail or settings.

```bash
curl https://127.0.0.1:8443/api/users -H "Authorization: Bearer $TOKEN"
```

Add `-k` while the server uses its self-signed certificate.

| Token | May call |
|---|---|
| Reading | `GET /api/users`, `/api/users/{id}/shares`, `/api/users/{id}/profile`, `/api/groups`, `/api/addresses`, `/api/queue`, `/api/trace`, `/api/dashboard` |
| Changes allowed | Also `POST /api/users`, `/api/groups`, `/api/users/{id}/aliases`; `PUT /api/users/{id}`, `/api/users/{id}/shares`, `/api/users/{id}/profile`, `/api/groups/{id}`; `DELETE /api/users/{id}`, `/api/users/{id}/shares/{shareId}`, `/api/aliases?address=`, `/api/groups/{id}` |

Create a mailbox:

```bash
curl https://127.0.0.1:8443/api/users -H "Authorization: Bearer $TOKEN" -H "Content-Type: application/json" \
  -d '{"email":"ann@example.com","displayName":"Ann","password":"a-long-password","quotaMb":2048}'
# {"id":7}
```

### Administrator session

`POST /api/login` with `{"name","password","code"}` sets the session cookie. When two-factor is on and `code` is
missing, the reply is 401 with `"totpRequired": true`.

```bash
curl -c jar https://127.0.0.1:8443/api/login -H "X-Admin-Request: 1" -H "Content-Type: application/json" \
  -d '{"name":"admin","password":"..."}'
curl -b jar https://127.0.0.1:8443/api/dashboard
```

What a signed-in administrator may call depends on their role. See [Roles](#roles-and-permissions).

### Webmail session

`POST /mail/api/login` with `{"email","password","code"}`. Two-factor sign-in is required, so there are three outcomes:

1. **Not set up yet:** the reply is `{"setup":{"token","secret","qr"}}`. Put the secret into an authenticator app, then
   send `POST /mail/api/setup` with `{"token","code"}`. The reply holds the recovery codes and signs you in.
   To sign in without setting it up, send `POST /mail/api/setup/skip` with `{"token"}`.
2. **Set up, no code sent:** 401 with `"totpRequired": true`. Send the request again with `code`.
3. **Code accepted:** `{"ok": true}` and the session cookie. A recovery code works in place of a code, once.

If the reply to a later call is 403 with `"mustChange": true`, call `POST /mail/api/password` first.

## Administration API

All paths below start with `/api`.

### Session, account and sign-in

| Method and path | Body or query | What it does |
|---|---|---|
| `GET /session` | | Who is signed in, their role and permissions, and whether first setup is needed. |
| `POST /setup` | `name, password, token` | Creates the first administrator, with the code in `admin-setup-token.txt`. |
| `POST /login` | `name, password, code, stay` | Signs in. `stay` is minutes: 30, 60, 240, 480, 1440, 10080, 20160 or 43200. |
| `POST /logout` | | Signs out. |
| `POST /admin/password` | `current, password` | Changes your password. |
| `POST /admin/totp/begin`, `/enable`, `/disable` | `password, code` | Sets up or removes your two-factor sign-in. |
| `GET /passkeys`, `DELETE /passkeys/{passkeyId}` | | Your passkeys. |
| `POST /passkeys/challenge`, `POST /passkeys` | | Adds a passkey (WebAuthn). |
| `POST /passkey/challenge`, `POST /passkey/login` | | Signs in with a passkey. |
| `GET /oidc/start`, `GET /oidc/callback` | | Single sign-on. Opened in a browser. |

### Mailboxes

| Method and path | Body or query | What it does |
|---|---|---|
| `GET /users` | | All mailboxes with usage, aliases, devices and state. |
| `POST /users` | `email, displayName, password, quotaMb` | New mailbox; answers `{"id"}`. A quota of 0 is unlimited. |
| `PUT /users/{id}` | `displayName, enabled, quotaMb`; optional `password, blocked, directory, resource, deletedDays, junkDays, retentionDays, hold` | Changes a mailbox. **Send `displayName`, `enabled` and `quotaMb` every time**: left out, they become the address, off and unlimited. `blocked` adds up the ways to sign in that are off: ActiveSync 1, IMAP 2, webmail 4, SMTP 8, CalDAV/CardDAV 16. |
| `DELETE /users/{id}` | | Deletes the mailbox and its mail. |
| `POST /shared-mailboxes` | `email, displayName, members[], level, sendAs` | New shared mailbox. `level`: 1 read, 2 change. |
| `POST /users/{id}/aliases` | `alias` | Adds an address. |
| `DELETE /aliases?address=` | | Removes an address. |
| `POST /users/{id}/devices/{device}/{action}` | | `approve`, `wipe`, `unwipe` or `remove` a phone. |
| `POST /users/{id}/webmail/reset` | | Resets webmail two-factor. |
| `GET /vulnerabilities` | | Settings, the last vulnerability check and how far the CVE list is read (`cve`). Full administrators. |
| `PUT /vulnerabilities` | `check, patch, cveOrg` | `patch` is `security`, `all` or `off`. `cveOrg` searches the official CVE list. |
| `POST /vulnerabilities/check` | | Checks now and returns the result. |
| `POST /vulnerabilities/acknowledge` | `name, ids, undo` | Sets findings of a component aside, so they stop warning. No `ids` means all it has now. |
| `GET /vulnerabilities/updates` | | For each affected library, SQLite or runtime: the newer package there is, if any. Asks nuget.org. |
| `POST /vulnerabilities/update` | `name, password` | Replaces that component and restarts. A signed-in administrator only, not a token. |
| `POST /users/{id}/helpdesk-reset` | `password, mustChange` | Sets a new password. |
| `GET`, `PUT /users/{id}/password-state` | `on` | Whether a new password is asked for at next webmail sign-in. |
| `GET`, `PUT /users/{id}/profile` | `firstName, lastName, jobTitle, department, phone, mobile, fax, office, street, city, state, postalCode, country` | Contact details. |
| `GET`, `PUT /users/{id}/profile-policy` | `access, fields[]` | What the owner may change of their own details. |
| `GET`, `PUT /users/{id}/timezone` | `zone` | IANA name such as `America/Denver`; empty follows the default. |
| `GET`, `PUT /users/{id}/sendlimit` | `limit` | Recipients a day: 0 follows the server, -1 none. |
| `GET /users/{id}/setup` | | What to enter on a phone or in a mail program. |
| `POST /users/{id}/setup/send` | `to` | Emails those instructions. |

The other `/users/{id}/...` calls under [Mail and data](#mail-calendars-and-contacts) also work here, for
administrators allowed to open mailboxes.

### Groups and addresses

| Method and path | Body or query | What it does |
|---|---|---|
| `GET /groups` | | Groups and distribution lists. |
| `POST /groups`, `PUT /groups/{id}` | `name, address, policy, members[]` | `address` makes it a list. `policy` (who may send): 0 anyone, 1 signed-in users, 2 members. |
| `DELETE /groups/{id}` | | Removes a group. |
| `GET /addresses?q=` | | Mailboxes, aliases, lists and contacts matching the text. |

### Mail flow

| Method and path | Body or query | What it does |
|---|---|---|
| `GET /queue` | | Mail waiting to be sent. |
| `POST /queue/{id}/retry`, `DELETE /queue/{id}` | | Tries again now, or deletes. |
| `GET /trace` | `from, to, subject, attachment, has` (`yes`/`no`), `direction, ip, outcome, since, until, messageId, detail` | Message trace. At least one filter. `*` and `?` are wildcards. `outcome`: delivered, sent, queued, deferred, junk, unscanned, refused or failed. At most 500 rows. |
| `POST /test-mail` | `to` | Sends a test message. |
| `GET /dns`, `GET /dns/check` | | DNS records to publish, and whether they exist. |
| `POST /dkim` | | Makes a DKIM key. |
| `GET /security` | | Failed sign-ins, lockouts and block and allow rules. |
| `POST /security/unlock` | `address` | Lifts a lockout. |
| `GET /geoip`, `POST /geoip/update` | | The country database, and fetching a newer one. Full administrators. |
| `POST /admin/exposure/acknowledge` | | Dismisses the warning that the pages are reachable from outside. Full administrators. |
| `POST /security/blocks` | `kind` (`sender` or `ip`), `value, allow, note` | Adds a rule. A sender is an address or `@domain`. |
| `DELETE /security/blocks/{ruleId}` | | Removes a rule. |
| `GET`, `PUT /reports` | `mailbox` | DMARC and TLS reports, and where they arrive. |

### Server

| Method and path | Body or query | What it does |
|---|---|---|
| `GET /dashboard` | | Counts and things needing attention. |
| `GET /settings` | | All settings (stored secrets are not returned). |
| `PUT /settings` | `settings, clearSmartHostPassword, clearUpdateToken` | Saves settings. Send the whole `settings` object from `GET` with your changes. Many need a restart. |
| `POST /restart` | | Restarts the server. |
| `GET /certificate`, `GET /certificate/download` | | The certificate, and its public part. |
| `POST /certificate/upload` | `pfx, password` or `certificatePem, keyPem` | Installs a certificate (`pfx` is base64). |
| `POST /certificate/self-signed`, `/certificate/request` | | New self-signed certificate, or a signing request. |
| `POST /certificate/acme` | `enabled, agreeToTerms, email, names[], directory, httpPort` | Let's Encrypt. |
| `GET /connection-test` | | The health checks. |
| `GET /clock`, `POST /clock/check` | | Server time, zone and accuracy. |
| `GET /logs` | `kind` (`mailbox`, `system` or empty), `level, q` | Recent log lines and the log files. |
| `GET /logs/files/{name}` | | Downloads a log file. |
| `POST /logs/level` | `level, keepDays` | `Error`, `Warning`, `Information` or `Debug`. |
| `GET /storage` | | Where files are and the space left. |
| `GET`, `PUT /logs/forward` | `host, port, transport` | Sending the log to a syslog collector (`udp`, `tcp` or `tls`). |
| `GET /ha` | | The standby server: state, last confirmation, problems. |
| `POST /ha/connect` | `address, code` | Pairs with a waiting standby. |
| `POST /ha/alone` | | Takes mail without an unreachable standby until it returns. |
| `DELETE /ha` | | Ends the pairing. |
| `POST /ha/standby` | `takeoverPassword, port, password` | Makes this server a standby and restarts; answers `code`. |
| `GET`, `PUT /alerts` | `enabled, to, certificateDays, diskFreeMb, queueMinutes` | Email alerts. |
| `POST /alerts/test` | | Sends a test alert. |
| `GET /antivirus`, `POST /antivirus/test` | | Virus scanner state and test. |
| `GET /modules`, `/modules/latest`, `/modules/clamav/stats` | | Scanner modules. |
| `POST /modules/{module}/{action}` | | `clamav` or `spamscanner`; `enable, disable, start, stop, restart, signatures, logs, cloudflare-on, cloudflare-off`. |
| `POST /modules/clamav/reload` | | Reloads signatures. |
| `POST /modules/spamscanner/scan`, `/learn` | `data, kind` | Tests or teaches the spam filter. |
| `GET /upgrade` | `check` | Installed and available versions. |
| `POST /upgrade/upload` | the package file as the body | Stages a package. |
| `POST /upgrade/download` | | Stages the latest release. |
| `POST /upgrade/apply` | `sha256, password` | Installs the staged package. |

### Organization and signatures

| Method and path | Body or query | What it does |
|---|---|---|
| `GET /organization` | | Names, logo, look, default time zone and signature templates. |
| `PUT /organization` | `siteName, company, website, phone, address` | Names. |
| `PUT /organization/appearance` | `look, accent, suite, rail` | Default look. |
| `PUT /organization/logo` | `data` | Logo picture. |
| `PUT /organization/timezone` | `zone` | Default time zone; empty for none. |
| `PUT /organization/signing` | `on` | Adds company signatures on the server. |
| `PUT /organization/profile-policy` | `access, fields[]` | Default for what people may change of their details. |
| `POST /signature-templates` | `id, name, html` | Adds or changes a template. |
| `DELETE /signature-templates/{id}` | | Removes one. |
| `PUT /signature-assignments` | `kind` (`all`, `group`, `user`), `target, templateId, onReplies` | Gives a template; a null `templateId` removes it. |
| `POST /signature-templates/preview` | `html, userId` | Fills in a template. |

### Backups and restore

| Method and path | Body or query | What it does |
|---|---|---|
| `GET /backups` | | Backups and schedule. |
| `POST /backups` | `full` | Runs a backup. |
| `GET /backups/progress` | | Whether one is running, its step and percentage. |
| `PUT /backups/settings` | `settings, clearPassphrase` | Where and when. |
| `GET`, `DELETE /backups/{name}` | | Downloads or deletes a backup. Only one with a passphrase downloads this way. |
| `POST /backups/{name}/protect` | `password` | Makes a password protected copy of a backup without a passphrase; answers `id`. |
| `GET /backups/{name}/protected/{id}` | | Downloads that copy, once. |
| `POST /backups/restore` | `name, password, passphrase, components[]` | Restores. |
| `GET /backup` | | Downloads a copy of the database, encrypted with this server's key. |
| `POST /restore-mail/search` | `from, to, mailbox, folder, words, sender, recipient, since, until, missingOnly, passphrase` | Finds mail in backups. |
| `POST /restore-mail/view` | `backup, id, passphrase` | Shows one message. |
| `GET /restore-mail/eml?backup=&id=` | | Downloads it. |
| `POST /restore-mail/restore`, `/restore-mail/mailbox` | `messages[] {backup, id}, backup, mailbox, separate, passphrase` | Puts mail or a whole mailbox back. |

### Moving mail in

| Method and path | Body or query | What it does |
|---|---|---|
| `GET /migrations` | | Jobs and progress. |
| `POST /migrations` | `host, port, security, acceptAnyCertificate, rows[] {mailbox, login, password}` | Copies mail from another IMAP server. |
| `DELETE /migrations/{id}` | | Stops a job. |

### Administrators, roles and tokens

For full administrators. `current` is your own password, asked again.

| Method and path | Body or query | What it does |
|---|---|---|
| `GET /admins` | | Administrators. |
| `POST /admins` | `name, password, current, role` | Adds one. |
| `POST /admins/{name}/role` | `role, current` | Changes a role. |
| `POST /admins/{name}/delete` | `current` | Removes one. |
| `GET /roles` | | Roles and the permissions there are. |
| `POST /roles` | `id, name, permissions[], current` | Adds or changes a role. |
| `POST /roles/{id}/delete` | `current` | Removes a role. |
| `GET /password-rules`, `PUT /password-rules` | | Password rules. |
| `GET /tokens` | | API tokens. |
| `POST /tokens` | `name, manage, days, current` | Makes a token; answers `{"token"}` once. |
| `DELETE /tokens/{id}` | | Removes a token. |

### Roles and permissions

A role is a set of permissions. A call that none of them lists is refused.

| Permission | Covers |
|---|---|
| `mailboxes` | Mailboxes, aliases, shared mailboxes, devices, passwords. |
| `resets` | Password and two-factor resets, lockouts. |
| `details` | Contact details. |
| `content` | The inside of mailboxes, moving mail in, restoring mail from backups. |
| `groups` | Groups and lists. |
| `mailflow` | Queue, trace, block lists, DNS, DKIM, reports. |
| `monitoring` | Dashboard, health, clock, logs, alerts. |
| `server` | Settings, certificate, scanners, restart. |
| `customization` | Names, logo, look, time zone default, signatures. |
| `backups` | Listing and running backups. |

The exact list is in `src/RJLP.MailServer/Admin/AdminPermissions.cs`.

### Sites

For super administrators, on the first site.

| Method and path | Body or query | What it does |
|---|---|---|
| `GET /sites` | | The sites. |
| `POST /sites` | `name, domain, hostname, adminName, adminPassword, manageOnly` | Adds a site. |
| `POST /sites/{id}/name` | `name` | Renames a site; `main` is the first. |
| `POST /sites/select` | `id` | Chooses the site later calls are about; empty is the first. |
| `POST /sites/key` | `id, current` | Shows a recovery key. |
| `POST /sites/{id}/lock` | `current` | Makes a site manage only, for good. |
| `POST /sites/{id}/delete` | `current` | Removes a site; its data is set aside. |

## Webmail API

All paths below start with `/mail/api`. A person reaches their own mailbox, and what others have shared with them as
far as the sharing allows.

### Session

| Method and path | Body or query | What it does |
|---|---|---|
| `GET /session` | | The signed-in user, aliases and branding. |
| `POST /login` | `email, password, code, app, stay` | `app: true` keeps an installed web app signed in. `stay` as above. |
| `POST /setup` | `token, code, app, stay` | Finishes two-factor setup. |
| `POST /setup/skip` | `token, stay` | Signs in without it, while setup chances last. |
| `POST /password` | `current, password` | Changes the password. |
| `POST /logout` | | Signs out. |
| `POST /passkey/challenge`, `/passkey/login` | | Passkey sign-in. |
| `GET /passkeys`, `POST /passkeys/challenge`, `POST /passkeys`, `DELETE /passkeys/{passkeyId}` | | Your passkeys. |
| `GET /oidc/start`, `/oidc/callback` | | Single sign-on. |
| `GET /mailboxes` | | Mailboxes shared with you. Access: 0 none, 1 read, 2 change. |
| `GET /search?q=` | | Searches mail, calendar, contacts, tasks and notes. |
| `GET`, `PUT /myprofile` | | Your contact details. |

### Mail, calendars and contacts

These paths are the same in both APIs. In webmail, `{id}` is your own mailbox or a shared one.

**Mail**

| Method and path | Body or query | What it does |
|---|---|---|
| `GET /users/{id}/mail/folders` | | Mail folders and unread counts. |
| `POST /users/{id}/mail/folders` | `name, parentId` | New folder. |
| `POST`, `DELETE /users/{id}/mail/folders/{folderId}` | `name, parentId` | Renames, moves or deletes. |
| `GET /users/{id}/mail/folders/{folderId}/messages` | `q, skip, sort` (`from`, `subject`, `size`, default date), `asc, only` (`unread`, `flagged`, `files`, `category:<name>`) | One page of messages: `total, pageSize, messages[]`. |
| `POST /users/{id}/mail/folders/{folderId}/read`, `/empty` | | Marks all read, or empties. |
| `GET /users/{id}/mail/messages/{messageId}` | | A message. `/html` and `/eml` give other forms. |
| `POST /users/{id}/mail/messages/{messageId}` | `action, folderId` | `read, unread, flag, unflag, delete, move, junk, notjunk, block`. |
| `POST .../messages/{messageId}/categories` | `categories[]` | Sets categories. |
| `POST .../messages/{messageId}/later` | `kind` (`snooze` or `follow`), `until` | Snooze or follow up. |
| `GET /users/{id}/mail/later` | | What is snoozed or followed. |
| `POST .../messages/{messageId}/respond` | `answer` (`accept`, `tentative`, `decline`) | Answers an invitation. |
| `POST .../messages/{messageId}/receipt` | `send` | Answers a read receipt request. |
| `GET .../messages/{messageId}/attachments/{index}` | | One attachment; add `/preview` to view it. `attachments.zip` gives all. |
| `POST /users/{id}/mail/send`, `/mail/draft` | see below | Sends, or saves a draft. |
| `GET /users/{id}/mail/scheduled` | | Mail waiting to be sent later. |
| `POST /users/{id}/mail/scheduled/{scheduledId}/cancel`, `/now` | | Cancels, or sends now. |
| `POST /users/{id}/import?name=&folder=` | the file as the body | Imports `.eml`, `.zip` or `.pst`. |
| `GET /users/{id}/export` | | Downloads the mailbox. |
| `GET /users/{id}/search?q=` | | Searches one mailbox. |

A message to send or save:

| Field | Meaning |
|---|---|
| `to, cc, bcc` | Addresses, comma separated. |
| `subject, text, html` | The message. |
| `from` | Another of your addresses or a shared mailbox you may send as. |
| `replyTo, forward` | The message being answered or forwarded. |
| `attachments[]` | `{name, data}` with base64 data. |
| `importance, receipt` | Importance, and whether a read receipt is asked for. |
| `draft, remove[]` | The draft being replaced, and attachments to drop from it. |
| `delay, sendAt` | Seconds during which sending can be undone, or a later time. |

**Calendars, contacts, tasks and notes**

| Method and path | Body or query | What it does |
|---|---|---|
| `GET /users/{id}/folders` | | Calendar, contact, task and note folders. |
| `POST /users/{id}/folders` | `name, kind` (`calendar`, `contacts`, `tasks`, `notes`) | New folder. |
| `POST`, `DELETE /users/{id}/folders/{folderId}` | `name` | Renames or deletes. |
| `GET /folders/{folderId}/items` | | What is in a folder. |
| `POST /folders/{folderId}/items`, `PUT /folders/{folderId}/items/{itemId}` | see below | Adds or changes. |
| `DELETE /folders/{folderId}/items/{itemId}` | | Deletes. |
| `POST /folders/{folderId}/import` | `name, data` | Imports `.ics` or `.vcf`. |
| `GET /users/{id}/freebusy?who=&from=&to=` | | When people are busy. |
| `GET /users/{id}/reminders?today=` | | Due reminders. |
| `GET`, `POST /users/{id}/calendars` | `name, url` | Subscribed calendars. |
| `POST /users/{id}/calendars/{folderId}/refresh` | | Fetches again. |
| `POST`, `DELETE /users/{id}/calendars/{folderId}/publish` | `busyOnly` | Publishes a calendar link. |
| `GET`, `PUT /users/{id}/booking` | `enabled, slug, title, days, from, to, minutes, ahead, timeZone` | Booking page. `days` adds up Sunday 1, Monday 2 ... Saturday 64; `from` and `to` are minutes after midnight. |
| `GET`, `POST /users/{id}/contactgroups`, `DELETE .../{groupId}` | `id, name, members` | Contact groups. |

Fields of an item depend on the folder:

| Folder | Fields |
|---|---|
| Calendar | `subject, location, start, end, allDay, timeZone, reminderMinutes, repeat, notes, attendees[], category` |
| Contacts | `firstName, lastName, company, jobTitle, email, email2, mobile, businessPhone, homePhone, street, city, state, postalCode, country, birthday, notes` |
| Tasks | `subject, dueDate` (`yyyy-MM-dd`), `importance` (0 low, 1 normal, 2 high), `complete, notes` |
| Notes | `subject, text` |

### Mailbox settings

| Method and path | Body or query | What it does |
|---|---|---|
| `GET`, `PUT /users/{id}/shares`, `DELETE .../{shareId}` | `userId` or `groupId`, `mail, calendar, contacts, tasks, notes, sendAs, onBehalf, invitations` | Who has access (0, 1, 2). |
| `GET`, `PUT /users/{id}/rules` | list of rules | Inbox rules: `name, field, contains, moveTo, copyTo, markRead, flag, delete, forwardTo, stop, disabled, more[], anyOf`. |
| `GET`, `PUT /users/{id}/oof` | `state, start, end, internalMessage, external, externalMessage, knownOnly` | Out of office. |
| `GET`, `POST /users/{id}/snippets`, `DELETE .../{snippetId}` | `id, kind` (`signature` or `template`), `name, subject, html` | Signatures and templates. |
| `PUT /users/{id}/signaturechoice` | | Which signature is used. |
| `GET /users/{id}/addresses?q=` | | Address suggestions. |
| `GET`, `PUT /users/{id}/timezone` | `zone` | Time zone. |
| `GET`, `POST /users/{id}/apppasswords`, `DELETE .../{passwordId}` | `name` | App passwords. A new one is shown once. |
| `PUT /users/{id}/apppasswords` | `only` | Require app passwords for phones and mail programs. |
| `GET`, `PUT /users/{id}/recovery` | `address, password` | Recovery address. |
| `GET /users/{id}/signins` | | Recent sign-ins. |
| `GET /users/{id}/mydevices`, `POST .../{device}/{action}` | | Your phones: `approve`, `remove`. |
| `GET /users/{id}/appsessions`, `DELETE .../{sessionId}` | | Signed-in web apps. |
| `GET /users/{id}/blocked`, `POST`, `DELETE .../{ruleId}` | `value` | Blocked senders. |
| `GET /users/{id}/deleted`, `POST .../{entryId}`, `DELETE` | | Recover or purge deleted items. |
| `GET`, `POST /users/{id}/files`, `DELETE .../{linkId}` | the file as the body | Files shared by link. |
| `GET`, `PUT`, `DELETE /users/{id}/certificate` | `data` | S/MIME public certificate. |
| `GET`, `POST`, `DELETE /users/{id}/push` | `endpoint, p256dh, auth, offsetMinutes` | Browser notifications. |
| `GET /users/{id}/outlooktrace`, `POST .../start`, `.../stop`, `GET .../download` | | Records an Outlook session for troubleshooting. |

## Public endpoints

On the public HTTPS port. None needs an administrator.

| Path | What it is |
|---|---|
| `GET`, `HEAD /healthz` | `200 ok` while the server can read its database and write; otherwise 503. For monitors. |
| `GET /metrics` | Prometheus figures, names starting `rjlp_mail_`. Needs `Authorization: Bearer <Monitoring.Token>`; 404 while no token is set. |
| `GET`, `POST /book/{slug}` | Booking page. |
| `GET`, `POST /reset`, `/reset/{token}` | Password reset by recovery address. |
| `GET /calendars/{token}.ics` | A published calendar. |
| `GET`, `HEAD /files/{token}/{name}` | A file shared by link. |
| `GET`, `POST /junk/release/{user}/{message}/{code}` | Release link from the junk summary. |
| `GET /setup`, `/setup/iphone.mobileconfig` | Device setup instructions and iPhone profile. |
| `GET /.well-known/acme-challenge/{token}` | Answers Let's Encrypt while a certificate is being issued. |

## Standard protocols

These follow their published specifications, so use a library or client for the protocol.

| Protocol | Where | Sign-in |
|---|---|---|
| Exchange ActiveSync 12.1 to 16.1 | `/Microsoft-Server-ActiveSync` | Address and password |
| MAPI over HTTP, Exchange Web Services, offline address book | `/mapi`, `/EWS/Exchange.asmx`, `/OAB` | Address and password |
| Autodiscover | `/autodiscover/autodiscover.xml` | Address and password |
| CalDAV and CardDAV | `/dav/` (also `/.well-known/caldav`, `/.well-known/carddav`) | Address and password or app password |
| IMAP | ports 143 (STARTTLS) and 993 (TLS) | Address and password or app password |
| POP3 | ports 110 (STLS) and 995 (TLS), when switched on | Address and password or app password |
| SMTP | ports 25 (inbound) and 587 (sending) | Sign-in needed to send |
| ManageSieve | port 4190, when switched on | Address and password |

For example, a CalDAV or CardDAV client needs only the server name, the address and the password.
