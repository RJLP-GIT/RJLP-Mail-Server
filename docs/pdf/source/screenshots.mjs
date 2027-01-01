// Takes the pictures used in the guides, from a demonstration server filled with invented people and mail.
//   node screenshots.mjs <rjlp-mail-server executable> <empty working folder> admin|web|standby
// The three parts use separate ports and folders, so they can run at the same time.
// Windows with Microsoft Edge. Ports 18101-18705, 8460 and 19333-19335 must be free.
import { spawn, spawnSync } from 'node:child_process';
import { mkdirSync, writeFileSync, rmSync } from 'node:fs';
import { createHmac } from 'node:crypto';
import { hostname, userInfo } from 'node:os';
import { fileURLToPath } from 'node:url';
import net from 'node:net';

const [exe, work, part] = process.argv.slice(2);
const at = ['admin', 'web', 'standby'].indexOf(part);
if (at < 0) throw new Error('Say admin, web or standby.');
const base = 18100 + at * 200, debug = 19333 + at;
const images = fileURLToPath(new URL('images/', import.meta.url));
const sleep = ms => new Promise(r => setTimeout(r, ms));
const password = 'correct horse battery staple';

function make(name, base) {
  const dir = `${work}/${name}`;
  rmSync(dir, { recursive: true, force: true }); mkdirSync(`${dir}/data`, { recursive: true });
  const config = `${dir}/rjlp-mail-server.json`, on = '127.0.0.1';
  writeFileSync(config, JSON.stringify({
    hostname: 'mail.example.com', domains: ['example.com'], dataDirectory: 'data',
    http: { address: on, httpsPort: base + 1, httpPort: 0 }, smtp: { address: on, port: base + 2, submissionPort: base + 3 },
    imap: { address: on, port: 0, tlsPort: base + 4 }, sieve: { port: 0 }, admin: { address: on, port: base + 5 },
    updates: { check: false }, filtering: { senderChecks: 'Off' }, monitoring: { publicAddressUrl: '' }
  }, null, 2));
  return { config, https: base + 1, smtp: base + 2, admin: base + 5 };
}
const cli = (s, args, input) => spawnSync(exe, ['--config', s.config, ...args, '--password-stdin'], { input: input + '\n', encoding: 'utf8' });
const serve = s => spawn(exe, ['--config', s.config, 'serve'], { stdio: 'ignore' });
async function up(port) {
  for (let i = 0; i < 150; i++) {
    if (await new Promise(r => { const c = net.connect(port, '127.0.0.1', () => { c.end(); r(true); }); c.on('error', () => r(false)); })) return;
    await sleep(200);
  }
  throw new Error('nothing on port ' + port);
}

function mail(port, { from, name, to = 'alex@example.com', subject, text, file }) {
  const head = `From: ${name} <${from}>\r\nTo: ${to}\r\nSubject: ${subject}\r\nDate: ${new Date().toUTCString()}\r\nMessage-ID: <${Math.random().toString(36).slice(2)}@${from.split('@')[1]}>\r\nMIME-Version: 1.0\r\n`;
  const plain = `Content-Type: text/plain; charset=utf-8\r\n\r\n${text.replace(/\n/g, '\r\n')}`;
  const body = file
    ? `Content-Type: multipart/mixed; boundary=b1\r\n\r\n--b1\r\n${plain}\r\n--b1\r\nContent-Type: application/pdf\r\nContent-Disposition: attachment; filename="${file}"\r\nContent-Transfer-Encoding: base64\r\n\r\n${Buffer.from('%PDF-1.4 demonstration '.repeat(900)).toString('base64').match(/.{1,76}/g).join('\r\n')}\r\n--b1--`
    : plain;
  const steps = ['EHLO demo', `MAIL FROM:<${from}>`, `RCPT TO:<${to}>`, 'DATA', `${head}${body}\r\n.`, 'QUIT'];
  return new Promise((resolve, reject) => {
    const c = net.connect(port, '127.0.0.1'); let buffer = '', i = 0;
    c.on('data', d => {
      buffer += d;
      const m = buffer.match(/(^|\n)(\d{3}) [^\n]*\r\n$/); if (!m) return;
      buffer = '';
      if (Number(m[2]) >= 400) { c.end(); return reject(new Error(`mail refused: ${m[0].trim()}`)); }
      if (i === steps.length) { c.end(); return resolve(); }
      c.write(steps[i++] + '\r\n');
    });
    c.on('error', reject);
  });
}

// ---- the browser ----
let socket, next = 1; const waiting = new Map();
const cdp = (method, params = {}) => new Promise(r => { const id = next++; waiting.set(id, r); socket.send(JSON.stringify({ id, method, params })); });
async function browser() {
  const edge = spawn('C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe', ['--headless=new', `--remote-debugging-port=${debug}`,
    '--ignore-certificate-errors', `--user-data-dir=${work}/edge-${part}`, '--no-first-run', 'about:blank'], { stdio: 'ignore' });
  let page;
  for (let i = 0; i < 60 && !page; i++) { await sleep(200); page = (await fetch(`http://127.0.0.1:${debug}/json`).then(r => r.json()).catch(() => [])).find(t => t.type === 'page'); }
  socket = new WebSocket(page.webSocketDebuggerUrl);
  await new Promise(r => socket.onopen = r);
  socket.onmessage = e => {
    const m = JSON.parse(e.data);
    if (m.id) { waiting.get(m.id)?.(m.result); waiting.delete(m.id); }
    else if (m.method === 'Page.javascriptDialogOpening') cdp('Page.handleJavaScriptDialog', { accept: true });
  };
  await cdp('Page.enable'); await cdp('Runtime.enable');
  await cdp('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: 'light' }] });
  await size(1280, 860);
  return edge;
}
const size = (width, height) => cdp('Emulation.setDeviceMetricsOverride', { width, height, deviceScaleFactor: 1.5, mobile: false });
async function js(expression) {
  const r = await cdp('Runtime.evaluate', { expression, returnByValue: true, awaitPromise: true });
  if (r.exceptionDetails) throw new Error(r.exceptionDetails.exception?.description ?? r.exceptionDetails.text);
  return r.result.value;
}
const go = async url => { await cdp('Page.navigate', { url }); await sleep(900); await cdp('Page.reload'); await sleep(1600); };
const press = async (label, wait = 900) => {
  const found = await js(`(() => { const t = ${JSON.stringify(label)}; const all = [...document.querySelectorAll('button,a,summary,[role=button],[role=tab],[role=option],li,tr,td,span')];
    const e = all.find(b => b.textContent.trim() === t && b.offsetParent) ?? all.find(b => b.textContent.trim().startsWith(t) && b.offsetParent);
    e?.click(); return !!e; })()`);
  if (!found) console.log('  (no control "' + label + '")');
  await sleep(wait);
  return found;
};

// Nothing about the computer the pictures were made on may appear in them, and demonstration ports are shown as the usual ones.
const ports = Object.fromEntries(['443', '25', '587', '993', '8443'].map((usual, i) => [base + 1 + i, usual]));
async function shot(name) {
  await js(`(() => {
    const ports = ${JSON.stringify(ports)}, secrets = ${JSON.stringify([hostname(), userInfo().username])};
    const here = /[A-Za-z]:[\\\\/][^\\n"<>|]*?rjlp-demo[\\\\/]work[\\\\/](?:main|spare)-\\w+/gi;
    const clean = v => { v = v.replace(here, 'C:\\\\ProgramData\\\\RJLP-Mail-Server'); for (const s of secrets) v = v.replace(new RegExp(s, 'gi'), 'demo');
      return v.replace(/\\b(?!192\\.0\\.2\\.)(?:10|172|192|169)\\.\\d+\\.\\d+\\.\\d+\\b/g, '192.0.2.10').replace(/\\b1[89]\\d{3}\\b/g, p => ports[p] ?? p); };
    const walk = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
    for (let n; (n = walk.nextNode());) { const v = clean(n.data); if (v !== n.data) n.data = v; }
    for (const i of document.querySelectorAll('input,textarea')) if (i.type !== 'password' && i.type !== 'file') { const v = clean(i.value === '127.0.0.1' && location.hash === '#network' ? '0.0.0.0' : i.value); if (v !== i.value) i.value = v; }
    document.activeElement?.blur?.();
  })()`);
  await sleep(150);
  writeFileSync(`${images}${name}.png`, Buffer.from((await cdp('Page.captureScreenshot', { format: 'png' })).data, 'base64'));
  console.log(name);
}

const call = (method, path, body, base = '/api') => js(`fetch(${JSON.stringify(base + path)}, { method: ${JSON.stringify(method)}, headers: { 'X-Admin-Request': '1', 'Content-Type': 'application/json' },
  body: ${body === undefined ? 'undefined' : JSON.stringify(JSON.stringify(body))} }).then(async r => { const t = await r.text(); if (!r.ok) return { failed: r.status + ' ' + t }; try { return JSON.parse(t); } catch { return t; } })`)
  .then(v => { if (v?.failed) console.log('  ' + method + ' ' + path + ' -> ' + v.failed); return v; });

const signInForm = (name, secret) => js(`(() => { const i = [...document.querySelectorAll('input')]; i[0].value = ${JSON.stringify(name)}; document.querySelector('input[type=password]').value = ${JSON.stringify(secret)}; document.querySelector('form button').click(); })()`);

function totp(key) {
  const bits = [...key].map(c => 'ABCDEFGHIJKLMNOPQRSTUVWXYZ234567'.indexOf(c).toString(2).padStart(5, '0')).join('');
  const counter = Buffer.alloc(8); counter.writeBigUInt64BE(BigInt(Math.floor(Date.now() / 30000)));
  const mac = createHmac('sha1', Buffer.from(bits.match(/.{8}/g).map(b => parseInt(b, 2)))).update(counter).digest();
  const at = mac[19] & 15;
  return String((mac.readUInt32BE(at) & 0x7fffffff) % 1000000).padStart(6, '0');
}

// ---- the demonstration ----
const main = make(`main-${part}`, base), spare = make(`spare-${part}`, base + 100);
let server, standby, edge;
try {
  cli(main, ['admin', 'password', 'admin'], password);
  server = serve(main); await up(main.admin);
  edge = await browser();
  const admin = `https://127.0.0.1:${main.admin}/`;
  await go(admin);
  await shot('admin-login');
  await signInForm('admin', password); await sleep(2000);

  // People
  const ids = {};
  for (const [email, displayName, quotaMb] of [['alex@example.com', 'Alex Morgan', 5120], ['priya@example.com', 'Priya Shah', 5120], ['sam@example.com', 'Sam Okafor', 2048], ['lee@example.com', 'Lee Fontaine', 2048]])
    ids[email.split('@')[0]] = (await call('POST', '/users', { email, displayName, password, quotaMb })).id;
  await call('POST', '/shared-mailboxes', { email: 'support@example.com', displayName: 'Customer Support', members: [ids.alex, ids.priya], level: 2, sendAs: true });
  await call('POST', `/users/${ids.alex}/aliases`, { alias: 'a.morgan@example.com' });
  await call('POST', '/groups', { name: 'Sales team', address: 'sales@example.com', policy: 0, members: ['alex@example.com', 'sam@example.com'] });
  await call('POST', '/groups', { name: 'Everyone', address: 'everyone@example.com', policy: 1, members: ['alex@example.com', 'priya@example.com', 'sam@example.com', 'lee@example.com'] });
  await call('PUT', `/users/${ids.alex}/profile`, { firstName: 'Alex', lastName: 'Morgan', jobTitle: 'Operations Manager', department: 'Operations', phone: '+1 555 0100', mobile: '+1 555 0142', office: 'Room 4', city: 'Springfield', country: 'United States' });

  // Mail
  const m = (from, name, subject, text, extra) => mail(main.smtp, { from, name, subject, text, ...extra });
  await m('billing@northfield.example', 'Northfield Billing', 'Invoice 2047 for December', 'Hello Alex,\n\nThe invoice for December is attached. Payment is due within 30 days.\n\nKind regards,\nNorthfield Billing', { file: 'invoice-2047.pdf' });
  await m('jo@riverside.example', 'Jo Bennett', 'Site visit on Thursday', 'Hi Alex,\n\nDoes 10:00 on Thursday still suit you for the site visit? I can bring the revised drawings.\n\nJo');
  await m('news@tradeweekly.example', 'Trade Weekly', 'Your weekly round-up', 'The five stories our readers opened most this week.');
  await m('orders@brightpaper.example', 'Bright Paper Co.', 'Order shipped: office supplies', 'Your order left our warehouse today and should arrive in two working days.');
  await m('dana@partner.example', 'Dana Whitfield', 'Draft agenda for the quarterly review', 'Alex,\n\nHere is a first pass at the agenda:\n\n1. Results for the quarter\n2. Staffing\n3. Plans for spring\n\nWhat would you add?\n\nDana', { file: 'agenda.pdf' });
  await m('jo@riverside.example', 'Jo Bennett', 'Photos from the opening', 'Thank you for coming. I have put the photos together for you.');
  await m('customer@mail.example', 'Chris Park', 'Question about my order', 'Hello, could you tell me when my order will arrive?', { to: 'support@example.com' });
  await m('it@northfield.example', 'Northfield IT', 'Maintenance window this weekend', 'Our portal will be unavailable on Saturday from 22:00 to 23:00.');

  // Calendar, contacts, tasks and notes
  const folders = await call('GET', `/users/${ids.alex}/folders`);
  const list = Array.isArray(folders) ? folders : folders.folders;
  const folder = kind => list.find(f => new RegExp(kind, 'i').test(f.kind ?? f.name)).id;
  const day = (offset, hour, minutes = 60) => { const d = new Date(); d.setDate(d.getDate() + offset); d.setHours(hour, 0, 0, 0); return { start: d.toISOString(), end: new Date(+d + minutes * 60000).toISOString() }; };
  const calendar = folder('calendar');
  for (const [subject, location, offset, hour, minutes] of [['Team meeting', 'Room 4', -21, 9, 60], ['Site visit', 'Riverside', -14, 10, 120], ['Lunch with Dana', 'Corner Cafe', -9, 12, 60], ['Budget review', 'Room 2', -7, 14, 90], ['Team meeting', 'Room 4', -3, 9, 60], ['Supplier call', '', -2, 11, 30], ['Dentist', '', -1, 16, 45], ['Year-end wrap up', 'Room 4', 0, 15, 60]])
    await call('POST', `/folders/${calendar}/items`, { subject, location, ...day(offset, hour, minutes), allDay: false, reminderMinutes: 15, notes: '' });
  for (const [firstName, lastName, company, jobTitle, email, mobile] of [['Jo', 'Bennett', 'Riverside Studio', 'Architect', 'jo@riverside.example', '+1 555 0111'], ['Dana', 'Whitfield', 'Partner & Co', 'Director', 'dana@partner.example', '+1 555 0122'], ['Chris', 'Park', '', '', 'customer@mail.example', '+1 555 0133'], ['Morgan', 'Reyes', 'Bright Paper Co.', 'Account manager', 'morgan@brightpaper.example', '+1 555 0144']])
    await call('POST', `/folders/${folder('contact')}/items`, { firstName, lastName, company, jobTitle, email, mobile });
  for (const [subject, days, importance, complete] of [['Send the quarterly agenda', 3, 2, false], ['Renew the domain', 12, 1, false], ['Book the meeting room', 1, 1, false], ['File November expenses', -5, 1, true]])
    await call('POST', `/folders/${folder('task')}/items`, { subject, dueDate: new Date(Date.now() + days * 864e5).toISOString().slice(0, 10), importance, complete, notes: '' });
  for (const [subject, text] of [['Wi-Fi for visitors', 'Network: Guest. Ask at reception for the password.'], ['Ideas for spring', 'Open day, new brochure, refresh the website photos.']])
    await call('POST', `/folders/${folder('note')}/items`, { subject, text });

  await call('POST', '/security/blocks', { kind: 'sender', value: '@unwanted.example', allow: false, note: 'Repeated advertising' });
  await call('POST', '/dkim');
  if (part === 'admin') await call('POST', '/backups', { full: true });
  await sleep(2500);

  const view = async (hash, name = hash, wait = 400) => { await go(`${admin}#${hash}`); await sleep(wait); await shot('admin-' + name); };
  if (part === 'admin') {
  // Administration pages
  // Set PAGES=last to take only the pictures after this block again.
  if (process.env.PAGES !== 'last') {
  await view('dashboard', 'home', 1500);
  await view('users');
  await press('Alex Morgan', 1500); await shot('admin-mailbox');
  console.log('  tabs: ' + await js(`[...document.querySelectorAll('[role=tab], .tabs button, nav.tabs button')].map(b => b.textContent.trim()).join(' | ')`));
  for (const [tab, name] of [['Sign-in', 'mailbox-signin'], ['Devices', 'mailbox-devices'], ['Sharing', 'mailbox-sharing']])
    if (await press(tab, 1200)) await shot('admin-' + name);
  for (const page of ['groups', 'migrate', 'sites', 'admins', 'roles', 'tokens', 'account', 'queue', 'blocked', 'reports', 'settings', 'network', 'delivery', 'security', 'geo', 'signin', 'modules', 'certificate', 'customization', 'clock', 'backups', 'alerts', 'logs', 'updates', 'ha'])
    await view(page);
  await call('POST', '/vulnerabilities/check');
  // The first check reads the CVE list in the background; wait for it so the page shows the result.
  for (let i = 0; i < 120 && (await call('GET', '/vulnerabilities'))?.cve?.busy; i++) await sleep(5000);
  await view('cve', 'cve', 1500);
  // Again with the first component and its first severity open, to show the tree.
  await js(`for (const d of [document.querySelector('.tree details'), document.querySelector('.tree details details')]) if (d) d.open = true;
    document.querySelector('.tree')?.closest('section')?.scrollIntoView()`);
  await sleep(500); await shot('admin-cve');
  await view('dns', 'dns', 5000);
  }
  await view('connection', 'health', 8000);
  await go(`${admin}#trace`);
  await js(`(() => { const label = [...document.querySelectorAll('label')].find(l => l.textContent.startsWith('To')); const i = label?.querySelector('input'); if (i) i.value = '*@example.com'; })()`);
  await press('Search', 500);
  await js(`document.querySelector('main form button[type=submit], main form button.primary')?.click()`); await sleep(1500);
  await shot('admin-trace');

  }
  if (part === 'web') {
  // Webmail, as Alex
  const webmail = `https://127.0.0.1:${main.https}/mail/`;
  await go(webmail); await js(`localStorage.setItem('webmail-prefs', JSON.stringify({ asked: true }))`); await go(webmail); await shot('web-signin');
  await signInForm('alex@example.com', password); await sleep(2500);
  await shot('web-twofactor');
  const key = (await js('document.body.innerText')).match(/by hand:\s*([A-Z2-7\s]{20,})/)[1].replace(/\s/g, '');
  await js(`(() => { document.querySelector('input').value = '${totp(key)}'; [...document.querySelectorAll('button')].find(b => b.textContent.trim() === 'Turn on').click(); })()`);
  await sleep(2000);
  await shot('web-recovery');
  await js(`[...document.querySelectorAll('button')].find(b => /continue|done|saved|open/i.test(b.textContent))?.click()`); await sleep(2500);
  await shot('web-inbox');
  await press('Dana Whitfield', 1500); await shot('web-message');
  if (await press('New', 1800)) await shot('web-compose');
  await go(webmail); await sleep(1000);
  for (const [label, name] of [['Calendar', 'calendar'], ['People', 'people'], ['Tasks', 'tasks'], ['Notes', 'notes'], ['Settings', 'settings']])
    if (await press(label, 1800)) await shot('web-' + name);
  for (const [label, name] of [['Mail', 'settings-mail'], ['Sign-in and devices', 'settings-signin'], ['Files and import', 'settings-files']])
    if (label !== 'Mail' ? await press(label, 1400) : await js(`(() => { const t = [...document.querySelectorAll('[role=tab], .tabs button')].find(b => b.textContent.trim() === 'Mail'); t?.click(); return !!t; })()`)) { await sleep(900); await shot('web-' + name); }

  }
  if (part === 'standby') {
  // The standby server
  const made = cli(spare, ['ha', 'standby', '8460'], 'takeover password 1');
  const code = made.stdout.trim().split('\n').pop().trim();
  standby = serve(spare); await up(spare.admin);
  await go(admin);
  if (await js(`!!document.querySelector('input[type=password]') && !location.hash.includes('ha')`)) { await signInForm('admin', password); await sleep(2000); }
  await call('POST', '/ha/connect', { address: '127.0.0.1', code });
  await sleep(4000);
  await view('ha', 'ha-insync', 800);
  await size(1000, 720);
  await go(`https://127.0.0.1:${spare.admin}/`); await shot('standby-page');
  await size(1280, 860);
  }
} catch (e) {
  console.log('ERROR ' + e.stack);
  process.exitCode = 1;
} finally {
  server?.kill(); standby?.kill(); edge?.kill();
  setTimeout(() => process.exit(), 500);
}
