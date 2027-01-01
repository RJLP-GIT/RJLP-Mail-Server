// The pages of RJLP-Mail Emergency Recovery. All content is put in as text, never as markup.
const token = location.hash.slice(1) || sessionStorage.getItem('token') || '';
if (location.hash) { sessionStorage.setItem('token', token); history.replaceState(null, '', location.pathname); }

const main = document.getElementById('main');
const message = document.getElementById('message');

function el(tag, props = {}, ...children) {
  const node = document.createElement(tag);
  for (const [name, value] of Object.entries(props)) {
    if (value === undefined || value === null) continue;
    if (name.startsWith('on')) node.addEventListener(name.slice(2), value);
    else if (name in node) node[name] = value;
    else node.setAttribute(name, value);
  }
  node.append(...children.flat().filter(c => c !== null && c !== undefined && c !== false));
  return node;
}

function say(text) {
  message.textContent = text || '';
  message.hidden = !text;
  if (text) message.scrollIntoView({ block: 'nearest' });
}

async function api(path, body) {
  const response = await fetch('/api' + path, {
    method: body === undefined ? 'GET' : 'POST',
    headers: { 'X-Recovery-Token': token, ...(body === undefined ? {} : { 'Content-Type': 'application/json' }) },
    body: body === undefined ? undefined : JSON.stringify(body)
  });
  if (response.status === 401) throw new Error('This page is out of date. Use the address shown in the program\'s window.');
  const data = await response.json().catch(() => null);
  if (!response.ok) throw Object.assign(new Error(data?.error || `Request failed (${response.status}).`), { data });
  return data;
}

/** Runs an action with its button held down, showing what goes wrong. */
async function busy(button, work) {
  say('');
  const label = button?.textContent;
  if (button) { button.disabled = true; button.textContent = 'Working…'; }
  try { await work(); }
  catch (error) { say(error.message); }
  finally { if (button) { button.disabled = false; button.textContent = label; } }
}

const size = bytes => bytes >= 1 << 30 ? (bytes / (1 << 30)).toFixed(1) + ' GB'
  : bytes >= 1 << 20 ? (bytes / (1 << 20)).toFixed(1) + ' MB' : Math.ceil(bytes / 1024) + ' KB';
const when = value => value ? new Date(value).toLocaleString() : '';

function field(label, input, hint) {
  return el('label', {}, label, hint ? el('small', {}, hint) : null, input);
}

// ---- opening ----

/** A text box for a path, with a list of this computer's files to choose from. */
function pathBox(input) {
  const list = el('div', { className: 'files', hidden: true });
  const show = async folder => {
    const found = await api('/list?folder=' + encodeURIComponent(folder || ''));
    list.replaceChildren(
      el('div', { className: 'hint' }, found.folder || 'Drives'),
      found.parent ? el('div', {}, el('button', { className: 'link', type: 'button', onclick: () => busy(null, () => show(found.parent)) }, '⬆ Up')) : '',
      ...found.folders.map(path => el('div', {}, el('button', { className: 'link', type: 'button', onclick: () => busy(null, () => show(path)) },
        '📁 ' + (path.split(/[\\/]/).filter(Boolean).pop() || path)))),
      ...found.files.map(file => el('div', {}, el('button', {
        className: 'link', type: 'button', onclick: () => { input.value = file.path; list.hidden = true; input.dispatchEvent(new Event('change')); }
      }, `${file.path.split(/[\\/]/).pop()}  (${size(file.size)}, ${when(file.changed)})`))));
    list.hidden = false;
  };
  const browse = el('button', { type: 'button', onclick: () => list.hidden ? busy(browse, () => show('')) : (list.hidden = true) }, 'Browse…');
  return [el('div', { className: 'row' }, input, browse), list];
}

function openPage() {
  document.getElementById('another').hidden = true;
  document.getElementById('opened').textContent = '';
  const file = el('input', { type: 'text', spellcheck: false });
  const password = el('input', { type: 'password', autocomplete: 'off' });
  const key = el('input', { type: 'password', autocomplete: 'off', spellcheck: false });
  const keyFile = el('input', { type: 'text', spellcheck: false });
  const open = el('button', { className: 'primary', type: 'submit' }, 'Open');
  const unlock = el('div', { className: 'unlock' });

  // A key is given in one of two ways, and only the chosen one is shown and sent.
  let byFile = false;
  const typed = el('div', {}, field('Recovery key', key, '64 characters, 0-9 and A-F. The server shows it with: rjlp-mail-server sites keys'));
  const chosenFile = el('div', { hidden: true },
    el('label', {}, 'Key file', el('small', {}, 'keys\\main.key, or keys\\<site>.key, beside the server\'s settings. One made on Windows works only on that computer.')),
    pathBox(keyFile));
  const way = (label, isFile, checked) => el('label', { className: 'choice' },
    el('input', { type: 'radio', name: 'way', checked, onchange: () => { byFile = isFile; typed.hidden = isFile; chosenFile.hidden = !isFile; } }), ' ' + label);
  const keyPart = () => [way('I have the recovery key', false, !byFile), way('I have the key file', true, byFile), typed, chosenFile];

  // What the chosen file needs: 'password', 'key', 'nothing', or 'both' for an old backup that lacks its key.
  let needs = null, looked = null;
  function show(what) {
    needs = what;
    const title = text => el('h3', {}, text);
    unlock.replaceChildren(...(
      what === 'password' ? [title('Enter the backup password. Nothing else is needed.'), field('Backup password', password, 'The password set for backups, or given when this one was downloaded.')]
        : what === 'key' ? [title('This file is encrypted. You need ONE of these, not both.'), ...keyPart()]
          : what === 'nothing' ? [title('No password or key is needed. Press Open.')]
            : what === 'both' ? [title('This backup does not carry its key: it needs its password, and ONE of the two keys.'), field('Backup password', password), ...keyPart()]
              : [el('p', { className: 'hint' }, 'You never need all three. Choose the file, and you will be asked only for what it takes:'),
                el('ul', { className: 'hint' },
                  el('li', {}, 'A protected backup (.zip.enc): its backup password.'),
                  el('li', {}, 'A database (mail.db) or an unprotected backup (.zip): the recovery key or the key file.'))]
    ).flat());
    open.disabled = what === null;
  }

  async function look() {
    const name = file.value.trim();
    if (name === looked) return;
    looked = name;
    say('');
    if (!name) return show(null);
    try { show((await api('/inspect', { file: name })).needs); }
    catch (error) { looked = null; show(null); say(error.message); }
  }
  file.addEventListener('change', look);
  file.addEventListener('input', () => { if (file.value.trim() !== looked) { looked = null; show(null); open.disabled = false; } });

  const form = el('form', { className: 'card' },
    el('h2', {}, 'Open a database or a backup'),
    el('p', { className: 'hint' }, 'A private copy is read. The file you choose is not changed.'),
    el('label', {}, 'Database or backup', el('small', {}, 'mail.db, or a backup file (.zip or .zip.enc). A differential backup needs its full backup in the same folder.')),
    pathBox(file),
    unlock,
    el('p', {}, open));
  form.addEventListener('submit', event => {
    event.preventDefault();
    busy(open, async () => {
      // A path typed in and sent straight off has not been looked at yet: ask for what it needs first.
      if (looked !== file.value.trim()) {
        await look();
        if (needs !== 'nothing') return;
      }
      const usesPassword = needs === 'password' || needs === 'both', usesKey = needs === 'key' || needs === 'both';
      try {
        const result = await api('/open', {
          file: file.value, password: usesPassword ? password.value : '',
          key: usesKey && !byFile ? key.value : '', keyFile: usesKey && byFile ? keyFile.value : ''
        });
        await browsePage(result.open);
      } catch (error) {
        if (needs === 'password' && error.message.startsWith('This database is encrypted')) show('both');
        throw error;
      }
    });
  });
  show(null);
  main.replaceChildren(form);
}

// ---- browsing ----

// What has been chosen: whole mailboxes, whole folders, and single entries, per mailbox.
let chosen = new Map();
const choice = user => {
  if (!chosen.has(user)) chosen.set(user, { all: false, folders: new Set(), items: new Map() });
  return chosen.get(user);
};
const picks = () => [...chosen].map(([user, c]) => ({
  user, all: c.all, folders: [...c.folders],
  items: [...c.items].filter(([, ids]) => ids.size).map(([folder, ids]) => ({ folder, ids: [...ids] }))
})).filter(p => p.all || p.folders.length || p.items.length);

async function browsePage(summary) {
  chosen = new Map();
  document.getElementById('another').hidden = false;
  document.getElementById('opened').textContent = `${summary.kind}: ${summary.file}` + (summary.created ? ` (made ${when(summary.created)})` : '');
  const mailboxes = await api('/mailboxes');
  const userPane = el('div', { className: 'pane' });
  const folderPane = el('div', { className: 'pane' });
  const entryPane = el('div', { className: 'pane' });
  const count = el('span', {});
  const download = el('button', { className: 'primary' }, 'Download as zip (not encrypted)');
  const recover = el('button', { className: 'primary' }, 'Recover to a server…');
  const check = el('button', {}, 'Check the database');

  const counted = () => {
    const list = picks();
    const parts = [
      [list.filter(p => p.all).length, 'mailbox(es)'],
      [list.reduce((n, p) => n + (p.all ? 0 : p.folders.length), 0), 'folder(s)'],
      [list.reduce((n, p) => n + (p.all ? 0 : p.items.reduce((m, i) => m + i.ids.length, 0)), 0), 'single item(s)']
    ].filter(([n]) => n).map(([n, what]) => `${n} ${what}`);
    count.textContent = parts.length ? 'Chosen: ' + parts.join(', ') : 'Tick what you want to recover.';
    download.disabled = recover.disabled = !list.length;
  };

  const box = (checked, disabled, change) => el('input', {
    type: 'checkbox', checked, disabled, onchange: event => { change(event.target.checked); counted(); }
  });
  const select = row => {
    for (const other of row.parentElement.children) other.classList.remove('current');
    row.classList.add('current');
  };

  const showMailbox = async user => {
    const folders = await api(`/mailboxes/${user.id}/folders`);
    const mine = choice(user.id);
    const path = folder => {
      const parent = folders.find(f => f.id === folder.parentId);
      return (parent ? path(parent) + ' / ' : '') + folder.name;
    };
    folderPane.replaceChildren(...folders.sort((a, b) => path(a).localeCompare(path(b))).map(folder => {
      const row = el('div', { className: 'pick' },
        box(mine.all || mine.folders.has(folder.id), mine.all, on => {
          on ? mine.folders.add(folder.id) : mine.folders.delete(folder.id);
          mine.items.delete(folder.id);
          if (row.classList.contains('current')) busy(null, () => showFolder(user, folder));
        }),
        el('button', { className: 'link', onclick: () => { select(row); busy(null, () => showFolder(user, folder)); } }, path(folder)),
        el('small', {}, folder.count === null ? 'damaged' : folder.count));
      return row;
    }));
    entryPane.replaceChildren(el('p', { className: 'hint' }, 'Choose a folder.'));
  };

  const showFolder = async (user, folder, search = '', skip = 0) => {
    const page = await api(`/mailboxes/${user.id}/folders/${folder.id}?skip=${skip}&q=${encodeURIComponent(search)}`);
    const mine = choice(user.id);
    const whole = mine.all || mine.folders.has(folder.id);
    const find = el('input', { type: 'text', value: search, placeholder: `Search ${folder.name}`, onkeydown: event => {
      if (event.key === 'Enter') busy(null, () => showFolder(user, folder, event.target.value));
    } });
    entryPane.replaceChildren(find, ...page.entries.map(entry => {
      const row = el('div', { className: 'pick' },
        box(whole || mine.items.get(folder.id)?.has(entry.id) === true, whole, on => {
          if (!mine.items.has(folder.id)) mine.items.set(folder.id, new Set());
          on ? mine.items.get(folder.id).add(entry.id) : mine.items.get(folder.id).delete(entry.id);
        }),
        el('button', { className: 'link', onclick: () => folder.kind === 'mail' && busy(null, () => showMessage(user, folder, entry, search, skip)) },
          el('strong', {}, entry.title || '(no subject)'), el('br'), entry.detail),
        el('small', {}, entry.when ? when(entry.when) : ''));
      return row;
    }), el('p', { className: 'bar' },
      el('span', {}, page.total ? `${skip + 1}–${skip + page.entries.length} of ${page.total}` : 'Nothing here.'),
      skip > 0 ? el('button', { onclick: () => busy(null, () => showFolder(user, folder, search, skip - 200)) }, 'Previous') : null,
      skip + page.entries.length < page.total ? el('button', { onclick: () => busy(null, () => showFolder(user, folder, search, skip + 200)) }, 'Next') : null));
  };

  const showMessage = async (user, folder, entry, search, skip) => {
    const mail = await api(`/mailboxes/${user.id}/messages/${entry.id}`);
    entryPane.replaceChildren(
      el('button', { onclick: () => busy(null, () => showFolder(user, folder, search, skip)) }, '← Back to ' + folder.name),
      el('h2', {}, mail.subject || '(no subject)'),
      el('div', {}, 'From: ' + mail.from), el('div', {}, 'To: ' + mail.to), mail.cc ? el('div', {}, 'Cc: ' + mail.cc) : '',
      el('div', {}, when(mail.date)),
      mail.attachments.length ? el('div', { className: 'hint' }, 'Attached: ' + mail.attachments.join(', ')) : '',
      el('pre', {}, mail.text));
    entryPane.scrollTop = 0;
  };

  const userRows = () => userPane.replaceChildren(...(mailboxes.length ? mailboxes.map(user => {
    const row = el('div', { className: 'pick' },
      box(choice(user.id).all, false, on => {
        choice(user.id).all = on;
        if (row.classList.contains('current')) busy(null, () => showMailbox(user));
      }),
      el('button', { className: 'link', onclick: () => { select(row); busy(null, () => showMailbox(user)); } },
        el('strong', {}, user.displayName), el('br'), user.email),
      el('small', {}, size(user.bytes)));
    return row;
  }) : [el('p', {}, 'There are no mailboxes in this database.')]));

  download.onclick = () => busy(null, async () => {
    const { ticket } = await api('/export', picks());
    location.href = '/download/' + ticket;
  });
  recover.onclick = () => { say(''); recoverPage(mailboxes, picks(), () => main.replaceChildren(...view)); };
  check.onclick = () => busy(check, async () => {
    const { result } = await api('/check', {});
    say(result.length === 1 && result[0] === 'ok' ? 'The database passed its check.'
      : 'The database is damaged:\n' + result.join('\n') + '\n\nRecover what can be read; the zip lists what could not be.');
  });
  const all = el('button', { onclick: () => { mailboxes.forEach(u => choice(u.id).all = true); userRows(); counted(); folderPane.replaceChildren(); entryPane.replaceChildren(); } }, 'Choose every mailbox');

  const view = [
    summary.keepsMailPrivate ? el('p', { className: 'hint' },
      'This site was set to keep its mail private from the administrator of the whole server. Open its mail only with the agreement of its owner.') : '',
    el('div', { className: 'bar' }, count, all, check, download, recover),
    el('div', { className: 'panes' }, userPane, folderPane, entryPane)];
  main.replaceChildren(...view);
  userRows();
  counted();
}

// ---- recovering to a server ----

function recoverPage(mailboxes, list, back) {
  const server = el('input', { type: 'text', placeholder: 'https://mail.example.com:8443', spellcheck: false });
  const name = el('input', { type: 'text', autocomplete: 'off' });
  const password = el('input', { type: 'password', autocomplete: 'off' });
  const code = el('input', { type: 'text', autocomplete: 'off', inputMode: 'numeric' });
  const newPassword = el('input', { type: 'password', autocomplete: 'new-password' });
  const under = el('input', { type: 'text', placeholder: 'leave empty to use the original folders' });
  const targets = list.map(pick => {
    const user = mailboxes.find(u => u.id === pick.user);
    return { user: pick.user, source: user.email, input: el('input', { type: 'text', value: user.email, spellcheck: false }) };
  });
  const start = el('button', { className: 'primary', type: 'submit' }, 'Start recovery');
  const trustBox = el('div', {});
  let trust = null;
  const form = el('form', { className: 'card' },
    el('h2', {}, 'Recover to a server'),
    el('p', { className: 'hint' }, 'The server must be running RJLP-Mail Server. Sign in as its administrator. What is already there is skipped. Recovered mail is marked as read.'),
    field('Address of its administration page', server, 'By default this page only answers on the server itself.'),
    field('Administrator name', name), field('Password', password),
    field('Authenticator code', code, 'Only if the account uses two-step sign-in.'),
    el('h2', {}, 'Into which mailbox'),
    targets.map(t => field(t.source, t.input)),
    field('Password for mailboxes that have to be made', newPassword, 'Leave empty to make none.'),
    field('Put mail under a folder named', under, 'Contacts, calendars, tasks and notes always join the folder of the same name.'),
    trustBox,
    el('p', { className: 'bar' }, start, el('button', { type: 'button', onclick: () => { say(''); back(); } }, 'Back')));
  form.addEventListener('submit', event => {
    event.preventDefault();
    busy(start, async () => {
      try {
        await api('/recover', {
          server: server.value, name: name.value, password: password.value, code: code.value, trust,
          newPassword: newPassword.value, under: under.value, picks: list,
          targets: targets.map(t => ({ user: t.user, address: t.input.value }))
        });
      } catch (error) {
        const fingerprint = error.data?.fingerprint;
        if (fingerprint) {
          const accept = el('input', { type: 'checkbox', onchange: event => trust = event.target.checked ? fingerprint : null });
          trustBox.replaceChildren(el('label', {}, accept, ' Trust the certificate with this fingerprint (compare it with the server\'s first)',
            el('small', {}, 'SHA-256 ' + fingerprint.match(/.{4}/g).join(' '))));
        }
        throw error;
      }
      progressPage(back);
    });
  });
  server.addEventListener('input', () => { trust = null; trustBox.replaceChildren(); });
  main.replaceChildren(form);
}

function progressPage(back) {
  const step = el('h2', {}, 'Starting');
  const bar = el('progress', { max: 1, value: 0 });
  const figure = el('p', {});
  const log = el('div', { className: 'log' });
  const stop = el('button', { onclick: () => busy(null, () => api('/recover/stop', {})) }, 'Stop');
  const done = el('button', { className: 'primary', hidden: true, onclick: back }, 'Back to browsing');
  main.replaceChildren(el('div', { className: 'card' }, step, bar, figure, log, el('p', { className: 'bar' }, stop, done)));
  const poll = async () => {
    if (!log.isConnected) return;
    try {
      const status = await api('/recover');
      step.textContent = status.step;
      bar.max = status.total || 1;
      bar.value = status.finished && !status.failed ? bar.max : status.done;
      figure.textContent = `${status.done} of ${status.total}`;
      log.textContent = status.log.join('\n');
      if (status.finished) { stop.hidden = true; done.hidden = false; return; }
    } catch (error) { say(error.message); }
    setTimeout(poll, 500);
  };
  poll();
}

// ---- start ----

document.getElementById('another').onclick = () => { say(''); openPage(); };
document.getElementById('quit').onclick = () => busy(null, async () => {
  await api('/quit', {});
  sessionStorage.clear();
  main.replaceChildren(el('div', { className: 'card' }, 'The program has closed. You can close this tab.'));
});

busy(null, async () => {
  const state = await api('/state');
  if (state.open) await browsePage(state.open);
  else openPage();
});
