# RJLP-Mail Emergency Recovery

For getting mail, contacts, calendars, tasks and notes back when the server cannot be used: a failed computer, a
damaged installation, or something deleted that only an old backup still holds. It is one program that needs no
installation and no running server.

## What to have ready

- The mail database (`data\mail.db`, or `data\sites\<id>\mail.db` for a further site), **or** a backup file.
  A differential backup needs its full backup in the same folder.
- **One** thing to unlock it. You never need all three; which one depends on what you open, and the program asks
  only for that:

  | You open | You need |
  |---|---|
  | A protected backup (`.zip.enc`) | Its **backup password**. Nothing else: it carries the database key |
  | A database (`mail.db`) or an unprotected backup (`.zip`) | **Either** the **recovery key** **or** the **key file** |

  The recovery key is shown by `rjlp-mail-server sites keys`; keep a copy somewhere safe. The key file is
  `keys\main.key` or `keys\<id>.key`, beside the server's settings. A key file made on Windows only works on the
  computer that made it, so on another computer use the recovery key.

Without the key or the password of a protected backup, nothing can be read. There is no way round that.

## Starting it

- **Windows:** unpack and run `RJLP-Mail-Emergency-Recovery.exe`. To read a Windows key file, run it on the server.
- **Linux:** unpack and run `./RJLP-Mail-Emergency-Recovery`. To read the server's files, run it with `sudo`.

A window shows an address and your browser opens it. The pages answer only on this computer, and only to that
address. On a server with no browser, start it with `--no-browser --port 8890`, forward the port
(`ssh -L 8890:127.0.0.1:8890 you@server`) and open the address shown.

The program reads a copy of what you open, kept in the temporary folder and removed when you press **Close**, so
there must be room there for the database. Your file is not changed. If you open the database of a server that is
still running, stop the server first to be sure the copy is complete.

## Recovering

Tick whole mailboxes, folders, or single messages and items, then choose:

- **Download as zip.** One folder per mailbox: mail as `.eml`, contacts as `.vcf`, calendars and tasks as `.ics`,
  notes as `.txt`. **The zip is not encrypted.** Keep it somewhere private and delete it when you are done.
- **Recover to a server.** Give the address of the administration page of an RJLP-Mail Server (by default it
  answers only on the server itself, on port 8443) and sign in as its administrator. For each mailbox, give the
  address it should go to. A password can be given for mailboxes that have to be made; change it afterwards.
  If this computer does not trust the server's certificate, its fingerprint is shown: compare it before accepting.

What is already there is skipped, so a recovery can be repeated if it is interrupted.

## Limits

- Recovered mail is marked as read.
- A message is recognised as already there by its subject, sender, time and size. One that was stored with a
  different time than its own headers give can be added a second time.
- Changes made to single occurrences of a repeating appointment may not carry over to a server. The zip holds the
  appointment in the same simpler form as the server's own mailbox export.
- Items kept only because of a legal hold are in the zip, but are not sent to a server.
- Sharing, rules, signatures and settings are not recovered by this program. To bring back a whole server, use
  `rjlp-mail-server backup restore`.
- A database too badly damaged to open cannot be read. Use a backup.
