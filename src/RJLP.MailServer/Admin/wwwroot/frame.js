// What webmail and the administration pages share to look alike: the style, light or dark and chosen colours,
// the line drawings, command buttons with a drawing, coloured initials and panes.
import { h, button, say, field, select, panel } from './ui.js';

// "auto" follows the system. All of these choices are remembered in this browser.
const dark = matchMedia('(prefers-color-scheme: dark)');
const savedTheme = () => { try { return localStorage.getItem('webmail-theme') || 'auto'; } catch { return 'auto'; } };
let chosen = savedTheme();

// The styles themes.css draws, and the colours a person may put over any of them.
export const looks = [['standard', 'Standard'], ['roundcube', 'Roundcube style'], ['firefox', 'Firefox style'], ['outlook', 'Outlook desktop style']];
export const colourNames = [['accent', 'Buttons and highlights', '--accent'], ['suite', 'Top bar', '--suite'], ['rail', 'Side bar', '--rail']];
const savedStyle = () => { try { return JSON.parse(localStorage.getItem('webmail-style')) ?? {}; } catch { return {}; } };
let style = savedStyle();
// What the administrator set for everyone, kept so that a page starts out right before the server has answered.
const savedSite = () => { try { return JSON.parse(localStorage.getItem('webmail-site-style')) ?? {}; } catch { return {}; } };
let site = savedSite();
const known = look => looks.some(([key]) => key === look);
// A person's own choice first, then the site's, then Outlook. The site's colours belong to the site's style, so
// they are left behind by someone who picks another.
function effective() {
  const usual = known(site.look) ? site.look : 'outlook';
  const look = known(style.look) ? style.look : usual;
  const colour = key => style[key] ?? (look === usual ? site[key] : undefined);
  return { look, accent: colour('accent'), suite: colour('suite'), rail: colour('rail') };
}
export function setSiteStyle(next) {
  if (!next) return;
  site = next;
  try { localStorage.setItem('webmail-site-style', JSON.stringify(site)); } catch { /* private windows may refuse */ }
  applyStyle();
}
const isColour = value => /^#[0-9a-f]{6}$/i.test(value ?? '');

// Black or white, whichever can be read on the colour.
function textOn(colour) {
  const [r, g, b] = [1, 3, 5].map(i => parseInt(colour.slice(i, i + 2), 16) / 255)
    .map(c => c <= .04045 ? c / 12.92 : ((c + .055) / 1.055) ** 2.4);
  return .2126 * r + .7152 * g + .0722 * b > .18 ? '#000000' : '#ffffff';
}

function applyStyle() {
  const now = effective();
  document.documentElement.dataset.look = now.look;
  const set = (name, value) => value ? document.body.style.setProperty(name, value) : document.body.style.removeProperty(name);
  const accent = isColour(now.accent) && now.accent, suite = isColour(now.suite) && now.suite, rail = isColour(now.rail) && now.rail;
  // As text on a dark page a colour is lightened, so it can still be read.
  set('--accent', accent && (isDark() ? `color-mix(in srgb, ${accent} 60%, white)` : accent));
  set('--fill', accent);
  set('--fill-hover', accent && `color-mix(in srgb, ${accent} 82%, black)`);
  set('--fill-text', accent && textOn(accent));
  set('--select', accent && `color-mix(in srgb, ${accent} 24%, var(--panel))`);
  set('--suite', suite);
  set('--suite-text', suite && textOn(suite));
  set('--rail', rail);
  set('--rail-text', rail && textOn(rail));
}
export const theme = () => chosen;
export const isDark = () => chosen === 'dark' || chosen === 'auto' && dark.matches;
export function applyTheme(next = chosen) {
  chosen = next;
  try { localStorage.setItem('webmail-theme', chosen); } catch { /* private windows may refuse */ }
  document.documentElement.dataset.theme = isDark() ? 'dark' : 'light';
  applyStyle();
}
applyTheme();
// Follows the system when it changes; "changed" redraws whatever shows which theme is on.
export const watchTheme = changed => dark.addEventListener('change', () => { applyTheme(); changed(); });

// Pages with much on them are split into tabs. Which one was open is remembered while the page stays.
export const openTabs = {};
// A row of tabs over several groups of content. All stay in the page (so one form can span them); only the
// chosen one is visible.
export function tabs(key, entries) {
  const bar = h('div', { class: 'tabs', role: 'tablist' });
  const bodies = entries.map(([id, , ...content]) => h('div', null, ...content));
  const choose = id => {
    openTabs[key] = id;
    entries.forEach(([entry], i) => {
      bodies[i].hidden = entry !== id;
      bar.children[i].ariaSelected = String(entry === id);
    });
  };
  bar.append(...entries.map(([id, label]) => h('button', { type: 'button', role: 'tab', onclick: () => choose(id) }, label)));
  choose(entries.some(([id]) => id === openTabs[key]) ? openTabs[key] : entries[0][0]);
  // A field on a hidden tab cannot be pointed at by the browser, so bring its tab forward first.
  const show = node => { const i = bodies.findIndex(body => body.contains(node)); if (i >= 0) choose(entries[i][0]); };
  return { bar, bodies, show };
}

export const pane = (name, ...children) => h('div', { class: name }, ...children);

// What a colour is now, for the colour picker to start from.
function shownColour(variable) {
  const read = name => getComputedStyle(document.body).getPropertyValue(name).trim();
  const value = read(variable) || read('--bg');
  return isColour(value) ? value : '#000000';
}

// The "Appearance" choices, the same in webmail and administration. "changed" redraws what shows the theme.
export function appearancePanel(changed, ...more) {
  const keep = next => {
    style = next;
    try { localStorage.setItem('webmail-style', JSON.stringify(style)); } catch { /* private windows may refuse */ }
    applyStyle();
  };
  const look = select(looks, effective().look);
  const mode = select([['auto', 'Same as this device'], ['light', 'Light'], ['dark', 'Dark']], theme());
  const pickers = colourNames.map(([key, label, variable]) => {
    const node = h('input', { type: 'color', value: effective()[key] || shownColour(variable) });
    node.addEventListener('input', () => keep({ ...style, [key]: node.value }));
    return { key, label, variable, node };
  });
  const refresh = () => {
    look.value = effective().look;
    pickers.forEach(p => { p.node.value = effective()[p.key] || shownColour(p.variable); });
  };
  look.addEventListener('change', () => { keep({ ...style, look: look.value }); refresh(); });
  mode.addEventListener('change', () => { applyTheme(mode.value); refresh(); changed(); });
  return panel('Appearance', field('Style', look), field('Light or dark', mode),
    h('div', { class: 'colours' }, pickers.map(p => field(p.label, p.node))),
    h('div', { class: 'actions' }, button('Go back to the default look', () => { keep({}); refresh(); })), ...more);
}

// Simple line drawings, 24 units square.
const shapes = {
  mail: 'M3 6h18v12H3z M3 7l9 7 9-7', calendar: 'M4 5h16v15H4z M4 10h16 M8 3v4 M16 3v4',
  contacts: 'M12 12a4 4 0 1 0 0-8 4 4 0 0 0 0 8z M4 21c0-4 3.6-6 8-6s8 2 8 6', tasks: 'M4 4h16v16H4z M8 12l3 3 5-6',
  notes: 'M5 3h10l4 4v14H5z M15 3v4h4 M8 12h8 M8 16h6', plus: 'M12 5v14 M5 12h14',
  refresh: 'M20 12a8 8 0 1 1-2.3-5.6 M20 3v5h-5', trash: 'M4 7h16 M9 7V4h6v3 M6 7l1 13h10l1-13',
  reply: 'M10 8L5 12l5 4 M5 12h9c3 0 5 2 5 6', replyAll: 'M8 8l-5 4 5 4 M13 8l-5 4 5 4 M8 12h8c3 0 5 2 5 6',
  forward: 'M14 8l5 4-5 4 M19 12h-9c-3 0-5 2-5 6', flag: 'M6 21V4h12l-3 4 3 4H6', save: 'M12 3v12 M7 10l5 5 5-5 M5 21h14',
  open: 'M3 10l9-6 9 6v10H3z M3 10l9 6 9-6', edit: 'M4 20l4-1 11-11-3-3L5 16z', folder: 'M3 6h6l2 2h10v11H3z',
  settings: 'M4 7h10 M18 7h2 M16 5v4 M4 17h2 M10 17h10 M8 15v4', signOut: 'M10 4H5v16h5 M14 8l4 4-4 4 M9 12h9',
  sun: 'M12 16a4 4 0 1 0 0-8 4 4 0 0 0 0 8z M12 2v3 M12 19v3 M2 12h3 M19 12h3 M5 5l2 2 M17 17l2 2 M19 5l-2 2 M7 17l-2 2',
  moon: 'M20 15A8.5 8.5 0 0 1 9 4a8.5 8.5 0 1 0 11 11z', close: 'M6 6l12 12 M18 6L6 18',
  more: 'M5 11v2 M12 11v2 M19 11v2', home: 'M3 11l9-8 9 8 M5 10v10h14V10 M10 20v-6h4v6', server: 'M4 4h16v6H4z M4 14h16v6H4z M8 7h1 M8 17h1',
  back: 'M15 5l-7 7 7 7',
  user: 'M12 12a4 4 0 1 0 0-8 4 4 0 0 0 0 8z M4 21c0-4 3.6-6 8-6s8 2 8 6', lock: 'M5 11h14v10H5z M8 11V8a4 4 0 0 1 8 0v3 M12 15v2',
  group: 'M9 11a3.5 3.5 0 1 0 0-7 3.5 3.5 0 0 0 0 7z M2 20c0-3.5 3-5.5 7-5.5s7 2 7 5.5 M16 4.5a3.5 3.5 0 0 1 0 6.5 M18 14.8c2.4.8 4 2.6 4 5.2',
  import: 'M12 4v11 M7 10l5 5 5-5 M4 15v5h16v-5', shield: 'M12 3l8 3v6c0 5-3.5 8-8 9-4.500-1-8-4-8-9V6z M8.500 12l2.500 2.500 4.500-5',
  role: 'M3 5h18v14H3z M8.500 11a2 2 0 1 0 0-4 2 2 0 0 0 0 4z M5.500 16c0-2 1.400-3 3-3s3 1 3 3 M14 9h4 M14 13h4',
  code: 'M9 7l-5 5 5 5 M15 7l5 5-5 5', clock: 'M12 21a9 9 0 1 0 0-18 9 9 0 0 0 0 18z M12 7v5l4 2',
  search: 'M10 17a7 7 0 1 0 0-14 7 7 0 0 0 0 14z M15 15l6 6', block: 'M12 21a9 9 0 1 0 0-18 9 9 0 0 0 0 18z M6 6l12 12',
  globe: 'M12 21a9 9 0 1 0 0-18 9 9 0 0 0 0 18z M3 12h18 M12 3c-6 6-6 12 0 18 M12 3c6 6 6 12 0 18',
  chart: 'M4 4v16h16 M8 16v-5 M12 16V8 M16 16v-7', sliders: 'M4 7h10 M18 7h2 M16 5v4 M4 17h2 M10 17h10 M8 15v4',
  network: 'M9 3h6v5H9z M3 16h6v5H3z M15 16h6v5h-6z M12 8v4 M6 16v-4h12v4', send: 'M3 11l18-8-8 18-2-8z M11 13l10-10',
  puzzle: 'M4 8h5V6.500a2 2 0 1 1 4 0V8h5v5h-1.500a2 2 0 1 0 0 4H18v4H4z', certificate: 'M12 14a6 6 0 1 0 0-12 6 6 0 0 0 0 12z M8.500 13L7 22l5-3 5 3-1.500-9',
  palette: 'M12 3a9 9 0 1 0 0 18c1.500 0 2-1 2-2 0-1.500 1-2 2-2h2c2 0 3-1.500 3-4 0-5.500-4-10-9-10z M7.500 11v1 M11 7v1 M16 8v1',
  heart: 'M3 12h4l2-6 4 12 2-6h6', archive: 'M3 4h18v4H3z M5 8v12h14V8 M10 12h4',
  bell: 'M6 17V11a6 6 0 0 1 12 0v6l2 2H4z M10 21h4', log: 'M5 3h14v18H5z M8 8h8 M8 12h8 M8 16h5',
  update: 'M12 21a9 9 0 1 0 0-18 9 9 0 0 0 0 18z M12 17V8 M8 11.500L12 8l4 3.500', print: 'M7 9V3h10v6 M5 9h14v8h-3 M8 17H5 M8 14h8v7H8z', check: 'M5 12l5 5 9-11', key: 'M14 10a4 4 0 1 0-4 4l1 0 2 2h2v2h2v2h3v-3l-6-6z'
};

export function icon(name) {
  const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
  svg.setAttribute('viewBox', '0 0 24 24');
  svg.setAttribute('aria-hidden', 'true');
  const path = document.createElementNS('http://www.w3.org/2000/svg', 'path');
  path.setAttribute('d', shapes[name]);
  svg.append(path);
  return svg;
}

// A button with a drawing before its words.
export const tool = (name, label, work, cls) => {
  const node = button(label, work, cls);
  node.prepend(icon(name));
  node.dataset.icon = name; // the style sheet colours commands by their drawing
  return node;
};

// A coloured circle with initials; the same name always gets the same colour.
export function avatar(name) {
  const words = name.replace(/<.*>|["']/g, '').split(/[\s.@,]+/).filter(Boolean);
  const initials = (words.length > 1 ? words[0][0] + words[1][0] : (words[0] ?? '?').slice(0, 2)).toUpperCase();
  const colour = [...name].reduce((sum, c) => (sum + c.charCodeAt(0)) % 6, 0);
  return h('span', { class: `avatar av${colour}`, ariaHidden: 'true' }, initials);
}

// ---- right-click menus ----

export const closeMenu = () => document.querySelector('.menu')?.remove();

export function showMenu(x, y, entries) {
  closeMenu();
  const menu = h('div', { class: 'menu', role: 'menu' }, entries.map(([label, work]) =>
    h('button', { type: 'button', role: 'menuitem', onclick: () => { closeMenu(); work(); } }, label)));
  document.body.append(menu);
  menu.style.left = `${Math.max(4, Math.min(x, innerWidth - menu.offsetWidth - 4))}px`;
  menu.style.top = `${Math.max(4, Math.min(y, innerHeight - menu.offsetHeight - 4))}px`;
  menu.firstChild?.focus();
}

addEventListener('pointerdown', e => { if (!e.target.closest?.('.menu')) closeMenu(); });
addEventListener('keydown', e => { if (e.key === 'Escape') closeMenu(); });

// On every page: what was clicked first (an element's own "menu", or the buttons of a table row), then the
// page's commands. Text fields, links, pictures, selected text and Shift+right-click keep the browser's menu.
addEventListener('contextmenu', e => {
  const target = e.target;
  if (e.defaultPrevented || e.shiftKey || !target.closest?.('main, #ribbon') || String(getSelection())) return;
  if (target.closest('input, textarea, select, a[href], img, iframe, [contenteditable=true]')) return;
  const usable = node => !node.disabled && (node.offsetParent || node.classList.contains('overflowed')) && !node.classList.contains('more') &&
    node.textContent.trim();
  const press = node => [node.textContent.trim(), () => { say(''); node.click(); }];

  let own = [];
  for (let node = target; node && !own.length; node = node.parentElement) {
    if (node.menu) own = node.menu(e);
    else if (node.tagName === 'TR') own = [...node.querySelectorAll('button')].filter(usable).map(press);
    else if (node.matches('button.item, button.event')) own = [['Open', () => node.click()]];
    else if (node.matches('.folders button')) own = [['Open', () => node.click()]];
  }
  // The header's folder commands act on the folder in view, so they are not offered on a folder in the tree:
  // it brings its own.
  const onFolder = target.closest('.folders button');
  const page = [...document.querySelectorAll('#ribbon button')].filter(b => usable(b) && !(onFolder && b.dataset.folder)).map(press)
    .filter(([label]) => !own.some(([mine]) => mine.toLowerCase() === label.toLowerCase()));
  if (!own.length && !page.length) return;
  e.preventDefault();
  showMenu(e.clientX, e.clientY, [...own, ...page]);
});

// ---- the command bar keeps to one row: what does not fit goes under "More" ----

const bar = document.getElementById('ribbon');

// What a command that did not fit offers in the menu.
function offers(control) {
  if (control.matches('button')) {
    return control.disabled ? [] : [[`${control.ariaPressed === 'true' ? '✓ ' : ''}${control.textContent.trim()}`,
      () => { say(''); control.click(); }]];
  }
  if (control.matches('select')) {
    if (control.disabled) return [];
    const prefix = control.options[0]?.value === '' ? `${control.options[0].text.replace('…', '')} ` : '';
    return [...control.options].filter(o => o.value !== '' && !o.selected)
      .map(o => [prefix + o.text, () => { control.value = o.value; control.dispatchEvent(new Event('change')); }]);
  }
  return [...control.querySelectorAll('button, select')].flatMap(offers);
}

let width = 0;
const changes = new MutationObserver(() => fit());
function fit() {
  changes.disconnect();
  bar.querySelector(':scope > .more')?.remove();
  for (const node of bar.querySelectorAll('.overflowed')) node.classList.remove('overflowed');
  const over = () => bar.scrollWidth > bar.clientWidth + 1;
  if (over()) {
    const controls = [...bar.querySelectorAll(':scope > .group > *')];
    const more = tool('more', 'More', () => {
      const entries = controls.filter(c => c.classList.contains('overflowed')).flatMap(offers);
      const at = more.getBoundingClientRect();
      if (entries.length) showMenu(at.left, at.bottom + 2, entries);
    }, 'more');
    bar.append(more);
    // A box being typed in stays put.
    for (let i = controls.length - 1; i >= 0 && over(); i--) {
      if (controls[i].matches('input')) continue;
      controls[i].classList.add('overflowed');
      const group = controls[i].parentElement;
      if ([...group.children].every(c => c.classList.contains('overflowed'))) group.classList.add('overflowed');
    }
  }
  changes.observe(bar, { childList: true });
}
if (bar) {
  changes.observe(bar, { childList: true });
  new ResizeObserver(([entry]) => {
    if (Math.abs(entry.contentRect.width - width) < 1) return;
    width = entry.contentRect.width;
    fit();
  }).observe(bar);
}

export const nothing = (name, text) => h('div', { class: 'empty' }, icon(name), h('p', null, text));
