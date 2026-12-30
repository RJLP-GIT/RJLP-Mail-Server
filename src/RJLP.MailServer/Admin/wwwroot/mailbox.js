// A mailbox's mail (list, reading, writing) and the month calendar, used by the administration pages and webmail.
//
// Helpers come in as arguments so that this module does not depend on either page. Mail is untrusted: text is
// added through text nodes, and formatted (HTML) mail is only shown inside a sandboxed frame that cannot run
// scripts or reach this page, under a content security policy that blocks remote content.

import { richEditor, addressField } from './compose.js';

let folderId = null, query = '', skip = 0, opened = null, draft = null, shownFor = null;

// Renders the mail view of one mailbox. "ui" holds the helpers from app.js.
export async function mailView(ui, user) {
  const { h, api, apiBase, own, act, say, button, field, input, panel, table, form, show, when, size, readFile } = ui;
  if (shownFor !== user.id) { shownFor = user.id; folderId = null; query = ''; skip = 0; opened = null; draft = null; }
  const base = `/users/${user.id}/mail`;
  const folders = await api('GET', base + '/folders');
  const folder = folders.find(f => f.id === folderId) ?? folders.find(f => f.type === 2) ?? folders[0];
  folderId = folder?.id ?? null;
  // A mailbox shared only for sending has no folders to show.
  const list = folder ? await api('GET', `${base}/folders/${folder.id}/messages?skip=${skip}&q=${encodeURIComponent(query)}`)
    : { total: 0, pageSize: 50, messages: [] };
  const message = opened && await api('GET', `${base}/messages/${opened}`).catch(() => null);
  const refresh = () => { say(''); return show('mail'); };
  const open = id => { opened = id; draft = null; refresh(); };
  const write = values => { draft = values; refresh(); };
  const run = (id, action, success, extra) => act(async () => {
    await api('POST', `${base}/messages/${id}`, { action, ...extra });
    if (action === 'delete' || action === 'move') opened = null;
  }, success);

  const search = input(query, { type: 'search', placeholder: 'Words to look for' });

  function reader(m) {
    const quote = () => `\n\nOn ${when(m.received)}, ${m.from} wrote:\n` + (m.text ?? '').split('\n').map(line => '> ' + line).join('\n');
    const address = text => (text.match(/<([^>]+)>/g) ?? [text]).map(a => a.replace(/[<>]/g, '')).join(', ');
    const move = h('select', { onchange: () => move.value && run(m.id, 'move', 'Moved.', { folderId: Number(move.value) }) },
      h('option', { value: '' }, 'Move to…'), folders.filter(f => f.id !== m.folderId).map(f => h('option', { value: f.id }, f.name)));
    const body = h('pre', { class: 'mail' }, m.text ?? (m.html ? 'This message has only a formatted version.' : '(empty)'));
    const formatted = m.html && button('Show formatted version', () => {
      const frame = h('iframe', { class: 'mail', title: 'Message' });
      frame.setAttribute('sandbox', 'allow-popups allow-popups-to-escape-sandbox');
      frame.src = `${apiBase}${base}/messages/${m.id}/html`;
      body.replaceWith(frame);
      formatted.remove();
    });
    return panel(m.subject || '(no subject)',
      h('dl', null, h('dt', null, 'From'), h('dd', null, m.from), h('dt', null, 'To'), h('dd', null, m.to),
        m.cc && [h('dt', null, 'Cc'), h('dd', null, m.cc)], m.bcc && [h('dt', null, 'Bcc'), h('dd', null, m.bcc)], h('dt', null, 'Date'), h('dd', null, when(m.received))),
      h('div', { class: 'actions' },
        button('Reply', () => write({ to: address(m.replyTo), subject: /^re:/i.test(m.subject) ? m.subject : `Re: ${m.subject}`, text: quote(), replyTo: m.id }), 'primary'),
        button('Forward', () => write({ to: '', subject: `Fwd: ${m.subject}`, text: quote(), forward: m.id, carried: m.attachments.map(a => a.name) })),
        button(m.read ? 'Mark unread' : 'Mark read', () => run(m.id, m.read ? 'unread' : 'read')),
        button(m.flagged ? 'Remove flag' : 'Flag', () => run(m.id, m.flagged ? 'unflag' : 'flag')),
        move,
        h('a', { class: 'button', href: `${apiBase}${base}/messages/${m.id}/eml` }, 'Download .eml'),
        button('Delete', () => run(m.id, 'delete', 'Deleted.'), 'danger'),
        button('Close', () => open(null))),
      m.attachments.length > 0 && h('div', { class: 'actions' }, m.attachments.map(a =>
        h('a', { class: 'button', href: `${apiBase}${base}/messages/${m.id}/attachments/${a.index}`, download: a.name }, `${a.name} (${size(a.size)})`))),
      m.meeting && invitation(ui, base, m),
      body, formatted && h('div', { class: 'actions' }, formatted));
  }

  function composer(d) {
    const to = addressField(ui, user.id, 'To', d.to, 'Separate addresses with commas.');
    const cc = addressField(ui, user.id, 'Cc', d.cc), bcc = addressField(ui, user.id, 'Bcc', d.bcc);
    const subject = input(d.subject);
    const files = h('input', { type: 'file', multiple: true });
    const rich = richEditor(ui, { initial: d.text, signature: api('GET', `/users/${user.id}/snippets`)
      .then(found => {
        const reply = d.replyTo || d.forward;
        return found.items.find(s => s.id === (reply ? found.choice.reply : found.choice.new))?.html
          ?? (found.company && (found.company.onReplies || !reply) ? found.company.html : null);
      }) });
    return panel(own ? 'New message' : `Write as ${user.email}`,
      !own && h('p', { class: 'warning-text' }, 'Recipients see this as coming from the mailbox owner.'),
      form(() => act(async () => {
        const attachments = await Promise.all([...files.files].map(async f => ({ name: f.name, data: await readFile(f, true) })));
        await api('POST', base + '/send', { to: to.input.value, cc: cc.input.value, bcc: bcc.input.value, subject: subject.value, ...rich.content(),
          replyTo: d.replyTo ?? null, forward: d.forward ?? null, attachments });
        draft = null;
      }, 'Message sent.'), 'Send',
      to.node, cc.node, bcc.node, field('Subject', subject), h('div', null, h('strong', null, 'Message'), rich.node),
      field('Attach files', files, d.carried?.length ? `The forwarded files are included: ${d.carried.join(', ')}` : null)),
      button('Discard', () => write(null)));
  }

  const rows = list.messages.map(m => {
    const subject = h('button', { type: 'button', class: 'link' + (m.read ? '' : ' unread'), onclick: () => open(m.id) }, m.subject || '(no subject)');
    return [m.flagged ? '⚑' : '', subject, folder?.type === 5 ? m.to : m.from, when(m.received), size(m.size)];
  });
  const page = step => { skip = Math.max(0, skip + step); refresh(); };

  return [
    panel('Folders', h('div', { class: 'actions' }, folders.map(f =>
      button(f.unread ? `${f.name} (${f.unread})` : f.name, () => { folderId = f.id; skip = 0; opened = null; query = ''; refresh(); },
        f.id === folder?.id ? 'primary' : null)),
      button('New message', () => write({}), null))),
    draft && composer(draft),
    message && reader(message),
    folder && panel(`${folder.name} — ${list.total} message(s)`,
      form(() => { query = search.value; skip = 0; refresh(); }, 'Search', field('Search this folder', search)),
      rows.length ? table(['', 'Subject', folder?.type === 5 ? 'To' : 'From', 'Date', 'Size'], rows) : h('p', { class: 'muted' }, 'No messages.'),
      h('div', { class: 'actions' },
        skip > 0 && button('Newer', () => page(-list.pageSize)),
        skip + list.pageSize < list.total && button('Older', () => page(list.pageSize))))
  ];
}

// The invitation in a message, with buttons to answer it.
export function invitation(ui, base, m) {
  const { h, api, act, button, when } = ui;
  const i = m.meeting;
  const answer = (value, done) => () => act(() => api('POST', `${base}/messages/${m.id}/respond`, { answer: value }), done);
  const day = iso => iso.slice(0, 10);
  return h('div', null, h('p', null, h('b', null, i.method === 'CANCEL' ? 'Meeting cancelled: ' : i.method === 'REPLY' ? 'Meeting reply: ' : 'Invitation: '),
    i.subject, ' — ', i.allDay ? `${day(i.start)} (all day)` : `${when(i.start)} to ${when(i.end)}`, i.location && `, ${i.location}`),
    i.canRespond && h('div', { class: 'actions' },
      button('Accept', answer('accept', 'Accepted. The organizer was told.'), 'primary'),
      button('Tentative', answer('tentative', 'Marked tentative. The organizer was told.')),
      button('Decline', answer('decline', 'Declined. The organizer was told.'), 'danger')));
}

// Opens a message the next time the view is drawn (used by search).
export function openMessage(user, folder, message) { shownFor = user.id; folderId = folder; opened = message; query = ''; skip = 0; draft = null; }

// The first day of the month shown by the calendar.
let month = new Date(new Date().getFullYear(), new Date().getMonth(), 1);

// Whether an event falls on a day. All-day events are whole UTC days; others use the browser's time zone.
// Simple repeats are expanded; changes to single occurrences made on a phone are not shown.
export function occursOn(event, day) {
  const utc = event.allDay;
  const part = (date, name) => date[(utc ? 'getUTC' : 'get') + name]();
  const dayNumber = date => Date.UTC(part(date, 'FullYear'), part(date, 'Month'), part(date, 'Date')) / 86400000;
  const start = new Date(event.start), end = new Date(new Date(event.end) - 1);
  const target = Date.UTC(day.getFullYear(), day.getMonth(), day.getDate()) / 86400000;
  const first = dayNumber(start), length = Math.max(0, dayNumber(end) - first);
  if (target < first) return false;
  if (target <= first + length) return true;
  switch (event.repeat) {
    case 'daily': return true;
    case 'weekly': return (target - first) % 7 <= length;
    case 'monthly': return day.getDate() === part(start, 'Date');
    case 'yearly': return day.getDate() === part(start, 'Date') && day.getMonth() === part(start, 'Month');
    default: return false;
  }
}

// A month grid of the given calendar items; "open" is called with an item that is clicked.
// A new appointment on a day: all of it, or half an hour at nine.
export const blank = (day, allDay) => {
  if (allDay) {
    // Whole days are written as dates, whatever the time zone.
    const date = d => `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}T00:00:00Z`;
    return { id: null, data: { start: date(day), end: date(new Date(day.getFullYear(), day.getMonth(), day.getDate() + 1)), allDay } };
  }
  const start = new Date(day.getFullYear(), day.getMonth(), day.getDate(), 9);
  return { id: null, data: { start: start.toISOString(), end: new Date(+start + 1800000).toISOString(), allDay } };
};

export function monthView(ui, items, open, redraw, itemMenu) {
  const { h, button, panel } = ui;
  const move = step => { month = new Date(month.getFullYear(), month.getMonth() + step, 1); redraw(); };
  const offset = (month.getDay() + 6) % 7; // weeks start on Monday
  const days = new Date(month.getFullYear(), month.getMonth() + 1, 0).getDate();
  const cells = [];
  for (let i = 0; i < offset; i++) cells.push(h('div', { class: 'day empty' }));
  for (let n = 1; n <= days; n++) {
    const day = new Date(month.getFullYear(), month.getMonth(), n);
    const today = day.toDateString() === new Date().toDateString();
    const create = () => open(blank(day, false));
    const cell = h('div', { class: today ? 'day today' : 'day', title: 'Double-click to add an appointment', ondblclick: create },
      h('span', { class: 'muted' }, String(n)),
      items.filter(item => occursOn(item.data, day)).map(item => {
        const node = h('button', { type: 'button', class: 'event cat-' + (item.data.category || 'none').toLowerCase().replace(/[^a-z]/g, ''), title: item.data.subject, onclick: () => open(item),
          ondblclick: e => e.stopPropagation() },
        (item.data.allDay ? '' : new Date(item.data.start).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' }) + ' ') + item.data.subject);
        if (itemMenu) node.menu = itemMenu(item);
        return node;
      }));
    if (itemMenu) cell.menu = () => [['New appointment on this day', create]];
    cells.push(cell);
  }
  return panel(month.toLocaleDateString([], { month: 'long', year: 'numeric' }),
    h('div', { class: 'actions' }, button('Previous', () => move(-1)), button('Next', () => move(1))),
    h('div', { class: 'month' }, ['Mon', 'Tue', 'Wed', 'Thu', 'Fri', 'Sat', 'Sun'].map(d => h('b', null, d)), cells));
}
