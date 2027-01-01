# Architecture

RJLP-Mail Server is one program, written in C# on .NET 9, that runs as a Windows service, a Linux systemd service or
a container. It listens for every protocol itself, stores everything in encrypted SQLite databases, and serves its
own web pages. It needs no separate web server, database server or mail transfer agent.

## How the parts fit together

<svg viewBox="0 0 760 470" xmlns="http://www.w3.org/2000/svg" font-family="Segoe UI, sans-serif" font-size="13">
<defs><marker id="a" markerWidth="8" markerHeight="8" refX="7" refY="4" orient="auto"><path d="M0 0L8 4L0 8z" fill="#555"/></marker></defs>
<g fill="#eef5fc" stroke="#0072c6">
<rect x="10" y="10" width="170" height="54" rx="4"/><rect x="200" y="10" width="170" height="54" rx="4"/><rect x="390" y="10" width="170" height="54" rx="4"/><rect x="580" y="10" width="170" height="54" rx="4"/>
</g>
<g text-anchor="middle" fill="#1b1b1b">
<text x="95" y="33" font-weight="600">Phones, Outlook</text><text x="95" y="51">HTTPS 443</text>
<text x="285" y="33" font-weight="600">Browsers, CalDAV</text><text x="285" y="51">HTTPS 443</text>
<text x="475" y="33" font-weight="600">Mail programs</text><text x="475" y="51">587, 993, 995, 4190</text>
<text x="665" y="33" font-weight="600">Other mail servers</text><text x="665" y="51">SMTP 25</text>
</g>
<g stroke="#555" fill="none" marker-end="url(#a)"><path d="M95 64V106"/><path d="M285 64V106"/><path d="M475 64V106"/><path d="M665 64V106"/></g>
<g fill="#fff" stroke="#555">
<rect x="10" y="108" width="170" height="80" rx="4"/><rect x="200" y="108" width="170" height="80" rx="4"/><rect x="390" y="108" width="170" height="80" rx="4"/><rect x="580" y="108" width="170" height="80" rx="4"/>
</g>
<g text-anchor="middle" fill="#1b1b1b">
<text x="95" y="132" font-weight="600">ActiveSync</text><text x="95" y="152">MAPI over HTTP</text><text x="95" y="172">Autodiscover</text>
<text x="285" y="132" font-weight="600">Webmail</text><text x="285" y="152">CalDAV, CardDAV</text><text x="285" y="172">Booking, calendar links</text>
<text x="475" y="132" font-weight="600">IMAP, POP3</text><text x="475" y="152">SMTP submission</text><text x="475" y="172">ManageSieve</text>
<text x="665" y="132" font-weight="600">SMTP receiver</text><text x="665" y="152">Sender checks, scanners</text><text x="665" y="172">Blocklists, greylisting</text>
</g>
<g stroke="#555" fill="none" marker-end="url(#a)"><path d="M95 188V228"/><path d="M285 188V228"/><path d="M475 188V228"/><path d="M665 188V228"/></g>
<rect x="10" y="230" width="740" height="62" rx="4" fill="#0072c6"/>
<g text-anchor="middle" fill="#fff"><text x="380" y="256" font-weight="600" font-size="15">Delivery and storage</text><text x="380" y="277">Rules, sharing and access checks, meetings, search index, outbound queue</text></g>
<g stroke="#555" fill="none" marker-end="url(#a)"><path d="M190 292V336"/><path d="M570 292V336"/></g>
<g fill="#f4f4f4" stroke="#555"><rect x="10" y="338" width="360" height="72" rx="4"/><rect x="390" y="338" width="360" height="72" rx="4"/></g>
<g text-anchor="middle" fill="#1b1b1b">
<text x="190" y="366" font-weight="600">Encrypted database (one per site)</text><text x="190" y="388">Mail, accounts, calendars, contacts, queue</text>
<text x="570" y="366" font-weight="600">Files</text><text x="570" y="388">Keys, certificates, settings, large attachments, logs</text>
</g>
<g fill="#fff" stroke="#0072c6" stroke-dasharray="5 4"><rect x="10" y="422" width="740" height="38" rx="4"/></g>
<text x="380" y="446" text-anchor="middle" fill="#1b1b1b">Administration pages and API (port 8443, this computer only) manage everything above</text>
</svg>

## How a message arrives

1. The SMTP receiver accepts a connection on port 25 and applies blocklists and greylisting, if on.
2. SPF, DKIM and DMARC are checked, then the virus and spam scanners, if connected.
3. Delivery expands aliases and distribution lists, applies the owner's rules and stores the message.
4. The message is indexed for search, and phones and mail programs waiting for changes are told.
5. With a standby server, the sender is answered only after the standby has also written it.

Outgoing mail is queued in the database and sent by a background worker, directly or through a smart host, with
retries and delivery reports.

## Sites

The first site and every further one run the same services over separate folders, databases, keys and certificates.
Web requests are routed by host name, TLS certificates by the name the client asks for, and incoming mail by the
recipient. Only the first site opens ports.

## The standby server

<svg viewBox="0 0 760 210" xmlns="http://www.w3.org/2000/svg" font-family="Segoe UI, sans-serif" font-size="13">
<defs><marker id="b" markerWidth="8" markerHeight="8" refX="7" refY="4" orient="auto"><path d="M0 0L8 4L0 8z" fill="#555"/></marker></defs>
<g fill="#eef5fc" stroke="#0072c6"><rect x="10" y="20" width="270" height="170" rx="4"/><rect x="480" y="20" width="270" height="170" rx="4"/></g>
<g text-anchor="middle" fill="#1b1b1b">
<text x="145" y="48" font-weight="600" font-size="15">Main server</text><text x="145" y="84">1. Writes to the database log</text><text x="145" y="112">2. Sends the changed pages</text><text x="145" y="164">4. Answers "accepted"</text>
<text x="615" y="48" font-weight="600" font-size="15">Standby</text><text x="615" y="84">Collects pages in a journal</text><text x="615" y="112">Writes them to its copy</text><text x="615" y="140">No mail ports open</text>
</g>
<g stroke="#555" fill="none" marker-end="url(#b)"><path d="M280 108H478"/><path d="M480 160H282"/></g>
<g text-anchor="middle" fill="#1b1b1b"><text x="380" y="98">TLS, one port (8460)</text><text x="380" y="150">3. Safely stored</text></g>
</svg>

The main server follows each database's write-ahead log and passes on the pages of every finished transaction,
still encrypted. The standby collects a set in a journal and applies it only when all of it has arrived, so its
copy is never half written. Files outside the databases are compared by hash and copied, large ones in pieces. The
main server accepts only the standby's certificate, and the standby only a server holding the pairing secret. A
takeover is counted, so a replaced server that reconnects is told to stop taking mail.

## Ports

| Port | Protocol | Open to the internet | Notes |
|---|---|---|---|
| 25 | SMTP | Yes | Mail from other servers |
| 80 | HTTP | Yes | Let's Encrypt |
| 443 | HTTPS | Yes | ActiveSync, Outlook, webmail, CalDAV, CardDAV, autodiscover |
| 587 | SMTP submission | Yes | Mail programs sending |
| 143, 993 | IMAP | If used | |
| 110, 995 | POP3 | If used | Off until a port is set |
| 4190 | ManageSieve | If used | Rules from mail programs |
| 8443 | Administration | **No** | Listens on this computer only |
| 8460 | Standby link | Between the two servers | On the standby |
