// Webmail for mailbox owners. Sign-in always needs a second factor.
//
// Layout: a title bar with search, a ribbon of commands, then folders (every mailbox you may open, by address),
// a list and a reading pane, and the module switcher. All text reaches the page through text nodes, never
// innerHTML. A message being written can also sit in a panel in the corner, or in a window of its own.
import { invitation } from './mailbox.js';
import { calendarView } from './calendar.js';
import { composer } from './composer.js';
import { passkeyButton, passkeyPanel } from './passkeys.js';
import { itemEditor, itemLabel, itemSummary, contactFields, feedPanel, bookingPanel } from './pim.js';
import { personalView } from './personal.js';
import { h, say, client, actions, button, field, check, input, box, select, panel, table, form, password, when, size, readFile, importPanel, importItems, profileFields, logoImage, headerLogo, timeZonePanel, staySelect } from './ui.js';
import { clean } from './compose.js';
import { isDark, applyTheme, watchTheme, appearancePanel, setSiteStyle, icon, tool, avatar, nothing, pane, showMenu, closeMenu, tabs } from './frame.js';

watchTheme(() => { if (me) chrome(); });

const byId = id => document.getElementById(id);
const main = byId('main'), nav = byId('nav'), ribbon = byId('ribbon'), searchBar = byId('search'), tools = byId('tools'), title = byId('title');

// ---- choices kept in this browser ----

const prefs = { asked: false, undo: 30, pane: 'right', compact: false, conversations: false, notify: false, folders: 0, list: 0, height: 0 };
try { Object.assign(prefs, JSON.parse(localStorage.getItem('webmail-prefs') ?? '{}')); } catch { /* start with the defaults */ }
function savePrefs() {
  try { localStorage.setItem('webmail-prefs', JSON.stringify(prefs)); } catch { /* private windows may refuse */ }
}
// Seconds a sent message waits so that it can be taken back.
const undoSeconds = () => Math.min(120, Math.max(0, Math.round(Number(prefs.undo) || 0)));

const modules = { mail: 'Mail', calendar: 'Calendar', contacts: 'People', tasks: 'Tasks', notes: 'Notes', settings: 'Settings' };
const fresh = () => ({ module: 'mail', at: {}, open: new Set(), message: null, draft: null, item: null, editing: null,
  query: '', skip: 0, found: null, adding: false, extra: null, checked: new Set(), anchor: null, expanded: new Set(), formatted: null });

let me = null;          // the signed-in person
let longestStay; // the longest "Stay logged in" the server allows
let offerReset = false; // whether a forgotten password can be reset by email
let mailboxes = [];     // their own mailbox first, then those shared with them
let state = fresh();
let drawing = 0;        // only the newest render may touch the page
let quiet = false;      // set while the page looks for new mail by itself
let drafts = 0;         // numbers the messages being written
let view = null;        // the mail list on screen, for the keyboard and the right-click menu

// A message opened in its own window shows only the form.
// So does an appointment moved to one.
const eventWindow = location.hash === '#event';
const popup = eventWindow || location.hash.startsWith('#compose=');

const api = client('/mail/api', () => start(), () => quiet ? { 'X-Background': '1' } : {});
const act = actions(() => render());
const ui = {
  h, api, apiBase: '/mail/api', own: true, shared: false, password, act, say, button, field, input, box, check, select, panel, table,
  form, show: () => render(), when, size, readFile,
  closed: () => { if (eventWindow) return closeEventWindow(); state.editing = null; },
  get userId() { return me?.id; },
  get userEmail() { return me?.email; }
};

const go = changes => { say(''); Object.assign(state, changes); return render(); };

// ---- the installed app ----

// Running in its own window, as installed from the browser. It may stay signed in.
const installedApp = new URLSearchParams(location.search).has('app') || matchMedia('(display-mode: standalone)').matches;
let installOffer = null;   // the browser's offer to install, kept until the person asks for it
let worker = null;         // the service worker, where the browser allows one
addEventListener('beforeinstallprompt', e => { e.preventDefault(); installOffer = e; if (me && !popup) chrome(); });
addEventListener('appinstalled', () => { installOffer = null; if (me && !popup) chrome(); });
// Browsers refuse this unless the certificate is trusted; everything but installing still works then.
const registered = navigator.serviceWorker?.register('/mail/sw.js', { scope: '/mail' })
  .then(r => { worker = r; return r; }).catch(() => null) ?? Promise.resolve(null);

async function install() {
  if (!installOffer) return say('Use the browser menu: "Install this site as an app", or "Add to Home screen" on a phone.');
  await installOffer.prompt();
  installOffer = null;
  chrome();
}

// ---- desktop notifications ----

const canNotify = () => prefs.notify && window.Notification?.permission === 'granted';

function notify(title, body, tag) {
  if (!canNotify()) return;
  const options = { body, tag, icon: '/mail/icon-192.png' };
  if (worker?.active) return void worker.showNotification(title, options);
  try {
    const note = new Notification(title, options);
    note.onclick = () => { focus(); note.close(); };
  } catch { /* some phones only allow them from a service worker */ }
}

async function allowNotifications() {
  const granted = await Notification.requestPermission() === 'granted';
  prefs.notify = granted;
  prefs.asked = true;
  document.getElementById('offer')?.remove();
  savePrefs();
  if (!granted) say('The browser did not allow notifications. Change that in its settings for this site.', true);
  else subscribePush().catch(() => {});
  return granted;
}

// Asked once, with a button: browsers only show their own question after a click.
function offerNotifications() {
  if (!window.Notification || Notification.permission !== 'default' || prefs.asked) return;
  const close = () => card.remove();
  const card = note('Desktop notifications', 'Be told about new mail and reminders, even when this window is behind others.',
    button('Turn on', async () => { close(); await allowNotifications(); }, 'primary'),
    button('Not now', () => { prefs.asked = true; savePrefs(); close(); }));
  card.id = 'offer';
}

// ---- notifications while webmail is closed ----

const keyText = buffer => btoa(String.fromCharCode(...new Uint8Array(buffer))).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');

// Asks the browser to take notifications from this server, and tells the server where to send them. Where a
// browser cannot, notifications still come while webmail is open.
async function subscribePush() {
  if (!me || !await registered || !window.PushManager) return false;
  const { allowed, key } = await api('GET', `/users/${me.id}/push`);
  if (!allowed) return false;
  try {
    const { pushManager } = await navigator.serviceWorker.ready;
    let subscription = await pushManager.getSubscription();
    // Tied to the key of another server, or one since replaced.
    if (subscription && keyText(subscription.options.applicationServerKey) !== key) {
      await subscription.unsubscribe();
      subscription = null;
    }
    subscription ??= await pushManager.subscribe({ userVisibleOnly: true,
      applicationServerKey: Uint8Array.from(atob(key.replace(/-/g, '+').replace(/_/g, '/')), c => c.charCodeAt(0)) });
    const { endpoint, keys } = subscription.toJSON();
    await api('POST', `/users/${me.id}/push`, { endpoint, p256dh: keys.p256dh, auth: keys.auth, offsetMinutes: -new Date().getTimezoneOffset() });
    return true;
  } catch { return false; }
}

async function unsubscribePush() {
  if (!me || !await registered || !window.PushManager) return;
  try {
    const subscription = await (await navigator.serviceWorker.ready).pushManager.getSubscription();
    if (!subscription) return;
    await api('DELETE', `/users/${me.id}/push?endpoint=${encodeURIComponent(subscription.endpoint)}`);
    await subscription.unsubscribe();
  } catch { /* the server drops it when the service says it is gone */ }
}

// A card in the corner that stays until it is answered.
function note(heading, text, ...buttons) {
  let stack = document.getElementById('notes');
  if (!stack) document.body.append(stack = h('div', { id: 'notes', role: 'status' }));
  const card = h('div', { class: 'note' }, h('strong', null, heading), h('p', null, text), h('div', { class: 'actions' }, buttons));
  stack.append(card);
  return card;
}

// ---- reminders ----

const reminded = () => { try { return JSON.parse(localStorage.getItem('webmail-reminded') ?? '[]'); } catch { return []; } };

function showReminder(r) {
  const text = [r.start && when(r.start), r.detail].filter(Boolean).join(' — ');
  notify(r.title || 'Reminder', text, r.key);
  const card = note(r.title || 'Reminder', text,
    button('Dismiss', () => card.remove(), 'primary'),
    button('Again in 5 minutes', () => { card.remove(); setTimeout(() => me && showReminder(r), 300000); }));
}

async function checkReminders() {
  const now = new Date();
  const today = `${now.getFullYear()}-${String(now.getMonth() + 1).padStart(2, '0')}-${String(now.getDate()).padStart(2, '0')}`;
  const due = await api('GET', `/users/${me.id}/reminders?today=${today}`);
  const seen = reminded(), fresh = due.filter(r => !seen.includes(r.key));
  if (!fresh.length) return;
  try { localStorage.setItem('webmail-reminded', JSON.stringify([...seen, ...fresh.map(r => r.key)].slice(-300))); } catch { /* shown again next time */ }
  fresh.forEach(showReminder);
}

// ---- signing in ----

// What the site is called, as set by the administrator.
let brand = { siteName: '', company: '' };
const siteName = () => brand.siteName || 'RJLP-Mail';

async function start() {
  const session = await (await fetch('/mail/api/session')).json();
  me = session.user;
  brand = session.organization ?? brand;
  setSiteStyle(brand.appearance);
  offerReset = !!session.reset;
  longestStay = session.maxStay;
  ssoLink = session.sso;
  headerLogo(brand.logo);
  // The app asks for its own long sign-in, even if this browser already has an ordinary one.
  if (!me || installedApp && !popup && session.appAllowed && !session.app) return signIn();
  // Before anything is asked for: until the password is changed, everything else is refused.
  if (session.mustChange) return renewPassword();
  const shared = (await api('GET', '/mailboxes')).filter(s => s.mail > 0 || s.pim > 0 || s.sendAs);
  mailboxes = [{ ...me, own: true, mail: 2, pim: 2, calendar: 2, contacts: 2, tasks: 2, notes: 2, sendAs: true, aliases: session.aliases ?? [] }, ...shared];
  state = fresh();
  state.open.add(me.id);
  document.body.classList.remove('signed-out');
  if (popup) return startPopup();
  chrome();
  inboxSeen = null;
  await render();
  offerNotifications();
  if (canNotify()) subscribePush().catch(() => {});
  poll();
}

function signedOut() {
  me = null;
  drawing++;
  document.body.classList.add('signed-out');
  nav.replaceChildren();
  ribbon.replaceChildren();
  searchBar.replaceChildren();
  tools.replaceChildren();
  title.textContent = siteName();
  document.title = siteName();
  document.getElementById('dock')?.remove();
  document.getElementById('compose-window')?.remove();
  for (const under of [ribbon, main, nav]) under.inert = false;
  document.getElementById('notes')?.remove();
  closeMenu();
}

// A new password is wanted before anything else.
function renewPassword() {
  signedOut();
  const current = input('', { type: 'password', required: true, autocomplete: 'current-password' });
  const next = password(), again = password();
  next.required = again.required = true;
  main.replaceChildren(h('h1', null, 'Choose a new password'), panel(null,
    h('p', { class: 'muted' }, 'Your administrator asks you to change your password. Afterwards, update it in your phones and mail programs.'),
    form(async () => {
      if (next.value !== again.value) return say('The two new passwords are not the same.', true);
      try {
        say('');
        await api('POST', '/password', { current: current.value, password: next.value });
        await start();
      } catch (error) { say(error.message, true); }
    }, 'Change password', field('Current password', current), field('New password', next), field('New password again', again))),
  button('Sign out', async () => { await api('POST', '/logout'); signIn(); }));
}

let ssoLink;

function signIn() {
  signedOut();
  const email = input('', { type: 'email', required: true, autocomplete: 'username' });
  const secret = input('', { type: 'password', required: true, autocomplete: 'current-password' });
  const code = input('', { autocomplete: 'one-time-code' });
  const codeField = field('Authenticator code', code, 'Six digits from your app, or one of your recovery codes.');
  codeField.hidden = true;
  const stay = staySelect(longestStay);
  const submit = async () => {
    try {
      say('');
      const result = await api('POST', '/login', { email: email.value, password: secret.value, code: code.value, app: installedApp,
        stay: Number(stay.value) });
      if (result.setup) setUp(result.setup, Number(stay.value));
      else await start();
    } catch (error) {
      if (error.data?.totpRequired) { codeField.hidden = false; code.required = true; code.focus(); }
      say(error.message, !error.data?.totpRequired);
    }
  };
  main.replaceChildren(h('h1', null, 'Sign in'), panel(null,
    logoImage(brand.logo, 'logo-preview'), brand.company && h('p', { class: 'muted' }, brand.company),
    installedApp && h('p', { class: 'muted' }, 'This app stays signed in on this computer until you sign out. Only do this on your own device.'),
    form(submit, 'Sign in', field('Email address', email), field('Password', secret), codeField,
      // The installed app stays signed in anyway.
      !installedApp && field('Stay logged in for:', stay)),
    h('div', { class: 'actions' }, ssoLink && h('a', { class: 'button', href: '/mail/api/oidc/start',
      onclick: e => { e.currentTarget.href = `/mail/api/oidc/start?stay=${stay.value}`; } }, ssoLink),
      passkeyButton(api, start, () => installedApp ? '?app=1' : `?stay=${stay.value}`)),
    offerReset && h('p', null, h('a', { href: '/reset', target: '_blank' }, 'Forgot your password?'))));
}

// First sign-in: add this account to an authenticator app and prove it works.
function setUp(setup, stay) {
  const code = input('', { required: true, autocomplete: 'one-time-code', inputMode: 'numeric' });
  const submit = async () => {
    try {
      say('');
      const result = await api('POST', '/setup', { token: setup.token, code: code.value, app: installedApp, stay });
      main.replaceChildren(h('h1', null, 'Save your recovery codes'), panel(null,
        h('p', { class: 'warning-text' }, 'Each code works once if you lose your phone. They are not shown again.'),
        h('pre', { class: 'mail' }, result.recoveryCodes.join('\n')),
        h('div', { class: 'actions' }, button('I have saved them', start, 'primary'))));
    } catch (error) {
      if (error.status === 410) signIn();
      say(error.message, true);
    }
  };
  const skip = async () => {
    try {
      say('');
      await api('POST', '/setup/skip', { token: setup.token, stay });
      await start();
    } catch (error) {
      if (error.status === 410) signIn();
      say(error.message, true);
    }
  };
  main.replaceChildren(h('h1', null, 'Set up two-factor sign-in'), panel(null,
    h('p', { class: 'warning-text' }, setup.remaining
      ? `You can skip this now and ${setup.remaining} more time(s). After that an administrator has to reset your account.`
      : 'This is your last chance. If you skip now, an administrator has to reset your account before you can sign in again.'),
    h('p', null, '1. In Authy, Google Authenticator or Microsoft Authenticator, add an account and scan this code.'),
    h('img', { class: 'qr', src: setup.qr, alt: 'QR code for the authenticator app' }),
    h('p', { class: 'muted' }, 'Cannot scan it? Enter this key by hand: ', h('code', { class: 'secret' }, setup.secret)),
    h('p', null, '2. Enter the code the app now shows.'),
    form(submit, 'Turn on', field('Code', code)),
    h('div', { class: 'actions' }, button('Skip for now', skip), button('Cancel', signIn))));
}

// ---- the frame: title bar, search, module switcher ----

function chrome() {
  const words = input('', { type: 'search', placeholder: 'Search mail, calendar, people, tasks and notes', ariaLabel: 'Search everything' });
  searchBar.replaceChildren(h('form', { onsubmit: e => { e.preventDefault(); search(words.value); } }, words, h('button', null, 'Search')));
  const night = isDark();
  tools.replaceChildren(
    tool(night ? 'sun' : 'moon', night ? 'Light' : 'Dark', () => { applyTheme(night ? 'light' : 'dark'); chrome(); if (state.module === 'settings') render(); }),
    !installedApp && installOffer ? tool('save', 'Install app', install) : '',
    tool('settings', 'Settings', () => go({ module: 'settings' })),
    tool('signOut', 'Sign out', () => act(async () => { await unsubscribePush(); await api('POST', '/logout'); await start(); }, '', false)));
}

async function search(words) {
  if (words.trim().length < 2) return say('Enter at least two characters.', true);
  try {
    say('');
    const hits = await api('GET', `/search?q=${encodeURIComponent(words.trim())}`);
    await go({ module: 'search', found: { words: words.trim(), hits } });
  } catch (error) { say(error.message, true); }
}

async function render() {
  if (!me || popup) return;
  const turn = ++drawing;
  title.textContent = [brand.siteName, `${modules[state.module] ?? 'Search'} - ${me.email}`].filter(Boolean).join(' · ');
  nav.replaceChildren(...Object.entries(modules).filter(([key]) => key !== 'settings').map(([key, name]) =>
    h('button', { type: 'button', ariaCurrent: key === state.module ? 'page' : null,
      onclick: () => go({ module: key, message: null, item: null, editing: null, adding: false }) }, icon(key), name)));
  try {
    const next = state.module === 'mail' ? await mailModule() : state.module === 'settings' ? await settingsModule()
      : state.module === 'search' ? searchModule() : await itemsModule(state.module);
    if (turn !== drawing) return;
    ribbon.replaceChildren(...next.ribbon.filter(g => g?.some(Boolean)).map(g => h('div', { class: 'group' }, g)));
    place(next.panes);
    layout();
    renderDock();
    renderWindow();
    renderEvent();
  } catch (error) { if (turn === drawing) say(error.message, true); }
}

// Puts the panes on the page. A pane marked as unchanged is left where it is, so a message being read or
// written is not disturbed, and lists stay scrolled where they were.
function place(panes) {
  const old = [...main.children].filter(c => !c.classList.contains('splitter'));
  if (!old.some(c => c.dataset.key || c.dataset.scroll)) main.replaceChildren();
  panes.forEach((next, i) => {
    const existing = main.contains(old[i]) ? old[i] : null;
    if (!existing) return main.append(next);
    if (next.dataset.key && existing.dataset.key === next.dataset.key) return;
    const top = next.dataset.scroll && existing.dataset.scroll === next.dataset.scroll ? existing.scrollTop : 0;
    existing.replaceWith(next);
    next.scrollTop = top;
  });
  old.slice(panes.length).forEach(node => node.remove());
}

const marked = (node, data) => { Object.assign(node.dataset, data); return node; };

// ---- pane sizes and position ----

// Applies the chosen reading pane position and sizes, and adds handles for dragging the pane edges.
function layout() {
  const mail = state.module === 'mail';
  main.querySelectorAll(':scope > .splitter').forEach(s => s.remove());
  main.dataset.pane = mail ? prefs.pane : 'right';
  main.classList.toggle('reading-open', mail && prefs.pane === 'off' && !!(state.message || state.draft && !state.draft.docked && !state.draft.popped));
  document.body.classList.toggle('compact', prefs.compact);
  for (const [name, value] of [['--folders', prefs.folders], ['--list', prefs.list], ['--top', prefs.height]]) {
    if (value) main.style.setProperty(name, `${value}px`);
    else main.style.removeProperty(name);
  }
  const folders = main.querySelector(':scope > .folders'), list = main.querySelector(':scope > .list');
  if (!folders || !list) return;
  const handle = (key, target, vertical) => {
    const node = h('span', { class: 'splitter' + (vertical ? ' across' : ''), title: 'Drag to resize; double-click to reset' });
    const put = () => {
      node.style.left = vertical ? `${target.offsetLeft}px` : `${target.offsetLeft + target.offsetWidth}px`;
      node.style.top = vertical ? `${target.offsetTop + target.offsetHeight}px` : `${target.offsetTop}px`;
      node.style[vertical ? 'width' : 'height'] = `${vertical ? target.offsetWidth : target.offsetHeight}px`;
    };
    node.addEventListener('pointerdown', e => {
      e.preventDefault();
      node.setPointerCapture(e.pointerId);
      const start = vertical ? e.clientY : e.clientX, from = vertical ? target.offsetHeight : target.offsetWidth;
      const move = event => {
        const limit = vertical ? main.clientHeight - 160 : main.clientWidth / 2;
        prefs[key] = Math.round(Math.min(limit, Math.max(150, from + (vertical ? event.clientY : event.clientX) - start)));
        main.style.setProperty(key === 'height' ? '--top' : `--${key}`, `${prefs[key]}px`);
      };
      node.addEventListener('pointermove', move);
      node.addEventListener('pointerup', () => { node.removeEventListener('pointermove', move); savePrefs(); layout(); }, { once: true });
    });
    node.addEventListener('dblclick', () => { prefs[key] = 0; savePrefs(); layout(); });
    main.append(node);
    put();
  };
  handle('folders', folders);
  if (main.dataset.pane === 'right') handle('list', list);
  if (main.dataset.pane === 'bottom') handle('height', list, true);
}
addEventListener('resize', () => { if (me && !popup) layout(); });

// ---- the folder tree ----

const mailOrder = { 2: 1, 3: 2, 5: 3, 4: 4 };  // Inbox, Drafts, Sent, Deleted, then the rest

// The folders of one mailbox for a module; empty when that part is not shared.
async function foldersOf(mailbox, module) {
  if (module === 'mail')
    return mailbox.mail > 0 ? (await api('GET', `/users/${mailbox.id}/mail/folders`))
      .sort((a, b) => (mailOrder[a.type] ?? 9) - (mailOrder[b.type] ?? 9) || a.name.localeCompare(b.name)) : [];
  return mailbox.pim > 0 ? (await api('GET', `/users/${mailbox.id}/folders`)).filter(f => f.kind === module) : [];
}

// Every mailbox by address, each opening to show its folders. Returns the tree and the folder in view.
const favourites = () => prefs.favourites ??= [];
const isFavourite = (m, f) => favourites().some(x => x.m === m && x.f === f);
function setFavourite(mailbox, folder) {
  prefs.favourites = isFavourite(mailbox, folder.id) ? favourites().filter(x => x.m !== mailbox || x.f !== folder.id)
    : [...favourites(), { m: mailbox, f: folder.id, name: folder.name }];
  savePrefs();
  render();
}
const favouriteEntry = (mailbox, folder) => [isFavourite(mailbox, folder.id) ? 'Remove from favourites' : 'Add to favourites',
  () => setFavourite(mailbox, folder)];

// The chosen folders, at the top of the mail tree. One that has gone, or is no longer shared, is not shown.
function favouriteNodes(visible, lists, open) {
  const nodes = favourites().flatMap(x => {
    const owner = visible.find(m => m.id === x.m);
    const known = lists.get(x.m)?.find(f => f.id === x.f);
    if (!owner || lists.has(x.m) && !known) return [];
    const entry = h('button', { type: 'button', ariaCurrent: open.m === x.m && open.f === x.f ? 'true' : null,
      onclick: () => openFolder('mail', x.m, x.f), title: owner.email },
      known?.name ?? x.name, known?.unread > 0 && h('b', null, String(known.unread)));
    entry.style.paddingLeft = '1.6rem';
    entry.menu = () => [['Remove from favourites', () => setFavourite(x.m, { id: x.f })]];
    return [entry];
  });
  return nodes.length ? [h('h3', null, 'Favourites'), ...nodes] : [];
}

async function folderTree(module) {
  const visible = mailboxes.filter(m => module === 'mail' ? m.mail > 0 || m.sendAs : m.own || m[module] > 0);
  const wanted = state.at[module] ?? { mailbox: me.id };
  const lists = new Map(await Promise.all(visible.filter(m => state.open.has(m.id) || m.id === wanted.mailbox)
    .map(async m => [m.id, await foldersOf(m, module)])));
  const mailbox = visible.find(m => m.id === wanted.mailbox) ?? visible[0];
  const folders = lists.get(mailbox.id) ?? [];
  const folder = folders.find(f => f.id === wanted.folder) ?? folders.find(f => f.type === 2) ?? folders[0] ?? null;
  state.at[module] = { mailbox: mailbox.id, folder: folder?.id };

  const nodes = visible.map(m => {
    const open = state.open.has(m.id);
    const head = h('button', { type: 'button', class: 'mailbox', title: m.displayName, ariaExpanded: String(open),
      onclick: () => { if (open) state.open.delete(m.id); else state.open.add(m.id); render(); } }, `${open ? '▾' : '▸'} ${m.email}`);
    if (module === 'mail' ? managesFolders(m) : managesPim(m, module))
      head.menu = () => [['New folder', () => module === 'mail' ? newMailFolder(m, lists.get(m.id) ?? [], null) : addItemFolder(module, m.id)]];
    if (!open) return head;
    const list = lists.get(m.id);
    const branch = (parent, depth) => list.filter(f => (f.parentId ?? 0) === parent).flatMap(f => {
      const entry = h('button', { type: 'button', ariaCurrent: m.id === mailbox.id && f.id === folder?.id ? 'true' : null,
        onclick: () => openFolder(module, m.id, f.id) },
        f.name, f.unread > 0 && h('b', null, String(f.unread)), f.canWrite === false && ' (read only)');
      entry.style.paddingLeft = `${1.6 + depth}rem`;
      if (module === 'mail') entry.menu = () => [['Open', () => openFolder(module, m.id, f.id)], favouriteEntry(m.id, f),
        ...managesFolders(m) ? folderCommands(m, list, f).filter(c => c[3]).map(([, label, work]) => [label, work]) : []];
      else if (managesPim(m, module)) entry.menu = () => [['Open', () => openFolder(module, m.id, f.id)],
        [`New ${folderNouns[module]}`, () => addItemFolder(module, m.id, f.id)],
        ...f.standard ? [] : [[`Rename ${folderNouns[module]}`, () => renameFolder(`/users/${m.id}/folders/${f.id}`, f)],
          [`Delete ${folderNouns[module]}`, () => deleteItemFolder(module, m.id, f)]]];
      // Messages dragged from the list can be dropped on another folder of the same mailbox.
      if (module === 'mail' && m.id === mailbox.id && f.id !== folder?.id && f.canWrite !== false) {
        const dragged = e => e.dataTransfer.types.includes('application/x-messages');
        entry.addEventListener('dragover', e => { if (dragged(e)) { e.preventDefault(); entry.classList.add('over'); } });
        entry.addEventListener('dragleave', () => entry.classList.remove('over'));
        entry.addEventListener('drop', e => {
          if (!dragged(e)) return;
          e.preventDefault();
          entry.classList.remove('over');
          view?.apply(JSON.parse(e.dataTransfer.getData('application/x-messages')), 'move', `Moved to ${f.name}.`, { folderId: f.id });
        });
      }
      return [entry, ...branch(f.id, depth + 1)];
    });
    return [head, list.length ? branch(0, 0) : h('small', null, m.sendAs && module === 'mail' && !m.mail ? 'You may send as this address.' : 'Nothing here.')];
  });
  const top = module === 'mail' ? favouriteNodes(visible, lists, { m: mailbox.id, f: folder?.id }) : [];
  return { tree: pane('folders', top, nodes), mailbox, folder, folders };
}

const categoryNames = ['Red', 'Orange', 'Yellow', 'Green', 'Blue', 'Purple'];

// ---- later ----

// Asks when, then snoozes a message or sets a reminder for it.
async function later(messageId, kind) {
  const at = (days, hour) => {
    const date = new Date();
    date.setDate(date.getDate() + days);
    date.setHours(hour, 0, 0, 0);
    return date;
  };
  const monday = (8 - new Date().getDay()) % 7 || 7;
  const choices = kind === 'snooze'
    ? [['In three hours', new Date(Date.now() + 3 * 3600000)], ['Tomorrow morning', at(1, 8)], ['Next Monday', at(monday, 8)]]
    : [['Tomorrow', at(1, 9)], ['In two days', at(2, 9)], ['In a week', at(7, 9)]];
  const when_ = select([...choices.map(([label, date], i) => [String(i), `${label} (${date.toLocaleString([], { weekday: 'short', hour: '2-digit', minute: '2-digit' })})`]),
    ['own', 'At a time of my choosing']], '0');
  const own = input('', { type: 'datetime-local' });
  if (!await ask(kind === 'snooze' ? 'Snooze until' : 'Follow up', [['When', when_], ['Own time', own]], kind === 'snooze' ? 'Snooze' : 'Remind me')) return;
  const until = when_.value === 'own' ? new Date(own.value) : choices[Number(when_.value)][1];
  if (Number.isNaN(until.getTime())) return say('Enter the time.', true);
  await act(async () => {
    await api('POST', `/users/${me.id}/mail/messages/${messageId}/later`, { kind, until: until.toISOString() });
    if (kind === 'snooze') state.message = null;
  }, kind === 'snooze' ? 'Snoozed. It is in the Snoozed folder until then.'
    : 'You will be reminded. For mail you sent, only if nobody has replied.');
}

// ---- folders ----

// A small window that asks for a name, a place, or both. Resolves to null when closed without an answer.
function ask(heading, fields, ok) {
  return new Promise(resolve => {
    const dialog = h('dialog', { class: 'ask' });
    const done = value => { dialog.close(); dialog.remove(); resolve(value); };
    dialog.append(h('form', { onsubmit: e => { e.preventDefault(); done(true); } },
      h('h2', null, heading), fields.map(([label, control]) => h('label', null, label, control)),
      h('div', { class: 'actions' }, h('button', { type: 'submit', class: 'primary' }, ok), button('Cancel', () => done(null)))));
    dialog.addEventListener('cancel', e => { e.preventDefault(); done(null); });
    document.body.append(dialog);
    dialog.showModal();
    dialog.querySelector('input, select')?.select?.();
  });
}

// Where a folder can go: the top of the mailbox, or in any mail folder but itself and those inside it.
function places(folders, chosen, moving = null) {
  const list = [['0', 'Top of the mailbox']];
  const walk = (parent, depth) => folders.filter(f => (f.parentId ?? 0) === parent && f.id !== moving).forEach(f => {
    if (f.type !== 6) list.push([String(f.id), '\u00a0\u00a0\u00a0'.repeat(depth) + f.name]);
    walk(f.id, depth + 1);
  });
  walk(0, 1);
  return select(list, String(chosen ?? 0));
}

async function newMailFolder(owner, folders, parent) {
  const name = input('', { required: true, maxLength: 200 });
  const where = places(folders, parent && ![3, 4, 6].includes(parent.type) && !parent.isFixed || parent?.type === 2 ? parent.id : 0);
  if (!await ask('New folder', [['Name', name], ['Inside', where]], 'Create')) return;
  state.open.add(owner.id);
  await act(() => api('POST', `/users/${owner.id}/mail/folders`, { name: name.value, parentId: Number(where.value) }), 'Folder created.');
}

async function renameFolder(url, folder) {
  const name = input(folder.name, { required: true, maxLength: 200 });
  if (await ask('Rename folder', [['Name', name]], 'Rename'))
    await act(() => api('POST', url, { name: name.value }), 'Folder renamed.');
}

async function moveFolder(owner, folders, folder) {
  const where = places(folders, folder.parentId, folder.id);
  if (await ask(`Move "${folder.name}"`, [['To', where]], 'Move'))
    await act(() => api('POST', `/users/${owner.id}/mail/folders/${folder.id}`, { parentId: Number(where.value) }), 'Folder moved.');
}

function deleteMailFolder(owner, folders, folder) {
  let above = folder;
  while (above && above.type !== 4) above = folders.find(f => f.id === above.parentId);
  if (!confirm(above ? `Permanently delete "${folder.name}" and everything in it?` : `Move "${folder.name}" and everything in it to Deleted Items?`))
    return;
  act(() => api('DELETE', `/users/${owner.id}/mail/folders/${folder.id}`), above ? 'Folder deleted.' : 'Folder moved to Deleted Items.');
}

// Folders are managed in one's own mailbox, and in a shared one by those who may change its mail.
const managesFolders = m => m.own || m.mail === 2;

// The folder commands for one mail folder, for the header and for a right click. The last entry says
// whether the command applies: the standard folders cannot be renamed, moved or deleted.
const folderCommands = (owner, folders, folder) => {
  const changeable = !!folder && !folder.isFixed;
  return [
    ['folder', 'New folder', () => newMailFolder(owner, folders, folder), true],
    ['edit', 'Rename folder', () => renameFolder(`/users/${owner.id}/mail/folders/${folder.id}`, folder), changeable],
    ['open', 'Move folder', () => moveFolder(owner, folders, folder), changeable],
    ['trash', 'Delete folder', () => deleteMailFolder(owner, folders, folder), changeable]
  ];
};

// A header button for a folder command; the mark keeps it off other folders' right-click menus.
const folderTool = (name, label, work, enabled = true) => {
  const node = marked(tool(name, label, work), { folder: '1' });
  node.disabled = !enabled;
  return node;
};

// ---- mail ----

const addresses = text => (text.match(/<([^>]+)>/g) ?? text.split(',')).map(a => a.replace(/[<>]/g, '').trim()).filter(a => a.includes('@'));

function group(iso) {
  const date = new Date(iso), today = new Date();
  today.setHours(0, 0, 0, 0);
  const days = Math.ceil((today - date) / 86400000);
  return days <= 0 ? 'Today' : days === 1 ? 'Yesterday' : days < 7 ? 'This week' : days < 31 ? 'This month' : 'Older';
}

// Today's mail shows the time; earlier mail the day and the time.
const shortDate = iso => {
  const date = new Date(iso), time = date.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' });
  return group(iso) === 'Today' ? time : `${date.toLocaleDateString([], { weekday: 'short', day: 'numeric', month: 'short' })} ${time}`;
};

// ---- writing ----

// Leaving the message being written: it is kept as a draft, or else the writer is asked.
async function setAside() {
  const d = state.draft;
  if (!d) return true;
  await d.flush?.();
  return !d.dirty?.() || confirm('Discard what you have written?');
}

// Starts a new message. "from" is the mailbox it is sent as, when that is allowed.
async function write(from, values = {}, { popped = false } = {}) {
  const docked = !popped && state.draft?.docked;
  if (!await setAside()) return;
  state.draft = { serial: ++drafts, docked, popped, from: from.sendAs ? from.id : me.id, ...values };
  say('');
  if (!docked && !popped) state.module = 'mail';
  await render();
}

// A new message is written in a window in the middle of the page, over it. A click outside does not close it.
function renderWindow() {
  const d = state.draft;
  const open = document.getElementById('compose-window');
  const wanted = d?.popped ? String(d.serial) : null;
  for (const under of [ribbon, main, nav]) under.inert = Boolean(wanted);
  if (open?.dataset.serial === wanted) return;
  open?.remove();
  if (!wanted) return;
  const shut = button('×', async () => {
    if (!await setAside()) return;
    state.draft = null;
    render();
  }, 'modal-close');
  shut.title = 'Close (Esc; the draft is kept)';
  shut.ariaLabel = 'Close';
  const form = composeForm(d);
  const name = h('strong', null, d.title?.() ?? 'New message');
  form.addEventListener('input', () => { name.textContent = d.title(); });
  const head = h('div', { class: 'compose-head' }, name,
    button('Keep in corner', () => { d.popped = false; d.docked = true; render(); }), button('Open in new window', popOut), shut);
  const node = h('div', { id: 'compose-window', class: 'modal-back' },
    h('div', { class: 'modal', role: 'dialog', ariaModal: 'true', ariaLabel: 'New message' }, head, form));
  node.dataset.serial = wanted;
  document.body.append(node);
  node.querySelector('input')?.focus();
}
addEventListener('keydown', e => {
  if (e.key !== 'Escape' || e.target.closest?.('input, textarea, select, [contenteditable=true]') || document.querySelector('.menu')) return;
  document.querySelector('#compose-window .modal-close')?.click();
}, true);

// A new appointment is written the same way, in a window in the middle of the page.
function renderEvent() {
  const d = state.module === 'calendar' && state.editing?.popped ? state.editing : null;
  const open = document.getElementById('event-window');
  const wanted = d ? String(d.serial) : null;
  if (!state.draft?.popped) for (const under of [ribbon, main, nav]) under.inert = Boolean(wanted);
  if (open?.dataset.serial === wanted) return;
  open?.remove();
  if (!d) return;
  const discard = () => {
    if (d.changed && !confirm('Discard this appointment?')) return;
    state.editing = null;
    render();
  };
  // Anything typed or picked, in any field, is worth asking about before it is thrown away.
  d.node.addEventListener('input', () => d.changed = true);
  const shut = button('×', discard, 'modal-close');
  shut.title = 'Close (Esc)';
  shut.ariaLabel = 'Close';
  const node = h('div', { id: 'event-window', class: 'modal-back' },
    h('div', { class: 'modal', role: 'dialog', ariaModal: 'true', ariaLabel: 'New appointment' }, shut,
      h('div', { class: 'compose-tools' }, button('Open in new window', () => popOutEvent(d))), d.node));
  node.dataset.serial = wanted;
  document.body.append(node);
  node.querySelector('input')?.focus();
}
addEventListener('keydown', e => {
  if (e.key !== 'Escape' || document.querySelector('.menu')) return;
  document.querySelector('#event-window .modal-close')?.click();
}, true);

// Carries on in a separate window, which asks this one for what has been entered.
function popOutEvent(d) {
  const child = window.open('', '_blank', 'popup,width=720,height=820');
  if (!child) return say('Allow pop-up windows for this site to write in a separate window.', true);
  let data = d.item.data;
  // A time left half filled in cannot be carried over; the window starts from the day chosen.
  try { data = d.node.values(); } catch { }
  window.eventHandoff = { folder: d.editor, data };
  child.location = '/mail#event';
  state.editing = null;
  render();
}

function closeEventWindow() {
  if (window.opener && !window.opener.closed) window.opener.postMessage({ webmail: 'changed' }, location.origin);
  close();
  // A window the browser will not let a page close.
  main.replaceChildren(pane('full', h('p', null, 'You can close this window.')));
}

const composing = () => ({
  ui, me, senders: mailboxes.filter(m => m.sendAs), undoSeconds,
  current: d => state.draft === d,
  // Saving replaces the draft, so a selection pointing at the old copy moves to the new one.
  saved: (old, id) => { if (old && state.message === old) state.message = id; },
  sent: result => {
    if (state.message === result.draftId) state.message = null;
    state.draft = null;
    if (popup) return finishPopup(result);
    announce(result);
    render();
  },
  closed: id => {
    if (state.message === id) state.message = null;
    state.draft = null;
    if (popup) return close();
    render();
  }
});

const composeForm = d => d.node ??= composer(composing(), d);

// The values for carrying on with a saved draft.
const editValues = m => ({
  draftId: m.id, alias: aliasIn(m.from), to: m.to, cc: m.cc, bcc: m.bcc, subject: m.subject, html: m.html, text: m.text, importance: m.importance, receipt: m.receiptRequested, delivered: m.deliveryRequested,
  carried: m.attachments.filter(a => !a.inline)
});
const senderOf = m => mailboxes.find(x => x.sendAs && [x.email, ...x.aliases ?? []].some(a => m.from.toLowerCase().includes(a.toLowerCase()))) ?? mailboxes[0];
// Which of my aliases one of these address lists names, so that a reply or a draft goes from it.
const aliasIn = (...lists) => {
  const named = lists.flatMap(list => addresses(list ?? '')).map(a => a.toLowerCase());
  return (mailboxes[0].aliases ?? []).find(a => named.includes(a.toLowerCase()));
};

function answer(mailbox, m, kind) {
  const own = new Set([me.email, mailbox.email, ...mailboxes[0].aliases ?? []].map(a => a.toLowerCase()));
  const others = text => addresses(text ?? '').filter(a => !own.has(a.toLowerCase()));
  const forward = kind === 'forward';
  const head = forward
    ? ['---------- Forwarded message ----------', `From: ${m.from}`, `Date: ${when(m.received)}`, `Subject: ${m.subject}`, `To: ${m.to}`,
      m.cc && `Cc: ${m.cc}`].filter(Boolean)
    : [`On ${when(m.received)}, ${m.from} wrote:`];
  const quote = { head, html: m.html, text: m.text ?? '', forward };
  if (forward) return write(mailbox, {
    to: '', subject: /^fwd:/i.test(m.subject) ? m.subject : `Fwd: ${m.subject}`, quote,
    forward: m.id, carried: m.attachments.filter(a => !a.inline).map(a => a.name)
  });
  const all = kind === 'replyAll';
  return write(mailbox, {
    to: [...new Set([...addresses(m.replyTo), ...(all ? others(m.to) : [])])].join(', '),
    cc: all ? others(m.cc).join(', ') : '', subject: /^re:/i.test(m.subject) ? m.subject : `Re: ${m.subject}`, quote,
    replyTo: mailbox.sendAs ? m.id : null, alias: mailbox.own ? aliasIn(m.to, m.cc) : undefined
  });
}

// ---- the message panel in the corner, and windows ----

function renderDock() {
  const d = state.draft;
  let dock = document.getElementById('dock');
  if (!d?.docked) return dock?.remove();
  const node = composeForm(d);
  if (dock?.dataset.serial === String(d.serial)) return;
  dock?.remove();
  const name = h('strong', null, d.title?.() ?? 'New message');
  node.addEventListener('input', () => { name.textContent = d.title(); });
  const small = button('–', () => {
    const hidden = dock.classList.toggle('minimised');
    small.textContent = hidden ? '▴' : '–';
  });
  small.title = 'Minimise or restore';
  const back = button('⤢', () => { d.docked = false; go({ module: 'mail' }); });
  back.title = 'Show in the reading pane';
  const out = button('⧉', popOut);
  out.title = 'Open in its own window';
  const shut = button('×', async () => {
    if (!await setAside()) return;
    state.draft = null;
    render();
  });
  shut.title = 'Close (the draft is kept)';
  dock = h('div', { id: 'dock' }, h('div', { class: 'dock-head' }, name, small, back, out, shut), node);
  dock.dataset.serial = d.serial;
  document.body.append(dock);
}

// Carries on writing in a separate window, by way of the saved draft.
async function popOut() {
  const d = state.draft;
  if (!d) return;
  // Opened at once, while the browser still counts it as the result of the click.
  const child = window.open('', '_blank', 'popup,width=860,height=780');
  if (!child) return say('Allow pop-up windows for this site to write in a separate window.', true);
  const started = d.draftId || d.quote || d.to || d.dirty?.();
  const id = started ? await d.keep?.() : null;
  if (started && !id) {
    child.close();
    return say('A message written as a shared mailbox cannot be moved to another window.', true);
  }
  child.location = `/mail#compose=${id ?? 'new'}`;
  state.draft = null;
  render();
}

async function startPopup() {
  document.body.classList.add('popup');
  if (eventWindow) {
    const handed = window.opener?.eventHandoff;
    document.title = 'New appointment';
    return main.replaceChildren(pane('full', handed
      ? itemEditor(ui, handed.folder, { id: null, data: JSON.parse(JSON.stringify(handed.data)) })
      : h('p', null, 'Start the appointment again from the calendar.')));
  }
  const wanted = location.hash.slice('#compose='.length);
  let values = {};
  if (wanted !== 'new') {
    const m = await api('GET', `/users/${me.id}/mail/messages/${Number(wanted)}`).catch(error => say(error.message, true));
    if (!m) return main.replaceChildren();
    values = editValues(m);
    values.from = senderOf(m).id;
  }
  state.draft = { serial: ++drafts, from: me.id, ...values };
  document.title = 'New message';
  main.replaceChildren(pane('full', composeForm(state.draft)));
}

function finishPopup(result) {
  // The main window offers the undo, so this one can close.
  if (window.opener && !window.opener.closed) {
    window.opener.postMessage({ webmail: 'sent', result }, location.origin);
    return close();
  }
  main.replaceChildren(pane('full', h('p', null, 'You can close this window.')));
  announce(result);
}
addEventListener('message', e => {
  if (e.origin !== location.origin || !me || popup) return;
  if (e.data?.webmail === 'changed') return render();
  if (e.data?.webmail !== 'sent') return;
  announce(e.data.result);
  render();
});
addEventListener('beforeunload', e => { if (state.draft?.dirty?.()) e.preventDefault(); });

// ---- undo and scheduled sending ----

function announce({ pending, scheduled }) {
  if (!pending) return say('Message sent.');
  if (scheduled) return say(`Scheduled for ${when(pending.sendAt)}. Until then it waits in your Outbox.`);
  undoOffer(pending);
}

// A bar counting down while a sent message can still be taken back.
function undoOffer(pending) {
  const end = Date.now() + undoSeconds() * 1000;
  const left = h('span', { role: 'status' });
  const stack = document.getElementById('toasts') ?? document.body.appendChild(h('div', { id: 'toasts' }));
  const shut = () => { clearInterval(timer); bar.remove(); };
  const tick = () => {
    const seconds = Math.ceil((end - Date.now()) / 1000);
    if (seconds > 0) return left.textContent = `Sending in ${seconds} s`;
    shut();
    say('Message sent.');
    if (popup) main.replaceChildren(pane('full', h('p', null, 'You can close this window.')));
    else setTimeout(render, 1500);
  };
  const bar = h('div', { class: 'toast' }, left,
    button('Undo', () => { shut(); takeBack(pending.id); }, 'primary'),
    button('Send now', () => {
      shut();
      act(() => api('POST', `/users/${me.id}/mail/scheduled/${pending.id}/now`), 'Message sent.');
    }));
  stack.append(bar);
  const timer = setInterval(tick, 250);
  tick();
}

// Stops a waiting message and opens it again for changes.
async function takeBack(id) {
  try {
    const { id: draft } = await api('POST', `/users/${me.id}/mail/scheduled/${id}/cancel`);
    const m = await api('GET', `/users/${me.id}/mail/messages/${draft}`);
    say('Not sent. The message is in your Drafts.');
    if (popup) {
      state.draft = { serial: ++drafts, from: senderOf(m).id, ...editValues(m) };
      return main.replaceChildren(pane('full', composeForm(state.draft)));
    }
    await write(senderOf(m), editValues(m));
  } catch (error) { say(error.message, true); }
}

// ---- the message list ----

const conversationOf = subject => (subject ?? '').replace(/^(\s*(re|fw|fwd|aw|sv)\s*(\[\d+\])?\s*:)+/i, '').trim().toLowerCase();

async function openFolder(module, mailbox, folder) {
  if (module === 'mail' && state.draft && !state.draft.docked && !state.draft.popped) {
    if (!await setAside()) return;
    state.draft = null;
  }
  state.at[module] = { mailbox, folder };
  state.checked.clear();
  state.expanded.clear();
  go({ message: null, item: null, editing: null, query: '', only: '', skip: 0, adding: false, anchor: null });
}

async function mailModule() {
  const { tree, mailbox, folder, folders } = await folderTree('mail');
  const base = `/users/${mailbox.id}/mail`;
  const sort = prefs.sort || 'date';
  const asked = new URLSearchParams({ skip: state.skip, q: state.query, sort, only: state.only ?? '' });
  const list = folder ? await api('GET', `${base}/folders/${folder.id}/messages?${asked}`)
    : { total: 0, pageSize: 50, messages: [] };
  const waiting = folder?.type === 6 && mailbox.own ? await api('GET', `/users/${me.id}/mail/scheduled`) : [];
  const writing = state.draft && !state.draft.docked && !state.draft.popped;
  const message = state.message && !writing ? await api('GET', `${base}/messages/${state.message}`).catch(() => null) : null;
  if (message) message.mailbox = mailbox.id;
  const writable = !!folder && folder.canWrite !== false;
  for (const id of state.checked) if (!list.messages.some(m => m.id === id)) state.checked.delete(id);
  const picked = () => state.checked.size ? [...state.checked] : state.message ? [state.message] : [];

  // ---- what can be done with messages ----

  const apply = (ids, action, success, extra) => ids.length && act(async () => {
    for (const id of ids) await api('POST', `${base}/messages/${id}`, { action, ...extra });
    if (action === 'delete' || action === 'move') {
      if (ids.includes(state.message)) state.message = null;
      ids.forEach(id => state.checked.delete(id));
    }
  }, success);
  const remove = ids => {
    if (!writable || !ids.length) return;
    if (folder.type === 4 && ids.length > 1 && !confirm(`Delete ${ids.length} messages from Deleted Items?`)) return;
    apply(ids, 'delete', ids.length > 1 ? `${ids.length} messages deleted.` : 'Deleted.');
  };
  const toggle = (ids, key, on, off) => {
    const rows = list.messages.filter(m => ids.includes(m.id));
    const set = rows.some(m => key === 'read' ? !m.read : !m.flagged);
    apply(ids, set ? on : off);
  };
  const moveTo = (ids, id) => apply(ids, 'move', 'Moved.', { folderId: id });
  const inJunk = folder?.name === 'Junk Email' && !folder.parentId;
  const junk = ids => {
    if (!ids.length) return;
    if (inJunk) return act(async () => {
      for (const id of ids) await api('POST', `${base}/messages/${id}`, { action: 'notjunk' });
      state.message = null;
    }, 'Moved to the Inbox. Mail from this sender will not be treated as junk.');
    return act(async () => {
      for (const id of ids) await api('POST', `${base}/messages/${id}`, { action: 'junk' });
      state.message = null;
    }, 'Moved to Junk Email.');
  };
  const block = id => confirm('Block this sender? Their mail will go to Junk Email.') && act(async () => {
    await api('POST', `${base}/messages/${id}`, { action: 'block' });
    state.message = null;
  }, 'Sender blocked. You can undo this under Settings.');
  const targets = folders.filter(f => f.id !== folder?.id && f.canWrite !== false);

  const open = async summary => {
    if (writing) {
      if (!await setAside()) return;
      state.draft = null;
    }
    state.message = summary.id;
    state.anchor = summary.id;
    say('');
    // Opening a message marks it read, where that is allowed.
    if (!summary.read && writable) await api('POST', `${base}/messages/${summary.id}`, { action: 'read' }).catch(() => {});
    await render();
  };
  const reply = async (id, kind) => {
    try {
      const m = message?.id === id ? message : await api('GET', `${base}/messages/${id}`);
      await answer(mailbox, m, kind);
    } catch (error) { say(error.message, true); }
  };

  // ---- the ribbon ----

  const command = (name, label, work, enabled = !!message, hint) => {
    const node = tool(name, label, work);
    node.disabled = !enabled;
    if (hint) node.title = hint;
    return node;
  };
  const some = picked().length > 0;
  const move = select([['', 'Move to…'], ...targets.map(f => [String(f.id), f.name])], '');
  move.disabled = !some || !writable;
  move.setAttribute('aria-label', 'Move to');
  move.addEventListener('change', () => move.value && moveTo(picked(), Number(move.value)));
  const where = select([['right', 'Reading pane: right'], ['bottom', 'Reading pane: bottom'], ['off', 'Reading pane: off']], prefs.pane);
  where.setAttribute('aria-label', 'Reading pane');
  where.addEventListener('change', () => { prefs.pane = where.value; savePrefs(); render(); });
  const option = (label, key) => {
    const node = button(label, () => { prefs[key] = !prefs[key]; savePrefs(); state.expanded.clear(); render(); });
    node.ariaPressed = String(!!prefs[key]);
    return node;
  };

  const ribbonGroups = [
    [tool('plus', 'New Email', () => write(mailbox, {}, { popped: true }), 'primary'), tool('refresh', 'Refresh', () => go({}))],
    [writable && command('trash', 'Delete', () => remove(picked()), some, 'Delete (Del)')],
    [command('reply', 'Reply', () => reply(message.id, 'reply'), !!message, 'Reply (R)'),
      command('replyAll', 'Reply All', () => reply(message.id, 'replyAll'), !!message, 'Reply all (A)'),
      mailbox.sendAs && command('forward', 'Forward', () => reply(message.id, 'forward'), !!message, 'Forward (F)')],
    writable ? [(!inJunk || mailbox.own) && command('folder', inJunk ? 'Not junk' : 'Junk', () => junk(picked()), some),
      mailbox.own && command('close', 'Block sender', () => block(message.id)),
      mailbox.own && command('contacts', 'Add contact', () => addContact(message.from))] : [],
    writable ? [move, command('open', 'Read / unread', () => toggle(picked(), 'read', 'read', 'unread'), some, 'Mark read or unread (U)'),
      command('flag', 'Flag', () => toggle(picked(), 'flagged', 'flag', 'unflag'), some, 'Flag or remove the flag (S)')] : [],
    [writable && command('check', 'Mark all read', () => act(() => api('POST', `${base}/folders/${folder.id}/read`), 'All marked read.'),
      folder?.unread > 0),
      writable && (folder.type === 4 || inJunk) && command('trash', 'Empty folder', () =>
        confirm(`Permanently delete everything in ${folder.name}?`) && act(async () => {
          await api('POST', `${base}/folders/${folder.id}/empty`);
          state.message = null;
          state.checked.clear();
          state.skip = 0;
        }, 'Folder emptied.'), folder.total > 0 || folders.some(f => f.parentId === folder.id)),
      message && tool('print', 'Print', () => printMessage(message))],
    mailbox.own && message ? [command('calendar', 'Snooze', () => later(message.id, 'snooze'), true, 'Hide it until later'),
      command('flag', 'Follow up', () => later(message.id, 'follow'), true, 'Be reminded, or be told if nobody replies')] : [],
    [message && h('a', { class: 'button', href: `/mail/api${base}/messages/${message.id}/eml` }, icon('save'), 'Save message')],
    [where, option('Compact', 'compact'), option('Conversations', 'conversations')],
    managesFolders(mailbox) ? folderCommands(mailbox, folders, folder).map(command => folderTool(...command)) : []
  ];

  // ---- rows ----

  const select_ = (id, range) => {
    const ids = list.messages.map(m => m.id);
    const from = ids.indexOf(state.anchor), to = ids.indexOf(id);
    if (range && from >= 0) ids.slice(Math.min(from, to), Math.max(from, to) + 1).forEach(i => state.checked.add(i));
    else {
      if (!state.checked.delete(id)) state.checked.add(id);
      state.anchor = id;
    }
    render();
  };
  const menuFor = (e, m) => {
    e.preventDefault();
    const ids = state.checked.has(m.id) ? [...state.checked] : [m.id];
    const one = ids.length === 1;
    showMenu(e.clientX, e.clientY, [
      one && ['Open', () => open(m)],
      one && ['Reply', () => reply(m.id, 'reply')],
      one && ['Reply all', () => reply(m.id, 'replyAll')],
      one && mailbox.sendAs && ['Forward', () => reply(m.id, 'forward')],
      writable && ['Mark read or unread', () => toggle(ids, 'read', 'read', 'unread')],
      writable && ['Flag or remove flag', () => toggle(ids, 'flagged', 'flag', 'unflag')],
      writable && (!inJunk || mailbox.own) && [inJunk ? 'Not junk' : 'Report junk', () => junk(ids)],
      one && writable && mailbox.own && ['Block sender', () => block(m.id)],
      one && mailbox.own && ['Add sender to contacts', () => addContact(m.from)],
      one && mailbox.own && ['Snooze…', () => later(m.id, 'snooze')],
      one && mailbox.own && ['Follow up…', () => later(m.id, 'follow')],
      ...writable && one ? categoryNames.map(c => [`${m.categories?.includes(c) ? '✓ ' : ''}${c} category`,
        () => act(() => api('POST', `/users/${mailbox.id}/mail/messages/${m.id}/categories`,
          { categories: m.categories?.includes(c) ? m.categories.filter(x => x !== c) : [...m.categories ?? [], c] }))]) : [],
      writable && targets.length && ['Move to ›', () => showMenu(e.clientX, e.clientY, targets.map(f => [f.name, () => moveTo(ids, f.id)]))],
      writable && [one ? 'Delete' : `Delete ${ids.length} messages`, () => remove(ids)],
      ['Select all', () => { list.messages.forEach(x => state.checked.add(x.id)); render(); }]
    ].filter(Boolean));
  };

  const row = (m, { child = false, count = 0, key = null } = {}) => {
    const who = (folder.type === 5 || folder.type === 3 || folder.type === 6 ? m.to : m.from).replace(/"/g, '').replace(/ <.*>/, '') || '(nobody)';
    const tick = box(state.checked.has(m.id));
    tick.setAttribute('aria-label', `Select: ${m.subject || '(no subject)'}`);
    tick.addEventListener('click', e => select_(m.id, e.shiftKey));
    const due = waiting.find(s => s.messageId === m.id);
    const item = h('button', {
      type: 'button', class: 'item' + (m.read ? '' : ' unread'), ariaCurrent: m.id === state.message ? 'true' : null,
      onclick: e => e.ctrlKey || e.metaKey || e.shiftKey ? select_(m.id, e.shiftKey) : open(m)
    }, avatar(who), h('span', { class: 'who' }, who),
      h('span', { class: 'side' }, (m.categories ?? []).map(c => h('i', { class: 'tag cat-' + c.toLowerCase(), title: c })), m.flagged ? '⚑' : ''),
      h('span', { class: 'what' }, due ? `Sends ${when(due.sendAt)} — ` : '', m.subject || '(no subject)'),
      h('span', { class: 'preview' }, m.preview),
      h('span', { class: 'side date' }, shortDate(m.received)));
    const expand = count > 1 && button(`${state.expanded.has(key) ? '▾' : '▸'} ${count}`, () => {
      if (!state.expanded.delete(key)) state.expanded.add(key);
      render();
    }, 'count');
    if (expand) expand.title = `${count} messages in this conversation`;
    const line = h('div', { class: 'row' + (child ? ' child' : '') + (state.checked.has(m.id) ? ' checked' : ''), draggable: writable,
      oncontextmenu: e => menuFor(e, m) }, tick, item, expand);
    line.addEventListener('dragstart', e => {
      const ids = state.checked.has(m.id) ? [...state.checked] : [m.id];
      e.dataTransfer.setData('application/x-messages', JSON.stringify(ids));
      e.dataTransfer.effectAllowed = 'move';
    });
    return line;
  };

  // With conversations on, messages on this page with the same subject are shown together, newest first.
  const groups = new Map();
  for (const m of list.messages) {
    const key = prefs.conversations && conversationOf(m.subject) || `#${m.id}`;
    if (!groups.has(key)) groups.set(key, []);
    groups.get(key).push(m);
  }
  let heading = null;
  const rows = [...groups].flatMap(([key, members]) => {
    const [latest, ...older] = members;
    // Headings by day only make sense while the list is in date order.
    const next = sort === 'date' ? group(latest.received) : null;
    const title = next && next !== heading ? h('h3', null, heading = next) : null;
    const head = row(latest, { count: members.length, key });
    if (members.some(m => !m.read)) head.querySelector('.item').classList.add('unread');
    return [title, head, state.expanded.has(key) && older.map(m => row(m, { child: true }))];
  });

  const filter = input(state.query, { type: 'search', placeholder: 'Search this folder', ariaLabel: 'Search this folder' });
  const all = box(list.messages.length > 0 && list.messages.every(m => state.checked.has(m.id)));
  all.setAttribute('aria-label', 'Select all');
  all.addEventListener('change', () => {
    state.checked.clear();
    if (all.checked) list.messages.forEach(m => state.checked.add(m.id));
    render();
  });
  const order = select([['date', 'By date'], ['from', 'By sender'], ['subject', 'By subject'], ['size', 'By size']], sort);
  order.setAttribute('aria-label', 'Sort');
  order.addEventListener('change', () => { prefs.sort = order.value; savePrefs(); go({ skip: 0 }); });
  const only = select([['', 'All'], ['unread', 'Unread'], ['flagged', 'Flagged'], ['files', 'With attachments'],
    ...categoryNames.map(c => ['category:' + c, c + ' category'])], state.only ?? '');
  only.setAttribute('aria-label', 'Show');
  only.addEventListener('change', () => { state.checked.clear(); go({ only: only.value, skip: 0 }); });
  const bulk = state.checked.size > 0 && h('div', { class: 'bulk' }, h('strong', null, `${state.checked.size} selected`),
    writable && button('Delete', () => remove(picked())),
    writable && button('Read / unread', () => toggle(picked(), 'read', 'read', 'unread')),
    writable && button('Flag', () => toggle(picked(), 'flagged', 'flag', 'unflag')),
    button('Clear', () => { state.checked.clear(); render(); }));
  const listPane = marked(pane('list',
    folder && h('div', { class: 'filter' }, h('div', { class: 'filter-row' }, all,
      h('button', { type: 'button', class: 'star', title: favouriteEntry(mailbox.id, folder)[0], ariaPressed: String(isFavourite(mailbox.id, folder.id)),
        onclick: () => setFavourite(mailbox.id, folder) }, isFavourite(mailbox.id, folder.id) ? '★' : '☆'),
      h('form', { onsubmit: e => { e.preventDefault(); state.checked.clear(); go({ query: filter.value, skip: 0 }); } }, filter)),
      h('div', { class: 'filter-row arrange' }, only, order), bulk),
    rows.length ? rows : h('p', { class: 'muted pad' }, folder ? 'No messages.' : 'No folders are shared here.'),
    h('div', { class: 'actions pad' },
      state.skip > 0 && button('Newer', () => go({ skip: Math.max(0, state.skip - list.pageSize) })),
      state.skip + list.pageSize < list.total && button('Older', () => go({ skip: state.skip + list.pageSize })))),
    { scroll: `list:${folder?.id}:${state.skip}:${state.query}:${sort}:${state.only}` });

  // ---- the reading pane ----

  let reading;
  if (writing) {
    const d = state.draft;
    reading = marked(pane('reading', h('div', { class: 'compose-tools' },
      button('Keep in corner', () => { d.docked = true; render(); }), button('Open in new window', popOut)), composeForm(d)),
      { key: `draft:${d.serial}` });
  } else if (message) {
    const due = waiting.find(s => s.messageId === message.id);
    reading = marked(pane('reading',
      prefs.pane === 'off' && button('← Back to the list', () => go({ message: null }), 'back'),
      due && h('div', { class: 'held' }, h('span', null, `Waiting to be sent ${when(due.sendAt)}.`),
        button('Send now', () => act(() => api('POST', `/users/${me.id}/mail/scheduled/${due.id}/now`), 'Message sent.'), 'primary'),
        button('Cancel and edit', () => takeBack(due.id))),
      reader(message, base)), { key: `message:${mailbox.id}:${message.id}:${prefs.pane}:${due?.id ?? ''}:${message.receipt ?? ''}`, scroll: `message:${message.id}` });
  } else reading = marked(pane('reading', nothing('mail', 'Select a message to read it.')), { key: 'nothing' });

  view = {
    apply,
    ids: () => list.messages.map(m => m.id),
    open: id => open(list.messages.find(m => m.id === id)),
    reply: kind => message && reply(message.id, kind),
    remove: () => remove(picked()),
    read: () => writable && toggle(picked(), 'read', 'read', 'unread'),
    flag: () => writable && toggle(picked(), 'flagged', 'flag', 'unflag'),
    compose: () => write(mailbox, {}, { popped: true })
  };
  return { ribbon: ribbonGroups, panes: [marked(tree, { scroll: 'tree' }), listPane, reading] };
}

// Saves who a message is from in the person's own contacts, unless that address is already there.
async function addContact(from) {
  const address = /<([^<>]+)>/.exec(from)?.[1] ?? from.trim();
  const name = from.replace(/<[^<>]*>/, '').replace(/"/g, '').trim();
  if (!address.includes('@')) return say('This message has no sender address.', true);
  try {
    say('');
    const folders = (await api('GET', `/users/${me.id}/folders`)).filter(f => f.kind === 'contacts');
    const folder = folders.find(f => f.standard) ?? folders[0];
    if (!folder) return say('You have no contact list.', true);
    const known = await api('GET', `/folders/${folder.id}/items`);
    if (known.some(i => [i.data.email, i.data.email2].some(e => e?.toLowerCase() === address.toLowerCase())))
      return say(`${address} is already in your contacts.`);
    const words = name && name.toLowerCase() !== address.toLowerCase() ? name.split(/\s+/) : [address.split('@')[0]];
    await api('POST', `/folders/${folder.id}/items`,
      { firstName: words.length > 1 ? words.slice(0, -1).join(' ') : words[0], lastName: words.length > 1 ? words.at(-1) : '', email: address });
    say(`Added ${address} to your contacts.`);
  } catch (error) { say(error.message, true); }
}

function reader(m, base) {
  const body = h('pre', { class: 'mail' }, m.text ?? (m.html ? 'This message has only a formatted version.' : '(empty)'));
  // The formatted version is a page of its own with its own, stricter, security policy.
  const frame = () => {
    const node = h('iframe', { class: 'mail', title: 'Message' });
    node.setAttribute('sandbox', 'allow-popups allow-popups-to-escape-sandbox');
    node.src = `/mail/api${base}/messages/${m.id}/html`;
    return node;
  };
  // Formatted mail is shown only when asked for; the choice lasts while this message stays open.
  const formatted = m.html && state.formatted !== m.id && button('Show formatted version', () => {
    state.formatted = m.id;
    body.replaceWith(frame());
    formatted.remove();
  }, 'primary');
  const files = m.attachments.map(a => {
    const url = `/mail/api${base}/messages/${m.id}/attachments/${a.index}`;
    const kind = /\.(png|jpe?g|gif|webp|bmp)$/i.test(a.name) ? 'picture' : /\.pdf$/i.test(a.name) ? 'pdf' : null;
    return h('span', { class: 'attachment' },
      h('a', { class: 'button', href: url, download: a.name, title: 'Download' }, `📎 ${a.name} (${size(a.size)})`),
      kind === 'picture' && button('View', () => showPicture(`${url}/preview`, a.name)),
      kind === 'pdf' && h('a', { class: 'button', href: `${url}/preview`, target: '_blank', rel: 'noopener' }, 'View'));
  });
  return h('article', null, h('h2', null, m.subject || '(no subject)'),
    h('div', { class: 'from' }, avatar(m.from), h('div', null, h('b', null, m.from), h('div', { class: 'muted' }, `To: ${m.to}`),
      m.cc && h('div', { class: 'muted' }, `Cc: ${m.cc}`), m.bcc && h('div', { class: 'muted' }, `Bcc: ${m.bcc}`), h('div', { class: 'muted' }, when(m.received)))),
    files.length > 0 && h('div', { class: 'actions' }, files, m.attachments.filter(a => !a.inline).length > 1 &&
      h('a', { class: 'button', href: `/mail/api${base}/messages/${m.id}/attachments.zip` }, 'Download all (.zip)')),
    m.meeting && invitation(ui, base, m),
    m.booking && h('div', { class: 'held' }, h('span', null, 'Booked from your booking page.'),
      button('Send calendar invite', async () => {
        try { say((await api('POST', `${base}/messages/${m.id}/booking`)).message); }
        catch (error) { say(error.message, true); }
      }, 'primary')),
    m.receipt && m.mailbox === me.id && h('div', { class: 'held' }, h('span', null, `${m.receipt} asked to be told when you read this.`),
      button('Send receipt', () => act(() => api('POST', `${base}/messages/${m.id}/receipt`, { send: true }), 'Receipt sent.'), 'primary'),
      button('Do not send', () => act(() => api('POST', `${base}/messages/${m.id}/receipt`, { send: false })))),
    m.draft && m.mailbox === me.id && h('div', { class: 'actions' }, button('Edit draft', () => write(senderOf(m), editValues(m)), 'primary')),
    formatted && h('div', { class: 'actions' }, formatted), m.html && state.formatted === m.id ? frame() : body);
}

// Prints one message: a copy of it is all that the printed page holds, so that long mail is not cut off by the panes.
function printMessage(m) {
  const sheet = h('div', { id: 'print' }, h('h2', null, m.subject || '(no subject)'),
    [['From', m.from], ['To', m.to], ['Cc', m.cc], ['Date', when(m.received)],
      ['Attachments', m.attachments.filter(a => !a.inline).map(a => a.name).join(', ')]]
      .map(([label, value]) => value && h('div', null, h('b', null, `${label}: `), value)),
    h('hr'), m.html ? [...clean(m.html, { styles: true }).childNodes] : h('pre', { class: 'mail' }, m.text ?? ''));
  document.getElementById('print')?.remove();
  document.body.append(sheet);
  addEventListener('afterprint', () => sheet.remove(), { once: true });
  print();
}

// Shows a picture over the page.
async function showPicture(url, name) {
  try {
    const response = await fetch(url);
    if (!response.ok) throw new Error('This picture cannot be shown. Download it instead.');
    const source = await readFile(await response.blob(), true);
    const type = response.headers.get('content-type');
    const image = h('img', { alt: name });
    image.setAttribute('src', `data:${type};base64,${source}`);
    const shut = button('Close', () => cover.remove(), 'primary');
    const cover = h('div', { class: 'overlay', role: 'dialog', ariaLabel: name, onclick: e => { if (e.target === cover) cover.remove(); } },
      h('figure', null, image, h('figcaption', null, name, ' ', shut)));
    document.body.append(cover);
    shut.focus();
  } catch (error) { say(error.message, true); }
}

// ---- right-click menu and keyboard ----


const typing = () => !!document.activeElement?.closest('input:not([type=checkbox]), textarea, select, [contenteditable=true]');

addEventListener('keydown', e => {
  if (!me || popup) return;
  if (e.key === 'Escape') {
    const top = document.querySelector('.menu') ?? document.querySelector('.overlay');
    if (top) return top.remove();
    if (typing() || state.module !== 'mail' || state.draft?.popped) return;
    if (state.checked.size) { state.checked.clear(); return void render(); }
    if (state.message) return void go({ message: null });
    return;
  }
  if (typing() || e.ctrlKey || e.metaKey || e.altKey || state.module !== 'mail' || !view || document.querySelector('.menu, .overlay, #compose-window')) return;
  const step = e.key === 'ArrowDown' ? 1 : e.key === 'ArrowUp' ? -1 : 0;
  // The arrows move through the list; in the reading pane they scroll as usual.
  if (step) {
    if (document.activeElement?.closest('.reading, .folders, nav, #ribbon')) return;
    const ids = view.ids(), at = ids.indexOf(state.message);
    const id = ids[Math.max(0, Math.min(ids.length - 1, at < 0 ? 0 : at + step))];
    if (id == null) return;
    e.preventDefault();
    return void view.open(id).then(() => main.querySelector('.list .item[aria-current]')?.focus());
  }
  const work = {
    Delete: view.remove, r: () => view.reply('reply'), a: () => view.reply('replyAll'), f: () => view.reply('forward'),
    u: view.read, s: view.flag, n: view.compose,
    '/': () => main.querySelector('.filter input[type=search]')?.focus()
  }[e.key.length === 1 ? e.key.toLowerCase() : e.key];
  if (!work) return;
  e.preventDefault();
  work();
});

// ---- new mail ----

let inboxSeen = null, lastSeen = '';

// Looks for changes every half minute, redraws if there are any and nothing is being typed, and tells of new mail.
async function poll() {
  if (!me || popup) return;
  quiet = true;
  try {
    await checkReminders().catch(() => {});
    const base = `/users/${me.id}/mail`;
    const folders = await api('GET', `${base}/folders`);
    const inbox = folders.find(f => f.type === 2);
    if (!inbox) return;
    const { messages } = await api('GET', `${base}/folders/${inbox.id}/messages`);
    const newest = messages.reduce((max, m) => Math.max(max, m.id), 0);
    const arrived = inboxSeen === null ? [] : messages.filter(m => m.id > inboxSeen && !m.read);
    inboxSeen = Math.max(inboxSeen ?? 0, newest);
    document.title = inbox.unread ? `(${inbox.unread}) ${siteName()}` : siteName();
    if (arrived.length) {
      const [first] = arrived;
      notify(arrived.length > 1 ? `${arrived.length} new messages` : first.from.replace(/"/g, '').replace(/ <.*>/, ''),
        first.subject || '(no subject)', 'webmail-new');
    }

    const at = state.at.mail;
    const shown = at?.folder && !(at.mailbox === me.id && at.folder === inbox.id)
      ? (await api('GET', `/users/${at.mailbox}/mail/folders/${at.folder}/messages?skip=${state.skip}&q=${encodeURIComponent(state.query)}`)).messages
      : null;
    const now = JSON.stringify([folders, messages.map(m => [m.id, m.read, m.flagged]), shown?.map(m => [m.id, m.read, m.flagged])]);
    const changed = lastSeen && now !== lastSeen;
    if (!changed) lastSeen = now;
    else if (state.module === 'mail' && !typing() && !document.querySelector('.menu, .overlay')) {
      lastSeen = now;
      await render();
    }
  } catch { /* the next check tries again */ } finally { quiet = false; }
}
setInterval(poll, 30000);

// ---- calendar, people, tasks, notes ----

const nouns = { calendar: 'Appointment', contacts: 'Contact', tasks: 'Task', notes: 'Note' };
// What a folder of each kind is called.
const folderNouns = { calendar: 'calendar', contacts: 'contact folder', tasks: 'task list', notes: 'notes folder' };
const newFolderNames = { calendar: 'New Calendar', contacts: 'New Contacts', tasks: 'New Tasks', notes: 'New Notes' };
const folderKinds = { calendar: 'calendar', contacts: 'contacts', tasks: 'tasks', notes: 'notes' };

// Who may make, rename and delete folders of a kind: the owner, and for calendars and contacts those who may change them.
const managesPim = (m, module) => m.own || m[module] === 2;

function addItemFolder(module, mailbox, folder) {
  state.at[module] = { mailbox, folder };
  go({ adding: true, editing: null, item: null });
}

const deleteItemFolder = (module, mailbox, folder) => confirm(`Delete "${folder.name}" and everything in it?`) && act(async () => {
  await api('DELETE', `/users/${mailbox}/folders/${folder.id}`);
  delete state.at[module];
}, 'Folder deleted.');

async function itemsModule(module) {
  const { tree, mailbox, folder } = await folderTree(module);
  const items = folder ? await api('GET', `/folders/${folder.id}/items`) : [];
  if (module === 'calendar') items.sort((a, b) => a.data.start.localeCompare(b.data.start));
  else items.sort((a, b) => String(itemLabel(module, a.data)).localeCompare(String(itemLabel(module, b.data))));
  const selected = items.find(i => i.id === state.item);
  const writable = folder && folder.canWrite !== false;
  // A new appointment opens over the calendar; everything else in the reading pane.
  const edit = item => go({ item: item.id, adding: false, extra: null, editing: { item, folder: folder.id,
    popped: module === 'calendar' && !item.id, serial: ++drafts, editor: { id: folder.id, kind: folder.kind, own: mailbox.own } } });
  const remove = (item = selected) => confirm('Delete this item? Phones remove it too.') && act(async () => {
    await api('DELETE', `/folders/${folder.id}/items/${item.id}`);
    state.item = state.editing = null;
  }, 'Deleted.');

  const editing = state.editing?.folder === folder?.id ? state.editing : null;
  if (editing) editing.node ??= itemEditor(ui, { ...folder, own: mailbox.own }, editing.item);

  const ribbonGroups = [
    [writable && tool('plus', `New ${nouns[module]}`, () => edit({ id: null, data: {} }), 'primary'), tool('refresh', 'Refresh', () => go({})),
      writable && module !== 'notes' && tool('open', 'Import', () => importItems(ui, folder))],
    writable && selected ? [tool('edit', 'Edit', () => edit(selected)), tool('trash', 'Delete', () => remove())] : [],
    // Following and sharing calendars, and being booked, are the owner's own business.
    module === 'calendar' && mailbox.own && folder ? [tool('open', 'Calendar links', () => go({ extra: 'links', editing: null, adding: false })),
      tool('plus', 'Booking page', () => go({ extra: 'booking', editing: null, adding: false }))] : [],
    module === 'contacts' && mailbox.own ? [tool('plus', 'Contact groups', () => go({ extra: 'groups', editing: null, adding: false }))] : [],
    managesPim(mailbox, module) ? [folderTool('folder', `New ${folderNouns[module]}`, () => go({ adding: true, editing: null })),
      folderTool('edit', `Rename ${folderNouns[module]}`,
        () => renameFolder(`/users/${mailbox.id}/folders/${folder.id}`, folder), !!folder && !folder.standard),
      folderTool('trash', `Delete ${folderNouns[module]}`, () => deleteItemFolder(module, mailbox.id, folder), !!folder && !folder.standard)] : []
  ];

  let detail = null;
  if (state.adding) {
    const name = input(newFolderNames[module], { required: true });
    detail = panel(`New ${folderNouns[module]}`, form(() => act(async () => {
      await api('POST', `/users/${mailbox.id}/folders`, { name: name.value, kind: folderKinds[module] });
      state.adding = false;
    }, 'Folder created.'), 'Create', field('Name', name)), button('Cancel', () => go({ adding: false })));
  } else if (editing && !editing.popped) detail = editing.node;
  else if (state.extra && module === 'calendar' && mailbox.own && folder) {
    const base = `/users/${mailbox.id}`;
    detail = h('div', null, state.extra === 'links' ? feedPanel(ui, base, folder, await api('GET', base + '/calendars'))
      : bookingPanel(ui, base, await api('GET', base + '/booking')), button('Close', () => go({ extra: null })));
  } else if (state.extra === 'groups' && module === 'contacts' && mailbox.own) {
    detail = h('div', null, groupsPanel(`/users/${mailbox.id}`, await api('GET', `/users/${mailbox.id}/contactgroups`)),
      button('Close', () => go({ extra: null })));
  }

  // What a right click on one entry offers.
  const itemMenu = item => () => [
    ['Open', () => go({ item: item.id, editing: null, adding: false })],
    writable && ['Edit', () => edit(item)],
    writable && ['Delete', () => remove(item)]
  ].filter(Boolean);

  if (module === 'calendar') {
    const month = folder ? calendarView(ui, items,
      item => writable ? edit(item) : item.id && go({ item: item.id }), () => render(), writable ? itemMenu : null)
      : h('p', { class: 'muted pad' }, 'No calendar is available.');
    const info = !detail && selected && card(module, selected.data);
    return { ribbon: ribbonGroups, panes: [tree, ...(detail ? [pane('list pad', month), pane('reading', detail)]
      : [pane('wide', month, info)])] };
  }

  const filter = input('', { type: 'search', placeholder: `Find in ${folder?.name ?? 'folder'}`, ariaLabel: 'Filter this list' });
  let letter = null;
  const rows = items.flatMap(item => {
    const label = String(itemLabel(module, item.data));
    const initial = module === 'contacts' ? label.slice(0, 1).toUpperCase() : null;
    const head = initial && initial !== letter ? h('h3', null, letter = initial) : null;
    const line = h('button', { type: 'button', class: 'item', ariaCurrent: item.id === state.item ? 'true' : null,
      onclick: () => go({ item: item.id, editing: null, adding: false }) },
      avatar(label), h('span', { class: 'who' }, label), h('span', { class: 'side' }), h('span', { class: 'sub' }, itemSummary(ui, module, item.data)));
    line.menu = itemMenu(item);
    return [head, line];
  });
  filter.addEventListener('input', () => {
    const words = filter.value.toLowerCase();
    listPane.querySelectorAll('.item').forEach(row => row.hidden = !row.textContent.toLowerCase().includes(words));
  });
  const listPane = pane('list', folder && h('div', { class: 'filter' }, filter),
    rows.length ? rows : h('p', { class: 'muted pad' }, 'Nothing here yet.'));
  return { ribbon: ribbonGroups, panes: [tree, listPane, pane('reading',
    detail ?? (selected ? card(module, selected.data) : nothing(module, 'Select an entry to see it.')))] };
}

// Personal lists of addresses; typing a group's name in To puts everyone in it there.
function groupsPanel(base, groups) {
  const editor = group => {
    const name = input(group?.name ?? '', { required: true });
    const members = h('textarea', { rows: 4, required: true, value: (group?.members ?? []).join('\n') });
    return form(() => act(() => api('POST', base + '/contactgroups', { id: group?.id ?? 0, name: name.value, members: members.value }), 'Saved.'),
      'Save group', field('Name', name), field('Addresses', members, 'One a line, or separated by commas.'));
  };
  return panel('Contact groups',
    groups.map(g => h('details', null, h('summary', null, `${g.name} (${g.members.length})`), editor(g),
      button('Delete group', () => confirm(`Delete "${g.name}"? Contacts are not touched.`)
        && act(() => api('DELETE', `${base}/contactgroups/${g.id}`), 'Deleted.'), 'danger'))),
    h('h3', null, 'New group'), editor(null));
}

// A read-only view of one entry.
function card(module, d) {
  const rows = module === 'contacts'
    ? contactFields.filter(([key]) => d[key] && key !== 'firstName' && key !== 'lastName').map(([key, title]) => [title, d[key]])
    : module === 'calendar' ? [['When', itemSummary(ui, module, d)], ['Where', d.location], ['Organizer', d.organizer],
      ['Guests', (d.attendees ?? []).map((a, i) => `${a} (${d.answers?.[i] ?? 'no answer'})`).join(', ')]]
    : module === 'tasks' ? [['Status', itemSummary(ui, module, d)]] : [];
  const notes = module === 'notes' ? d.text : d.notes;
  return h('article', null, h('h2', null, itemLabel(module, d)),
    h('dl', null, rows.filter(([, value]) => value).flatMap(([title, value]) => [h('dt', null, title), h('dd', null, value)])),
    notes && h('pre', { class: 'mail' }, notes));
}

// ---- search results ----

async function openHit(hit) {
  const module = hit.type;
  state.at[module] = { mailbox: hit.mailboxId, folder: hit.folderId };
  state.open.add(hit.mailboxId);
  await go({ module, message: module === 'mail' ? hit.id : null, item: module === 'mail' ? null : hit.id,
    draft: null, editing: null, query: '', skip: 0, adding: false });
}

function searchModule() {
  const { words, hits } = state.found;
  const groups = Object.entries(modules).map(([type, name]) => [name, hits.filter(hit => hit.type === type)]).filter(([, list]) => list.length);
  return {
    ribbon: [[tool('close', 'Close search', () => go({ module: 'mail' }))]],
    panes: [pane('full', h('h2', null, `${hits.length} result(s) for “${words}”`),
      groups.map(([name, list]) => [h('div', { class: 'list' }, h('h3', null, `${name} (${list.length})`), list.map(hit =>
        h('button', { type: 'button', class: 'item', onclick: () => openHit(hit) },
          avatar(hit.title || '?'), h('span', { class: 'who' }, hit.title || '(no title)'),
          h('span', { class: 'side' }, hit.date ? new Date(hit.date).toLocaleDateString() : ''),
          h('span', { class: 'sub' }, [hit.detail, `${hit.mailbox} › ${hit.folder}`].filter(Boolean).join(' — ')))))]),
      !hits.length && h('p', { class: 'muted' }, 'Nothing matched.'))]
  };
}

// ---- settings ----

// The person's own contact details, as far as the administrator lets them see or change them.
async function myDetails() {
  const { access, fields, profile } = await api('GET', '/myprofile');
  if (access === 'hidden') return null;
  const rows = profileFields.map(([key, label]) => {
    const node = input(profile[key], { maxLength: 200, disabled: !fields.includes(key) });
    return { key, node, row: field(label, node) };
  });
  const note = h('p', { class: 'muted' }, fields.length ? 'Greyed fields are managed by your administrator.'
    : 'These are managed by your administrator.');
  const grid = h('div', { class: 'detail-grid' }, rows.map(r => r.row));
  return panel('My details', note, fields.length
    ? form(() => act(() => api('PUT', '/myprofile', Object.fromEntries(rows.map(r => [r.key, r.node.value]))), 'Saved.'), 'Save my details', grid)
    : grid);
}

async function settingsModule() {
  const current = input('', { type: 'password', required: true, autocomplete: 'current-password' });
  const next = password();
  next.required = true;
  const [personal, folders, blocked, apps] = await Promise.all([personalView(ui, me), api('GET', `/users/${me.id}/mail/folders`),
    api('GET', `/users/${me.id}/blocked`), api('GET', `/users/${me.id}/appsessions`)]);
  const shared = await api('GET', `/users/${me.id}/files`);
  const details = await myDetails();
  const passkeys = !me.directory && await passkeyPanel(api, me.email);
  const [devices, recovery] = await Promise.all([api('GET', `/users/${me.id}/mydevices`), api('GET', `/users/${me.id}/recovery`)]);
  const device = (d, verb) => () => act(() => api('POST', `/users/${me.id}/mydevices/${encodeURIComponent(d.deviceId)}/${verb}`), 'Done.');
  const rescue = input(recovery.address, { type: 'email' }), proof = input('', { type: 'password', required: true, autocomplete: 'current-password' });
  const sender = input('', { type: 'text', required: true, placeholder: 'name@example.com, or @example.com for a whole domain' });
  const choice = (key, options, after = () => {}) => {
    const node = select(options, String(prefs[key]));
    node.addEventListener('change', () => { prefs[key] = typeof prefs[key] === 'number' ? Number(node.value) : node.value; savePrefs(); after(); });
    return node;
  };
  const toggle = (key, label) => {
    const node = box(prefs[key]);
    node.addEventListener('change', () => { prefs[key] = node.checked; savePrefs(); });
    return check(label, node);
  };
  const delay = input(String(undoSeconds()), { type: 'number', min: '0', max: '120', step: '5' });
  delay.addEventListener('change', () => {
    prefs.undo = Math.min(120, Math.max(0, Math.round(Number(delay.value) || 0)));
    delay.value = prefs.undo;
    savePrefs();
  });
  const wanted = box(prefs.notify && window.Notification?.permission === 'granted');
  wanted.disabled = !window.Notification;
  wanted.addEventListener('change', async () => {
    if (wanted.checked) wanted.checked = await allowNotifications();
    else { prefs.notify = false; savePrefs(); await unsubscribePush(); }
  });
  const test = () => notify('Test notification', 'Notifications are working.', 'webmail-test');
  const keys = [['R / A / F', 'Reply, reply all, forward'], ['Delete', 'Delete the selected messages'], ['U / S', 'Read or unread, flag'],
    ['N', 'New message'], ['↑ ↓', 'Move through the list'], ['/', 'Search the folder'], ['Ctrl+Enter', 'Send the message being written'],
    ['Esc', 'Close or clear the selection'], ['Right-click', 'More commands on a message']];
  // personalView gives: signatures, templates, out of office, rules, app passwords, certificate, recovery, sign-ins.
  const [signing, templates, away, filing, appPasswords, certificate, recoverable, signins] = personal;
  const ownMail = [signing, templates, away, filing, certificate], ownSecurity = [appPasswords, signins];
  const settingsTabs = parts => {
    const view = tabs('mysettings', [['general', 'General', ...parts.general, ...parts.general2],
      ['mail', 'Mail', ...parts.mail], ['security', 'Sign-in and devices', ...parts.security2, ...parts.security],
      ['files', 'Files and import', ...parts.files, recoverable]].map(([id, label, ...content]) => [id, label, ...content.filter(Boolean)]));
    return [view.bar, ...view.bodies];
  };
  return {
    ribbon: [[tool('mail', 'Back to mail', () => go({ module: 'mail' }))]],
    panes: [pane('full', ...settingsTabs({ general: [details, timeZonePanel(api, act, me.id), appearancePanel(chrome,
      field('Reading pane', choice('pane', [['right', 'On the right'], ['bottom', 'At the bottom'], ['off', 'Off']])),
      toggle('compact', 'Compact message list'), toggle('conversations', 'Group messages into conversations (by subject, within a page)')),
      panel('Sending', field('Seconds to undo after sending', delay, 'From 0 (send at once) to 120.')),
      panel('Desktop notifications', h('p', { class: 'muted' }, 'New mail and reminders, also after webmail is closed, as long as the browser may run in the background. Signing out stops them.'),
        check('Show desktop notifications on this device', wanted),
        h('div', { class: 'actions' }, button('Send a test notification',
          () => canNotify() ? test() : say('Turn notifications on first.', true)))),
      panel('Install as an app', h('p', { class: 'muted' }, installedApp ? 'You are using the installed app.'
        : 'Puts webmail on the desktop or home screen in its own window, where it stays signed in. The server needs a certificate the browser trusts.'),
        !installedApp && h('div', { class: 'actions' }, button('Install app', install, 'primary')),
        apps.length > 0 && table(['Signed-in app', 'Since', 'Last used', ''], apps.map(a => [a.label, when(a.created), when(a.used),
          button('Sign out', () => act(() => api('DELETE', `/users/${me.id}/appsessions/${a.id}`), 'That app was signed out.'), 'danger')]))),
      ], security: [
      panel('Devices', h('p', { class: 'muted' }, 'Phones and tablets that sync this mailbox.'),
        devices.length ? table(['Type', 'ID', 'Last seen', ''], devices.map(d => [d.waiting ? `${d.deviceType} (waiting)` : d.deviceType,
          d.deviceId, when(d.lastSeen), h('div', { class: 'actions' }, d.waiting && button('Allow', device(d, 'approve'), 'primary'),
            button('Forget', () => confirm('Forget this device? It has to be set up to sync again.') && device(d, 'remove')()))]))
          : h('p', { class: 'muted' }, 'None yet.')),
      recovery.enabled && panel('Forgotten password', h('p', { class: 'muted' }, 'A link to choose a new password can be sent to an address you can read without this one.'),
        form(() => act(() => api('PUT', `/users/${me.id}/recovery`, { address: rescue.value, password: proof.value }), 'Saved.'), 'Save',
          field('Recovery address', rescue, 'Empty turns it off.'), field('Current password', proof))),
      ], mail: [
      panel('Blocked and trusted senders', h('p', { class: 'muted' }, 'Mail from a blocked sender goes to Junk Email.'),
        blocked.length > 0 && table(['Sender', '', ''], blocked.map(b => [b.value, b.allow ? 'never junk' : 'blocked',
          button('Remove', () => act(() => api('DELETE', `/users/${me.id}/blocked/${b.id}`), 'Removed.'))])),
        form(() => act(() => api('POST', `/users/${me.id}/blocked`, { value: sender.value }), 'Sender blocked.'), 'Block', field('Sender', sender))),
      ...ownMail,
      ], security2: [...ownSecurity, passkeys,
      !me.directory && panel('Change password', form(() => act(() => api('POST', '/password', { current: current.value, password: next.value }),
        'Password changed. Update it in your phones and mail programs.'), 'Change password',
        field('Current password', current), field('New password', next, 'At least 8 characters.'))),
      ], files: [
      shared.enabled && panel('Files sent as links', h('p', { class: 'muted' },
        `A file over ${shared.overMb} MB that you attach is stored here and sent as a link. Anyone with the link can download it for ${shared.days} days.`),
        shared.files.length ? table(['File', 'Size', 'Until', 'Downloads', ''], shared.files.map(f => [f.name, size(f.size), when(f.expires), String(f.downloads),
          button('Remove', () => confirm(`Stop the link to "${f.name}" working?`) &&
            act(() => api('DELETE', `/users/${me.id}/files/${f.id}`), 'The link no longer works.'), 'danger')]))
          : h('p', { class: 'muted' }, 'Nothing is shared.')),
      importPanel('/mail/api', me.id, folders),
      ], general2: [
      panel('Keyboard shortcuts', table(['Key', 'Does'], keys)),
      panel(me.email, h('p', { class: 'muted' }, `Using ${size(me.bytes)}${me.quotaMb ? ` of ${me.quotaMb} MB` : ''}.`))] }))]
  };
}

start();
