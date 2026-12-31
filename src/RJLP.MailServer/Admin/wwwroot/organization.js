// Settings, Customization: the names of this site and company, signature templates and who is given them.
// Saved in the database and in effect at once, unlike the settings file.
import { richEditor } from './compose.js';
import { profileFields, logoImage } from './ui.js';
import { looks, colourNames, setSiteStyle } from './frame.js';

// What someone may do with their own contact details: the choice, and the fields when they may change some.
export function policyEditor(ui, policy, usual) {
  const { h, field, check, box, select } = ui;
  const choices = [['hidden', 'Not shown to them'], ['view', 'Shown, not changeable'], ['edit', 'Shown, and some changeable']];
  const access = select(usual ? [['', `Follow the default (${choices.find(c => c[0] === usual.access)[1].toLowerCase()})`], ...choices] : choices,
    policy?.access ?? '');
  const ticks = profileFields.map(([key, label]) => ({ key, label, control: box(policy?.fields.includes(key)) }));
  const list = h('fieldset', { class: 'ticks' }, h('legend', null, 'May change'), ticks.map(t => check(t.label, t.control)));
  const narrow = () => { list.hidden = access.value !== 'edit'; };
  access.addEventListener('change', narrow);
  narrow();
  return { nodes: [field('Their own contact details in webmail', access), list],
    value: () => ({ access: access.value, fields: ticks.filter(t => t.control.checked).map(t => t.key) }) };
}

// The places a template can have, and what to call each in the list.
const places = [['FullName', 'Full name'], ['FirstName', 'First name'], ['LastName', 'Last name'], ['DisplayName', 'Display name'],
  ['JobTitle', 'Job title'], ['Department', 'Department'], ['Email', 'Email address'], ['Phone', 'Work phone'], ['Mobile', 'Mobile'],
  ['Fax', 'Fax'], ['Office', 'Office'], ['Address', 'Their address, on one line'], ['Street', 'Street'], ['City', 'City'],
  ['State', 'State or province'], ['PostalCode', 'Postal code'], ['Country', 'Country'], ['Company', 'Company name'],
  ['CompanyPhone', 'Company phone'], ['CompanyWebsite', 'Company website'], ['CompanyAddress', 'Company address']];

const starter = ['<b>{FullName}</b>', '{JobTitle}', '{Department}', '{Company}', 'Phone: {Phone}', 'Mobile: {Mobile}', '{Email}', '{CompanyWebsite}']
  .map(line => `<div>${line}</div>`).join('');

export async function organizationArea(node, { ui, saved }) {
  const { h, api, act, button, field, check, input, box, select, panel, table, form } = ui;
  let data;
  try { data = await api('GET', '/organization'); }
  catch (error) { node.replaceChildren(h('p', { class: 'warning-text' }, error.message)); return; }
  const { organization: o, logo, appearance, policy, signsOnServer, templates, assignments, groups, users } = data;

  // ---- names ----
  const siteName = input(o.siteName, { maxLength: 60, placeholder: 'RJLP-Mail Server' });
  const company = input(o.company, { maxLength: 200 }), website = input(o.website, { maxLength: 200 });
  const phone = input(o.phone, { maxLength: 200 });
  const address = h('textarea', { rows: 3, maxLength: 500, value: o.address });
  const names = panel('Site and company', form(() => act(async () => {
    const next = { siteName: siteName.value, company: company.value, website: website.value, phone: phone.value, address: address.value };
    await api('PUT', '/organization', next);
    saved({ ...next, logo });
  }, 'Saved.'), 'Save details',
  field('Site name', siteName, 'Shown in page titles, on the sign-in pages and as the name of the installed app.'),
  field('Company name', company, 'Shown on the sign-in pages and available to signatures.'),
  field('Company website', website), field('Company phone', phone), field('Company address', address)));

  // ---- logo ----
  const picture = h('input', { type: 'file', accept: 'image/png,image/jpeg,image/gif,image/webp' });
  const setLogo = async data => {
    await api('PUT', '/organization/logo', { data });
    saved({ ...o, logo: data && `data:image/png;base64,${data}` });
  };
  picture.addEventListener('change', () => picture.files[0] && act(async () => setLogo(await ui.readFile(picture.files[0], true)), 'Logo saved.'));
  const branding = panel('Logo', h('p', { class: 'muted' }, 'Shown at the top of the pages and on the sign-in pages. PNG, JPEG, GIF or WebP, up to 200 KB.'),
    logoImage(logo, 'logo-preview'), field('Choose a picture', picture),
    logo && h('div', { class: 'actions' }, button('Remove the logo', () => act(() => setLogo(''), 'Logo removed.'))));

  // ---- the look everyone starts with ----
  const style = select(looks, appearance.look);
  const colours = colourNames.map(([key, label]) => {
    const own = box(!!appearance[key]);
    const picker = h('input', { type: 'color', value: appearance[key] || '#0072c6', disabled: !appearance[key], ariaLabel: label });
    own.addEventListener('change', () => { picker.disabled = !own.checked; });
    return { key, nodes: [check(`${label}: our own colour`, own), picker], value: () => own.checked ? picker.value : '' };
  });
  const looksPanel = panel('Default appearance', h('p', { class: 'muted' }, 'What webmail and these pages look like until a person ' +
    'chooses otherwise. The colours go with this style: someone who picks another style gets that one\'s colours.'),
  form(() => act(async () => {
    const next = { look: style.value, ...Object.fromEntries(colours.map(c => [c.key, c.value()])) };
    await api('PUT', '/organization/appearance', next);
    setSiteStyle(next);
  }, 'Saved.'), 'Save appearance', field('Style', style), h('div', { class: 'colours' }, colours.flatMap(c => c.nodes))));

  // ---- own details ----
  const own = policyEditor(ui, policy);
  const permissions = panel('What people may do with their own details', h('p', { class: 'muted' },
    'The default for every mailbox. One mailbox can differ, on its Sign-in and access tab.'),
  form(() => act(() => api('PUT', '/organization/profile-policy', own.value()), 'Saved.'), 'Save permission', ...own.nodes));

  // ---- templates ----
  const editing = h('div');
  const edit = entry => {
    const name = input(entry.name ?? '', { maxLength: 100 });
    const editor = richEditor(ui, { html: entry.html ?? starter, rows: 8 });
    const insert = select([['', 'Insert a field…'], ...places.map(([key, label]) => [key, label])], '');
    insert.setAttribute('aria-label', 'Insert a field');
    insert.addEventListener('change', () => {
      if (insert.value) editor.insert(`{${insert.value}}`);
      insert.value = '';
    });
    const who = select(users.map(u => [String(u.id), u.displayName || u.email]));
    who.setAttribute('aria-label', 'Mailbox to preview');
    const preview = h('div', { class: 'signature-preview' });
    const show = () => act(async () => {
      const { html } = await api('POST', '/signature-templates/preview', { html: editor.html(), userId: Number(who.value) });
      const shown = richEditor(ui, { html }).node.querySelector('.editor');
      preview.replaceChildren(...shown.childNodes);
    }, '', false);
    editing.replaceChildren(h('h3', null, entry.id ? 'Change template' : 'New template'), field('Name', name),
      h('div', { class: 'picks' }, insert), editor.node,
      h('p', { class: 'muted' }, 'Names in braces are filled in for each mailbox. A line whose names are all empty for someone is left out.'),
      users.length > 0 ? h('div', { class: 'actions' }, who, button('Preview', show)) : '', preview,
      h('div', { class: 'actions' }, button('Save template', () => act(() => api('POST', '/signature-templates',
        { id: entry.id ?? null, name: name.value, html: editor.html() }), 'Template saved.'), 'primary'),
      button('Cancel', () => editing.replaceChildren())));
    name.focus();
  };
  const library = panel('Signature templates',
    templates.length ? table(['Name', ''], templates.map(t => [t.name, h('div', { class: 'actions' }, button('Edit', () => edit(t)),
      button('Delete', () => confirm(`Delete "${t.name}"? Those given it will no longer have it.`) &&
        act(() => api('DELETE', `/signature-templates/${t.id}`), 'Deleted.'), 'danger'))]))
      : h('p', { class: 'muted' }, 'None yet.'),
    h('div', { class: 'actions' }, button('New template', () => edit({}))), editing);

  // ---- who is given which ----
  const templateName = id => id === 0 ? 'No company signature' : templates.find(t => t.id === id)?.name ?? '(removed)';
  const person = id => users.find(u => u.id === id);
  const targetName = a => a.kind === 'all' ? 'Everyone'
    : a.kind === 'group' ? `Group: ${groups.find(g => g.id === a.target)?.name ?? '(removed)'}`
      : person(a.target)?.email ?? '(removed mailbox)';
  const kind = select([['all', 'Everyone'], ['group', 'A group'], ['user', 'One mailbox']], 'all');
  const group = select(groups.map(g => [String(g.id), g.name]));
  const mailbox = select(users.map(u => [String(u.id), u.email]));
  const groupField = field('Group', group), mailboxField = field('Mailbox', mailbox);
  const chosen = select([...templates.map(t => [String(t.id), t.name]), ['0', 'No company signature']]);
  const onReplies = box(true);
  const narrow = () => {
    groupField.hidden = kind.value !== 'group';
    mailboxField.hidden = kind.value !== 'user';
  };
  kind.addEventListener('change', narrow);
  narrow();
  const assign = (a, templateId) => api('PUT', '/signature-assignments', { kind: a.kind, target: a.target, templateId, onReplies: a.onReplies });
  const signing = box(signsOnServer);
  signing.addEventListener('change', () => act(() => api('PUT', '/organization/signing', { on: signing.checked }), 'Saved.'));
  const given = panel('Who is given which signature',
    check('Also add it on the server to mail sent from phones, Outlook and other programs', signing),
    h('p', { class: 'muted' }, 'Added when the message is sent, so the writer does not see it first. Signed and encrypted mail and meeting ' +
      'invitations are left alone. Ask people to remove signatures set on their own devices, or both appear.'),
    h('p', { class: 'muted' }, 'A mailbox\'s own entry wins over its group\'s, and a group\'s over Everyone. Of several groups, the first by name counts. ' +
      'The signature is added to mail written in webmail and on these pages; a person can pick another for a message.'),
    assignments.length ? table(['Who', 'Signature', 'Replies', ''], assignments.map(a => [targetName(a), templateName(a.templateId),
      a.onReplies ? 'Yes' : 'No', button('Remove', () => act(() => assign(a, null), 'Removed.'))]))
      : h('p', { class: 'muted' }, 'Nobody is given one yet.'),
    templates.length
      ? form(() => {
        const target = kind.value === 'group' ? Number(group.value) : kind.value === 'user' ? Number(mailbox.value) : 0;
        act(() => assign({ kind: kind.value, target, onReplies: onReplies.checked }, Number(chosen.value)), 'Assigned.');
      }, 'Assign', field('Give to', kind), groupField, mailboxField, field('Signature', chosen),
      check('Also on replies and forwards', onReplies))
      : h('p', { class: 'muted' }, 'Make a template first.'));

  node.replaceChildren(names, branding, looksPanel, permissions, library, given);
}
