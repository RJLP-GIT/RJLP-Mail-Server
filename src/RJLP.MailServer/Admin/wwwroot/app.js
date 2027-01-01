// Administration pages for the mail server. Plain ES modules, no framework and no build step.
//
// The pages look like webmail: a suite header, an app rail, a command bar and panes (webmail.css does both).
// Layout of this file: the list of pages and who may open each, the frame (rail, folder pane, search, page
// switching), then one function per page (each returns the elements to show): home, mailboxes and one mailbox, search,
// settings, certificates, DNS, queue, logs, account, backups, sharing and groups. Administrators, roles and tokens
// are in access.js, and the icons on the Home page in home.js.
//
// All text reaches the page through text nodes, never innerHTML: names, addresses and log lines are untrusted.
import { mailView, openMessage } from './mailbox.js';
import { pimView, openItem } from './pim.js';
import { personalView } from './personal.js';
import { h, say, client, actions, button, field, check, input, box, select, panel, table, form, password, when, size, readFile, importPanel, zoneSelect, timeZonePanel, profileFields, logoImage, headerLogo, staySelect, stayChoices } from './ui.js';
import { modulesArea } from './modules.js';
import { vulnerabilityPage } from './security-updates.js';
import { haPage } from './ha.js';
import { upgradePage } from './upgrade.js';
import { migrationPage } from './migration.js';
import { restoreMail } from './restore.js';
import { passkeyButton, passkeyPanel } from './passkeys.js';
import { organizationArea, policyEditor } from './organization.js';
import { administratorsPage, rolesPage, tokensPage } from './access.js';
import { tiles } from './home.js';
import { sitesPage, siteSelector } from './sites.js';
import { isDark, applyTheme, watchTheme, appearancePanel, setSiteStyle, icon, tool, avatar, nothing, pane, tabs, openTabs } from './frame.js';

const main = document.getElementById('main');
const nav = document.getElementById('nav');
const searchBar = document.getElementById('search');
const tools = document.getElementById('tools');
const ribbon = document.getElementById('ribbon');
const heading = document.getElementById('title');
let signedIn = null;
let brand = { siteName: '', company: '' };  // what the site is called
let role = 'full';        // the signed-in administrator's role, and what it lets them do
let site = null;          // the further site being worked in, or null for the first
let superAdmin = false;   // whether sites are theirs to manage
let permissions = [];
const full = () => role === 'full';
// What the super administrator keeps in a site that does not let them at its mail.
const keeperPages = ['dashboard', 'dns', 'certificate', 'backups'];
const can = (...ids) => full() || ids.some(id => permissions.includes(id));
let helping = null;       // the mailbox opened for sign-in help or contact details
let page = 'dashboard';
const api = client('/api', () => start());
const act = actions(() => show(page));

// The app rail: each area with its drawing and its pages, which are listed in the folder pane and on the Home page.
const areas = [['Home', 'home', ['dashboard']],
  ['People', 'contacts', ['users', 'lockouts', 'groups', 'migrate']],
  ['Access', 'key', ['sites', 'admins', 'roles', 'tokens', 'account']],
  ['Mail flow', 'mail', ['queue', 'trace', 'blocked', 'dns', 'reports']],
  ['Settings', 'settings', ['settings', 'network', 'delivery', 'security', 'geo', 'signin', 'modules', 'certificate', 'customization']],
  ['Server', 'server', ['connection', 'clock', 'backups', 'alerts', 'logs', 'updates', 'cve', 'ha']]];
const lastIn = {};        // the page last open in each area
const extra = () => ({ api, act, go, show });
// Address fragment -> [title, render, drawing, what it is for, who may open it]. Who is "full" for full
// administrators only, a list of permissions any one of which will do, or nothing for everyone.
const pages = {
  dashboard: ['Home', dashboard, 'home'],
  users: ['Mailboxes', () => can('mailboxes', 'content') ? users() : helpdeskPage(), 'contacts', 'Accounts, devices and storage', ['mailboxes', 'content', 'resets', 'details']],
  lockouts: ['Lockouts', lockoutsPage, 'lock', 'Let people who are locked out back in', ['resets']],
  groups: ['Groups', groups, 'group', 'Groups and distribution lists', ['groups']],
  migrate: ['Move mail in', () => migrationPage(api, act, () => show('migrate')), 'import', 'Copy mail from another server', ['content']],
  sites: ['Sites', () => sitesPage({ ...extra(), changed: frame }), 'globe', 'Further mail domains, each kept apart', 'full'],
  admins: ['Administrators', () => administratorsPage(extra()), 'shield', 'Who may use these pages', 'full'],
  roles: ['Roles', () => rolesPage(extra()), 'role', 'What each kind of administrator may do', 'full'],
  tokens: ['API tokens', () => tokensPage(extra()), 'code', 'Access for scripts', 'full'],
  account: ['My account', account, 'user', 'Your password, two-factor and look'],
  queue: ['Mail queue', queue, 'clock', 'Mail waiting to be sent', ['mailflow']],
  trace: ['Message trace', trace, 'search', 'What happened to a message', ['mailflow']],
  blocked: ['Blocked and lockouts', blockedPage, 'block', 'Block and allow lists, failed sign-ins', ['mailflow']],
  dns: ['DNS', dns, 'globe', 'Records to publish and DKIM', ['mailflow']],
  reports: ['Mail reports', mailReports, 'chart', 'DMARC and TLS reports', ['mailflow']],
  settings: ['General', () => settings('settings'), 'sliders', 'Server name, mail domains, updates', ['server']],
  network: ['Network and ports', () => settings('network'), 'network', 'HTTPS, SMTP, IMAP and Outlook', ['server']],
  delivery: ['Mail delivery', () => settings('delivery'), 'send', 'Relay, filtering and retention', ['server']],
  security: ['Security', () => settings('security'), 'lock', 'Devices, lockout, passwords and limits', ['server']],
  geo: ['Country filtering', () => settings('geo'), 'globe', 'Limit sign-ins and junk mail by country', ['server']],
  signin: ['Sign-in services', () => settings('signin'), 'key', 'Single sign-on, directory and webmail', ['server']],
  modules: ['Modules', () => settings('modules'), 'puzzle', 'Virus and spam scanning', ['server']],
  certificate: ['Certificate', certificate, 'certificate', "Let's Encrypt and your own", ['server']],
  customization: ['Customization', customization, 'palette', 'Names, logo, look and signatures', ['customization']],
  connection: ['Health', health, 'heart', 'Whether everything answers', ['monitoring']],
  clock: ['Date and time', clockPage, 'clock', "The server's clock and time zone", ['monitoring']],
  backups: ['Backups', backups, 'archive', 'Back up and restore', ['backups']],
  alerts: ['Alerts', alertsPage, 'bell', 'Warnings by email', ['monitoring']],
  logs: ['Logs', logs, 'log', 'What the server has been doing', ['monitoring']],
  updates: ['Updates', () => upgradePage(api, act, () => show('updates')), 'update', 'Install a newer version', 'full'],
  cve: ['Vulnerabilities', () => vulnerabilityPage(api, act, () => show('cve'), go), 'shield', 'Known security faults and patching', 'full'],
  ha: ['High availability', () => haPage(api, act, () => show('ha')), 'network', 'A standby server that can take over', 'full']
};
function allowed(key) {
  const needs = pages[key][4];
  if (role === 'sitekeeper') return keeperPages.includes(key);
  if (key === 'sites') return superAdmin && !site;
  // These are about the whole server, or your own sign-in, and belong to the first site.
  if (site && (key === 'updates' || key === 'ha' || key === 'modules' || key === 'cve' || superAdmin && (key === 'account' || key === 'tokens'))) return false;
  // Whoever has the mail flow pages lifts lockouts there.
  if (key === 'lockouts' && can('mailflow')) return false;
  return !needs || (needs === 'full' ? full() : can(...needs));
}
// The areas with something in them; "My account" alone is not worth a place, being at the top of every page.
const shownAreas = () => areas.map(([label, drawing, keys]) => [label, drawing, keys.filter(allowed)])
  .filter(([, , keys]) => keys.some(key => key !== 'account'));
// Pages reached from other pages rather than the folder pane: [title, render, the entry to highlight].
const hidden = { user: ['Mailbox', userPage, 'users'], setup: ['Setup sheet', setupSheet, 'users'], search: ['Search', searchPage, null] };

// What the views shared with webmail need from this page. They ask for "mail" or "data", which are tabs of a mailbox.
const ui = () => ({ h, api, apiBase: '/api', userId: selected?.id, userEmail: selected?.email, act, say, button, field, input, box, check, select, panel, table, form,
  show: name => { userTab = name; return show('user'); }, when, size, readFile });

let selected = null;      // the mailbox being worked on
let userTab = 'profile';  // and which of its tabs
let found = null;         // the last search

const go = (name, tab) => {
  say('');
  if (tab) openTabs[name] = tab;
  return show(name);
};

// Renders a page. Pages are rebuilt from the server each time, so there is no client-side state to keep
// in step (apart from which mailbox, folder and item are open). A page returns either its content, shown in
// one wide pane, or { ribbon, content } or { ribbon, panes } to add commands or lay out panes of its own.
async function show(name) {
  if (pages[name] ? !allowed(name) : hidden[name]?.[2] && !allowed(hidden[name][2])) name = 'dashboard';
  page = name;
  const [title, render, parent] = hidden[name] ?? pages[name];
  if (!hidden[name]) { location.hash = name; selected = null; }
  const current = hidden[name] ? parent : name;
  const area = shownAreas().find(a => a[2].includes(current));
  if (area) lastIn[area[0]] = current;
  if (current !== 'users') { ticked.clear(); adding = null; helping = null; }
  heading.textContent = [site?.domain ?? brand.siteName, `${title} - ${signedIn}`].filter(Boolean).join(' · ');
  document.title = `${title} - ${brand.siteName ? `${brand.siteName} administration` : 'RJLP-Mail Server administration'}`;
  nav.replaceChildren(...shownAreas().map(([label, drawing, keys]) => h('button', { type: 'button',
    ariaCurrent: keys.includes(current) ? 'page' : null, onclick: () => go(lastIn[label] ?? keys[0]) }, icon(drawing), label)));
  try {
    const result = await render();
    if (page !== name) return;
    const view = Array.isArray(result) ? { content: result } : result;
    // Panes keep their place when the same thing is drawn again, for instance after saving.
    const places = new Map([...main.children].filter(c => c.dataset.scroll).map(c => [c.dataset.scroll, c.scrollTop]));
    // Search and My account belong to no area of their own, so search lists every page.
    const listed = area ? [area] : current === 'account' ? [['You', 'key', ['account']]] : shownAreas();
    const folders = !view.alone && pane('folders', ...listed.flatMap(([label, , keys]) => [h('h3', null, label), ...keys.map(key =>
      h('button', { type: 'button', ariaCurrent: key === current ? 'page' : null, onclick: () => go(key) }, icon(pages[key][2]), pages[key][0]))]));
    const panes = [folders, ...view.panes ?? [scrolls(name, pane('wide', h('h1', null, title), ...view.content.filter(Boolean)))]].filter(Boolean);
    const groups = [...view.ribbon ?? [], [tool('refresh', 'Refresh', () => { say(''); show(name); })]];
    ribbon.replaceChildren(...groups.filter(g => g.some(Boolean)).map(g => h('div', { class: 'group' }, g)));
    main.replaceChildren(...panes);
    for (const node of panes) if (places.has(node.dataset.scroll)) node.scrollTop = places.get(node.dataset.scroll);
  } catch (error) { say(error.message, true); }
}

// Names what a pane is showing, so that its scroll position survives a redraw of the same thing.
const scrolls = (key, node) => { node.dataset.scroll = key; return node; };

// Entry point: shows the requested page if signed in, otherwise first-run setup or sign-in.
async function start() {
  const session = await (await fetch('/api/session')).json();
  document.body.classList.toggle('signed-out', !session.name);
  exposureWarning(session.exposed);
  signedIn = session.name;
  role = session.role ?? 'full';
  permissions = session.permissions ?? [];
  site = session.site ?? null;
  domains = session.domains ?? [];
  superAdmin = session.superAdmin ?? false;
  brand = session.organization ?? brand;
  setSiteStyle(brand.appearance);
  headerLogo(brand.logo);
  if (session.name) {
    frame();
    return show(pages[location.hash.slice(1)] ? location.hash.slice(1) : 'dashboard');
  }

  heading.textContent = brand.siteName || 'RJLP-Mail Server';
  document.title = brand.siteName ? `${brand.siteName} administration` : 'RJLP-Mail Server administration';
  for (const node of [nav, searchBar, tools, ribbon]) node.replaceChildren();
  const setup = session.setupRequired;
  const code = input('', { required: true, autocomplete: 'off' });
  const name = input(setup ? 'admin' : '', { required: true, autocomplete: 'username' });
  const secret = input('', { type: 'password', required: true, autocomplete: setup ? 'new-password' : 'current-password' });
  const otp = input('', { autocomplete: 'one-time-code', inputMode: 'numeric' });
  const otpField = field('Authenticator code', otp, 'Six digits from your app, or one of your recovery codes.');
  otpField.hidden = true;
  const stay = staySelect(session.maxStay);
  const submit = async () => {
    try {
      say('');
      await api('POST', setup ? '/setup' : '/login', { name: name.value, password: secret.value, token: code.value, code: otp.value,
        stay: Number(stay.value) });
      await start();
    } catch (error) {
      if (error.data?.totpRequired) { otpField.hidden = false; otp.required = true; otp.focus(); }
      say(error.message, !error.data?.totpRequired);
    }
  };
  main.replaceChildren(h('h1', null, setup ? 'Create the administrator account' : 'Sign in'), panel(null,
    logoImage(brand.logo, 'logo-preview'), brand.company && h('p', { class: 'muted' }, brand.company),
    form(submit, setup ? 'Create account' : 'Sign in',
      setup && field('Setup code', code, 'Found in admin-setup-token.txt in the server\'s data directory.'),
      field('Name', name), field('Password', secret, setup && 'At least 8 characters.'), otpField,
      field('Stay logged in for:', stay)),
    !setup && h('div', { class: 'actions' }, passkeyButton(api, start, () => `?stay=${stay.value}`),
      session.sso && h('a', { class: 'button', href: '/api/oidc/start',
        onclick: e => { e.currentTarget.href = `/api/oidc/start?stay=${stay.value}`; } }, session.sso))));
}

// Stays until a full administrator dismisses it; who did is shown on the health page.
function exposureWarning(endpoint) {
  const box = document.getElementById('exposed');
  box.hidden = !endpoint;
  box.replaceChildren(...!endpoint ? [] : [
    h('span', null, `Warning: this administration interface is accessible from outside this computer (${endpoint}). ` +
      'Limit who may use it under Settings, Security or Country filtering, and use two-factor sign-in.'),
    button('Dismiss', () => act(async () => { await api('POST', '/admin/exposure/acknowledge'); exposureWarning(null); }, '', false), 'primary')]);
}

function frame() {
  const words = input('', { type: 'search', placeholder: 'Search mailboxes, groups, settings and the open mailbox', ariaLabel: 'Search' });
  searchBar.replaceChildren(!can('mailboxes', 'content', 'groups') ? '' : h('form', { onsubmit: e => { e.preventDefault(); search(words.value.trim(), false); } },
    words, h('button', null, 'Search')));
  const night = isDark();
  tools.replaceChildren(
    tool(night ? 'sun' : 'moon', night ? 'Light' : 'Dark', () => { applyTheme(night ? 'light' : 'dark'); frame(); }),
    ...(site && superAdmin ? [] : [tool('key', 'My account', () => go('account'))]),
    tool('signOut', 'Sign out', () => act(async () => { await api('POST', '/logout'); await start(); }, '', false)));
  if (superAdmin) siteSelector(api, site?.id ?? '').then(choose => {
    tools.querySelector('.site-choice')?.remove();
    if (choose) tools.prepend(choose);
  }).catch(error => say(error.message, true));
}
watchTheme(() => { if (signedIn) frame(); });

// Home: what needs attention, and every page this administrator may open as icons in groups.
async function dashboard() {
  const d = can('monitoring', 'server') ? await api('GET', '/dashboard') : null;
  const stat = (label, value, target) => h('section', null, h('span', { class: 'muted' }, label),
    h('b', null, target && allowed(target) ? h('button', { type: 'button', class: 'link', onclick: () => go(target) }, String(value)) : String(value)));
  const groups = shownAreas().filter(([label]) => label !== 'Home').map(([label, drawing, keys]) => [label, drawing, keys.map(key => ({
    title: pages[key][0], drawing: pages[key][2], about: pages[key][3], open: () => go(key),
    words: settingIndex.filter(([, target]) => target === key).map(([name]) => name)
  }))]);
  const urgent = d ? d.advice.filter(a => a.level !== 'info').length : 0;
  const advice = d && panel('Recommendations', table(['', 'What to do', ''], d.advice.map(a => [
    h('span', { class: a.level === 'info' ? 'muted' : a.level + '-text' }, a.level === 'danger' ? 'Fix now' : a.level === 'warning' ? 'Warning' : 'Note'),
    a.text, allowed(a.page) && button('Open', () => go(a.page))])));
  return { alone: true, panes: [scrolls('home', pane('wide home',
    h('h1', null, brand.siteName || 'Control panel'),
    d && h('div', { class: 'grid' }, stat('Mailboxes', d.mailboxes, 'users'), stat('Messages', d.messages), stat('Storage', size(d.bytes)),
      stat('Devices', d.devices), stat('Queued mail', d.queued, 'queue')),
    urgent > 0 && h('p', { class: 'warning-text' }, `${urgent} thing(s) need attention. `,
      h('button', { type: 'button', class: 'link', onclick: () => advice.scrollIntoView() }, 'Show')),
    ...tiles(groups),
    advice,
    d && panel('This server', h('dl', null, h('dt', null, 'Name'), h('dd', null, d.hostname), h('dt', null, 'Running since'), h('dd', null, when(d.started)),
      h('dt', null, 'Certificate expires'), h('dd', null, when(d.certificateExpires)), ...d.system ? computer(d.system) : []))))] };
}

// The computer's figures, as terms and descriptions of the list above.
function computer(s) {
  const row = (term, value) => [h('dt', null, term), h('dd', null, value)];
  const unknown = 'Not available';
  const gb = bytes => `${(bytes / 1073741824).toFixed(1)} GB`;
  const lookup = s.asksPublicAddress ? 'Could not be determined' : 'Not asked for (see Settings, Monitoring)';
  return [
    ...row('CPU load', s.cpu === null ? unknown : `${s.cpu}% of ${s.processors} processor(s)`),
    ...row('Memory, total usable', s.memoryTotal === null ? unknown : gb(s.memoryTotal)),
    ...row('Memory in use', s.memoryUsed === null ? unknown : `${gb(s.memoryUsed)} (${Math.round(100 * s.memoryUsed / s.memoryTotal)}%)`),
    ...row('Memory used by the mail server', size(s.memoryServer)),
    ...s.sameAddress ? row('IP address (WAN)', s.publicAddress)
      : [...row('IP address (WAN)', s.publicAddress ?? lookup), ...row('IP address (local)', s.localAddresses.join(', ') || unknown)],
    ...row('Data folder', s.dataFolder),
    ...row('Program folder', s.programFolder)];
}

// ---- mailboxes ----

// Each protocol has a bit; a set bit switches it off.
const protocolNames = [[1, 'ActiveSync (phones)'], [2, 'IMAP'], [32, 'POP3'], [4, 'Webmail'], [8, 'Sending through SMTP'], [16, 'CalDAV and CardDAV']];
let userFilter = '', userStatus = 'all';

const change = (user, values) => api('PUT', `/users/${user.id}`,
  { displayName: user.displayName, enabled: user.enabled, quotaMb: user.quotaMb, password: '', ...values });
const fullness = user => user.quotaMb ? user.bytes / (user.quotaMb * 1048576) : 0;
const openUser = (user, tab = 'profile') => { selected = user; userTab = tab; go('user'); };

const statuses = {
  all: ['All mailboxes', () => true], enabled: ['Can sign in', u => u.enabled], disabled: ['Sign-in disabled', u => !u.enabled],
  full: ['Storage nearly full', u => fullness(u) >= 0.9], blocked: ['Webmail two-factor needs a reset', u => u.webmail === 'blocked'],
  nodevice: ['No device connected', u => !u.devices.length]
};

const ticked = new Set();  // mailboxes ticked for a change to several at once
let adding = null;         // 'new' or 'import' while that form fills the reading pane
let domains = [];          // the mail domains of the site being looked after

// The list of mailboxes (find, sort out, change several at once) and the commands that go with it.
function directory(list) {
  const filter = input(userFilter, { type: 'search', placeholder: 'Address, name or alias', ariaLabel: 'Find a mailbox' });
  const status = select(Object.entries(statuses).map(([key, [title]]) => [key, title]), userStatus);
  status.ariaLabel = 'Show';
  const count = h('span', { class: 'muted' });
  const quota = input('', { type: 'number', min: 0, placeholder: 'MB', ariaLabel: 'Storage limit in MB', class: 'short' });

  const bulk = (verb, work) => () => {
    const targets = list.filter(u => ticked.has(u.id));
    if (!targets.length) return say('Tick one or more mailboxes first.', true);
    if (confirm(`${verb} for ${targets.length} mailbox(es)?`))
      act(async () => { for (const user of targets) await work(user); ticked.clear(); }, 'Done.');
  };
  const rows = list.map(user => {
    const tick = box(ticked.has(user.id));
    tick.ariaLabel = `Select ${user.email}`;
    tick.addEventListener('change', () => { if (tick.checked) ticked.add(user.id); else ticked.delete(user.id); });
    const state = user.hold ? h('span', { class: 'warning-text sub' }, 'Legal hold')
      : user.shared ? h('span', { class: 'muted sub' }, 'Shared mailbox')
      : !user.enabled ? h('span', { class: 'danger-text sub' }, 'Sign-in disabled')
      : user.webmail === 'blocked' ? h('span', { class: 'warning-text sub' }, 'Two-factor needs reset')
      : fullness(user) >= 0.9 ? h('span', { class: 'warning-text sub' }, 'Storage nearly full') : null;
    const open = h('button', { type: 'button', class: 'item', ariaCurrent: selected?.id === user.id ? 'true' : null, onclick: () => openUser(user) },
      avatar(user.displayName || user.email), h('span', { class: 'who' }, user.displayName || user.email),
      h('span', { class: 'side' }, size(user.bytes)), h('span', { class: 'what' }, user.email), state);
    return { user, tick, row: h('div', { class: 'row' }, tick, open) };
  });
  const apply = () => {
    userFilter = filter.value;
    userStatus = status.value;
    const words = userFilter.toLowerCase();
    let shown = 0;
    for (const { user, tick, row } of rows) {
      row.hidden = !(statuses[userStatus][1](user) && [user.email, user.displayName, ...user.aliases].join(' ').toLowerCase().includes(words));
      // What is filtered away is never changed by a bulk action.
      if (row.hidden) { tick.checked = false; ticked.delete(user.id); } else shown++;
    }
    count.textContent = `${shown} of ${list.length} mailbox(es)`;
  };
  filter.addEventListener('input', apply);
  status.addEventListener('change', apply);
  apply();

  const every = box(false);
  every.ariaLabel = 'Select all shown';
  every.addEventListener('change', () => rows.filter(r => !r.row.hidden).forEach(r => {
    r.tick.checked = every.checked;
    r.tick.dispatchEvent(new Event('change'));
  }));

  const compose = kind => () => { say(''); adding = kind; go('users'); };
  return {
    list: scrolls('mailboxes', pane('list',
      h('div', { class: 'filter' }, filter, h('div', { class: 'filter-row' }, every, status), count),
      rows.map(r => r.row), !list.length && h('p', { class: 'muted pad' }, 'No mailboxes yet.'))),
    ribbon: !can('mailboxes') ? [] : [
      [tool('plus', 'New mailbox', compose('new'), 'primary'), tool('contacts', 'New shared mailbox', compose('shared')),
        tool('open', 'Import', compose('import'))],
      [tool('check', 'Allow sign-in', bulk('Allow sign-in', u => change(u, { enabled: true }))),
        tool('close', 'Disable sign-in', bulk('Disable sign-in', u => change(u, { enabled: false }))),
        tool('key', 'Reset two-factor', bulk('Reset webmail two-factor', u => api('POST', `/users/${u.id}/webmail/reset`))),
        quota, tool('save', 'Set limit', () => quota.value === '' ? say('Enter a limit; 0 means unlimited.', true)
          : bulk(`Set the limit to ${quota.value} MB`, u => change(u, { quotaMb: Number(quota.value) }))())]
    ]
  };
}

// A window in the middle of the screen, over the page. The page beneath cannot be used until it is closed; a click
// outside does not close it, so that nothing typed is lost by accident.
function popout(key, label, close, ...content) {
  return scrolls(key, h('div', { class: 'modal-back' }, h('div', { class: 'modal', role: 'dialog', ariaModal: 'true', ariaLabel: label },
    h('button', { type: 'button', class: 'modal-close', ariaLabel: 'Close', title: 'Close (Esc)', onclick: () => { say(''); close(); } }, '×'),
    ...content)));
}
addEventListener('keydown', e => {
  if (e.key !== 'Escape' || e.target.closest?.('input, textarea, select, [contenteditable=true]') || document.querySelector('.menu')) return;
  main.querySelector('.modal-close')?.click();
}, true);

// The list of mailboxes across the whole page, with a window over it when there is one.
function overList(view, window) {
  view.list.classList.add('whole-width');
  view.list.inert = Boolean(window);
  return { ribbon: view.ribbon, panes: [view.list, ...window ? [window] : []] };
}

// The Mailboxes page: the list, and the form for a new mailbox when asked for.
async function users() {
  const list = await api('GET', '/users');
  const title = { new: 'New mailbox', shared: 'New shared mailbox' }[adding] ?? 'Import several mailboxes';
  const close = () => { adding = null; show('users'); };
  return overList(directory(list), adding && popout(`users:${adding}`, title, close,
    h('h2', null, title), adding === 'new' ? newMailbox() : adding === 'shared' ? newSharedMailbox(list) : importMailboxes(list)));
}

// The start of an address, with the site's domain already there. A whole address typed in is taken as it is, and
// an empty box stays empty. An existing address on one of the domains is shown split the same way.
function newAddress(label, { value = '', required = true, help, placeholder = '' } = {}) {
  const [before, after] = value.split('@');
  const own = domains.find(d => d.toLowerCase() === after?.toLowerCase());
  const local = input(own ? before : value, { required, placeholder, autocomplete: 'off', spellcheck: false, ariaLabel: label });
  const choice = domains.length > 1 ? select(domains.map(d => [d, `@${d}`]), own ?? domains[0]) : null;
  choice?.setAttribute('aria-label', 'Domain');
  const suffix = h('span', { class: 'muted' }, choice ?? (domains.length ? `@${domains[0]}` : ''));
  suffix.hidden = local.value.includes('@');
  local.addEventListener('input', () => { suffix.hidden = local.value.includes('@'); });
  const whole = () => {
    const typed = local.value.trim();
    return !typed || typed.includes('@') || !domains.length ? typed : `${typed}@${choice?.value ?? domains[0]}`;
  };
  return { node: field(label, h('span', { class: 'address-at' }, local, suffix), help), whole };
}

// A mailbox nobody signs in to, such as info@ or sales@, made together with those who use it.
function newSharedMailbox(list) {
  const address = newAddress('Email address'), name = input('', { maxLength: 200 });
  const members = list.filter(u => !u.shared && !u.resource).map(u => ({ id: u.id, control: box(false), label: u.email }));
  const level = select([['2', 'Read and change'], ['1', 'Read only']], '2'), sendAs = box(true);
  return [h('p', { class: 'muted' }, 'Its mail, calendar and contacts appear beside each member\'s own. Nobody signs in to it directly.'),
    form(() => act(async () => {
      await api('POST', '/shared-mailboxes', { email: address.whole(), displayName: name.value.trim(),
        members: members.filter(m => m.control.checked).map(m => m.id), level: Number(level.value), sendAs: sendAs.checked });
      adding = null;
    }, 'Shared mailbox created.'),
      'Create shared mailbox', address.node, field('Display name', name),
      h('fieldset', { class: 'members' }, h('legend', null, 'Members'),
        members.length ? members.map(m => check(m.label, m.control)) : h('p', null, 'Create a mailbox for a person first.')),
      field('Members may', level), check('Members may send mail as this address', sendAs))];
}

function newMailbox() {
  const address = newAddress('Email address'), name = input(''), secret = password(), quota = input('0', { type: 'number', min: 0 });
  const first = input('', { maxLength: 200 }), last = input('', { maxLength: 200 }), renew = box(true);
  secret.required = true;
  return form(() => act(async () => {
    const full = [first.value.trim(), last.value.trim()].filter(Boolean).join(' ');
    const { id } = await api('POST', '/users', { email: address.whole(), displayName: name.value.trim() || full, password: secret.value,
      quotaMb: Number(quota.value) });
    if (full) await api('PUT', `/users/${id}/profile`, { firstName: first.value, lastName: last.value });
    if (renew.checked) await api('PUT', `/users/${id}/password-state`, { on: true });
    adding = null;
  }, 'Mailbox created.'),
    'Create mailbox', address.node, field('First name', first), field('Last name', last),
    field('Display name', name, 'Empty uses the first and last name.'), field('Password', secret, 'At least 8 characters.'),
    check('Ask for a new password at the first webmail sign-in', renew),
    field('Storage limit (MB)', quota, '0 means unlimited.'));
}

// One mailbox per line: address, name, password, limit. A missing password is generated and shown once.
function importMailboxes(existing) {
  const lines = h('textarea', { rows: 6, placeholder: 'sam@example.com, Sam Lee\nkim@example.com, Kim Roy, a long password, 2048' });
  const file = h('input', { type: 'file', accept: '.csv,.txt' });
  file.addEventListener('change', async () => { if (file.files[0]) lines.value = await readFile(file.files[0]); });
  const report = h('div');
  const generate = () => {
    const letters = 'abcdefghjkmnpqrstuvwxyzABCDEFGHJKMNPQRSTUVWXYZ23456789';
    let made = '';
    while (!(/[a-z]/.test(made) && /[A-Z]/.test(made) && /[0-9]/.test(made)))
      made = [...crypto.getRandomValues(new Uint8Array(16))].map(b => letters[b % letters.length]).join('');
    return made;
  };
  // With a heading row, columns are found by name and may include contact details; without one, the order is fixed.
  const plain = ['email', 'name', 'password', 'quotamb'];
  const known = new Map([...plain.map(k => [k, k]), ['displayname', 'name'], ['quota', 'quotamb'],
    ...profileFields.flatMap(([key, label]) => [[key.toLowerCase(), key], [label.toLowerCase().replace(/ /g, ''), key]])]);
  const run = async () => {
    say('');
    const taken = new Map(existing.map(u => [u.email.toLowerCase(), u.id]));
    const results = [];
    let columns = null;
    for (const cells of csvRows(lines.value)) {
      if (cells[0].toLowerCase() === 'email') {
        columns = cells.map(c => known.get(c.toLowerCase().replace(/[ _]/g, '')) ?? '');
        continue;
      }
      const row = Object.fromEntries((columns ?? plain).map((key, i) => [key, cells[i] ?? '']).filter(([key]) => key));
      const { name = '', password: given = '', quotamb = '0' } = row;
      // A name alone gets the site's domain.
      const typed = (row.email ?? '').trim();
      const email = typed && !typed.includes('@') && domains.length ? `${typed}@${domains[0]}` : typed;
      const details = Object.fromEntries(profileFields.map(([key]) => [key, row[key]]).filter(([, value]) => value));
      // Details given are laid over what the mailbox has, so an empty cell changes nothing.
      const describe = async id => Object.keys(details).length > 0 &&
        await api('PUT', `/users/${id}/profile`, { ...await api('GET', `/users/${id}/profile`), ...details });
      try {
        const id = taken.get(email.toLowerCase());
        if (id) {
          results.push([email, await describe(id) ? 'Details updated' : 'Already exists', '']);
          continue;
        }
        const secret = given || generate();
        const full = [details.firstName, details.lastName].filter(Boolean).join(' ');
        const made = await api('POST', '/users', { email, displayName: name || full, password: secret, quotaMb: Number(quotamb) || 0 });
        taken.set(email.toLowerCase(), made.id);
        results.push([email, 'Created', given ? '(as given)' : secret]);
        await describe(made.id);
      } catch (error) { results.push([email, error.message, '']); }
    }
    report.replaceChildren(h('p', { class: 'warning-text' }, 'Note any generated passwords now: they are not shown again.'),
      table(['Address', 'Result', 'Password'], results), button('Done', () => { adding = null; show('users'); }, 'primary'));
  };
  return h('div', null, form(run, 'Import', field('CSV file', file), field('Or type the lines', lines,
    'address, name, password, storage limit in MB. Only the address is required. Or start with a heading row naming the columns, such as ' +
    'email,firstName,lastName,jobTitle,phone: rows for existing mailboxes then update their contact details.')), report);
}

// The rows of a CSV file, as trimmed cells; a quoted cell may hold commas, quotes and line breaks.
function csvRows(text) {
  const rows = [[]];
  let cell = '', quoted = false;
  const end = () => { rows.at(-1).push(cell.trim()); cell = ''; };
  for (let i = 0; i < text.length; i++) {
    const c = text[i];
    if (quoted) {
      if (c !== '"') cell += c;
      else if (text[i + 1] === '"') { cell += '"'; i++; }
      else quoted = false;
    } else if (c === '"' && !cell.trim()) { quoted = true; cell = ''; }
    else if (c === ',') end();
    else if (c === '\n') { end(); rows.push([]); }
    else cell += c;
  }
  end();
  return rows.filter(r => r.some(Boolean));
}

// Everything about one mailbox.
async function userPage() {
  const [list, groupList] = await Promise.all([api('GET', '/users'), api('GET', '/groups')]);
  const user = list.find(u => u.id === selected?.id);
  if (!user) { go('users'); return []; }
  selected = user;
  const view = directory(list);
  // The tabs, each with who may use it.
  const entries = [['profile', 'Profile', 'mailboxes', 'content'], ['access', 'Sign-in and access', 'mailboxes'],
    ['addresses', 'Addresses and groups', 'mailboxes'], ['devices', 'Devices', 'mailboxes'], ['sharing', 'Sharing', 'content'],
    ['mail', 'Mail', 'content'], ['data', 'Calendar and contacts', 'content'], ['options', 'Rules and recovery', 'content']]
    .filter(([, , ...needs]) => can(...needs));
  if (!entries.some(([key]) => key === userTab)) userTab = 'profile';
  const bar = h('div', { class: 'tabs', role: 'tablist' }, entries.map(([key, title]) =>
    h('button', { type: 'button', role: 'tab', ariaSelected: String(key === userTab), onclick: () => { say(''); userTab = key; show('user'); } }, title)));
  const profile = userTab === 'profile';
  const [folders, contact] = await Promise.all([profile && can('content') ? api('GET', `/users/${user.id}/mail/folders`) : null,
    profile && can('mailboxes', 'details') ? api('GET', `/users/${user.id}/profile`) : null]);
  const views = {
    profile: () => profileTab(user, folders, contact), access: () => accessTab(user), addresses: () => addressTab(user, groupList),
    devices: () => devicesTab(user), sharing, mail: () => mailView(ui(), user), data: () => pimView(ui(), user),
    options: () => personalView(ui(), user)
  };
  const content = await views[userTab]();
  return overList(view, popout(`user:${user.id}:${userTab}`, `Mailbox ${user.email}`, () => { selected = null; go('users'); },
    who(user), bar, ...content.filter(Boolean)));
}

// The contact details of a mailbox, which signature templates are filled from.
function contactPanel(user, contact) {
  const fields = profileFields.map(([key, label]) => ({ key, label, control: input(contact[key], { maxLength: 200 }) }));
  return h('section', { class: 'contact' }, h('h2', null, 'Contact details'), h('p', { class: 'muted' }, 'Used to fill in the company signature, if this mailbox is given one.'),
    form(() => act(() => api('PUT', `/users/${user.id}/profile`, Object.fromEntries(fields.map(f => [f.key, f.control.value]))), 'Saved.'),
      'Save contact details', ...fields.map(f => field(f.label, f.control))));
}

// Whose mailbox the reading pane is about.
const who = user => h('div', { class: 'from who-head no-print' }, avatar(user.displayName || user.email),
  h('div', null, h('h2', null, user.displayName || user.email), h('div', { class: 'muted' }, user.email)));

function profileTab(user, folders, contact) {
  const name = input(user.displayName), quota = input(user.quotaMb, { type: 'number', min: 0 }), secret = password(), enabled = box(user.enabled);
  const kind = select([['', 'A person'], ['room', 'A room (books itself)'], ['equipment', 'Equipment (books itself)']], user.resource);
  const days = value => input(value < 0 ? '' : value, { type: 'number', min: 0, max: 3650, placeholder: 'Server setting' });
  const emptyDeleted = days(user.deletedDays), emptyJunk = days(user.junkDays);
  const chosenDays = control => control.value === '' ? -1 : Number(control.value);
  const retention = input(user.retentionDays < 0 ? '' : user.retentionDays, { type: 'number', min: 0, max: 36500, placeholder: 'Server setting' });
  const hold = box(user.hold);
  const saveRetention = () => {
    const keep = chosenDays(retention);
    if (keep > 0 && keep !== user.retentionDays &&
        !confirm(`Delete all mail in ${user.email} that is more than ${keep} day(s) old? This happens within the hour and again as mail ages.`)) return;
    act(() => change(user, { retentionDays: keep, hold: hold.checked }), 'Saved.');
  };
  const summary = h('p', { class: 'muted' },
    `${user.messages} messages, ${size(user.bytes)}${user.quotaMb ? ` of ${user.quotaMb} MB` : ''}, ${user.devices.length} device(s)`);
  const takeOut = h('a', { class: 'button', href: `/api/users/${user.id}/export` }, 'Export mailbox');
  if (!can('mailboxes')) return [panel('Profile', summary), contact && contactPanel(user, contact),
    folders && importPanel('/api', user.id, folders), panel('Export', h('div', { class: 'actions' }, takeOut))];
  return [
    panel('Profile', summary,
      form(() => act(() => change(user, { displayName: name.value, enabled: enabled.checked, quotaMb: Number(quota.value), password: secret.value,
        resource: kind.value, deletedDays: chosenDays(emptyDeleted), junkDays: chosenDays(emptyJunk) }), 'Saved.'),
        'Save changes', field('Display name', name), field('This mailbox is', kind,
          'A room or equipment accepts invitations from people on this server when it is free, and declines them when it is not.'),
        field('Storage limit (MB)', quota, '0 means unlimited.'),
        field('New password', secret, 'Leave empty to keep the current one.'), check('Allowed to sign in', enabled),
        field('Empty Deleted Items after (days)', emptyDeleted, 'Empty follows the server setting; 0 keeps everything.'),
        field('Empty Junk Email after (days)', emptyJunk, 'Empty follows the server setting; 0 keeps everything.'))),
    panel('Retention and legal hold', form(saveRetention, 'Save retention',
      field('Delete mail older than (days)', retention, 'Empty follows the server setting; 0 keeps mail for ever.'),
      check('Legal hold', hold),
      h('p', { class: 'muted' }, 'While held, nothing is removed for good: deleted and changed mail is kept, retention and automatic emptying stop, and the mailbox cannot be deleted. Export the mailbox to get what was deleted.'))),
    timeZonePanel(api, act, user.id),
    contact && contactPanel(user, contact),
    panel('Set up a phone', h('p', { class: 'muted' }, 'A sheet with the settings and a QR code, to print or send.'),
      h('div', { class: 'actions' }, button('Setup sheet', () => go('setup')))),
    folders && importPanel('/api', user.id, folders),
    panel(can('content') ? 'Export or delete' : 'Delete', h('div', { class: 'actions' }, can('content') && takeOut,
      button('Delete mailbox', () => {
        if (prompt(`This permanently deletes ${user.email} and all its mail. Type the address to confirm.`) === user.email)
          act(async () => { await api('DELETE', `/users/${user.id}`); selected = null; page = 'users'; }, 'Mailbox deleted.');
      }, 'danger')))
  ];
}

// How many recipients one mailbox may send to; fills itself in once fetched.
function sendingLimit(user) {
  const holder = panel('Sending limit', h('p', { class: 'muted' }, 'Loading…'));
  api('GET', `/users/${user.id}/sendlimit`).then(data => {
    const mode = select([['0', 'The server\'s limit'], ['own', 'A limit of its own'], ['-1', 'No limit']],
      data.limit > 0 ? 'own' : String(data.limit));
    const count = input(data.limit > 0 ? data.limit : data.perDay, { type: 'number', min: 1 });
    const own = field('Recipients a day', count);
    const sync = () => { own.hidden = mode.value !== 'own'; };
    mode.addEventListener('change', sync);
    sync();
    holder.replaceChildren(h('h2', null, 'Sending limit'), h('p', { class: 'muted' },
      `Sent to ${data.sentToday} recipient(s) in the last day. The server allows ${data.perHour || 'any number'} an hour and ${data.perDay || 'any number'} a day.`),
      form(() => act(() => api('PUT', `/users/${user.id}/sendlimit`, { limit: mode.value === 'own' ? Number(count.value) : Number(mode.value) }), 'Saved.'),
        'Save limit', field('Limit', mode), own));
  }).catch(error => say(error.message, true));
  return holder;
}

// Makes someone choose a new password the next time they sign in to webmail.
function renewalPanel(user) {
  const holder = panel('Password change', h('p', { class: 'muted' }, 'Loading…'));
  api('GET', `/users/${user.id}/password-state`).then(({ mustChange }) => {
    const on = box(mustChange);
    holder.replaceChildren(h('h2', null, 'Password change'), h('p', { class: 'muted' },
      'Applies to webmail. Phones and mail programs go on working with the current password until it is changed.'),
      form(() => act(() => api('PUT', `/users/${user.id}/password-state`, { on: on.checked }), 'Saved.'), 'Save',
        check('Ask for a new password at the next webmail sign-in', on)));
  }).catch(error => say(error.message, true));
  return holder;
}

// The mailboxes as seen by someone who only helps people sign in or keeps their contact details: nothing of the mail.
async function helpdeskPage() {
  const list = await api('GET', '/users');
  const user = list.find(u => u.id === helping);
  const close = () => { helping = null; show('users'); };
  const contact = user && can('details') ? await api('GET', `/users/${user.id}/profile`) : null;
  const secret = password(), renew = box(true);
  secret.required = true;
  const window = user && popout(`help:${user.id}`, user.email, close, who(user),
    can('resets') && panel('Reset the password', form(() => act(() => api('POST', `/users/${user.id}/helpdesk-reset`,
      { password: secret.value, mustChange: renew.checked }), 'Password reset.'), 'Reset password',
    field('New password', secret), check('Ask them to change it at the next webmail sign-in', renew))),
    can('resets') && panel('Webmail two-factor sign-in', h('p', { class: 'muted' }, 'Only after you are sure who is asking.'),
      button('Reset two-factor', () => confirm(`Reset two-factor sign-in for ${user.email}?`) &&
        act(() => api('POST', `/users/${user.id}/webmail/reset`), 'Two-factor sign-in reset.'))),
    contact && contactPanel(user, contact));
  const mailboxes = pane('wide', h('h1', null, 'Mailboxes'), panel(null, table(['Name', 'Address', ''], list.map(u => [u.displayName, u.email,
    button('Help', () => { say(''); helping = u.id; show('users'); })]))));
  return { panes: [scrolls('helpdesk', mailboxes), ...window ? [window] : []] };
}

async function lockoutsPage() {
  const { failures } = await api('GET', '/security');
  return [panel('Failed sign-ins', failures.length
    ? table(['Address', 'Failures', 'Last', 'State', ''], failures.map(f => [f.address, String(f.failures), when(f.last),
      f.locked ? 'Locked out' : 'Not locked', button('Unlock', () => act(() => api('POST', '/security/unlock', { address: f.address }), 'Unlocked.'))]))
    : h('p', { class: 'muted' }, 'No recent failed sign-ins.'))];
}

// Whether this person sees or changes their own contact details.
function permissionPanel(user) {
  const holder = panel('Permissions', h('p', { class: 'muted' }, 'Loading…'));
  api('GET', `/users/${user.id}/profile-policy`).then(({ own, usual }) => {
    const editor = policyEditor(ui(), own, usual);
    holder.replaceChildren(h('h2', null, 'Permissions'),
      form(() => act(() => api('PUT', `/users/${user.id}/profile-policy`, editor.value()), 'Saved.'), 'Save permission', ...editor.nodes));
  }).catch(error => say(error.message, true));
  return holder;
}

function accessTab(user) {
  const protocols = protocolNames.map(([bit, title]) => [bit, title, box(!(user.blocked & bit))]);
  const directory = box(user.directory);
  return [
    panel('Ways to sign in', form(() => act(() => change(user, {
      blocked: protocols.reduce((sum, [bit, , control]) => sum | (control.checked ? 0 : bit), 0), directory: directory.checked }), 'Saved.'),
      'Save access', protocols.map(([, title, control]) => check(title, control)),
      check('Password is checked against the directory (LDAP)', directory))),
    permissionPanel(user),
    renewalPanel(user),
    panel('Webmail two-factor sign-in',
      h('p', { class: user.webmail === 'blocked' ? 'warning-text' : 'muted' },
        user.webmail === 'on' ? 'Set up.'
          : user.webmail === 'blocked' ? 'No setup chances left. Reset it to let this person try again.'
          : user.webmailTries ? `Not set up, ${user.webmailTries} chance(s) used.` : 'Not set up yet.'),
      (user.webmail !== 'off' || user.webmailTries > 0) && h('div', { class: 'actions' }, button('Reset webmail two-factor', () =>
        confirm(`Reset webmail two-factor sign-in for ${user.email}? They set it up again at their next sign-in.`) &&
        act(() => api('POST', `/users/${user.id}/webmail/reset`), 'Webmail two-factor was reset.')))),
    sendingLimit(user),
    panel('App passwords', h('p', { class: 'muted' }, `${user.appPasswords} in use.`),
      can('content') && button('Manage app passwords', () => { userTab = 'options'; show('user'); }))
  ];
}

function addressTab(user, groupList) {
  const alias = newAddress('Extra address', { placeholder: 'sales' });
  const mine = [user.email, ...user.aliases].map(a => a.toLowerCase());
  const memberships = groupList.map(g => [g, box(g.members.some(m => mine.includes(m.toLowerCase())))]);
  const save = () => act(async () => {
    for (const [g, control] of memberships) {
      const member = g.members.some(m => mine.includes(m.toLowerCase()));
      if (member === control.checked) continue;
      const members = control.checked ? [...g.members, user.email] : g.members.filter(m => !mine.includes(m.toLowerCase()));
      await api('PUT', `/groups/${g.id}`, { name: g.name, address: g.address, policy: g.policy, members });
    }
  }, 'Groups saved.');
  return [
    panel('Aliases',
      user.aliases.length > 0 && table(['Address', ''], user.aliases.map(a => [a, button('Remove', () => act(() => api('DELETE', `/aliases?address=${encodeURIComponent(a)}`), 'Alias removed.'))])),
      form(() => act(() => api('POST', `/users/${user.id}/aliases`, { alias: alias.whole() }), 'Alias added.'), 'Add alias', alias.node)),
    can('groups') && panel('Groups and distribution lists', groupList.length
      ? form(save, 'Save groups', memberships.map(([g, control]) => check(g.address ? `${g.name} (${g.address})` : g.name, control)))
      : h('p', { class: 'muted' }, 'There are no groups yet.'))
  ];
}

// Records what Outlook and the server say to each other, for working out why it will not connect.
function outlookTrace(user) {
  const holder = panel('Outlook trace', h('p', { class: 'muted' }, 'Loading…'));
  const base = `/users/${user.id}/outlooktrace`;
  const fill = () => api('GET', base).then(({ mapi, state }) => holder.replaceChildren(h('h2', null, 'Outlook trace'),
    h('p', { class: 'muted' }, 'Records what Outlook sends and receives for this mailbox, for an hour or until stopped. Passwords and cookies are left out; the file can contain mail.'),
    mapi ? '' : h('p', { class: 'warning-text' }, 'Exchange (MAPI) access is switched off under Settings, so Outlook is set up over IMAP. Only its setup requests would be recorded.'),
    h('p', null, state.recording ? `Recording until ${when(state.until)}. ${state.requests} request(s) so far.`
      : state.size ? `A recording of ${size(state.size)} is ready.` : 'Nothing recorded.'),
    h('div', { class: 'actions' },
      !state.recording && button(state.size ? 'Start again' : 'Start recording', () => act(() => api('POST', `${base}/start`), 'Recording. Now try Outlook.', false).then(fill)),
      state.recording && button('Stop', () => act(() => api('POST', `${base}/stop`), 'Stopped.', false).then(fill)),
      state.recording && button('Refresh', fill),
      state.size > 0 && h('a', { class: 'button', href: `/api${base}/download`, download: '' }, 'Download'),
      state.size > 0 && button('Delete', () => act(() => api('POST', `${base}/delete`), 'Deleted.', false).then(fill), 'danger'))))
    .catch(error => say(error.message, true));
  fill();
  return holder;
}

// What someone needs to add this mailbox to a phone, on one printable page.
async function setupSheet() {
  const [s, list] = await Promise.all([api('GET', `/users/${selected.id}/setup`), api('GET', '/users')]);
  const view = directory(list);
  const to = input('', { type: 'email', required: true, placeholder: 'their.other@address.com' });
  const row = (label, value) => [h('dt', null, label), h('dd', null, value)];
  const sheet = [
    h('div', { class: 'actions no-print' }, button('‹ Back to the mailbox', () => go('user')), tool('print', 'Print', () => print(), 'primary')),
    panel(`Mail setup for ${s.displayName || s.email}`,
      !s.activeSync && h('p', { class: 'warning-text' }, 'ActiveSync is switched off for this mailbox, so a phone cannot use these settings.'),
      h('img', { src: s.qr, alt: 'QR code of the setup page' }),
      h('p', null, 'Scan the code with the phone\'s camera, or open ', h('b', null, s.url), '.'),
      h('dl', null, row('Email address and username', s.email), row('Password', 'The one you were given'),
        row('Exchange (ActiveSync) server', s.server),
        s.imapPort > 0 && row('IMAP server', `${s.host}, port ${s.imapPort}, SSL/TLS`),
        s.smtpPort > 0 && row('SMTP server', `${s.host}, port ${s.smtpPort}, STARTTLS`),
        s.webmail && row('Webmail', s.webmail)),
      !s.iphone && h('p', { class: 'warning-text' }, 'This address is not in a mail domain listed under Settings, so no iPhone profile can be made for it.')),
    h('div', { class: 'no-print' }, panel('Send these steps', form(() => act(() => api('POST', `/users/${selected.id}/setup/send`, { to: to.value }),
      'Sent.', false), 'Send', field('Send to', to, 'An address the person can already read. The password is not included.'))))
  ];
  return { ribbon: view.ribbon, panes: [view.list, pane('reading', ...sheet)] };
}

function devicesTab(user) {
  const device = d => {
    const run = (verb, question) => () => (!question || confirm(question)) &&
      act(() => api('POST', `/users/${user.id}/devices/${encodeURIComponent(d.deviceId)}/${verb}`), 'Done.');
    return [d.waiting ? `${d.deviceType} (waiting)` : d.deviceType, h('span', null, d.deviceId), when(d.lastSeen),
      h('div', { class: 'actions' },
        d.waiting && button('Allow', run('approve'), 'primary'),
        d.wipe ? button('Cancel wipe', run('unwipe'))
          : button('Wipe', run('wipe', `Erase this ${d.deviceType} (${d.deviceId}) the next time it connects? This cannot be undone once it connects.`), 'danger'),
        button('Forget', run('remove', d.wipe ? 'Forgetting this device also cancels its pending wipe. Continue?' : 'Forget this device? It will need to sync again.')))];
  };
  return [panel('Devices', user.devices.length ? table(['Type', 'ID', 'Last seen', ''], user.devices.map(device))
    : h('p', { class: 'muted' }, 'No devices have connected.')), can('content') && outlookTrace(user)];
}

// ---- search ----

// Settings that can be found by name: label -> the page it is on.
const settingIndex = [
  ['Site name', 'customization'], ['Company details', 'customization'], ['Logo and default appearance', 'customization'], ['Signature templates', 'customization'],
  ['Server name', 'settings'], ['Mail domains', 'settings'], ['Largest message', 'settings'], ['Catch-all and plus addresses', 'settings'],
  ['Monitoring token for metrics', 'settings'], ['Update check and GitHub token', 'settings'],
  ['HTTPS and HTTP ports', 'network'], ['SMTP inbound and submission ports', 'network'], ['IMAP and ManageSieve ports', 'network'],
  ['Administration page address and port', 'network'], ['Outlook (MAPI) and offline address book', 'network'], ['MTA-STS', 'network'],
  ['Smart host', 'delivery'], ['DKIM selector', 'delivery'], ['DNS server', 'delivery'], ['SPF, DKIM and DMARC checks', 'delivery'],
  ['Greylisting and DNS blocklists', 'delivery'], ['Deleted item recovery, retention and quota warnings', 'delivery'],
  ['Journaling and winmail.dat', 'delivery'], ['Disclaimer', 'delivery'], ['Large files as links', 'delivery'], ['Send a test message', 'delivery'],
  ['Time server', 'settings'], ['Clock and time zone', 'clock'], ['Default time zone for mailboxes', 'clock'],
  ['Lockout and failed sign-ins', 'security'], ['Device provisioning and screen lock', 'security'], ['Password rules', 'security'],
  ['Allowed networks', 'security'], ['Sending limits', 'security'],
  ['Sign-in restrictions by country', 'geo'], ['Incoming mail by country', 'geo'], ['Country database (GeoIP, MaxMind)', 'geo'],
  ['Active Directory or LDAP', 'signin'], ['Single sign-on (OpenID Connect)', 'signin'], ['Webmail', 'signin'], ['ActiveSync 16', 'signin'],
  ['ClamAV virus scanning', 'modules'], ['Spam Scanner spam filtering', 'modules']
];

async function search(words, inside) {
  if (words.length < 2) return say('Enter at least two characters.', true);
  try {
    say('');
    const [list, groupList] = await Promise.all([api('GET', '/users'), api('GET', '/groups')]);
    const open = page === 'user' ? selected : found?.open;
    // Looking inside mailboxes is logged for each one, so it happens for the open mailbox, or when asked for.
    const targets = !can('content') ? [] : inside ? list : open ? [open] : [];
    const hits = [];
    for (const user of targets) hits.push(...await api('GET', `/users/${user.id}/search?q=${encodeURIComponent(words)}`));
    const needle = words.toLowerCase();
    const has = (...values) => values.filter(Boolean).join(' ').toLowerCase().includes(needle);
    found = {
      words, inside, open, hits, list,
      users: !allowed('users') ? [] : list.filter(u => has(u.email, u.displayName, ...u.aliases, ...u.devices.flatMap(d => [d.deviceId, d.deviceType]))),
      groups: !allowed('groups') ? [] : groupList.filter(g => has(g.name, g.address, ...g.members)),
      settings: [...settingIndex.filter(([label, key]) => has(label) && allowed(key)),
        ...Object.entries(pages).filter(([key, [title]]) => has(title) && allowed(key)).map(([key, [title]]) => [title, key])]
    };
    await go('search');
  } catch (error) { say(error.message, true); }
}

async function openHit(hit) {
  const user = found.list.find(u => u.id === hit.mailboxId);
  if (hit.type === 'mail') openMessage(user, hit.folderId, hit.id);
  else openItem(user, hit.folderId, (await api('GET', `/folders/${hit.folderId}/items`)).find(i => i.id === hit.id) ?? null);
  openUser(user, hit.type === 'mail' ? 'mail' : 'data');
}

async function searchPage() {
  if (!found) return [panel(null, h('p', null, 'Type in the box at the top.'))];
  const kinds = { mail: 'Mail', calendar: 'Calendar', contacts: 'Contacts', tasks: 'Tasks', notes: 'Notes' };
  const linked = (text, work) => h('button', { type: 'button', class: 'link', onclick: work }, text);
  return [
    h('p', { class: 'muted' }, `Results for “${found.words}”`),
    found.users.length > 0 && panel('Mailboxes', table(['Address', 'Name'], found.users.map(u => [linked(u.email, () => openUser(u)), u.displayName]))),
    found.groups.length > 0 && panel('Groups', table(['Name', 'Address'], found.groups.map(g => [linked(g.name, () => go('groups')), g.address ?? '']))),
    found.settings.length > 0 && panel('Settings and pages', table(['Go to'], found.settings.map(([label, target]) => [linked(label, () => go(target))]))),
    ...Object.entries(kinds).map(([type, title]) => {
      const list = found.hits.filter(hit => hit.type === type);
      return list.length > 0 && panel(`${title} (${list.length})`, table(['Title', 'Details', 'Where'], list.map(hit =>
        [linked(hit.title || '(no title)', () => openHit(hit)), hit.detail, `${hit.mailbox} › ${hit.folder}`])));
    }),
    !found.users.length && !found.groups.length && !found.settings.length && !found.hits.length && panel(null, h('p', { class: 'muted' }, 'Nothing matched.')),
    !found.inside && can('content') && panel(null, h('p', { class: 'muted' }, found.open ? `Mail, calendars and contacts were searched in ${found.open.email} only.`
      : 'Mail, calendars and contacts have not been searched.'),
      button('Also search inside every mailbox', () => confirm('This reads every mailbox and is written to the log. Continue?') && search(found.words, true)))
  ];
}

// Certificate: automatic (ACME), current details, manual installation and signing requests.
async function certificate() {
  const c = await api('GET', '/certificate');
  const pfx = h('input', { type: 'file', accept: '.pfx,.p12' }), pfxPassword = input('', { type: 'password', autocomplete: 'off' });
  const pem = h('input', { type: 'file', accept: '.pem,.crt,.cer' }), key = h('input', { type: 'file', accept: '.pem,.key' });
  const csr = h('textarea', { rows: 12, readOnly: true, hidden: true });
  const install = body => api('POST', '/certificate/upload', body);
  const installed = 'Certificate installed. New connections use it now.';
  const view = tabs('certificate', [
    ['current', 'Current certificate',
    panel('Current certificate', h('dl', null,
      ...[['Subject', c.subject], ['Issued by', c.selfSigned ? 'Self-signed' : c.issuer], ['Names', c.names.join(', ')],
        ['Valid from', when(c.notBefore)], ['Expires', when(c.notAfter)], ['SHA-256', c.thumbprint], ['File', c.file]]
        .flatMap(([k, v]) => [h('dt', null, k), h('dd', null, v)])),
      full() && h('div', { class: 'actions' }, h('a', { class: 'button', href: '/api/certificate/download' }, 'Download public certificate')))],
    ['auto', "Let's Encrypt (free)", letsEncrypt(c.acme)],
    ['files', 'Install from files',
    panel('Install a PFX file', form(() => act(async () => {
      if (!pfx.files[0]) throw new Error('Choose a file.');
      await install({ pfx: await readFile(pfx.files[0], true), password: pfxPassword.value });
    }, installed), 'Install', field('PFX or P12 file', pfx), field('File password', pfxPassword))),
    panel('Install PEM files', form(() => act(async () => {
      if (!pem.files[0]) throw new Error('Choose a certificate file.');
      await install({ certificatePem: await readFile(pem.files[0]), keyPem: key.files[0] ? await readFile(key.files[0]) : null });
    }, installed), 'Install', field('Certificate chain', pem, 'For Let\'s Encrypt use fullchain.pem.'),
      field('Private key', key, c.pendingRequest ? 'Leave empty if this answers your signing request.' : 'For Let\'s Encrypt use privkey.pem.')))],
    ['other', 'Request or self-signed',
    panel('Buy or request a certificate', h('p', null, `Creates a signing request for ${c.suggestedNames.join(', ')}. Send it to your certificate authority, then install the reply above.`),
      csr, h('div', { class: 'actions' }, button('Create signing request', () => act(async () => {
        csr.value = (await api('POST', '/certificate/request')).pem;
        csr.hidden = false;
      }, 'Copy the request below.', false)))),
    panel('Self-signed (testing only)', h('p', null, 'Replaces the current certificate. Devices must be told to trust it.'),
      h('div', { class: 'actions' }, button('Generate self-signed certificate', () =>
        confirm('Replace the current certificate with a self-signed one?') && act(() => api('POST', '/certificate/self-signed'), installed))))]
  ]);
  return [view.bar, ...view.bodies];
}

// Restarts the server after confirmation; the session is lost, so the page asks for a reload.
async function restart() {
  if (!confirm('Restart the server now? Connected phones reconnect on their own. You will need to sign in again.')) return;
  await act(async () => {
    await api('POST', '/restart');
    main.replaceChildren(h('h1', null, 'Restarting…'), h('p', null,
      'Reload this page in a few seconds. If you changed the administration port or address, open the new one.'));
  }, '', false);
}

// Site name, logo, default appearance and signatures. Saved at once, apart from the settings file.
function customization() {
  const area = h('div', { class: 'manage custom' });
  organizationArea(area, { ui: ui(), saved: next => { brand = next; headerLogo(brand.logo); } });
  return [area];
}

// Settings: edits a copy of the configuration file and sends the whole object back. Every setting is on the form
// whichever page is open, so saving one page leaves the rest as they were.
// When the country database is from, with fetching it now.
function geoipBox() {
  const text = h('p', { class: 'muted' }, 'Looking…');
  const show = s => {
    text.className = s.error ? 'warning-text' : 'muted';
    text.textContent = (s.present ? `Database of ${new Date(s.built).toLocaleDateString()}.` : 'No database yet.') +
      (s.error ? ` Last attempt failed: ${s.error}` : s.configured ? '' : ' Save an account ID and licence key first.');
  };
  api('GET', '/geoip').then(show, error => { text.textContent = error.message; });
  return h('div', null, text, h('div', { class: 'actions' }, button('Download now', async e => {
    e.target.disabled = true;
    text.textContent = 'Downloading…';
    try { show(await api('POST', '/geoip/update')); } catch (error) { say(error.message, true); }
    e.target.disabled = false;
  })), h('p', { class: 'muted' }, 'This product includes GeoLite2 data created by MaxMind, available from https://www.maxmind.com.'));
}

async function settings(category) {
  const data = await api('GET', '/settings');
  const s = data.settings;
  const controls = [];
  // Each control remembers where its value belongs in the settings object.
  function setting(section, key, label, help, kind) {
    const target = section ? s[section] : s;
    let control;
    if (kind === 'bool') control = box(target[key]);
    else if (Array.isArray(kind)) control = select(kind, target[key]);
    else if (kind === 'list') control = h('textarea', { rows: 3, value: (target[key] ?? []).join('\n') });
    else if (kind === 'text') control = h('textarea', { rows: 4, value: target[key] ?? '' });
    else if (kind === 'secret') control = password();
    else control = input(kind === 'mb' ? Math.round(target[key] / 1048576) : kind === 'decimal' ? target[key] ?? 0 : target[key],
      kind === 'decimal' || typeof target[key] === 'number' ? { type: 'number', min: 0, required: true, step: kind === 'decimal' ? 'any' : 1 } : {});
    // These decide who gets in, what is copied elsewhere and where updates come from: full administrators only.
    if (!full() && (['oidc', 'ldap', 'compliance', 'updates', 'admin'].includes(section) ||
        section === 'security' && ['adminNetworks', 'trustedProxies', 'adminCountries', 'adminBlockedCountries', 'countryFile'].includes(key))) {
      control.disabled = true;
      return kind === 'bool' ? check(label, control) : field(label, control, help);
    }
    controls.push(() => {
      target[key] = kind === 'bool' ? control.checked
        : kind === 'list' ? control.value.split(/[\s,]+/).filter(Boolean)
        : kind === 'mb' ? Number(control.value) * 1048576
        : kind === 'decimal' || typeof target[key] === 'number' ? Number(control.value) : control.value.trim();
    });
    if (kind === 'secret') control.minLength = 0;
    return kind === 'bool' ? check(label, control) : field(label, control, help);
  }
  const clear = box(false), forget = box(false);
  const test = input('', { type: 'email', required: true });
  const retained = s.filtering.deleteMailAfterDays;
  const save = () => act(async () => {
    controls.forEach(apply => apply());
    const keep = s.filtering.deleteMailAfterDays;
    if (keep > 0 && keep !== retained &&
        !confirm(`Delete all mail more than ${keep} day(s) old from every mailbox that has no setting of its own and no legal hold?`))
      throw new Error('Nothing was saved.');
    await api('PUT', '/settings', { settings: s, clearSmartHostPassword: clear.checked, clearUpdateToken: forget.checked });
  }, 'Saved. Restart to apply.');

  const test_ = panel('Send a test message', h('p', { class: 'muted' }, 'Uses the settings the server is running with. Check the mail queue for delivery errors.'),
    form(() => act(() => api('POST', '/test-mail', { to: test.value }), 'Test message accepted for delivery.', false),
      'Send', field('Send to', test)));
  // Page -> its panels.
  const layout = {
    settings: [
      panel('General',
        setting(null, 'hostname', 'Server name', 'The public DNS name phones connect to.'),
        setting(null, 'domains', 'Mail domains', 'One per line.', 'list'),
        setting(null, 'maxMessageBytes', 'Largest message (MB)', null, 'mb')),
      panel('Extra addresses',
        setting('addresses', 'plusAddressing', 'Deliver name+anything@ to name@', null, 'bool'),
        setting('addresses', 'catchAll', 'Catch-all mailboxes', 'One a line as domain=mailbox, such as example.com=info@example.com. Mail to unknown addresses goes there, spam included. Empty turns it off.', 'list')),
      panel('Updates',
        setting('updates', 'check', 'Look for new releases twice a day', null, 'bool'),
        setting('updates', 'repository', 'GitHub repository', 'As owner/name.'),
        setting('updates', 'token', 'GitHub access token', 'Leave empty. Only needed if the repository above is a private one of your own; read access to its contents is enough. Empty keeps a stored one.', 'secret'),
        check('Forget the stored token', forget)),
      panel('Date and time',
        setting('time', 'server', 'Time server', 'The clock is compared with it every hour; see Server, Date and time. Empty turns this off.')),
      panel('Monitoring',
        setting('monitoring', 'token', 'Token for /metrics', 'At least 20 characters. Empty turns the figures off.'),
        setting('monitoring', 'publicAddressUrl', 'Public address service', 'Asked for the address the internet sees, shown on the dashboard. Empty asks nobody and shows local addresses only.'))],
    network: [
      panel('Phones, webmail and autodiscover (HTTPS)',
        setting('http', 'address', 'Listen address', '0.0.0.0 means every network interface.'),
        setting('http', 'httpsPort', 'HTTPS port', 'Normally 443. 0 disables.'),
        setting('http', 'httpPort', 'HTTP port', 'Only behind a TLS reverse proxy. 0 disables.'),
        setting('http', 'allowInsecureAuth', 'Accept passwords over plain HTTP (reverse proxy only)', null, 'bool')),
      panel('SMTP (receiving and sending)',
        setting('smtp', 'address', 'Listen address'),
        setting('smtp', 'port', 'Inbound port', 'Normally 25. 0 disables.'),
        setting('smtp', 'submissionPort', 'Submission port', 'Normally 587. 0 disables.'),
        setting('smtp', 'maxConnections', 'Most simultaneous connections'),
        setting('smtp', 'allowInsecureAuth', 'Accept passwords without STARTTLS (unsafe)', null, 'bool'),
        setting('smtp', 'mtaSts', 'MTA-STS: ask other servers to insist on encryption', 'Start with testing. Needs a certificate that also covers mta-sts. plus each domain; then publish the records on the DNS page.',
          [['off', 'Off'], ['testing', 'Testing: report problems, deliver anyway'], ['enforce', 'Enforce: do not deliver without verified TLS']])),
      panel('IMAP (for clients without ActiveSync; password only, no two-factor)',
        setting('imap', 'address', 'Listen address'),
        setting('imap', 'port', 'IMAP port (STARTTLS)', 'Normally 143. 0 disables.'),
        setting('imap', 'tlsPort', 'IMAP over TLS port', 'Normally 993. 0 disables.'),
        setting('imap', 'pop3Port', 'POP3 port (STLS)', 'Normally 110. 0 is off. POP3 collects the Inbox only; IMAP is better where the program offers it.'),
        setting('imap', 'pop3TlsPort', 'POP3 over TLS port', 'Normally 995. 0 is off. Open it in the firewall too.'),
        setting('sieve', 'port', 'ManageSieve port (rules from mail programs)', 'Normally 4190. 0 is off. Open it in the firewall too.'),
        setting('imap', 'maxConnections', 'Most simultaneous connections'),
        setting('imap', 'allowInsecureAuth', 'Accept passwords without STARTTLS (unsafe)', null, 'bool')),
      panel('Outlook for Windows as an Exchange account',
        setting('mapi', 'enabled', 'Offer MAPI over HTTP to Outlook', 'Mail, calendar, contacts, tasks, notes and the address book. When on, Outlook setting up an account is given this in place of IMAP. Note: in Outlook, connect by selecting Exchange 2013 or earlier.', 'bool'),
        setting('mapi', 'offlineAddressBook', 'Offer Outlook an offline address book', 'Outlook keeps a copy of the address list for use without a connection.', 'bool')),
      panel('This administration page',
        setting('admin', 'address', 'Listen address', '127.0.0.1 allows only this computer (use an SSH tunnel from elsewhere).'),
        setting('admin', 'port', 'Port'))],
    delivery: [
      panel('Outgoing mail',
        setting('outbound', 'smartHost', 'Smart host', 'Your provider\'s relay. Empty delivers directly.'),
        setting('outbound', 'smartHostPort', 'Smart host port', '587 uses STARTTLS, 465 uses TLS.'),
        setting('outbound', 'smartHostUser', 'Smart host user'),
        setting('outbound', 'smartHostPassword', 'Smart host password', data.hasSmartHostPassword ? 'Stored. Leave empty to keep it.' : null, 'secret'),
        data.hasSmartHostPassword && check('Remove the stored password', clear),
        setting('outbound', 'dnsServer', 'DNS server', 'Empty uses the system\'s.'),
        setting('outbound', 'dkimSelector', 'DKIM selector', 'Create the key on the DNS page.'),
        setting('outbound', 'dane', 'DANE: hold to certificates published in signed DNS', 'Only with a DNS resolver that checks DNSSEC, reached over a trusted path such as this computer. Mail to a domain whose certificate does not match waits.', 'bool'),
        setting('outbound', 'tlsReports', 'Send TLS reports to domains that ask for them', null, 'bool'),
        setting('outbound', 'disclaimer', 'Company disclaimer', 'Added to the end of mail sent to other servers, not to signed or encrypted mail or invitations. Empty adds nothing.', 'text')),
      panel('Incoming mail',
        setting('filtering', 'senderChecks', 'Sender checks (SPF, DKIM, DMARC)', null,
          [['Off', 'Off'], ['Mark', 'Failing mail goes to Junk'], ['Enforce', 'Also refuse what the sender\'s domain says to']]),
        setting('filtering', 'blocklists', 'DNS blocklists', 'One a line, such as zen.spamhaus.org. Check each list\'s terms; some do not answer public DNS resolvers.', 'list'),
        setting('filtering', 'greylisting', 'Greylisting: ask unknown senders to try again (delays first mail by a few minutes or more)', null, 'bool'),
        setting('filtering', 'junkDigest', 'Email each owner a daily summary of Junk Email with release links', null, 'bool'),
        setting('filtering', 'unpackWinmail', 'Unpack winmail.dat attachments from Outlook senders', null, 'bool')),
      panel('Retention and journal',
        setting('filtering', 'recoverableDays', 'Days deleted items can be recovered'),
        setting('filtering', 'emptyDeletedDays', 'Empty Deleted Items after (days)', '0 keeps everything. A mailbox can have its own.'),
        setting('filtering', 'emptyJunkDays', 'Empty Junk Email after (days)', '0 keeps everything.'),
        setting('filtering', 'deleteMailAfterDays', 'Delete mail older than (days)', 'Retention for every mailbox, in every folder but Drafts. 0 keeps mail. A mailbox can have its own.'),
        setting('filtering', 'quotaWarningPercent', 'Warn owners at this percent of their storage limit'),
        setting('compliance', 'journalMailbox', 'Journal mailbox', 'A mailbox here that is given a copy of every message sent or received, hidden recipients included. Empty turns it off. Check what your privacy law requires before using it.')),
      panel('Large files as links',
        setting('links', 'enabled', 'Let webmail send large files as download links', null, 'bool'),
        setting('links', 'overMb', 'Send as a link when larger than (MB)'),
        setting('links', 'maxMb', 'Largest file (MB)'),
        setting('links', 'days', 'Days a link works'),
        setting('links', 'totalMb', 'Most one mailbox may have shared (MB)'))],
    security: [
      panel('Devices',
        setting('security', 'requireProvisioning', 'Require device provisioning (needed for remote wipe)', null, 'bool'),
        setting('security', 'requireDevicePassword', 'Require a screen lock on devices', null, 'bool'),
        setting('security', 'approveDevices', 'New phones wait until the owner or an administrator allows them', null, 'bool')),
      panel('Sign-in protection',
        setting('security', 'maxAuthFailures', 'Failed sign-ins before lockout'),
        setting('security', 'lockoutMinutes', 'Lockout length (minutes)'),
        !site && setting('security', 'maxStayAdminMinutes', 'Longest "Stay logged in" for administrators', null, stayChoices),
        !site && setting('security', 'maxStayWebmailMinutes', 'Longest "Stay logged in" for webmail', 'The installed webmail app stays signed in regardless.', stayChoices),
        setting('security', 'signInAlerts', 'Tell people about sign-ins from somewhere new', null,
          [['web', 'Webmail and administration'], ['all', 'Phones and mail programs too (phones change address often)'], ['off', 'Never']]),
        setting('security', 'passwordReset', 'Let people reset a forgotten password through a recovery email address', null, 'bool')),
      panel('Where web pages may be used from',
        setting('security', 'adminNetworks', 'Networks allowed to use these pages', 'One per line, such as 192.168.1.0/24. Empty allows any. This computer is always allowed.', 'list'),
        setting('security', 'webmailNetworks', 'Networks allowed to use webmail', 'Empty allows any. Phones and mail programs are not affected.', 'list'),
        h('p', { class: 'muted' }, 'To limit by country instead, or as well, see ', h('button', { type: 'button', class: 'link', onclick: () => go('geo') }, 'Country filtering'), '.')),
      panel('Load balancer',
        setting('security', 'trustedProxies', 'Addresses of load balancers that send the PROXY protocol', 'One a line, such as 10.0.0.5. Every connection from them, on every port, must then start with it, so list only the balancer itself. Leave empty without one.', 'list')),
      panel('Sending limits',
        setting('security', 'sendLimitPerHour', 'Most recipients one mailbox may send to in an hour', '0 means no limit.'),
        setting('security', 'sendLimitPerDay', 'Most recipients in a day', '0 means no limit. A mailbox can have its own, on its Sign-in and access tab.'))],
    geo: [
      panel('How sign-in restrictions work',
        h('p', null, h('strong', null, 'Allowed countries are a whitelist: '), 'once you name one, every country not on the list is refused.'),
        h('p', null, h('strong', null, 'Blocked countries '), 'refuse only the ones named. Most people need one list or the other; a country on both is refused.'),
        h('p', { class: 'muted' }, 'Use two-letter codes such as US, one a line. This computer and addresses in your listed networks are always allowed. Nothing here affects mail arriving from other servers.')),
      panel('Sign-in: administration pages',
        h('p', { class: 'muted' }, 'Who may open these pages.'),
        setting('security', 'adminCountries', 'Allowed countries (whitelist only)', 'Only these countries can sign in; every other country is refused. Empty turns the whitelist off.', 'list'),
        setting('security', 'adminBlockedCountries', 'Blocked countries', 'These countries are refused; every other country can sign in. Empty blocks nothing.', 'list')),
      panel('Sign-in: webmail and password reset',
        h('p', { class: 'muted' }, 'Who may open webmail and reset a password.'),
        setting('security', 'webmailCountries', 'Allowed countries (whitelist only)', 'Only these countries can sign in; every other country is refused. Empty turns the whitelist off.', 'list'),
        setting('security', 'webmailBlockedCountries', 'Blocked countries', 'These countries are refused; every other country can sign in. Empty blocks nothing.', 'list')),
      panel('Sign-in: phones and mail programs',
        h('p', { class: 'muted' }, 'ActiveSync, Outlook, IMAP, POP3, SMTP sending, calendars and contacts.'),
        setting('security', 'mailCountries', 'Allowed countries (whitelist only)', 'Only these countries can sign in; every other country is refused. Empty turns the whitelist off.', 'list'),
        setting('security', 'mailBlockedCountries', 'Blocked countries', 'These countries are refused; every other country can sign in. Empty blocks nothing.', 'list')),
      panel('Incoming mail',
        h('p', { class: 'muted' }, 'What happens to mail from other servers, by the country the sending server is in. This never stops anyone signing in.'),
        setting('filtering', 'junkCountries', 'Countries whose mail goes to Junk Email', 'Two-letter codes. Nothing is refused. Senders listed as never spam are left alone.', 'list')),
      panel('Country database',
        h('p', { class: 'muted' }, 'Both kinds of filtering look addresses up here.' + (site ? '' : ' For MaxMind\'s free GeoLite2 database, create an account at maxmind.com, make a licence key there, enter both and save. The server then downloads it and keeps it up to date.')),
        !site && full() && setting('security', 'maxMindAccountId', 'MaxMind account ID'),
        !site && full() && setting('security', 'maxMindLicenseKey', 'MaxMind licence key', data.hasMaxMindKey ? 'Stored. Leave empty to keep it.' : null, 'secret'),
        !site && full() && geoipBox(),
        setting('security', 'countryFile', 'Country database file', 'Leave empty to use the MaxMind database. Or name a .mmdb file, or a CSV of first address, last address, country.'))],
    signin: [
      panel('Single sign-on (OpenID Connect)',
        setting('oidc', 'enabled', 'Single sign-on with OpenID Connect', 'Register this address with your provider: https://your-server/mail/api/oidc/callback (and, for administrators, the administration address followed by /api/oidc/callback). The provider then decides how people sign in, including any second factor.', 'bool'),
        setting('oidc', 'issuer', 'Provider address (issuer)'),
        setting('oidc', 'clientId', 'Client id'),
        setting('oidc', 'clientSecret', 'Client secret', 'Leave empty to keep the one saved.', 'secret'),
        setting('oidc', 'buttonText', 'Button text'),
        setting('oidc', 'admins', 'Administrators who may use it', 'One a line as email=administrator name.', 'list'),
        setting('oidc', 'trustUnverifiedEmail', 'Accept addresses the provider does not mark as verified', 'Only for a provider where nobody but you can add people.', 'bool')),
      panel('Directory sign-in (Active Directory or LDAP)',
        setting('ldap', 'enabled', 'Allow mailboxes to use their directory password', null, 'bool'),
        setting('ldap', 'server', 'Directory server'),
        setting('ldap', 'port', 'Port', '636 for LDAP over TLS.'),
        setting('ldap', 'tls', 'Use TLS', null, 'bool'),
        setting('ldap', 'bindName', 'Sign-in name', '{email}, {user} and {domain} are replaced.'),
        setting('ldap', 'certificateFile', 'Server certificate file', 'Only if not issued by a trusted authority.')),
      panel('Webmail and newer phone features',
        setting('webmail', 'enabled', 'Webmail at /mail (two-factor sign-in required)', null, 'bool'),
        setting('webmail', 'setupChances', 'Sign-ins allowed to set up two-factor before a reset is needed'),
        setting('webmail', 'allowAppSignIn', 'Let the installed webmail app stay signed in (30 days without use signs it out)', null, 'bool'),
        setting('webmail', 'allowPush', 'Notify people while webmail is closed (through their browser maker\'s push service)', null, 'bool'),
        setting('eas', 'version16', 'Offer ActiveSync 16', null, 'bool'))],
    modules: [
      panel('Virus scanning (ClamAV)',
        h('p', { class: 'muted' }, 'Every message received or sent is checked by clamd, and infected mail is refused. Install and manage it below.'),
        setting('antivirus', 'enabled', 'Check mail for viruses', null, 'bool'),
        setting('antivirus', 'host', 'Scanner computer', 'Normally 127.0.0.1. Mail goes there unencrypted.'),
        setting('antivirus', 'port', 'Scanner port', 'The TCPSocket of clamd, normally 3310.'),
        setting('antivirus', 'acceptUnscanned', 'Accept mail when it cannot be checked (otherwise senders are asked to try again)', null, 'bool')),
      panel('Spam filtering (Spam Scanner)',
        h('p', { class: 'muted' }, 'Mail from other servers that it judges to be spam goes to Junk Email. Spam Scanner is under the Business Source License 1.1.'),
        setting('filtering', 'spamScannerUrl', 'Spam Scanner address', 'e.g. http://127.0.0.1:7832. Empty turns it off.'),
        setting('filtering', 'spamThreshold', 'Junk from this score', '0 leaves it to Spam Scanner, which uses 5. Lower is stricter.', 'decimal'),
        setting('filtering', 'spamAllow', 'Never spam', 'One a line: address, domain, IP address or range.', 'list'),
        setting('filtering', 'spamBlock', 'Always junk', 'One a line, as above.', 'list'),
        setting('filtering', 'spamLanguages', 'Languages expected', 'Two-letter codes such as en or fr. Others add 3 to the score. Empty accepts all.', 'list'),
        setting('filtering', 'ignoreJunkReports', 'Ignore Junk and Not junk in webmail (otherwise they teach Spam Scanner, for everyone)', null, 'bool'))]
  };
  const bodies = Object.entries(layout).map(([key, panels]) => {
    const body = h('div', null, ...panels);
    body.hidden = key !== category;
    return body;
  });
  const shown = bodies[Object.keys(layout).indexOf(category)];
  const whole = form(save, 'Save settings', ...bodies);
  // A field on another page cannot be pointed at by the browser, so say where it is.
  whole.addEventListener('invalid', e => {
    const at = bodies.findIndex(body => body.contains(e.target));
    if (bodies[at] !== shown) say(`A value on the ${pages[Object.keys(layout)[at]][0]} page is not valid.`, true);
  }, true);
  // These have buttons of their own, so they stay outside the settings form.
  const after = h('div', { class: 'manage' });
  if (category === 'delivery') after.append(test_);
  if (category === 'modules') modulesArea(after, { api, act, redraw: () => show('modules'), full: full() });
  if (category === 'security') api('GET', '/password-rules').then(current => {
    const length = input(current.minLength, { type: 'number', min: 8, max: 64, required: true }), mixed = box(current.mixed);
    after.replaceChildren(panel('Mailbox passwords', form(() => act(() => api('PUT', '/password-rules',
      { minLength: Number(length.value), mixed: mixed.checked }), 'Saved.', false), 'Save password rules',
    field('Shortest password', length, 'Applies to passwords set from now on.'),
    check('Require three of: small letters, capitals, digits and other characters', mixed))));
  }).catch(error => say(error.message, true));

  return [
    data.restartRequired && panel(null, h('p', { class: 'warning-text' }, 'Saved settings are waiting for a restart.'),
      button('Restart now', restart, 'primary')),
    !full() && ['settings', 'network', 'delivery', 'signin', 'security', 'geo'].includes(category) &&
      h('p', { class: 'muted' }, 'Greyed out settings can be changed by a full administrator only.'),
    whole, after,
    h('p', { class: 'muted' }, `Settings file: ${data.file}. Saving rewrites it without comments and keeps a .bak copy. `,
      h('button', { type: 'button', class: 'link', onclick: restart }, 'Restart the server'))
  ];
}

// DNS records to publish, and DKIM key creation.
const verdicts = { ok: 'Pass', warn: 'Check', fail: 'Fail', off: 'Off' };

// One screen of passes and failures. Run when the page opens: it looks names up and connects to every port.
// The zone of mailboxes that have not chosen one.
function defaultZonePanel(current) {
  const zone = zoneSelect(current, 'Not set');
  return panel('Default time zone for mailboxes',
    h('p', { class: 'muted' }, 'For mailboxes without their own, set on their Profile page or by the owner in webmail. Booking pages, ' +
      'reminders and the times in mail from the server go by it. When not set, a booking page keeps the zone it was made in and mail says UTC.'),
    form(() => act(() => api('PUT', '/organization/timezone', { zone: zone.value }), 'Saved.'), 'Save default', field('Time zone', zone)));
}

// The server's clock and time zone, and how far the clock is from a time server.
async function clockPage() {
  let c = await api('GET', '/clock');
  if (!c.last) c = await api('POST', '/clock/check');
  const ahead = Date.parse(c.utc) - Date.now();  // the server's clock compared with this computer's
  const sign = c.offsetMinutes < 0 ? '−' : '+';
  const offset = `UTC${sign}${String(Math.floor(Math.abs(c.offsetMinutes) / 60)).padStart(2, '0')}:${String(Math.abs(c.offsetMinutes) % 60).padStart(2, '0')}`;
  const local = h('b'), utc = h('dd');
  const tick = () => {
    if (local.textContent && !local.isConnected) return clearInterval(timer);
    const now = Date.now() + ahead;
    // Shifted by the server's offset and shown as UTC, so that it reads as a clock on the server would.
    local.textContent = new Date(now + c.offsetMinutes * 60000).toLocaleString([], { timeZone: 'UTC', dateStyle: 'full', timeStyle: 'medium' });
    utc.textContent = new Date(now).toISOString().slice(0, 19).replace('T', ' ');
  };
  const timer = setInterval(tick, 1000);
  tick();
  const last = c.last;
  const verdict = !last ? h('p', { class: 'muted' }, 'The clock is not compared with a time server.')
    : last.offsetSeconds === null ? h('p', { class: 'warning-text' }, `Could not ask ${last.server}: ${last.error}`)
    : c.problem ? h('p', { class: 'danger-text' }, c.problem)
    : h('p', { class: 'ok-text' }, `The clock is right: ${Math.abs(last.offsetSeconds).toFixed(1)} second(s) from ${last.server}.`);
  return [
    panel('Server time', h('p', null, local), h('dl', null,
      h('dt', null, 'Time zone'), h('dd', null, `${c.zoneName} (${c.zone}, ${offset} now)`),
      h('dt', null, 'UTC'), utc,
      h('dt', null, 'This computer'), h('dd', null, Math.abs(ahead) < 5000 ? 'Agrees with the server.'
        : `${Math.round(Math.abs(ahead) / 1000)} seconds ${ahead > 0 ? 'behind' : 'ahead of'} the server.`))),
    can('customization') && defaultZonePanel(c.defaultZone),
    panel('Accuracy', verdict, last && h('p', { class: 'muted' }, `Checked ${when(last.time)}.`),
      h('div', { class: 'actions' }, button('Check now', () => act(() => api('POST', '/clock/check'), '')),
        allowed('settings') && button('Choose the time server', () => go('settings')))),
    panel('Changing the clock or time zone', h('p', { class: 'muted' },
      'These belong to the operating system. On the server, as an administrator:'),
      h('pre', { class: 'mail' }, c.windows
        ? 'w32tm /resync                    set the clock now\ntzutil /l                        list time zones\ntzutil /s "Eastern Standard Time"'
        : 'timedatectl set-ntp true         keep the clock right\ntimedatectl list-timezones\nsudo timedatectl set-timezone America/New_York'),
      h('p', { class: 'muted' }, 'Restart the mail server after changing the time zone.'))
  ];
}

async function health() {
  const storage = await api('GET', '/storage');
  const places = table(['What', 'Where', 'Free on that disk'], storage.locations.map(l => [l.name,
    h('span', null, l.path, l.usedBytes != null && h('span', { class: 'muted' }, ` (${size(l.usedBytes)} in use)`)),
    l.freeBytes == null ? 'Unknown' : size(l.freeBytes)]));
  places.querySelectorAll('td:nth-child(2)').forEach(cell => cell.className = 'wrap');
  const results = h('div');
  const run = button('Check again', async () => {
    run.disabled = true;
    results.replaceChildren(h('p', { class: 'muted' }, 'Checking…'));
    try {
      const checks = await api('GET', '/connection-test');
      const problems = checks.filter(c => c.status === 'fail').length;
      results.replaceChildren(h('p', null, problems ? `${problems} problem(s) found.` : 'No problems found.'),
        ...[...new Set(checks.map(c => c.area))].map(area => panel(area, table(['Result', 'What', 'Details'], checks.filter(c => c.area === area)
          .map(c => [h('span', { class: `verdict ${c.status}` }, verdicts[c.status]), c.name, c.detail])))));
    } catch (error) { say(error.message, true); results.replaceChildren(); }
    run.disabled = false;
  }, 'primary');
  run.click();
  return [panel(null, h('p', { class: 'muted' },
    'DNS records, certificate, ports, disk space, backups and scanners, checked from the server itself. A firewall or router in front of it cannot be seen from here.'),
    h('div', { class: 'actions' }, run)), results,
    panel('Storage locations', h('p', { class: 'muted' }, `Version ${storage.version}. The install script can change these; see Moving an installation in the README.`), places)];
}

const dnsMarks = { ok: ['✓', 'ok', 'Published'], missing: ['✗', 'fail', 'Not found'], different: ['✗', 'fail', 'Not as expected'],
  unknown: ['?', 'warn', 'Could not be checked'] };

async function dns() {
  const d = await api('GET', '/dns');
  const marks = d.records.map(() => h('span', { class: 'muted' }, '…'));
  const found = d.records.map(() => h('span', { class: 'muted' }, 'Checking…'));
  const rows = d.records.map((r, i) => [marks[i], r.name, r.type, h('span', null, r.value), found[i]]);
  const records = table(['', 'Name', 'Type', 'Value', 'What DNS says'], rows);
  records.querySelectorAll('td:not(:first-child)').forEach(cell => cell.className = 'wrap');
  const summary = h('p', { class: 'muted' });
  const again = button('Check again', () => check());
  const check = async () => {
    again.disabled = true;
    summary.textContent = 'Looking the records up…';
    try {
      const results = await api('GET', '/dns/check');
      results.forEach((result, i) => {
        const [symbol, look, meaning] = dnsMarks[result.status];
        marks[i].className = `verdict ${look}`;
        marks[i].textContent = symbol;
        marks[i].title = meaning;
        marks[i].setAttribute('aria-label', meaning);
        found[i].textContent = result.detail.length > 90 ? result.detail.slice(0, 90) + '…' : result.detail;
      });
      summary.textContent = `${results.filter(r => r.status === 'ok').length} of ${results.length} published. ` +
        'A new or changed record can take a while to show here.';
    } catch (error) { say(error.message, true); summary.textContent = ''; }
    again.disabled = false;
  };
  if (rows.length) check();
  return [
    panel('Records to create at your DNS provider', rows.length ? records : h('p', null, 'Add a mail domain in Settings first.'),
      rows.length > 0 && h('div', { class: 'actions' }, again), rows.length > 0 && summary,
      h('p', { class: 'muted' }, `Also ask your provider to set reverse DNS for this server to ${d.hostname}.`),
      d.smartHost && h('p', { class: 'warning-text' }, `Mail leaves through ${d.smartHost}. Add it to your SPF record as your provider describes.`)),
    panel('DKIM signing', d.hasDkim ? h('p', { class: 'ok-text' }, 'A key is configured. Publish the _domainkey record above.')
      : h('div', null, h('p', null, 'Signing lets other servers verify that mail came from you.'),
        button('Generate DKIM key', () => act(() => api('POST', '/dkim'), 'Key created. Publish the new record.'), 'primary')))
  ];
}

// What other providers report about mail claiming to be from here, and about connections to this server.
async function mailReports() {
  const r = await api('GET', '/reports');
  const address = input(r.mailbox, { type: 'email', placeholder: 'postmaster@example.com' });
  const day = iso => new Date(iso).toLocaleDateString();
  const verdict = ok => h('span', { class: `verdict ${ok ? 'ok' : 'fail'}` }, ok ? '✓ Pass' : '✗ Fail');
  const sources = new Map();
  for (const row of r.dmarc) {
    const key = `${row.domain}|${row.source}|${row.dkim}|${row.spf}`;
    const total = sources.get(key) ?? { ...row, count: 0, reporters: new Set() };
    total.count += row.count;
    total.reporters.add(row.reporter);
    sources.set(key, total);
  }
  const list = [...sources.values()].sort((a, b) => b.count - a.count);
  const sent = list.reduce((n, s) => n + s.count, 0), passed = list.reduce((n, s) => n + (s.dkim || s.spf ? s.count : 0), 0);
  return [
    panel('Where reports arrive', h('p', { class: 'muted' },
      'Choose a mailbox here, then publish the DMARC and _smtp._tls records on the DNS page. Providers send reports about once a day; ' +
      'those received in the last 90 days are read.'),
      form(() => act(() => api('PUT', '/reports', { mailbox: address.value }), 'Saved. Update the records on the DNS page.'), 'Save',
        field('Mailbox or alias', address, 'A mailbox of its own keeps reports out of the way. Empty stops asking.'))),
    panel('Who sends mail as your domains (DMARC)', list.length ? [
      h('p', null, `${sent} message(s) reported; ${passed} passed DKIM or SPF, ${sent - passed} did not.`),
      table(['Domain', 'Sending address', 'Messages', 'DKIM', 'SPF', 'Treated as', 'Reported by'], list.map(s => [s.domain, s.source,
        String(s.count), verdict(s.dkim), verdict(s.spf), s.disposition === 'none' ? 'Delivered' : s.disposition, [...s.reporters].join(', ')]))]
      : h('p', { class: 'muted' }, 'No DMARC reports yet.')),
    panel('Encrypted delivery to this server (TLS reports)', r.tls.length ? table(['Domain', 'Reported by', 'Day', 'Secure', 'Failed', 'Problems'],
      r.tls.map(t => [t.domain, t.reporter, day(t.from), String(t.succeeded), h('span', { class: t.failed ? 'danger-text' : null }, String(t.failed)),
        t.problems])) : h('p', { class: 'muted' }, 'No TLS reports yet.'))
  ];
}

// Outgoing mail that has not been delivered yet.
async function queue() {
  const list = await api('GET', '/queue');
  return [panel(null, list.length ? table(['From', 'To', 'Attempts', 'Last error', ''], list.map(q => [q.sender, q.recipient, String(q.attempts), q.error,
    h('div', { class: 'actions' }, button('Retry now', () => act(() => api('POST', `/queue/${q.id}/retry`), 'Retry scheduled.')),
      button('Delete', () => confirm('Discard this unsent message?') && act(() => api('DELETE', `/queue/${q.id}`), 'Deleted.'), 'danger'))]))
    : h('p', { class: 'muted' }, 'No mail is waiting to be sent.'))];
}

// What happened to messages over the last thirty days. Nothing is shown until a search is made.
const noFilters = () => ({ from: '', to: '', subject: '', attachment: '', has: '', direction: '', ip: '', outcome: '', since: '', until: '', messageId: '', detail: '' });
let traced = noFilters();
const outcomes = ['delivered', 'sent', 'queued', 'deferred', 'junk', 'unscanned', 'refused', 'failed'];

// One line of a spreadsheet file. A value that could be taken for a formula is made plain text.
const csvLine = cells => cells.map(c => {
  const text = String(c ?? '');
  return `"${(/^[=+\-@\t\r]/.test(text) ? "'" + text : text).replaceAll('"', '""')}"`;
}).join(',');

async function trace() {
  const searched = Object.values(traced).some(Boolean);
  let result = null;
  if (searched) {
    const query = new URLSearchParams(Object.entries(traced).filter(([, v]) => v));
    // Dates are whole days where the administrator is.
    if (traced.since) query.set('since', new Date(`${traced.since}T00:00:00`).toISOString());
    if (traced.until) query.set('until', new Date(`${traced.until}T23:59:59.999`).toISOString());
    try { result = await api('GET', `/trace?${query}`); } catch (error) { say(error.message, true); }
  }
  const boxes = {
    from: input(traced.from, { placeholder: 'e.g. *@example.com' }),
    to: input(traced.to, { placeholder: 'e.g. alice*' }),
    subject: input(traced.subject, { placeholder: 'e.g. invoice or Re:*' }),
    attachment: input(traced.attachment, { placeholder: 'e.g. *.pdf or invoice' }),
    direction: select([['', 'Any'], ['incoming', 'Incoming'], ['outgoing', 'Outgoing'], ['internal', 'Internal']], traced.direction),
    ip: input(traced.ip, { placeholder: 'e.g. 203.0.113.7 or 203.0.113.0/24' }),
    has: select([['', 'Either'], ['yes', 'With attachments'], ['no', 'Without attachments']], traced.has),
    since: input(traced.since, { type: 'date' }),
    until: input(traced.until, { type: 'date' }),
    outcome: select([['', 'Anything'], ...outcomes.map(o => [o, o])], traced.outcome),
    messageId: input(traced.messageId),
    detail: input(traced.detail, { placeholder: 'e.g. virus or *timed out*' })
  };
  const search = () => {
    const next = Object.fromEntries(Object.entries(boxes).map(([key, node]) => [key, node.value.trim()]));
    if (!Object.values(next).some(Boolean)) return say('Fill in at least one filter.', true);
    say('');
    traced = next;
    show('trace');
  };
  const clear = () => { traced = noFilters(); say(''); show('trace'); };
  const filters = panel('Search', h('p', { class: 'muted' },
    'Covers the last 30 days. * stands for any characters and ? for one; without them the text may appear anywhere. All filled filters must match.'),
    form(search, 'Search',
      h('div', { class: 'filters' }, field('From', boxes.from), field('To', boxes.to), field('Subject', boxes.subject),
        field('Attachment name', boxes.attachment), field('Attachments', boxes.has), field('Direction', boxes.direction),
        field('Sender IP address', boxes.ip), field('From date', boxes.since), field('To date', boxes.until),
        field('What happened', boxes.outcome), field('Message ID', boxes.messageId), field('Details', boxes.detail))));
  if (!result) return [filters];

  const rows = result.rows;
  const files = r => r.files === null ? 'not recorded' : r.files.join(', ');
  const download = () => {
    const lines = [csvLine(['Time', 'Direction', 'From', 'Sender IP', 'To', 'Subject', 'What happened', 'Details', 'Attachments', 'Bytes', 'Message ID']),
      ...rows.map(r => csvLine([r.time, r.direction, r.sender, r.ip, r.recipient, r.subject, r.outcome, r.detail, files(r), r.size || '', r.messageId]))];
    const link = h('a', { href: URL.createObjectURL(new Blob(['\ufeff' + lines.join('\r\n')], { type: 'text/csv' })), download: 'message-trace.csv' });
    link.click();
    URL.revokeObjectURL(link.href);
  };
  const history = r => () => { traced = { ...noFilters(), messageId: r.messageId }; show('trace'); };
  return [filters, panel(result.truncated ? 'Newest 500 matches (narrow the search to see the rest)' : `${rows.length} match${rows.length === 1 ? '' : 'es'}`,
    h('div', { class: 'actions' }, button('Clear', clear), rows.length > 0 && button('Export to CSV', download)),
    rows.length
      ? table(['When', 'Direction', 'From', 'To', 'Subject', 'What happened', 'Details', 'Attachments', 'Size', ''], rows.map(r => [
        when(r.time), r.direction,
        h('div', null, h('span', { title: r.messageId }, r.sender || '(mail server)'), r.ip && h('small', { class: 'muted block' }, r.ip)),
        r.recipient, r.subject ?? h('span', { class: 'muted' }, 'not recorded'),
        h('span', { class: ['failed', 'refused'].includes(r.outcome) ? 'danger-text' : ['deferred', 'junk'].includes(r.outcome) ? 'warning-text' : null }, r.outcome),
        r.detail, files(r), r.size ? size(r.size) : '', r.messageId ? button('History', history(r)) : '']))
      : h('p', { class: 'muted' }, 'Nothing found.'))];
}

// Addresses locked out after failed sign-ins, and the server's own block and allow lists.
async function blockedPage() {
  const data = await api('GET', '/security');
  const kind = select([['sender', 'Sender address or @domain'], ['ip', 'IP address or range']], 'sender');
  const value = input('', { required: true }), why = input('');
  const action = select([['block', 'Block'], ['allow', 'Allow']], 'block');
  const add = (rule) => act(() => api('POST', '/security/blocks', rule), rule.allow ? 'Allowed.' : 'Blocked.');
  return [
    panel('Failed sign-ins', data.failures.length
      ? table(['Address', 'Failures', 'Last', 'State', ''], data.failures.map(f => [f.address, String(f.failures), when(f.last),
        h('span', { class: f.locked ? 'danger-text' : 'muted' }, f.locked ? 'Locked out' : 'Not locked'),
        h('div', { class: 'actions' }, button('Unlock', () => act(() => api('POST', '/security/unlock', { address: f.address }), 'Unlocked.')),
          button('Block for good', () => add({ kind: 'ip', value: f.address, allow: false, note: 'after failed sign-ins' }), 'danger'))]))
      : h('p', { class: 'muted' }, 'No recent failed sign-ins.')),
    panel('Block and allow lists', h('p', { class: 'muted' },
      'A blocked address cannot sign in or deliver mail; a blocked sender is refused. An allowed address is never locked out, and an allowed sender is never treated as junk. Owners keep their own lists in webmail.'),
      data.blocks.length > 0 && table(['Type', 'Value', 'Rule', 'Note', ''], data.blocks.map(b => [b.kind === 'ip' ? 'IP' : 'Sender', b.value,
        b.allow ? 'Allow' : 'Block', b.note, button('Remove', () => act(() => api('DELETE', `/security/blocks/${b.id}`), 'Removed.'))])),
      form(() => add({ kind: kind.value, value: value.value.trim(), allow: action.value === 'allow', note: why.value }), 'Add rule',
        field('Type', kind), field('Value', value, 'For example spam@example.com, @example.com, 203.0.113.7 or 203.0.113.0/24.'),
        field('Rule', action), field('Note', why)))
  ];
}

// Warnings sent by email.
async function alertsPage() {
  const data = await api('GET', '/alerts');
  const s = data.settings;
  const enabled = box(s.enabled), to = input(s.to, { type: 'email' });
  const number = value => input(value, { type: 'number', min: 0, required: true });
  const days = number(s.certificateDays), disk = number(s.diskFreeMb), queued = number(s.queueMinutes);
  return [
    panel('Right now', data.current.length ? data.current.map(a => h('p', { class: 'warning-text' }, h('b', null, a.subject), ' — ', a.text))
      : h('p', { class: 'ok-text' }, 'Nothing needs attention.')),
    panel('Email alerts', h('p', { class: 'muted' }, 'Checked every five minutes; each problem is reported at most once a day. A failed backup and a mailbox reaching its sending limit are reported too.'),
      form(() => act(() => api('PUT', '/alerts', { enabled: enabled.checked, to: to.value.trim(), certificateDays: Number(days.value),
        diskFreeMb: Number(disk.value), queueMinutes: Number(queued.value) }), 'Alert settings saved.'), 'Save',
        check('Send alerts', enabled), field('Send to', to, 'An address outside this server still gets them if local mailboxes are the problem.'),
        field('Warn this many days before the certificate expires', days, '0 turns this off.'),
        field('Warn when free disk space falls below (MB)', disk, '0 turns this off.'),
        field('Warn when mail has waited to be sent for (minutes)', queued, '0 turns this off.')),
      button('Send a test alert', () => act(() => api('POST', '/alerts/test'), 'Test alert sent.', false)))
  ];
}

// Recent log lines kept in memory by the server.
const logFilter = { kind: '', level: 'Debug', q: '' };
const logLevels = ['Error', 'Warning', 'Information', 'Debug'];
const logKinds = [['', 'Everything'], ['mailbox', 'Mailbox actions'], ['system', 'System']];

async function logs() {
  const query = () => new URLSearchParams(logFilter).toString();
  const first = await api('GET', `/logs?${query()}`);
  // Only a full administrator may see or change where else the log goes.
  const forward = await api('GET', '/logs/forward').catch(() => null);
  const host = input(forward?.host ?? '', { placeholder: 'leave empty to send nothing' });
  const port = input(forward?.port ?? 514, { type: 'number', min: 1, max: 65535 });
  const transport = select([['udp', 'UDP'], ['tcp', 'TCP'], ['tls', 'TLS (encrypted)']], forward?.transport ?? 'udp');
  const saveForward = () => act(() => api('PUT', '/logs/forward', { host: host.value, port: Number(port.value), transport: transport.value }), 'Saved.');
  let entries = first.entries, latest = 0;
  const results = h('div');
  const draw = () => results.replaceChildren(h('p', { class: 'muted' }, `${entries.length} line(s), newest first.`),
    entries.length ? table(['Time', 'Level', 'Source', 'Mailbox', 'Message'], entries.map(e =>
      [when(e.time), h('span', { class: `level ${e.level.toLowerCase()}` }, e.level), e.source, e.mailbox ?? '', e.message]))
      : h('p', { class: 'muted' }, 'Nothing matches.'));
  // Only the list is redrawn, so that the search box keeps the cursor while its results change.
  const reload = async () => {
    const mine = ++latest;
    try {
      const next = await api('GET', `/logs?${query()}`);
      if (mine === latest) { entries = next.entries; draw(); }
    } catch (error) { say(error.message, true); }
  };
  draw();

  const tabs = h('div', { class: 'tabs', role: 'tablist' }, logKinds.map(([key, title]) => h('button', {
    type: 'button', role: 'tab', ariaSelected: String(key === logFilter.kind), onclick: () => { logFilter.kind = key; show('logs'); }
  }, title)));
  const level = select(logLevels.map((name, i) => [name, i === 3 ? 'All levels' : i === 0 ? 'Errors only' : `${name} and worse`]), logFilter.level);
  level.addEventListener('change', () => { logFilter.level = level.value; reload(); });
  const text = input(logFilter.q, { type: 'search', placeholder: 'Address, source or words' });
  let typing;
  text.addEventListener('input', () => { clearTimeout(typing); typing = setTimeout(() => { logFilter.q = text.value.trim(); reload(); }, 250); });
  const capture = select(logLevels.map(name => [name, name]), first.capture);
  capture.addEventListener('change', () => act(() => api('POST', '/logs/level', { level: capture.value }), `Now recording ${capture.value} and worse.`));
  const download = () => {
    const lines = entries.map(e => [e.time, e.level, e.source, e.mailbox ?? '-', e.message].join('\t'));
    const link = h('a', { href: URL.createObjectURL(new Blob([lines.join('\n')], { type: 'text/plain' })), download: 'server-log.txt' });
    link.click();
    URL.revokeObjectURL(link.href);
  };

  const keep = input(first.keepDays, { type: 'number', min: 0, max: 365 });
  const saveKeep = () => act(() => api('POST', '/logs/level', { level: capture.value, keepDays: Number(keep.value) }), 'Saved.');

  return { ribbon: [[tool('save', 'Download shown lines', download)]], content: [
    panel('What to record', field('Level', capture,
      'Debug adds every request from phones and mail programs. Use it while looking into a problem.')),
    panel('Log files', h('p', { class: 'muted' }, `One file a day in ${first.folder}. They survive restarts.`),
      field('Days to keep', keep, '0 writes no files.'), h('div', { class: 'actions' }, button('Save', saveKeep)),
      first.files.length > 0 && table(['File', 'Size'], first.files.map(f =>
        [h('a', { href: `/api/logs/files/${f.name}`, download: f.name }, f.name), size(f.size)]))),
    forward && panel('Send to a log server', h('p', { class: 'muted' },
      'Copies every recorded line to a syslog collector. Lines name mailboxes, so use TLS unless the network between is private.'),
    field('Server', host), field('Port', port, 'Usually 514, or 6514 with TLS.'), field('Send over', transport),
    forward.problem ? h('p', { class: 'warning-text' }, `Last problem: ${forward.problem}`) : '',
    h('div', { class: 'actions' }, button('Save', saveForward))),
    tabs,
    panel('Recent activity', field('Show', level), field('Find', text), results)
  ] };
}

// The signed-in administrator's password and sign-out.
async function account() {
  const current = input('', { type: 'password', required: true, autocomplete: 'current-password' }), next = password();
  next.required = true;
  const session = await api('GET', '/session');
  return [appearancePanel(frame), twoFactor(session.totp), await passkeyPanel(api, signedIn), panel('Change your password', form(() => act(() => api('POST', '/admin/password', { current: current.value, password: next.value }), 'Password changed.'),
    'Change password', field('Current password', current), field('New password', next, 'At least 8 characters.'))),
    panel(null, button('Sign out', () => act(async () => { await api('POST', '/logout'); await start(); }, '', false)))];
}

// Turning two-factor sign-in on (scan a code, confirm, keep the recovery codes) or off.
function twoFactor(enabled) {
  const secret = input('', { type: 'password', required: true, autocomplete: 'current-password' });
  const code = input('', { required: true, autocomplete: 'one-time-code' });
  const title = 'Two-factor sign-in (Authy, Google or Microsoft Authenticator)';
  if (enabled) return panel(title, h('p', { class: 'ok-text' }, 'On. Signing in needs a code from your app.'),
    h('details', null, h('summary', null, 'Turn off'),
      form(() => act(() => api('POST', '/admin/totp/disable', { password: secret.value, code: code.value }), 'Two-factor sign-in is off.'), 'Turn off',
        field('Password', secret), field('Code', code, 'From your app, or a recovery code.'))));

  const content = h('div');
  const confirmStep = setup => {
    code.value = '';
    content.replaceChildren(
      h('p', null, '1. In your authenticator app choose to add an account and scan this code.'),
      h('img', { class: 'qr', src: setup.qr, alt: 'QR code for the authenticator app' }),
      h('p', { class: 'muted' }, 'Cannot scan it? Enter this key by hand: ', h('code', { class: 'secret' }, setup.secret)),
      h('p', null, '2. Enter the code the app now shows.'),
      form(async () => {
        try {
          say('');
          const result = await api('POST', '/admin/totp/enable', { code: code.value });
          content.replaceChildren(h('p', { class: 'warning-text' },
            'Two-factor sign-in is on. Save these recovery codes now: each works once if you lose your phone, and they are not shown again.'),
            h('pre', { class: 'mail' }, result.recoveryCodes.join('\n')),
            h('div', { class: 'actions' }, button('I have saved them', () => show('account'), 'primary')));
        } catch (error) { say(error.message, true); }
      }, 'Turn on', field('Code', code)));
  };
  content.replaceChildren(form(async () => {
    try { say(''); confirmStep(await api('POST', '/admin/totp/begin', { password: secret.value })); }
    catch (error) { say(error.message, true); }
  }, 'Set up', field('Your password', secret)));
  return panel(title, h('p', { class: 'muted' }, 'Protects this administration page. Webmail has its own, set up by each mailbox owner.'), content);
}

// ---- backups ----

const weekdays = ['Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday', 'Sunday'];

// Backup on demand, the schedule, and the list of existing backups with restore.
async function backups() {
  const b = await api('GET', '/backups');
  const s = b.settings;
  const directory = input(s.directory, { placeholder: b.destination });
  const configuration = box(s.configuration), mailboxes = box(s.mailboxes), system = box(s.system);
  const passphrase = password(), clear = box(false), keep = input(s.keepFull, { type: 'number', min: 1, required: true });
  passphrase.minLength = 0;
  const copyTo = input(s.copyTo, { placeholder: '\\\\nas\\backups or /mnt/backup' });
  const endpoint = input(s.s3.endpoint, { placeholder: 'https://s3.eu-west-1.amazonaws.com' }), region = input(s.s3.region);
  const bucket = input(s.s3.bucket), prefix = input(s.s3.prefix), accessKey = input(s.s3.accessKey, { autocomplete: 'off' });
  const secretKey = password(), copyPassword = password(), ftpPassword = password();
  secretKey.minLength = copyPassword.minLength = ftpPassword.minLength = 0;
  const copyUser = input(s.copyUser, { autocomplete: 'off', placeholder: 'NAS\\backup' });
  const ftpHost = input(s.ftp.host, { placeholder: 'nas.example.com' }), ftpUser = input(s.ftp.user, { autocomplete: 'off' });
  const ftpPort = input(s.ftp.port, { type: 'number', min: 1, max: 65535, required: true });
  const ftpFolder = input(s.ftp.folder, { placeholder: '/backups' }), ftpFingerprint = input(s.ftp.fingerprint);
  const ftpSecurity = select([['explicit', 'FTPS: ask for TLS after connecting (usual)'], ['implicit', 'FTPS: TLS from the start'],
    ['none', 'Plain FTP, not encrypted'], ['sftp', 'SFTP (over SSH)']], s.ftp.security);
  const ftpWarning = h('p', { class: 'warning-text' }, 'Plain FTP sends the user name and password so that others on the way can read them.');
  ftpWarning.hidden = s.ftp.security !== 'none';
  ftpSecurity.onchange = () => {
    ftpWarning.hidden = ftpSecurity.value !== 'none';
    if (['21', '22', '990'].includes(ftpPort.value)) ftpPort.value = { implicit: 990, sftp: 22 }[ftpSecurity.value] ?? 21;
  };
  const schedule = (title, value, next) => {
    const enabled = box(value.enabled), time = input(value.time, { type: 'time', required: true });
    const days = weekdays.map(day => [day, box(value.days.includes(day))]);
    const element = h('fieldset', null, h('legend', null, title), check('Run automatically', enabled),
      h('div', { class: 'actions' }, days.map(([day, c]) => check(day.slice(0, 3), c))), field('Time (server clock)', time),
      next && h('p', { class: 'muted' }, `Next: ${when(next)}`));
    return { element, read: () => ({ enabled: enabled.checked, time: time.value, days: days.filter(([, c]) => c.checked).map(([d]) => d) }) };
  };
  const fullRuns = schedule('Full backup', s.full, b.nextFull), diff = schedule('Differential backup', s.differential, b.nextDifferential);
  // How far a backup has got, asked while it runs.
  const bar = h('progress', { max: 100, value: 0, ariaLabel: 'Backup progress' }), doing = h('span', { class: 'muted', role: 'status' });
  const meter = h('div', { class: 'backup-progress' }, bar, doing);
  meter.hidden = !b.running;
  const follow = ours => {
    let asking = false;
    const timer = setInterval(async () => {
      if (!meter.isConnected) return clearInterval(timer);
      if (asking) return;
      asking = true;
      const now = await api('GET', '/backups/progress').catch(() => null);
      asking = false;
      if (now?.running && now.step) {
        bar.value = now.percent;
        doing.textContent = `${now.step}: ${now.percent}%`;
      } else if (now && !now.running && !ours) {
        // One that was already going when the page was opened has finished.
        clearInterval(timer);
        show('backups');
      }
    }, 400);
    return timer;
  };
  if (b.running) setTimeout(() => follow(false));
  const run = async isFull => {
    meter.hidden = false;
    bar.value = 0;
    doing.textContent = 'Starting';
    const timer = follow(true);
    await act(() => api('POST', '/backups', { full: isFull }), 'Backup written.');
    clearInterval(timer);
    meter.hidden = true;
  };

  const restorePanel = file => {
    const secret = input('', { type: 'password', required: true, autocomplete: 'current-password' });
    const phrase = input('', { type: 'password', autocomplete: 'off' });
    const parts = [['configuration', 'Configuration', box(false)], ['mailboxes', 'Mailboxes and accounts', box(true)],
      ['system', 'Certificates and keys', box(false)]];
    return panel(`Restore ${file.name}`, h('p', { class: 'warning-text' },
      'Everything changed since this backup is replaced, including administrator passwords. The server restarts. Phones download their mail again.'),
      form(async () => {
        if (!confirm('Restore this backup now?')) return;
        await act(async () => {
          await api('POST', '/backups/restore', { name: file.name, password: secret.value, passphrase: phrase.value,
            components: parts.filter(([, , c]) => c.checked).map(([key]) => key) });
          main.replaceChildren(h('h1', null, 'Restoring…'), h('p', null, 'Reload this page in a few seconds and sign in again.'));
        }, '', false);
      }, 'Restore', parts.map(([, title, control]) => check(title, control)),
      file.encrypted && field('Backup passphrase', phrase, 'Leave empty to use the one in the settings.'),
      field('Your administrator password', secret)),
      button('Cancel', () => show('backups')));
  };
  const restoreArea = h('div');

  // A backup without a passphrase is given a password on its way out.
  const protectPanel = file => {
    const word = password(), again = password();
    word.required = again.required = true;
    word.minLength = again.minLength = 10;
    return panel(`Download ${file.name}`, h('p', { class: 'muted' },
      'This backup has no passphrase, so the download is encrypted with a password you choose now. It includes the database key and can be restored on any computer. ' +
      'Without the password it cannot be opened.' + (file.full ? '' : ' Download its full backup with the same password as well.')),
      form(async () => {
        if (word.value !== again.value) return alert('The two passwords are not the same.');
        await act(async () => {
          const made = await api('POST', `/backups/${file.name}/protect`, { password: word.value });
          h('a', { href: `/api/backups/${file.name}/protected/${made.id}`, download: '' }).click();
          restoreArea.replaceChildren();
        }, '', false);
      }, 'Download', field('Password', word, 'At least 10 characters.'), field('Password again', again)),
      button('Cancel', () => restoreArea.replaceChildren()));
  };

  const view = tabs('backups', [
    ['now', 'Backups',
    panel('Back up now', b.last && h('p', { class: b.last.ok ? 'ok-text' : 'danger-text' }, `${when(b.last.time)}: ${b.last.message}`),
      h('div', { class: 'actions' }, button('Full backup', () => run(true), 'primary'), button('Differential backup', () => run(false))),
      meter,
      h('p', { class: 'muted' }, 'A differential backup holds everything changed since the last full one, and needs that one to restore.')),
    restoreArea,
    panel(`Backups in ${b.destination}`, b.files.length ? table(['Created', 'Type', 'Size', ''], b.files.map(f => [when(f.created),
      (f.full ? 'Full' : 'Differential') + (f.encrypted ? ', encrypted' : ''), size(f.size),
      full() && h('div', { class: 'actions' }, f.encrypted ? h('a', { class: 'button', href: `/api/backups/${f.name}` }, 'Download')
        : button('Download', () => { restoreArea.replaceChildren(protectPanel(f)); restoreArea.scrollIntoView(); }),
        button('Restore', () => { restoreArea.replaceChildren(restorePanel(f)); restoreArea.scrollIntoView(); }),
        button('Delete', () => confirm(f.full ? 'Delete this full backup and the differential ones that need it?' : 'Delete this backup?') &&
          act(() => api('DELETE', `/backups/${f.name}`), 'Deleted.'), 'danger'))])) : h('p', { class: 'muted' }, 'No backups yet.'))],
    ...can('content') ? [['find', 'Find and restore mail', ...restoreMail({ api, act, files: b.files, hasPassphrase: b.hasPassphrase })]] : [],
    ...full() ? [['schedule', 'Schedule and settings',
    panel('Settings', form(() => act(() => api('PUT', '/backups/settings', { clearPassphrase: clear.checked, settings: {
      directory: directory.value, configuration: configuration.checked, mailboxes: mailboxes.checked, system: system.checked,
      passphrase: passphrase.value, keepFull: Number(keep.value), full: fullRuns.read(), differential: diff.read(),
      copyTo: copyTo.value.trim(), copyUser: copyUser.value.trim(), copyPassword: copyPassword.value,
      ftp: { host: ftpHost.value.trim(), port: Number(ftpPort.value), security: ftpSecurity.value, user: ftpUser.value.trim(),
        password: ftpPassword.value, folder: ftpFolder.value.trim(), fingerprint: ftpFingerprint.value.trim() },
      s3: { endpoint: endpoint.value.trim(), region: region.value.trim(), bucket: bucket.value.trim(),
        prefix: prefix.value.trim(), accessKey: accessKey.value.trim(), secretKey: secretKey.value }
    } }), 'Backup settings saved.'), 'Save backup settings',
      field('Folder', directory, 'On the server. Another disk is safest. Empty uses the data directory. A share that needs a password goes under Second folder.'),
      site && h('p', { class: 'muted' }, `In any folder or server set below, this site's backups go into their own folder, ${site.domain}.`),
      h('p', null, 'Include:'), check('Configuration', configuration), check('Mailboxes, contacts, calendars and accounts', mailboxes),
      check('Certificates and keys', system),
      field('Encryption passphrase', passphrase, b.hasPassphrase ? 'Set. Leave empty to keep it.'
        : 'Strongly recommended: backups contain all mail and private keys. With one, a backup also holds the database key and restores on any computer. ' +
          'Without one it restores only on this server, and a download asks for a password.'),
      b.hasPassphrase && check('Stop encrypting new backups', clear),
      field('Full backups to keep', keep),
      h('h3', null, 'Copies away from this server'),
      h('p', { class: 'muted' }, 'Every new backup is read back to check it, then copied to each place set here.'),
      field('Second folder', copyTo, 'A network share or another disk. Leave empty for none.'),
      b.shareSignIn ? [field('Share user name', copyUser, 'Such as NAS\\backup. Leave empty to use the account the service runs as.'),
        field('Share password', copyPassword, b.hasCopyPassword ? 'Stored. Leave empty to keep it.' : null)]
        : h('p', { class: 'muted' }, 'To use a share that needs a password, mount it in Linux and give the folder here.'),
      h('details', { open: Boolean(s.ftp.host) }, h('summary', null, 'FTP or SFTP server'),
        h('p', { class: 'muted' }, 'Needs an encryption passphrase. Saving signs in and writes a test file.'),
        field('Server', ftpHost, 'Leave empty for none.'), field('Connection', ftpSecurity), ftpWarning, field('Port', ftpPort),
        field('User name', ftpUser), field('Password', ftpPassword, b.hasFtpPassword ? 'Stored. Leave empty to keep it.' : null),
        field('Folder on that server', ftpFolder),
        field('Fingerprint', ftpFingerprint, 'SFTP: the host key, always needed. FTPS: only for a certificate of your own making. Saving shows the one it saw.')),
      h('details', null, h('summary', null, 'Cloud storage (S3 compatible)'),
        h('p', { class: 'muted' }, 'Amazon S3, Backblaze B2, Cloudflare R2, Wasabi, MinIO and others. Needs an encryption passphrase.'),
        field('Service address', endpoint, 'Leave empty for none.'), field('Region', region), field('Bucket', bucket),
        field('Folder in the bucket', prefix), field('Access key', accessKey),
        field('Secret key', secretKey, b.hasSecretKey ? 'Stored. Leave empty to keep it.' : null)),
      fullRuns.element, diff.element))]] : []
  ]);
  return [view.bar, ...view.bodies];
}

// ---- automatic certificates ----

// The Let's Encrypt form; "a" is the acme object from GET /certificate.
function letsEncrypt(a) {
  const email = input(a.email, { type: 'email' }), names = h('textarea', { rows: 3, value: a.names.join('\n') });
  const port = input(a.httpPort, { type: 'number', min: 1, max: 65535 });
  const directory = select([['production', "Let's Encrypt"], ['staging', "Let's Encrypt staging (test certificates)"],
    ...(a.directory === 'custom' ? [['custom', 'Authority set in the configuration file']] : [])], a.directory);
  const agree = box(a.agreeToTerms), enabled = box(a.enabled);
  return panel("Free automatic certificate (Let's Encrypt)",
    h('p', { class: 'muted' }, 'The names must resolve to this server, and port 80 must be reachable from the Internet. ',
      'Renewal happens on its own, 30 days before expiry.'),
    a.lastError && h('p', { class: 'danger-text' }, `Last attempt (${when(a.lastAttempt)}) failed: ${a.lastError}`),
    form(() => act(() => api('POST', '/certificate/acme', {
      enabled: enabled.checked, agreeToTerms: agree.checked, email: email.value, directory: directory.value,
      names: names.value.split(/[\s,]+/).filter(Boolean), httpPort: Number(port.value)
    }), enabled.checked ? 'Certificate issued and installed.' : 'Saved.'), 'Save and request',
    check('Get and renew certificates automatically', enabled),
    h('label', { class: 'check' }, agree, h('span', null, 'I accept the ',
      h('a', { href: 'https://letsencrypt.org/repository/', target: '_blank', rel: 'noreferrer' }, "authority's terms of service"))),
    field('Contact email', email, 'Receives warnings if a certificate is about to expire.'),
    field('Names', names, 'One per line. Every name needs a DNS record.'),
    field('Authority', directory, 'Try staging first: the real service limits repeated failures.'),
    field('Challenge port', port, 'Leave at 80 unless a router or proxy forwards port 80 to another port.')));
}

// ---- contacts and calendars ----

// ---- sharing ----

const levels = [['0', 'No access'], ['1', 'Read only'], ['2', 'Read and change']];

// Who else may see or change the selected mailbox.
async function sharing() {
  const base = `/users/${selected.id}/shares`;
  const [shares, people, groupList] = await Promise.all([api('GET', base), api('GET', '/users'), api('GET', '/groups')]);
  const targets = [...people.filter(u => u.id !== selected.id).map(u => [`u${u.id}`, u.email]),
    ...groupList.map(g => [`g${g.id}`, `Group: ${g.name}`])];
  const target = select(targets, targets[0]?.[0]);
  const mail = select(levels, '0'), calendar = select(levels, '0'), contacts = select(levels, '0'), tasks = select(levels, '0'), notes = select(levels, '0'), sendAs = box(false), onBehalf = box(false), invitations = box(false);
  const level = n => levels[n][1];
  return [
    panel('Who has access', h('p', { class: 'muted' }, 'Shared folders appear on the other person\'s phone beside their own.'),
      shares.length ? table(['Who', 'Mail', 'Calendar', 'Contacts', 'Tasks', 'Notes', 'Send', 'Invitations', ''], shares.map(s => [s.name, level(s.mail), level(s.calendar),
        level(s.contacts), level(s.tasks), level(s.notes), s.sendAs ? 'As' : s.onBehalf ? 'On behalf' : 'No', s.invitations ? 'Told' : '',
        button('Remove', () => act(() => api('DELETE', `${base}/${s.id}`), 'Access removed.'), 'danger')]))
        : h('p', null, 'This mailbox is not shared.')),
    panel('Give access', targets.length ? form(() => act(() => api('PUT', base, {
      userId: target.value[0] === 'u' ? Number(target.value.slice(1)) : null,
      groupId: target.value[0] === 'g' ? Number(target.value.slice(1)) : null,
      mail: Number(mail.value), calendar: Number(calendar.value), contacts: Number(contacts.value), tasks: Number(tasks.value), notes: Number(notes.value), sendAs: sendAs.checked,
      onBehalf: onBehalf.checked, invitations: invitations.checked
    }), 'Sharing updated.'), 'Save access', field('Person or group', target, 'Saving again for the same one replaces their access.'),
      field('Mail', mail), field('Calendars', calendar), field('Contacts', contacts), field('Task lists', tasks), field('Notes', notes), check('May send mail as this address', sendAs), check('May send on behalf of this address (their own name is shown too)', onBehalf),
      check('Is told of meeting invitations sent to this mailbox', invitations))
      : h('p', null, 'Create another mailbox or a group first.'))
  ];
}

// ---- groups and distribution lists ----

const policies = [['0', 'Anyone, including people outside'], ['1', 'Only people with a mailbox here, signed in'], ['2', 'Only members, signed in']];

const kinds = { mailbox: 'Mailbox', list: 'List', alias: 'Alias', contact: 'Contact' };

// The members of a group: the ones chosen so far, and a box that suggests mailboxes, lists and contacts.
function memberPicker(initial) {
  const members = [...initial];
  const chosen = h('div', { class: 'chips' }), suggestions = h('div', { class: 'suggestions' });
  const search = input('', { type: 'text', placeholder: 'Type a name or address', autocomplete: 'off' });
  let timer, latest = 0, offered = [];

  const draw = () => chosen.replaceChildren(...members.map(address => h('span', { class: 'chip' }, address,
    h('button', { type: 'button', ariaLabel: `Remove ${address}`, onclick: () => { members.splice(members.indexOf(address), 1); draw(); } }, '×'))));
  const add = address => {
    if (!members.some(m => m.toLowerCase() === address.toLowerCase())) members.push(address);
  };
  const clear = () => { clearTimeout(timer); latest++; offered = []; suggestions.replaceChildren(); };
  const pick = address => { add(address); search.value = ''; clear(); draw(); search.focus(); };
  // Takes anything typed or pasted that is already an address.
  const takeTyped = () => {
    const parts = search.value.split(/[\s,;]+/).filter(Boolean);
    if (!parts.length || !parts.every(p => p.includes('@'))) return false;
    parts.forEach(add);
    search.value = '';
    clear();
    draw();
    return true;
  };

  search.addEventListener('input', () => {
    clear();
    const text = search.value.trim();
    if (!text) return;
    const mine = latest;
    timer = setTimeout(async () => {
      try {
        const found = await api('GET', `/addresses?q=${encodeURIComponent(text)}`);
        if (mine !== latest) return;
        offered = found.filter(f => !members.some(m => m.toLowerCase() === f.address.toLowerCase()));
        suggestions.replaceChildren(...offered.map(f => h('button', { type: 'button', onclick: () => pick(f.address) },
          h('strong', null, f.name || f.address), h('small', null,
            [f.name && f.address, kinds[f.kind] + (f.detail ? ` ${f.kind === 'alias' ? 'for' : 'of'} ${f.detail}` : '')].filter(Boolean).join(' · ')))));
        if (!offered.length) suggestions.replaceChildren(h('p', { class: 'muted' }, 'No match. Type a full address and press Enter.'));
      } catch (error) { say(error.message, true); }
    }, 200);
  });
  search.addEventListener('keydown', e => {
    if (e.key !== 'Enter') return;
    e.preventDefault();
    if (!takeTyped() && offered.length) pick(offered[0].address);
  });
  draw();
  return {
    node: h('div', { class: 'picker' }, chosen, field('Add members', search, 'Search mailboxes, lists and contacts, or type any address and press Enter.'), suggestions),
    values: () => { takeTyped(); return members; }
  };
}

// Create form (group is null) or edit form for a group or distribution list.
function groupForm(group) {
  const name = input(group?.name, { required: true });
  const address = newAddress('List address', { value: group?.address ?? '', required: false,
    help: 'Optional. Mail sent here goes to every member.' });
  const members = memberPicker(group?.members ?? []);
  const policy = select(policies, String(group?.policy ?? 1));
  const body = () => ({ name: name.value, address: address.whole() || null, policy: Number(policy.value), members: members.values() });
  return form(() => act(() => api(group ? 'PUT' : 'POST', group ? `/groups/${group.id}` : '/groups', body()), 'Group saved.'),
    group ? 'Save changes' : 'Create group', field('Name', name),
    address.node,
    field('Who may send to the list', policy),
    members.node);
}

// All groups and distribution lists.
async function groups() {
  const list = await api('GET', '/groups');
  return [
    panel('New group', h('p', { class: 'muted' }, 'Use groups to share mailboxes with several people, and give one an address to make a distribution list.'), groupForm(null)),
    ...list.map(g => h('section', null, h('h2', null, g.name),
      h('p', { class: 'muted' }, `${g.address ?? 'No list address'}, ${g.members.length} member(s)`),
      h('details', null, h('summary', null, 'Manage'), groupForm(g),
        h('div', { class: 'actions' }, button('Delete group', () => confirm(`Delete the group ${g.name}? Access shared with it ends.`) &&
          act(() => api('DELETE', `/groups/${g.id}`), 'Group deleted.'), 'danger')))))
  ];
}

start().catch(error => say(error.message, true));
