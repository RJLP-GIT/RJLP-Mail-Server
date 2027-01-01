# Getting started

RJLP-Mail Server gives you your own email, calendar, contacts, tasks and notes. You can use them in a web browser,
on your phone, in Outlook and in other mail programs, and they stay in step everywhere.

Your administrator gives you three things:

| You need | Example |
|---|---|
| Your **email address** | `alex@example.com` |
| A **password** | chosen by you or your administrator |
| The **server name** | `mail.example.com` |

Wherever this guide says `mail.example.com`, use your own server name. The pictures show invented people and mail.

## Signing in for the first time

Open `https://mail.example.com/mail` in a browser and enter your email address and password.

![The webmail sign-in page](images/web-signin.png){75%}

**Stay logged in for** sets how long this browser stays signed in: 30 minutes without use, or up to 30 days. Keep to
30 minutes on a computer that others use, and press **Sign out** when you finish.

Webmail asks you to use **two-factor sign-in**: your password, and a code from your phone. The first time, you set
it up:

1. Install an authenticator app on your phone, such as Authy, Google Authenticator or Microsoft Authenticator.
2. In the app, add an account and scan the QR code on the screen.
3. Type the code the app shows and press **Turn on**.

![Setting up two-factor sign-in](images/web-twofactor.png){85%}

You are then shown ten **recovery codes**. Save them somewhere safe, away from your phone. Each one replaces an
authenticator code once.

![Recovery codes](images/web-recovery.png){75%}

> You can press **Skip for now**, but only a few times (five unless your administrator has changed it). After that
> your administrator has to reset your account before you can sign in. Set it up soon. If you lose both your phone and your recovery codes, ask for the same reset.

**Passkeys** let you skip the password and code. Under *Settings → Sign-in and devices*, add a passkey (Windows
Hello, your phone or a security key), then choose **Sign in with a passkey** next time.

If your administrator has set up **single sign-on**, the sign-in page has a button for it too, and you sign in the
way you do for your work or Google account.

# Phones, Outlook and other programs

## Android

Add an account of type **Exchange**, then enter your email address and password. If asked, the server is your server
name and the user name is your full email address. Mail, calendar, contacts and, where the phone supports them,
tasks and notes stay in step both ways.

## iPhone and iPad

1. Open `https://mail.example.com/setup` in Safari.
2. Download the profile.
3. Install it under *Settings → Profile Downloaded* and enter your password.

Your administrator can also print or send you a **setup sheet** with your settings and a QR code.

## Outlook for Windows

This is for **classic** Outlook. The newer "new Outlook" cannot add an Exchange account on your own server.

- **As an Exchange account** (mail, calendar and contacts), if your administrator has switched it on: add the
  account and choose **Exchange 2013 or earlier**. Other Exchange choices do not connect.
- **As an IMAP account** (mail only): incoming port 993 with SSL/TLS, outgoing port 587 with STARTTLS, and your
  full email address as the user name.

## Other programs

| For | Use | Settings |
|---|---|---|
| Mail (Thunderbird, Apple Mail and others) | IMAP | Port 993 SSL/TLS to receive, port 587 STARTTLS to send |
| Programs or equipment that only collect mail | POP3, if switched on | Port 995 SSL/TLS (Inbox only) |
| Calendar and tasks | CalDAV | Server name; if asked for an address, `https://mail.example.com/dav/` |
| Contacts | CardDAV | The same |

The user name is always your full email address. These programs sign in with a password only, so give each one its
own **app password** under *Settings → Sign-in and devices*. You can remove one without changing your main
password, which is useful when a device is lost.

> Do not connect the same calendar or contacts to one device twice (for example ActiveSync and CalDAV), or
> everything appears double.

# Mail in the browser

Mail, Calendar, People, Tasks and Notes are down the left, and commands run along the top. In mail you see your
folders, the list of messages and the reading pane. When the window is too narrow for every command, the rest are
under **More**.

![The Inbox](images/web-inbox.png)

## Finding your way

- **Search** at the top looks through mail, calendar, contacts, tasks and notes, including what is shared with you.
- **Right-click** almost anything to see what you can do with it.
- The button at the top switches between **light and dark**.
- **Install app** at the top (or *Add to Home screen* on a phone) gives webmail its own window and keeps you signed
  in. Only do this on your own device. In a browser you are signed out after 30 minutes without use.

## Reading

![Reading a message](images/web-message.png)

- Messages open as plain text. **Show formatted version** shows colours and layout. Pictures on the internet are
  never loaded, which also stops senders tracking you.
- Pictures and PDF attachments can be viewed without downloading. You can also **Save**, **print** or
  **Download all** attachments.
- **Junk / Not junk**, **Block sender** and **Add contact** are above each message.
- The reading pane can be on the right, at the bottom or off, and **Conversations** groups messages with the same
  subject.

## Organising

- **Sort and filter** by date, sender, subject or size, or show only unread, flagged or with attachments.
- **Folders:** make, rename, move and delete them from the header or by right-clicking. Use the star to keep
  favourites.
- **Several at once:** tick messages, or use Ctrl-click and Shift-click, then delete, move, flag or drag them.
- **Search this folder** also looks inside attached Word, Excel, PowerPoint, text and most PDF files. Scanned pages
  and password-protected files cannot be searched.
- **Snooze** hides a message until a time you choose. It waits in the *Snoozed* folder and comes back unread.
- **Follow up** reminds you about a message. For one you sent, you are reminded only if nobody has replied.
- **Colour categories:** right-click a message and choose a colour, then filter by it. Mail colours are seen in
  webmail only; appointment categories also reach your phone.

## Keyboard shortcuts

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

## Writing

Press **New Email**.

![Writing a message](images/web-compose.png)

- Start typing in *To*, *Cc* or *Bcc* and your contacts and colleagues are suggested.
- Format with fonts, colours, lists, links, pictures and tables, or write in plain text.
- **Attach** files by choosing them or dropping them on the message. A large file (over 15 MB) is sent as a
  download link that works for 14 days. Anyone who has the link can download it; remove links under *Settings →
  Files and import*.
- **Undo send:** you have 30 seconds to take a message back (change this under *Settings*).
- **Send later:** pick a date and time. The message waits in your **Outbox** and goes even if the browser is closed.
- **Drafts** are saved as you write and appear on your phone too.
- **Keep in corner** or **Open in new window** lets you write while reading other mail.
- Tick **Ask for a read receipt** or **Ask for a delivery receipt** if you want to be told.
- If you have more than one address, choose it under **From**. A reply to mail sent to an alias uses that alias.

# Calendar, people, tasks and notes

## Calendar

Choose the **Day**, **Week** or **Month** view. Double-click an empty time or day to add an appointment.

![The calendar, month view](images/web-calendar.png)

- **Meetings:** add people under *Meeting*, and use **Check when they are free** for colleagues. Invitations and
  changes are sent when you save. Accept or decline invitations from the message.
- **Reminders** appear while webmail is open.
- **Calendars from elsewhere:** **Calendar links** adds a holiday or sports calendar by its web address. It reaches
  your phone like your own calendars, is read again every few hours, and any changes you make to it are lost.
- **Share a calendar by link:** *Calendar links → Make a link* gives a read-only address. Anyone who has it can read
  the calendar, so choose **Show only when I am busy** if that is all they need. **Stop sharing** ends it.

### Booking page

**Booking page** lets people outside your organisation pick a free time with you.

1. Choose your days, hours and the length of a booking.
2. Tick **The page is open** and give people the address.

They are sent an invitation and you are sent an email. That email has **Send calendar invite**, which sends the
invitation again and puts the appointment back on your calendar if it is gone.

## People

![Your contacts](images/web-people.png)

**Contact groups** makes a list such as *Family*. Type its name in *To* to add everyone in it. Groups are used in
webmail only.

## Tasks and notes

![Tasks](images/web-tasks.png)

![Notes](images/web-notes.png)

**Import** brings in contacts (`.vcf`, `.csv`) or appointments and tasks (`.ics`) with the button above the folder.
You can create, rename and delete calendars, contact folders, task lists and notes folders from the header or by
right-clicking.

# Shared mailboxes

Mailboxes shared with you, such as `support@`, are listed under your own folders by their address. Open one to see
its mail, calendar, contacts, tasks or notes. Folders marked *read only* cannot be changed.

- If you have been allowed to, you can send as that address by choosing it as the sender.
- If you were allowed to send **on behalf of** someone, the reader also sees your name.
- If you were made their delegate for invitations, you get a note with the invitation attached; change the meeting
  in their calendar.
- On a phone, shared folders appear beside your own, for example *Inbox (Support)*. Choose which ones to sync.

# Your settings

Press **Settings** at the top. There are four tabs.

## General

Your details, time zone, appearance and storage used.

![Settings, General](images/web-settings.png)

- **Time zone** is used for your booking page, reminders and the times in emails from the server.
- **Appearance** starts in the style of Outlook for Windows (your company may have set another) and also offers a
  standard look and ones in the manner of Roundcube and Firefox, each light or dark, with your own colours. The
  choice stays in that browser.
- **Desktop notifications** tell you about new mail and reminders, even when webmail is closed.

## Mail

![Settings, Mail](images/web-settings-mail.png)

- **Out of office:** each sender gets at most one reply a day.
- **Rules:** move, copy, flag, delete or forward new mail automatically.
- **Signatures and templates.** Your company may give you a signature already.
- **Blocked and trusted senders.**

## Sign-in and devices

![Settings, Sign-in and devices](images/web-settings-signin.png)

- Change your **password**, and add **app passwords** or **passkeys**.
- Check **recent sign-ins**. Tell your administrator about any you do not recognise.
- **A new phone that will not connect:** your administrator may require new phones to be allowed first. You get an
  email when one tries. Under *Devices*, choose **Allow**, or change your password if it is not yours.

## Files and import

![Settings, Files and import](images/web-settings-files.png)

- **Import mail** from `.eml`, `.zip` or Outlook `.pst` files (export `.ost` to `.pst` in Outlook first).
- **Recover deleted items**, which are kept for 14 days unless your administrator has changed that.
- Remove **large-file links** you no longer want to work.

# When something is wrong

| Problem | Try |
|---|---|
| Sign-in is refused | Check the address and password. After several wrong tries, wait 15 minutes |
| The code is not accepted | Set your phone's clock to automatic; each code works once |
| Forgotten password | If offered, use **Forgot your password?** on the sign-in page. It needs a recovery address saved beforehand under *Settings*, and your authenticator code |
| The phone says it cannot verify the server | Tell your administrator: this is about the server's certificate |
| New mail is slow on the phone | Set the folder to *push* in the phone's mail settings |
| A shared folder is missing | Wait for the next folder sync, or remove and add the account |
| Something was deleted by mistake | Look in *Deleted Items*, then *Settings → Files and import → Recover deleted items*, then ask your administrator to restore it from a backup |

You also get an email when your account is signed in to from somewhere new, and when an administrator resets your
password or two-factor sign-in.
