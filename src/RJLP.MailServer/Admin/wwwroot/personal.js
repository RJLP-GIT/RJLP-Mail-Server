// A mailbox's own options: automatic replies, rules, app passwords, certificate and recovery of deleted items.
// Used by webmail for the owner and by the administration pages for any mailbox.

import { richEditor } from './compose.js';

export async function personalView(ui, user) {
  const { h, api, act, button, field, check, input, box, select, panel, table, form, when, size, readFile } = ui;
  const base = `/users/${user.id}`;
  const [writing, oof, { certificate }, apps, rules, deleted, folders] = await Promise.all([
    api('GET', base + '/snippets'),
    api('GET', base + '/oof'), api('GET', base + '/certificate'), api('GET', base + '/apppasswords'),
    api('GET', base + '/rules'), api('GET', base + '/deleted'), api('GET', base + '/mail/folders')]);

  // ---- signatures and templates ----
  // One list with an editor below it, for either kind.
  const library = (kind, heading, help, extra) => {
    const of = writing.items.filter(s => s.kind === kind);
    const editing = h('div');
    const edit = entry => {
      const name = input(entry.name ?? '', { required: true, maxLength: 100 });
      const subject = input(entry.subject ?? '', { maxLength: 500 });
      const editor = richEditor(ui, { html: entry.html || null, rows: 6 });
      editing.replaceChildren(field('Name', name), ...(kind === 'template' ? [field('Subject', subject)] : []), editor.node,
        h('div', { class: 'actions' }, button(`Save ${kind}`, () => act(() => api('POST', base + '/snippets',
          { id: entry.id ?? null, kind, name: name.value, subject: subject.value, html: editor.html() }), 'Saved.'), 'primary'),
        button('Cancel', () => editing.replaceChildren())));
      name.focus();
    };
    return panel(heading, h('p', { class: 'muted' }, help),
      of.length ? table(['Name', ''], of.map(s => [s.name, h('div', { class: 'actions' }, button('Edit', () => edit(s)),
        button('Delete', () => confirm(`Delete "${s.name}"?`) && act(() => api('DELETE', `${base}/snippets/${s.id}`), 'Deleted.'), 'danger'))]))
        : h('p', { class: 'muted' }, 'None yet.'),
      h('div', { class: 'actions' }, button(`New ${kind}`, () => edit({}))), editing, extra);
  };

  const signatures = [['0', writing.company ? `The company's (${writing.company.name})` : 'None'], ...writing.items.filter(s => s.kind === 'signature').map(s => [String(s.id), s.name])];
  const forNew = select(signatures, String(writing.choice.new)), forReply = select(signatures, String(writing.choice.reply));
  const choose = () => act(() => api('PUT', base + '/signaturechoice', { new: Number(forNew.value), reply: Number(forReply.value) }),
    'Signature choice saved.');
  forNew.addEventListener('change', choose);
  forReply.addEventListener('change', choose);
  const signing = library('signature', 'Signatures', 'Added to messages written here. Phones and mail programs have their own.',
    signatures.length > 1 && h('div', null, field('Signature for new messages', forNew), field('Signature for replies and forwards', forReply)));
  const templates = library('template', 'Templates', 'Saved replies you can put into a message while writing it.');

  // ---- automatic replies ----
  const local = iso => {
    if (!iso) return '';
    const d = new Date(iso);
    return new Date(d - d.getTimezoneOffset() * 60000).toISOString().slice(0, 16);
  };
  const state = select([['0', 'Off'], ['1', 'On'], ['2', 'On between two times']], String(oof.state));
  const from = input(local(oof.start), { type: 'datetime-local' }), until = input(local(oof.end), { type: 'datetime-local' });
  const times = h('div', null, field('From', from), field('Until', until));
  const toggle = () => { times.hidden = state.value !== '2'; };
  state.addEventListener('change', toggle);
  toggle();
  const internal = h('textarea', { rows: 4, value: oof.internalMessage ?? '' });
  const external = box(oof.external), known = box(oof.knownOnly);
  const outside = h('textarea', { rows: 4, value: oof.externalMessage ?? '' });
  const away = panel('Out of office', form(() => act(() => api('PUT', base + '/oof', {
    state: Number(state.value), start: from.value ? new Date(from.value).toISOString() : null,
    end: until.value ? new Date(until.value).toISOString() : null,
    internalMessage: internal.value, external: external.checked, externalMessage: outside.value, knownOnly: known.checked
  }), 'Saved.'), 'Save', field('Automatic replies', state), times,
    field('Reply to people on this server', internal), check('Also reply to people elsewhere', external),
    field('Reply to people elsewhere', outside), check('Only if they are in the contacts', known)));

  // ---- rules ----
  const where = { from: 'From', to: 'To or Cc', subject: 'Subject', body: 'Message text', any: 'Anything' };
  const folderName = id => folders.find(f => f.id === id)?.name ?? '(missing folder)';
  const condition = t => t.field === 'any' && !t.contains ? 'every message' : `${where[t.field]} contains “${t.contains}”`;
  const conditions = r => [r, ...r.more ?? []].map(condition).join(r.anyOf ? ' or ' : ' and ');
  const describe = r => [r.moveTo && `move to ${folderName(r.moveTo)}`, r.copyTo && `copy to ${folderName(r.copyTo)}`, r.markRead && 'mark read', r.flag && 'flag',
    r.delete && 'move to Deleted Items', r.forwardTo && `forward to ${r.forwardTo}`, r.stop && 'stop', r.disabled && '(switched off)'].filter(Boolean).join(', ');
  const saveRules = (next, message) => act(() => api('PUT', base + '/rules', next), message);
  const ruleName = input(''), ruleField = select(Object.entries(where), 'from'), contains = input('');
  const moveTo = select([['', 'Stay in the Inbox'], ...folders.map(f => [String(f.id), f.name])], '');
  const markRead = box(false), flag = box(false), trash = box(false), stop = box(false);
  const copyTo = select([['', 'No copy'], ...folders.map(f => [String(f.id), f.name])], '');
  // Further conditions, each a row of its own.
  const extra = [], rows = h('div');
  const match = select([['all', 'All of the conditions'], ['any', 'Any one of the conditions']], 'all');
  const matching = field('A message must meet', match);
  matching.hidden = true;
  const addCondition = () => {
    if (extra.length >= 9) return;
    const look = select(Object.entries(where), 'subject'), words = input('');
    const row = h('div', null, field('Look at', look), field('Contains', words),
      button('Remove condition', () => { extra.splice(extra.indexOf(entry), 1); row.remove(); matching.hidden = !extra.length; }));
    const entry = { look, words };
    extra.push(entry);
    rows.append(row);
    matching.hidden = false;
  };
  const forwardTo = input('', { type: 'email' });
  const filing = panel('Rules for arriving mail',
    rules.length ? table(['Name', 'When', 'Then', ''], rules.map((r, i) => [r.name || '(unnamed)',
      conditions(r), describe(r),
      h('div', { class: 'actions' },
        i > 0 && button('Up', () => saveRules(rules.toSpliced(i - 1, 2, r, rules[i - 1]))),
        button('Remove', () => saveRules(rules.toSpliced(i, 1), 'Removed.'), 'danger'))]))
      : h('p', { class: 'muted' }, 'No rules.'),
    h('details', null, h('summary', null, 'Add a rule'), form(() => saveRules([...rules, {
      name: ruleName.value, field: ruleField.value, contains: contains.value, moveTo: moveTo.value ? Number(moveTo.value) : null,
      markRead: markRead.checked, flag: flag.checked, delete: trash.checked, forwardTo: forwardTo.value || null, stop: stop.checked,
      copyTo: copyTo.value ? Number(copyTo.value) : null, anyOf: match.value === 'any',
      more: extra.length ? extra.map(e => ({ field: e.look.value, contains: e.words.value })) : null
    }], 'Rule added.'), 'Add rule', field('Name', ruleName), field('Look at', ruleField), field('Contains', contains),
      rows, h('div', { class: 'actions' }, button('Add another condition', addCondition)), matching,
      field('Move to', moveTo), field('Also put a copy in', copyTo), check('Mark as read', markRead), check('Flag', flag), check('Move to Deleted Items', trash),
      field('Forward a copy to', forwardTo), check('Do not apply later rules', stop))));

  // ---- app passwords ----
  const appName = input('', { required: true, placeholder: 'My phone' }), only = box(apps.only);
  only.addEventListener('change', () => act(() => api('PUT', base + '/apppasswords', { only: only.checked }), 'Saved.'));
  const issued = h('div');
  const passwords = panel('App passwords',
    h('p', { class: 'muted' }, 'A separate password for each phone or mail program. Removing one signs out only that program.'),
    apps.passwords.length > 0 && table(['Name', 'Created', 'Last used', ''], apps.passwords.map(p => [p.name, when(p.created),
      p.used ? when(p.used) : 'never',
      button('Remove', () => confirm(`Remove "${p.name}"? That program stops working.`) &&
        act(() => api('DELETE', `${base}/apppasswords/${p.id}`), 'Removed.'), 'danger')])),
    issued,
    form(async () => {
      try {
        const result = await api('POST', base + '/apppasswords', { name: appName.value });
        issued.replaceChildren(h('p', { class: 'warning-text' }, 'Enter this as the password in the program. It is not shown again:'),
          h('pre', { class: 'mail' }, result.password));
        appName.value = '';
      } catch (error) { ui.say(error.message, true); }
    }, 'Create app password', field('Name', appName)),
    check('Phones and mail programs must use an app password', only));

  // ---- certificate ----
  const file = h('input', { type: 'file', accept: '.cer,.crt,.pem,.der' });
  const smime = panel('S/MIME certificate',
    h('p', { class: 'muted' }, 'The public certificate, so that others on this server can send encrypted mail. Never upload a private key.'),
    certificate && h('p', null, `${certificate.subject}, expires ${when(certificate.expires)}`),
    form(() => act(async () => {
      if (!file.files[0]) throw new Error('Choose a file.');
      await api('PUT', base + '/certificate', { data: await readFile(file.files[0], true) });
    }, 'Certificate saved.'), 'Upload', field('Certificate file', file)),
    certificate && h('div', { class: 'actions' }, button('Remove', () => act(() => api('DELETE', base + '/certificate'), 'Removed.'), 'danger')));

  // ---- recovery ----
  const recovery = panel('Recover deleted items',
    deleted.length ? table(['What', 'Title', 'Was in', 'Deleted', 'Size', ''], deleted.map(d => [d.kind, d.title || '(no title)',
      d.folder, when(d.deleted), size(d.size), button('Restore', () => act(() => api('POST', `${base}/deleted/${d.id}`), 'Restored.'))]))
      : h('p', { class: 'muted' }, 'Nothing to recover.'),
    deleted.length > 0 && h('div', { class: 'actions' }, button('Delete all for good', () =>
      confirm('These cannot be recovered afterwards. Continue?') && act(() => api('DELETE', base + '/deleted'), 'Emptied.'), 'danger')));

  // Times arrive as .NET ticks.
  const at = ticks => ui.when(new Date((ticks - 621355968000000000) / 10000).toISOString());
  const places = await api('GET', base + '/signins');
  const signins = panel('Recent sign-ins',
    h('p', { class: 'muted' }, 'Where this mailbox has been signed in from in the last 90 days. If one is not familiar, change the password.'),
    places.length ? table(['Last', 'With', 'From', 'First seen', 'Times'],
      places.map(p => [at(p.last), p.program, p.address, at(p.first), String(p.count)])) : h('p', { class: 'muted' }, 'None yet.'));
  return [signing, templates, away, filing, passwords, smime, recovery, signins];
}
