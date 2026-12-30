// Who may administer this server: the administrators, the roles they can be given, and tokens for scripts.
import { h, say, button, field, check, input, box, select, panel, table, form, password } from './ui.js';

const FULL = ['full', 'Full administrator'];
const own = () => input('', { type: 'password', required: true, autocomplete: 'current-password' });

export async function administratorsPage({ api, act, go }) {
  const [list, { roles }] = await Promise.all([api('GET', '/admins'), api('GET', '/roles')]);
  const choices = [FULL, ...roles.map(r => [r.id, r.name])];
  const name = input('', { required: true, autocomplete: 'off' }), secret = password(), current = own();
  secret.required = true;
  const kind = select(choices, 'full');
  const roleOf = admin => {
    if (admin.you) return 'Full administrator';
    const choice = select(choices, admin.role);
    choice.setAttribute('aria-label', `Role of ${admin.name}`);
    choice.addEventListener('change', () => {
      if (!current.value) { choice.value = admin.role; return say('Enter your own password below first.', true); }
      act(() => api('POST', `/admins/${encodeURIComponent(admin.name)}/role`, { role: choice.value, current: current.value }), 'Role changed.');
    });
    return choice;
  };
  const remove = admin => {
    if (!current.value) return say('Enter your own password below first.', true);
    if (confirm(`Remove the administrator ${admin.name}?`))
      act(() => api('POST', `/admins/${encodeURIComponent(admin.name)}/delete`, { current: current.value }), 'Removed.');
  };
  return [
    panel('Who can administer this server', table(['Name', 'Role', 'Two-factor', ''], list.map(a => [a.name + (a.you ? ' (you)' : ''), roleOf(a),
      a.totp ? 'On' : h('span', { class: 'warning-text' }, 'Off'), !a.you && button('Remove', () => remove(a), 'danger')])),
      h('p', { class: 'muted' }, 'A role decides what someone may do here. Each administrator turns on two-factor sign-in on their My account page.'),
      h('div', { class: 'actions' }, button('See and change roles', () => go('roles')))),
    panel('Add an administrator', form(() => act(() => api('POST', '/admins', { name: name.value, password: secret.value, current: current.value, role: kind.value }),
      'Administrator added.'), 'Add administrator', field('Name', name), field('Their password', secret, 'At least 8 characters.'), field('Role', kind),
      field('Your password', current, 'Needed to add, change or remove administrators.')))
  ];
}

let editing = null;  // the role in the form below the list; null is a new one

export async function rolesPage({ api, act, show }) {
  const { permissions, roles } = await api('GET', '/roles');
  const role = roles.find(r => r.id === editing);
  const current = own();
  const name = input(role?.name ?? '', { required: true, maxLength: 40 });
  const ticks = permissions.map(p => ({ ...p, control: box(role?.permissions.includes(p.id)) }));
  const names = ids => ids.map(id => permissions.find(p => p.id === id)?.name ?? id).join(', ');
  const edit = id => () => { say(''); editing = id; show('roles'); };
  const remove = r => () => {
    if (!current.value) return say('Enter your own password below first.', true);
    if (confirm(`Remove the role ${r.name}?`))
      act(async () => { await api('POST', `/roles/${r.id}/delete`, { current: current.value }); if (editing === r.id) editing = null; }, 'Role removed.');
  };
  const save = () => act(async () => {
    await api('POST', '/roles', { id: role?.id ?? null, name: name.value,
      permissions: ticks.filter(t => t.control.checked).map(t => t.id), current: current.value });
    editing = null;
  }, 'Role saved.');
  return [
    panel('Roles', table(['Role', 'May', 'Administrators', ''], [
      ['Full administrator', 'Everything, including administrators, roles, upgrades and restoring backups.', '', ''],
      ...roles.map(r => [r.name, names(r.permissions), String(r.admins), r.builtIn ? h('span', { class: 'muted' }, 'Built in')
        : h('div', { class: 'actions' }, button('Change', edit(r.id)), button('Remove', remove(r), 'danger'))])])),
    panel(role ? `Change the role ${role.name}` : 'New role', form(save, role ? 'Save role' : 'Add role',
      field('Name', name),
      h('fieldset', { class: 'permissions' }, h('legend', null, 'May'), ticks.map(t =>
        h('div', null, check(t.name, t.control), h('p', { class: 'muted' }, t.help)))),
      field('Your password', current, 'Needed to add, change or remove roles.')),
      role && h('div', { class: 'actions' }, button('Cancel', edit(null))))
  ];
}

let newToken = '';  // shown once, on the redraw that follows making it

export async function tokensPage({ api, act, show }) {
  const tokens = await api('GET', '/tokens');
  const label = input('', { required: true, autocomplete: 'off' }), days = input(90, { type: 'number', min: 1, max: 730 }),
    manage = box(false), mine = own();
  const made = h('input', { readOnly: true, hidden: !newToken, value: newToken, ariaLabel: 'The new token' });
  newToken = '';
  return [panel('API tokens', h('p', { class: 'muted' }, 'For scripts: send it as "Authorization: Bearer …" to /api on this port. A token can list mailboxes, groups, sharing, the queue and the message trace, and with changes allowed can add, change and delete mailboxes, aliases, sharing and groups. It never reads mail or settings.'),
    tokens.length ? table(['Name', 'May', 'Expires', ''], tokens.map(t => [t.name, t.manage ? 'Read and change' : 'Read', new Date(t.expires).toLocaleDateString(),
      button('Remove', () => act(() => api('DELETE', `/tokens/${t.id}`), 'Token removed.'), 'danger')])) : h('p', null, 'There are none.')),
  panel('Make a token', made, form(async () => {
    try {
      const answer = await api('POST', '/tokens', { name: label.value, days: Number(days.value), manage: manage.checked, current: mine.value });
      newToken = answer.token; await show('tokens'); say('Copy the token now: it is not shown again.');
    } catch (error) { say(error.message, true); }
  }, 'Make a token', field('Name', label), field('Lasts (days)', days), check('May make changes', manage), field('Your password', mine)))];
}
