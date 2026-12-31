# Changes

Each release takes its notes from its own section here, so add one before tagging a new version.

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
