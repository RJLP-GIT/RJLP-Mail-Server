// Finding mail in backups and putting it back: a timeline of the backups, a search across them, and the
// messages found, which can be read, downloaded or restored.
import { h, say, button, field, check, input, box, select, panel, table, when, size } from './ui.js';

let kept = null; // the search on screen, so that restoring or changing page does not lose it

export function restoreMail({ api, act, files }) {
  const backups = [...files].reverse(); // oldest first
  if (!backups.length) return [panel('Find and restore mail', h('p', { class: 'muted' }, 'No backups yet.'))];
  kept ??= { fields: {}, result: null };
  const last = backups.length - 1;
  const at = name => backups.findIndex(b => b.name === name);
  let first = Math.max(0, at(kept.fields.from)), end = at(kept.fields.to) < 0 ? last : at(kept.fields.to);

  // ---- the timeline ----

  const oldest = Date.parse(backups[0].created), span = Math.max(1, Date.parse(backups[last].created) - oldest);
  const marks = backups.map((b, i) => {
    const mark = h('button', { type: 'button', class: b.full ? 'mark full' : 'mark', title: `${b.full ? 'Full' : 'Differential'}, ${when(b.created)}`,
      ariaLabel: `${b.full ? 'Full' : 'Differential'} backup of ${when(b.created)}`, onclick: () => choose(i, i) });
    mark.style.left = `${backups.length === 1 ? 50 : (Date.parse(b.created) - oldest) / span * 100}%`;
    return mark;
  });
  const slider = value => input(value, { type: 'range', min: 0, max: last, step: 1 });
  const fromSlider = slider(first), toSlider = slider(end);
  const chosen = h('p', { class: 'muted', role: 'status' });
  const choose = (a, b) => {
    [first, end] = [Math.min(a, b), Math.max(a, b)];
    fromSlider.value = first;
    toSlider.value = end;
    marks.forEach((mark, i) => mark.ariaPressed = String(i >= first && i <= end));
    chosen.textContent = first === end ? `The backup of ${when(backups[first].created)}`
      : `${end - first + 1} backups, from ${when(backups[first].created)} to ${when(backups[end].created)}`;
    mailboxButton.disabled = first !== end;
  };
  fromSlider.oninput = () => choose(Number(fromSlider.value), Math.max(end, Number(fromSlider.value)));
  toSlider.oninput = () => choose(Math.min(first, Number(toSlider.value)), Number(toSlider.value));

  // ---- the search ----

  const f = kept.fields;
  const boxes = {
    mailbox: input(f.mailbox, { placeholder: 'name@example.com' }), words: input(f.words, { placeholder: 'Subject, people or text' }),
    sender: input(f.sender), recipient: input(f.recipient), folder: input(f.folder, { placeholder: 'Inbox' }),
    since: input(f.since, { type: 'date' }), until: input(f.until, { type: 'date' })
  };
  const missing = box(f.missingOnly ?? false), phrase = input('', { type: 'password', autocomplete: 'off' });
  const separate = box(false);
  const results = h('div');

  const passphrase = () => phrase.value || null;
  const query = () => ({
    from: backups[first].name, to: backups[end].name, missingOnly: missing.checked, passphrase: passphrase(),
    mailbox: boxes.mailbox.value.trim(), words: boxes.words.value.trim(), sender: boxes.sender.value.trim(),
    recipient: boxes.recipient.value.trim(), folder: boxes.folder.value.trim(),
    since: boxes.since.value ? new Date(`${boxes.since.value}T00:00:00`).toISOString() : null,
    until: boxes.until.value ? new Date(`${boxes.until.value}T23:59:59`).toISOString() : null
  });
  const search = async () => {
    kept.fields = { ...query(), passphrase: null, since: boxes.since.value, until: boxes.until.value };
    results.replaceChildren(h('p', { class: 'muted' }, 'Opening the backups and searching…'));
    try {
      say('');
      kept.result = await api('POST', '/restore-mail/search', query());
      draw();
    } catch (error) { results.replaceChildren(); say(error.message, true); }
  };

  const report = done => {
    const parts = [`${done.restored} message(s) restored`];
    if (done.items) parts.push(`${done.items} contact, calendar, task or note item(s) restored`);
    if (done.alreadyThere) parts.push(`${done.alreadyThere} already there`);
    say(`${parts.join(', ')}.${done.problems.length ? ' ' + done.problems.join(' ') : ''}`, done.problems.length > 0);
  };
  const putBack = (path, body) => act(async () => {
    const done = await api('POST', path, { ...body, separate: separate.checked, passphrase: passphrase() });
    if (kept.result) await search();
    report(done);
  }, '', false);

  const view = async (m, area) => {
    try {
      const mail = await api('POST', '/restore-mail/view', { backup: m.backup, id: m.id, passphrase: passphrase() });
      area.replaceChildren(panel(mail.subject || '(no subject)',
        h('p', { class: 'muted' }, `From ${mail.from} to ${mail.to}${mail.cc ? `, copy to ${mail.cc}` : ''}, ${when(mail.received)}, in ${mail.folder} of ${mail.mailbox}`),
        mail.attachments.length > 0 && h('p', null, `Attachments: ${mail.attachments.join(', ')}`),
        h('pre', { class: 'message-text' }, mail.text),
        h('div', { class: 'actions' }, button('Restore this message', () => putBack('/restore-mail/restore', { messages: [{ backup: m.backup, id: m.id }] }), 'primary'),
          h('a', { class: 'button', href: `/api/restore-mail/eml?backup=${encodeURIComponent(m.backup)}&id=${m.id}` }, 'Download'),
          button('Close', () => area.replaceChildren()))));
      area.scrollIntoView({ block: 'nearest' });
    } catch (error) { say(error.message, true); }
  };

  function draw() {
    const { messages, truncated, problems } = kept.result;
    const picks = messages.map(() => box(false));
    const all = box(false);
    all.ariaLabel = 'Choose all';
    all.onchange = () => picks.forEach(p => p.checked = all.checked);
    const reader = h('div');
    const rows = messages.map((m, i) => {
      picks[i].ariaLabel = `Choose ${m.subject}`;
      return [picks[i], h('button', { type: 'button', class: 'link', onclick: () => view(m, reader) }, m.subject || '(no subject)'),
        m.sender, when(m.received), `${m.mailbox}, ${m.folder}`,
        h('span', { title: `In ${m.copies} backup(s), ${when(m.first)} to ${when(m.last)}` }, `${m.copies} (${size(m.size)})`),
        h('span', { class: m.present ? 'muted' : 'danger-text' }, m.present ? `In ${m.present}` : 'No longer in the mailbox')];
    });
    const found = table(['', 'Subject', 'From', 'Received', 'Was in', 'Copies', 'Now'], rows);
    found.querySelector('th').append(all);
    const restore = () => {
      const messagesChosen = messages.filter((_, i) => picks[i].checked).map(m => ({ backup: m.backup, id: m.id }));
      if (!messagesChosen.length) return say('Tick the messages to restore.', true);
      putBack('/restore-mail/restore', { messages: messagesChosen });
    };
    results.replaceChildren(
      ...problems.map(p => h('p', { class: 'danger-text' }, p)),
      h('p', { class: 'muted' }, messages.length ? `${messages.length} message(s)${truncated ? ' shown; there are more, so narrow the search' : ''}.` : 'Nothing found.'),
      ...messages.length ? [h('div', { class: 'actions' }, button('Restore ticked messages', restore, 'primary')), reader, found] : []);
  }

  const mailboxButton = button('Restore the whole mailbox from this backup', () => {
    const mailbox = boxes.mailbox.value.trim();
    if (!mailbox || /[*?]/.test(mailbox)) return say('Enter the full address of one mailbox.', true);
    if (confirm(`Put back everything of ${mailbox} that this backup holds and the mailbox no longer has?`))
      putBack('/restore-mail/mailbox', { backup: backups[first].name, mailbox });
  });

  const form = h('form', { onsubmit: e => { e.preventDefault(); search(); } },
    h('div', { class: 'timeline' }, h('div', { class: 'track' }, marks),
      h('div', { class: 'ends' }, h('span', null, when(backups[0].created)), h('span', null, when(backups[last].created)))),
    h('div', { class: 'filters' }, field('Oldest backup to search', fromSlider), field('Newest backup to search', toSlider)), chosen,
    h('div', { class: 'filters' }, field('Mailbox', boxes.mailbox), field('Words', boxes.words), field('From', boxes.sender),
      field('To', boxes.recipient), field('Folder', boxes.folder), field('Received from', boxes.since), field('Received to', boxes.until),
      field('Passphrase', phrase, 'Only for backups made with an earlier one.')),
    check('Only messages no longer in the mailbox', missing),
    check('Restore into a folder called "Restored from backup" instead of where the message was', separate),
    h('div', { class: 'actions' }, h('button', { class: 'primary' }, 'Search'), mailboxButton));
  choose(first, end);
  if (kept.result) draw();
  return [panel('Find and restore mail', h('p', { class: 'muted' },
    'Look inside backups without restoring the server. Each tall mark is a full backup, each short one a differential; ' +
    'press a mark to search that backup alone. * stands for any characters and ? for one.'), form), results];
}
