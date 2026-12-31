// Contacts, calendars, tasks and notes of one mailbox, used by the administration pages and webmail.
import { calendarView } from './calendar.js';
import { importItems } from './ui.js';

let shownFor = null;
let chosen = null;  // folder id being viewed
let editing = null; // item being edited, or { id: null } for a new one

const contactFields = [['firstName', 'First name'], ['lastName', 'Last name'], ['company', 'Company'], ['jobTitle', 'Job title'],
  ['email', 'Email', 'email'], ['email2', 'Second email', 'email'], ['mobile', 'Mobile'], ['businessPhone', 'Work phone'],
  ['homePhone', 'Home phone'], ['street', 'Street'], ['city', 'City'], ['state', 'State or region'], ['postalCode', 'Postal code'],
  ['country', 'Country'], ['birthday', 'Birthday', 'date']];

const pad = n => String(n).padStart(2, '0');
const localInput = d => `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}T${pad(d.getHours())}:${pad(d.getMinutes())}`;
const addDays = (iso, days) => { const d = new Date(iso); d.setUTCDate(d.getUTCDate() + days); return d.toISOString(); };

// The folders of one mailbox and what is in the chosen one.
export async function pimView(ui, user) {
  const { h, api, act, say, button, field, input, select, panel, table, form, show, when } = ui;
  if (shownFor !== user.id) { shownFor = user.id; chosen = null; editing = null; }
  const base = `/users/${user.id}`;
  const folders = await api('GET', base + '/folders');
  if (!folders.length) return [panel(null, h('p', { class: 'muted' }, 'No calendars or contact lists are available.'))];
  const folder = folders.find(f => f.id === chosen) ?? folders[0];
  chosen = folder.id;
  const items = await api('GET', `/folders/${folder.id}/items`);
  const kind = folder.kind, calendar = kind === 'calendar';
  const name = input('', { required: true }), type = select([['calendar', 'Calendar'], ['contacts', 'Contact list'], ['tasks', 'Task list'], ['notes', 'Notes folder']], 'calendar');
  const open = item => { editing = item; say(''); show('data'); };
  const remove = item => confirm('Delete this item? Phones remove it too.') &&
    act(() => api('DELETE', `/folders/${folder.id}/items/${item.id}`), 'Deleted.');

  const label = d => itemLabel(kind, d);
  const noun = { calendar: 'event', contacts: 'contact', tasks: 'task', notes: 'note' }[kind];
  const summary = d => itemSummary(ui, kind, d);
  items.sort((a, b) => calendar ? a.data.start.localeCompare(b.data.start) : String(label(a.data)).localeCompare(String(label(b.data))));

  return [
    panel('Folders', h('div', { class: 'actions' }, folders.map(f =>
      button(`${f.name} (${f.items})`, () => { chosen = f.id; editing = null; show('data'); }, f.id === folder.id ? 'primary' : null))),
      !folder.standard && !ui.shared && h('div', { class: 'actions' }, button(`Delete "${folder.name}"`, () =>
        confirm(`Delete "${folder.name}" and everything in it?`) && act(async () => { await api('DELETE', `${base}/folders/${folder.id}`); chosen = null; }, 'Folder deleted.'), 'danger')),
      !ui.shared && h('details', null, h('summary', null, 'Add a folder'),
        form(() => act(() => api('POST', base + '/folders', { name: name.value, kind: type.value }), 'Folder created.'), 'Create',
          field('Name', name), field('Type', type)))),
    editing && itemEditor(ui, folder, editing),
    calendar && calendarView(ui, items, open, () => show('data')),
    panel(folder.name,
      h('div', { class: 'actions' }, button(`New ${noun}`, () => open({ id: null, data: {} }), 'primary'),
        kind !== 'notes' && button('Import…', () => importItems(ui, folder))),
      items.length > 0 && field('Filter', h('input', { type: 'search', oninput: e => {
        const words = e.target.value.toLowerCase();
        e.target.closest('section').querySelectorAll('tbody tr').forEach(row => row.hidden = !row.textContent.toLowerCase().includes(words));
      } })),
      items.length ? table([kind === 'contacts' ? 'Name' : 'Title', calendar ? 'When' : 'Details', ''], items.map(item => [label(item.data), summary(item.data),
        h('div', { class: 'actions' }, button('Edit', () => open(item)), button('Delete', () => remove(item), 'danger'))]))
        : h('p', { class: 'muted' }, 'Nothing here yet.'))
  ];
}

// The calendar followed from elsewhere, and the link by which others may read this one.
export function feedPanel(ui, base, folder, { subscriptions, publications }) {
  const { h, api, act, button, field, input, box, check, panel, form } = ui;
  const followed = subscriptions.find(s => s.folderId === folder.id);
  const shared = publications.find(p => p.folderId === folder.id);
  const at = `${base}/calendars/${folder.id}`;
  const name = input('', { required: true }), url = input('', { required: true, placeholder: 'https://… or webcal://…' });
  const busy = box(shared?.busyOnly ?? false);
  const publish = () => act(() => api('POST', at + '/publish', { busyOnly: busy.checked }), 'Link made.');
  const link = shared && new URL(shared.path, location.origin).href;
  return panel('Calendar links',
    followed && h('div', null,
      h('p', { class: 'muted' }, `Follows ${followed.url}. It is read again every few hours, and changes made here are overwritten.`),
      followed.error && h('p', { class: 'danger-text' }, followed.error),
      h('div', { class: 'actions' }, button('Read it again now', () => act(() => api('POST', at + '/refresh'), 'Read.')))),
    h('h3', null, 'Add a calendar from a web address'),
    form(() => act(async () => {
        const made = await api('POST', base + '/calendars', { name: name.value, url: url.value });
        if (made.error) throw new Error(`The calendar was added but could not be read: ${made.error}`);
      }, 'Calendar added.'), 'Add', field('Name', name), field('Address', url, 'For example a public holiday or sports calendar.')),
    h('h3', null, `Share "${folder.name}" by link`),
    h('div', null,
      shared && field('Anyone with this link can read the calendar', input(link, { readOnly: true, onfocus: e => e.target.select() })),
      check('Show only when I am busy, not what for', busy),
      h('div', { class: 'actions' }, button(shared ? 'Make a new link' : 'Make a link', publish),
        shared && button('Stop sharing', () => act(() => api('DELETE', at + '/publish'), 'No longer shared.'), 'danger'))));
}

// The page where people outside can pick a free time.
export function bookingPanel(ui, base, { page, zone: chosen }) {
  const { h, api, act, field, input, box, check, panel, form } = ui;
  const clock = minutes => `${pad(Math.floor(minutes / 60) % 24)}:${pad(minutes % 60)}`;
  const minutesOf = text => { const [hours, minutes] = text.split(':').map(Number); return hours * 60 + minutes; };
  const enabled = box(page?.enabled ?? false);
  const slug = input(page?.slug ?? (ui.userEmail ?? '').split('@')[0].toLowerCase().replace(/[^a-z0-9-]/g, '-'), { required: true });
  const title = input(page?.title ?? 'Meeting', { required: true });
  const weekdays = ['Sunday', 'Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday'];
  const days = weekdays.map((_, i) => box(((page?.days ?? 62) & (1 << i)) !== 0));
  const from = input(clock(page?.from ?? 540), { type: 'time', required: true }), to = input(clock(page?.to ?? 1020), { type: 'time', required: true });
  const length = input(page?.minutes ?? 30, { type: 'number', min: 10, max: 480 }), ahead = input(page?.ahead ?? 14, { type: 'number', min: 1, max: 90 });
  const zone = chosen || (page?.timeZone ?? Intl.DateTimeFormat().resolvedOptions().timeZone);
  const save = () => act(() => api('PUT', base + '/booking', {
    enabled: enabled.checked, slug: slug.value, title: title.value, days: days.reduce((sum, d, i) => sum | (d.checked ? 1 << i : 0), 0),
    from: minutesOf(from.value), to: minutesOf(to.value), minutes: Number(length.value), ahead: Number(ahead.value), timeZone: zone
  }), 'Booking page saved.');
  const link = page?.enabled && new URL(`/book/${page.slug}`, location.origin).href;
  return panel('Booking page', h('p', { class: 'muted' }, 'People outside pick a free time, which is put in your calendar and they are invited.'),
    link && field('Give people this address', input(link, { readOnly: true, onfocus: e => e.target.select() })),
    form(save, 'Save', check('The page is open', enabled), field('Address ending', slug), field('What is booked', title),
      h('fieldset', null, h('legend', null, 'Days'), days.map((d, i) => check(weekdays[i], d))),
      field('From', from), field('To', to), field('Minutes each', length), field('Days ahead', ahead),
      h('p', { class: 'muted' }, `Times are ${zone}. Anything marked busy in your calendars is not offered. The zone is set under Settings, General.`)));
}

function saveItem(ui, folder, item, data) {
  const { api, act } = ui;
  const path = `/folders/${folder.id}/items` + (item.id ? `/${item.id}` : '');
  return act(async () => { await api(item.id ? 'PUT' : 'POST', path, data); editing = null; ui.closed?.(); }, 'Saved.');
}

const cancelEdit = ui => ui.button('Cancel', () => { editing = null; ui.closed?.(); ui.show('data'); });

export const itemLabel = (kind, d) => kind === 'contacts' ? [d.lastName, d.firstName].filter(Boolean).join(', ') || d.company || d.email || '(no name)'
  : d.subject || '(no title)';

export const itemSummary = (ui, kind, d) => kind === 'calendar'
  ? (d.allDay ? d.start.slice(0, 10) + ' (all day)' : ui.when(d.start)) + (d.repeat === 'none' ? '' : `, repeats ${d.repeat}`)
  : kind === 'tasks' ? [d.complete ? 'Done' : 'Open', d.dueDate && `due ${d.dueDate}`, d.importance === 2 && 'important'].filter(Boolean).join(', ')
  : kind === 'notes' ? (d.text ?? '').slice(0, 80)
  : [d.email, d.mobile || d.businessPhone || d.homePhone].filter(Boolean).join(', ');

// The form for a new or existing item of a folder.
export const itemEditor = (ui, folder, item) =>
  ({ calendar: eventEditor, contacts: contactEditor, tasks: taskEditor, notes: noteEditor })[folder.kind](ui, folder, item);

export { contactFields };

// Opens an item the next time the view is drawn (used by search).
export function openItem(user, folderId, item) { shownFor = user.id; chosen = folderId; editing = item; }

// The contact form; item.id is null for a new contact.
function contactEditor(ui, folder, item) {
  const { h, field, input, panel, form } = ui;
  const controls = contactFields.map(([key, title, type]) => [key, title, input(item.data[key], { type: type ?? 'text' })]);
  const notes = h('textarea', { rows: 3, value: item.data.notes ?? '' });
  return panel(item.id ? 'Edit contact' : 'New contact',
    form(() => saveItem(ui, folder, item, { ...Object.fromEntries(controls.map(([key, , c]) => [key, c.value])), notes: notes.value }), 'Save contact',
      controls.map(([, title, control]) => field(title, control)), field('Notes', notes)), cancelEdit(ui));
}

// The event form. Times are entered in the browser's time zone, which is sent along so the server can
// describe it to phones; that keeps repeating events at the same wall-clock time across daylight saving.
function eventEditor(ui, folder, item) {
  const { h, api, field, input, box, button, check, select, panel, form } = ui;
  const d = item.data;
  const nextHour = new Date(Math.ceil(Date.now() / 3600000) * 3600000);
  const start = d.start ? new Date(d.start) : nextHour, end = d.end ? new Date(d.end) : new Date(+nextHour + 3600000);
  const title = input(d.subject, { required: true }), place = input(d.location);
  const allDay = box(d.allDay);
  const from = input(localInput(start), { type: 'datetime-local', required: true }), to = input(localInput(end), { type: 'datetime-local', required: true });
  // All-day events are edited as whole days; the stored end is the day after the last one.
  const fromDay = input(d.allDay ? d.start.slice(0, 10) : localInput(start).slice(0, 10), { type: 'date' });
  const toDay = input(d.allDay ? addDays(d.end, -1).slice(0, 10) : localInput(start).slice(0, 10), { type: 'date' });
  const reminder = input(d.reminderMinutes ?? 15, { type: 'number', min: 0 });
  const repeats = [['none', 'Does not repeat'], ['daily', 'Daily'], ['weekly', 'Weekly'], ['monthly', 'Monthly'], ['yearly', 'Yearly']];
  if (d.repeat === 'custom') repeats.push(['custom', 'Keep the pattern set on the device']);
  const repeat = select(repeats, d.repeat ?? 'none');
  const notes = h('textarea', { rows: 3, value: d.notes ?? '' });
  const colours = ['Red', 'Orange', 'Yellow', 'Green', 'Blue', 'Purple'];
  // A category made on a device is offered as it is, so that saving does not lose it.
  const category = select([['', 'None'], ...[...colours, ...d.category && !colours.includes(d.category) ? [d.category] : []].map(c => [c, c])], d.category ?? '');
  // Guests are invited in the owner's name, so only the owner's own calendar, and their own meetings, offer it.
  const organizing = folder.own !== false && (!d.organizer || d.organizer.toLowerCase() === ui.userEmail?.toLowerCase());
  const others = (d.attendees ?? []).filter(a => a.toLowerCase() !== ui.userEmail?.toLowerCase());
  const guests = input(others.join(', '), { placeholder: 'Email addresses, separated by commas', autocomplete: 'off' });
  const addresses = () => guests.value.split(/[,;]/).map(a => a.replace(/^.*<|>.*$/g, '').trim()).filter(Boolean);
  const freeness = h('div', { class: 'freebusy', role: 'status' });
  // Shows when the people here are taken on the day of the meeting.
  const availability = async () => {
    const day = new Date(allDay.checked ? `${fromDay.value}T00:00` : from.value);
    if (!addresses().length || Number.isNaN(+day)) return freeness.replaceChildren(h('p', { class: 'muted' }, 'Add guests and a start time first.'));
    const begin = new Date(day.getFullYear(), day.getMonth(), day.getDate()), end = new Date(+begin + 86400000);
    try {
      const people = await api('GET', `/users/${ui.userId}/freebusy?who=${encodeURIComponent(addresses().join(','))}&from=${begin.toISOString()}&to=${end.toISOString()}`);
      const wanted = allDay.checked ? [begin, end] : [new Date(from.value), new Date(to.value)];
      const time = value => new Date(value).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' });
      freeness.replaceChildren(h('p', { class: 'muted' }, `On ${begin.toLocaleDateString()}:`), h('ul', null, people.map(p => {
        const clash = p.busy.some(b => new Date(b.start) < wanted[1] && new Date(b.end) > wanted[0]);
        return h('li', null, h('b', null, p.address), ': ', !p.known ? 'not on this server, so their time is not known'
          : !p.busy.length ? 'free all day'
          : h('span', { class: clash ? 'danger-text' : 'ok-text' }, `${clash ? 'busy then' : 'free then'}; taken ${p.busy.map(b => `${time(b.start)}–${time(b.end)}`).join(', ')}`));
      })));
    } catch (error) { freeness.replaceChildren(h('p', { class: 'danger-text' }, error.message)); }
  };
  // Looked up again whenever the guests or the time change.
  if (organizing) for (const control of [guests, from, to, fromDay, allDay])
    control.addEventListener('change', () => addresses().length ? availability() : freeness.replaceChildren());
  const answers = (d.attendees ?? []).map((a, i) => `${a}: ${d.answers?.[i] ?? 'no answer'}`);
  const meeting = organizing
    ? h('fieldset', null, h('legend', null, 'Meeting'),
      field('Invite', guests, 'Invitations are sent when you save, and again when you save changes.'),
      answers.length > 0 && h('p', { class: 'muted' }, answers.join('; ')),
      h('div', { class: 'actions' }, button('Check when they are free', availability)), freeness)
    : d.organizer && h('p', { class: 'muted' }, `Meeting arranged by ${d.organizer}.`);
  const timed = h('div', null, field('Starts', from), field('Ends', to));
  const days = h('div', null, field('First day', fromDay), field('Last day', toDay));
  const toggle = () => { timed.hidden = allDay.checked; days.hidden = !allDay.checked; from.required = to.required = !allDay.checked; };
  allDay.addEventListener('change', toggle);
  toggle();
  const values = () => ({
    subject: title.value, location: place.value, allDay: allDay.checked,
    start: allDay.checked ? `${fromDay.value}T00:00:00Z` : new Date(from.value).toISOString(),
    end: allDay.checked ? addDays(`${toDay.value}T00:00:00Z`, 1) : new Date(to.value).toISOString(),
    timeZone: Intl.DateTimeFormat().resolvedOptions().timeZone,
    reminderMinutes: reminder.value === '' ? null : Number(reminder.value), repeat: repeat.value, notes: notes.value,
    category: category.value,
    ...(organizing ? { attendees: addresses() } : {})
  });
  const node = panel(item.id ? 'Edit event' : 'New event', form(() => saveItem(ui, folder, item, values()), 'Save event', field('Title', title), field('Location', place), check('All day', allDay), timed, days,
  field('Repeats', repeat), field('Reminder (minutes before)', reminder, 'Empty for none.'), meeting, field('Category', category), field('Notes', notes)), cancelEdit(ui));
  // What has been entered so far, for carrying on in another window.
  node.values = values;
  return node;
}

function taskEditor(ui, folder, item) {
  const { h, field, input, box, check, select, panel, form } = ui;
  const d = item.data;
  const title = input(d.subject, { required: true }), due = input(d.dueDate, { type: 'date' });
  const importance = select([['0', 'Low'], ['1', 'Normal'], ['2', 'High']], String(d.importance ?? 1));
  const done = box(d.complete);
  const notes = h('textarea', { rows: 3, value: d.notes ?? '' });
  return panel(item.id ? 'Edit task' : 'New task', form(() => saveItem(ui, folder, item, {
    subject: title.value, dueDate: due.value || null, importance: Number(importance.value), complete: done.checked, notes: notes.value
  }), 'Save task', field('Title', title), field('Due', due), field('Importance', importance), check('Completed', done), field('Notes', notes)),
  cancelEdit(ui));
}

function noteEditor(ui, folder, item) {
  const { h, field, input, panel, form } = ui;
  const title = input(item.data.subject, { required: true });
  const text = h('textarea', { rows: 10, value: item.data.text ?? '' });
  return panel(item.id ? 'Edit note' : 'New note',
    form(() => saveItem(ui, folder, item, { subject: title.value, text: text.value }), 'Save note', field('Title', title), field('Text', text)),
    cancelEdit(ui));
}
