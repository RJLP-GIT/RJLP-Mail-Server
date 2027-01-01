# High availability: a standby server

A second server keeps a complete copy of the first and can take its place. The main server does all the work; the
standby takes no mail until you tell it to take over.

## What you can rely on

- **A message is not accepted until both computers have it.** The sender is told "250 accepted" (or the phone,
  webmail or mail program that it was saved) only after the standby has written it to its disk.
- **If the standby cannot be reached, mail is not taken.** Senders keep it and try again. You can choose to
  *Carry on without the standby*; mail accepted from then until it returns exists on one computer only. Once the
  standby is back and up to date, mail waits for it again without you doing anything.
- Everything is copied: mailboxes, calendars, contacts, settings, sites, certificates, keys and large attachments
  kept as links.

What it does not do:

- It does not take over by itself. You press the button, so two servers never both think they are in charge.
- It is not a backup. A deleted message is deleted on both. Keep [backups](../TECHNICAL.md#backup-and-restore).
- Mail already queued for other servers may be sent a second time after a takeover. A sender whose "accepted" was
  lost on the way may also deliver a message twice. Neither loses mail.
- People sign in again to the web pages after a takeover.
- Mail is a little slower to accept, by the time it takes to reach the standby.

## What you need

- Two computers with the same version of the server. Windows and Linux can be mixed.
- A way for the main server to reach **one TCP port** on the standby (8460 unless you choose another). The same
  network or the open internet both work: the link is encrypted with TLS, the main server accepts only the
  standby's own certificate, and the standby only a server holding the pairing secret. No VPN is needed.
- Where possible, limit that port in the standby's firewall to the main server's address.
- The Windows installer opens port 8460 for the program. Open it yourself on Linux, or if you choose another port.

## Setting up

1. Install the server on the second computer and create its administrator.
2. On its *Server → High availability* page, choose **Make this server the standby**. Give a takeover password of
   at least 12 characters and keep it somewhere safe. Whatever that computer held is put aside, not deleted
   (`mail.db.before-standby-…`).
3. Copy the pairing code it shows.
4. On the main server, *Server → High availability → Add a standby server*: enter the standby's address and the code.
5. Wait for **The standby has everything**. The first copy of a large server takes a while; mail is accepted as
   usual during it.

From the command line, with the server stopped: `rjlp-mail-server ha standby [port]`.

The standby's administration page is a single page showing whether its copy is complete, with **Take over**. It
listens where the administration page did (this computer only, unless you changed it).

## Taking over

1. Make sure the main server really is down, or disconnect it.
2. Open the standby's page, enter the takeover password and press **Take over now**.
3. Send people to the new server (below).

The standby starts as the mail server with the main server's settings, ports and mailboxes, keeping its own
folders and listening addresses. From the command line, with the standby stopped:
`rjlp-mail-server ha takeover`.

### Sending people to the new server

- **Same network:** move the mail server's IP address to the new computer, or change what your router forwards.
- **Different locations:** change the DNS record of the server name to the new address. Give that record a short
  time to live (300 seconds) beforehand. Check the SPF record allows the new address, and that the new address
  has reverse DNS.
- A script can do it for you: put `takeover.ps1` (Windows) or `takeover.sh` (Linux) in the `replication` folder
  inside the standby's data folder. It is run during the takeover, for at most 60 seconds.

### The old server

If the old server comes back, the new one tells it that it has been replaced. It then takes and sends no mail.
Do not simply remove the pairing on it and carry on: mail would be split between two servers. Instead choose
**Make this server the standby** on it and pair it with the new main server.

The old server can only be told while it can reach the new one on the pairing port. Until then, keep it off the
network if it was running without the standby when it failed.

## Upgrading

Upgrade the standby first, with the install script, then the main server. While the standby restarts, the main
server does not accept mail for that short time.

## Removing

*Remove the standby* on the main server. On the standby, stop the service and run `rjlp-mail-server ha off`; it
then starts as a normal server with the copy it holds, so do this only if the main server is retired.
