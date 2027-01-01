// Helpers shared by the administration pages and webmail. Plain ES modules, no framework and no build step.
//
// All text reaches the page through text nodes, never innerHTML: names, addresses and mail are untrusted.

// Creates an element. Keys starting "on" become event listeners, "class" sets the class, and other
// keys set DOM properties. Children may be strings, nodes, arrays, or false/null (ignored).
export function h(tag, props, ...children) {
  const node = document.createElement(tag);
  for (const [key, value] of Object.entries(props || {})) {
    if (key.startsWith('on')) node.addEventListener(key.slice(2), value);
    else if (key === 'class') node.className = value;
    else if (value !== false && value != null) node[key] = value;
  }
  node.append(...children.flat(Infinity).filter(c => c != null && c !== false));
  return node;
}

const banner = document.getElementById('message');

// Shows a status or error message below the header; empty text hides it.
export function say(text, isError) {
  banner.textContent = text;
  banner.className = isError ? 'error' : '';
  banner.hidden = !text;
}

// Calls the JSON API under "base". The custom header proves the request came from this page, and a 401
// means the session ended, so "signedOut" shows the sign-in screen.
// "extra" may add headers to a request.
export const client = (base, signedOut, extra = () => ({})) => async function api(method, path, body) {
  const response = await fetch(base + path, {
    method,
    headers: { 'X-Admin-Request': '1', ...extra(), ...(body ? { 'Content-Type': 'application/json' } : {}) },
    body: body ? JSON.stringify(body) : undefined
  });
  const data = response.headers.get('content-type')?.includes('json') ? await response.json() : null;
  if (response.status === 401 && path !== '/login') { await signedOut(); throw new Error('Please sign in again.'); }
  // A new password became required while signed in: the same way out shows the screen for it.
  if (data?.mustChange && !response.ok) { await signedOut(); throw new Error(data.error); }
  if (!response.ok) throw Object.assign(new Error(data?.error || `Request failed (${response.status})`), { data, status: response.status });
  return data;
};

// Runs an action and reports the outcome; "refresh" redraws the page afterwards.
export const actions = refresh => async function act(work, success, after = true) {
  try {
    say('');
    await work();
    if (after) await refresh();
    if (success) say(success);
  } catch (error) { say(error.message, true); }
};

// Form building blocks. Each returns an element.
export const button = (text, onclick, cls) => h('button', { type: 'button', class: cls, onclick }, text);
export const field = (label, input, help) => h('label', null, label, help && h('small', null, help), input);
export const check = (label, input) => h('label', { class: 'check' }, input, label);
export const input = (value, props) => h('input', { value: value ?? '', ...props });
export const box = checked => h('input', { type: 'checkbox', checked });
export const select = (options, value) => {
  const node = h('select', null, options.map(([v, text]) => h('option', { value: v }, text)));
  if (value != null) node.value = value;
  return node;
};
// "Stay logged in for" on the sign-in pages. The browser remembers the last choice.
export const stayChoices = [['30', '30 minutes without use'], ['60', '1 hour'], ['240', '4 hours'], ['480', '8 hours'], ['1440', '1 day'],
  ['10080', '7 days'], ['20160', '14 days'], ['43200', '30 days']];
// "max" is the longest the server allows, in minutes.
export function staySelect(max = 43200) {
  const choice = select(stayChoices.filter(([minutes]) => Number(minutes) <= max), '30');
  try { choice.value = localStorage.getItem('stay') || '30'; } catch { /* storage is switched off */ }
  if (!choice.value) choice.value = '30';
  choice.onchange = () => { try { localStorage.setItem('stay', choice.value); } catch { /* as above */ } };
  return choice;
}
export const panel = (title, ...children) => h('section', null, title && h('h2', null, title), ...children);
export const table = (heads, rows) => h('table', null, h('thead', null, h('tr', null, heads.map(t => h('th', null, t)))),
  h('tbody', null, rows.map(cells => h('tr', null, cells.map(c => h('td', null, c))))));
export const form = (submit, label, ...children) => h('form', { onsubmit: e => { e.preventDefault(); submit(); } },
  ...children, h('div', { class: 'actions' }, h('button', { class: 'primary' }, label)));
export const password = () => input('', { type: 'password', autocomplete: 'new-password', minLength: 8 });
export const when = iso => new Date(iso).toLocaleString();
export const size = bytes => bytes < 1048576 ? `${Math.ceil(bytes / 1024)} KB` : `${(bytes / 1048576).toFixed(1)} MB`;

// The contact details a mailbox can hold, in the order the forms show them.
export const profileFields = [['firstName', 'First name'], ['lastName', 'Last name'], ['jobTitle', 'Job title'], ['department', 'Department'],
  ['phone', 'Work phone'], ['mobile', 'Mobile'], ['fax', 'Fax'], ['office', 'Office'], ['street', 'Street address'], ['city', 'City'],
  ['state', 'State or province'], ['postalCode', 'Postal code'], ['country', 'Country']];

// A company logo, when one has been set.
// Every time zone the browser knows, after a first choice that means "none of my own".
export const zoneSelect = (value, none) => {
  const zones = ['UTC', ...Intl.supportedValuesOf('timeZone')];
  if (value && !zones.includes(value)) zones.push(value);
  return select([['', none], ...zones.map(zone => [zone, zone.replaceAll('_', ' ')])], value);
};

// A mailbox's own time zone, in webmail for its owner and on the administration page. Fills itself in once fetched.
export function timeZonePanel(api, act, id) {
  const holder = panel('Time zone', h('p', { class: 'muted' }, 'Loading…'));
  api('GET', `/users/${id}/timezone`).then(({ own, usual }) => {
    const zone = zoneSelect(own, usual ? `The server's default (${usual})` : 'Not set');
    holder.replaceChildren(h('h2', null, 'Time zone'),
      h('p', { class: 'muted' }, 'Used for the booking page, reminders and the times in mail from the server.'),
      form(() => act(() => api('PUT', `/users/${id}/timezone`, { zone: zone.value }), 'Time zone saved.'), 'Save time zone',
        field('Time zone', zone)));
  }).catch(error => say(error.message, true));
  return holder;
}

export const logoImage = (logo, cls) => logo && h('img', { class: cls, src: logo, alt: '' });

// Puts the logo before the title at the top of the page, or takes it away.
export function headerLogo(logo) {
  document.querySelector('header .logo')?.remove();
  if (logo) document.querySelector('header').prepend(logoImage(logo, 'logo'));
}

// Adds mail to a mailbox from .eml, .zip or .pst files. The file is sent as it is, so large ones are not held in memory.
export function importPanel(apiBase, userId, folders) {
  const files = h('input', { type: 'file', accept: '.eml,.zip,.pst', multiple: true, required: true });
  const folder = select([['', 'Keep the folders in the file'], ...folders.map(f => [String(f.id), f.name])], '');
  const status = h('p', { class: 'muted', role: 'status' });
  const start = h('button', { class: 'primary' }, 'Import');
  const send = async () => {
    const total = { imported: 0, duplicates: 0, skipped: 0, failed: 0 }, problems = [];
    start.disabled = true;
    say('');
    let done = 0;
    for (const file of files.files) {
      status.textContent = `Importing ${file.name} (${++done} of ${files.files.length}). Keep this page open.`;
      try {
        const query = new URLSearchParams({ name: file.name, ...(folder.value ? { folder: folder.value } : {}) });
        const response = await fetch(`${apiBase}/users/${userId}/import?${query}`,
          { method: 'POST', headers: { 'X-Admin-Request': '1', 'Content-Type': 'application/octet-stream' }, body: file });
        const data = response.headers.get('content-type')?.includes('json') ? await response.json() : null;
        if (!response.ok) throw new Error(data?.error || `Request failed (${response.status})`);
        for (const key of Object.keys(total)) total[key] += data[key];
        problems.push(...data.notes);
      } catch (error) { problems.push(`${file.name}: ${error.message}`); }
    }
    start.disabled = false;
    files.value = '';
    const extra = [total.duplicates && `${total.duplicates} already there`, total.skipped && `${total.skipped} not email`,
      total.failed && `${total.failed} could not be read`].filter(Boolean).join(', ');
    status.textContent = [`${total.imported} message(s) imported${extra ? ` (${extra})` : ''}.`, ...new Set(problems)].join(' ');
  };
  return panel('Import mail', h('p', { class: 'muted' },
    'Choose .eml files, a .zip of them, or an Outlook .pst file. Only email is imported from a .pst file; .ost files cannot be read.'),
    h('form', { onsubmit: e => { e.preventDefault(); send(); } }, field('Files', files), field('Into', folder),
      h('div', { class: 'actions' }, start)), status);
}

// Asks for a .vcf, .csv or .ics file and adds what it holds to a folder of contacts, appointments or tasks.
export function importItems(ui, folder) {
  const file = h('input', { type: 'file', accept: folder.kind === 'contacts' ? '.vcf,.csv' : '.ics' });
  file.addEventListener('change', async () => {
    const [chosen] = file.files;
    if (!chosen) return;
    let result;
    await ui.act(async () => {
      result = await ui.api('POST', `/folders/${folder.id}/import`, { name: chosen.name, data: await readFile(chosen, true) });
    });
    if (result) say([`${result.added} added`, result.duplicates && `${result.duplicates} already there`,
      result.failed && `${result.failed} could not be read`].filter(Boolean).join(', ') + '.');
  });
  file.click();
}

// Reads a chosen file as text, or as base64 for binary formats.
export const readFile = (file, asBase64) => new Promise((resolve, reject) => {
  const reader = new FileReader();
  reader.onload = () => resolve(asBase64 ? reader.result.split(',')[1] : reader.result);
  reader.onerror = () => reject(new Error('Could not read the file.'));
  if (asBase64) reader.readAsDataURL(file); else reader.readAsText(file);
});
