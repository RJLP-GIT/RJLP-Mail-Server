// Sites: each mail domain with its own database, certificate, settings and administrators. Only the super
// administrator, a full administrator of the first site, has this page and the selector in the header.
import { h, say, button, field, check, input, box, panel, table, form, password } from './ui.js';

const call = (api, path, body) => api('POST', path, body);

// Moves the pages to another site. Everything is loaded again, so nothing of the last site is left on screen.
export async function openSite(api, id) {
  await call(api, '/sites/select', { id });
  location.hash = 'dashboard';
  location.reload();
}

// The selector in the header.
export async function siteSelector(api, currentId) {
  const { sites, first } = await api('GET', '/sites');
  if (!sites.length) return null;
  const choose = h('select', { class: 'site-choice', ariaLabel: 'Site' },
    h('option', { value: '' }, `${firstName(first)} (Admin)`),
    sites.filter(s => s.running).map(s => h('option', { value: s.id }, s.name)));
  choose.value = currentId;
  choose.addEventListener('change', () => openSite(api, choose.value).catch(error => say(error.message, true)));
  return choose;
}

// What the first site is called: the name given to it, or else its domain.
const firstName = first => first.name || (first.domains[0] ?? first.hostname);

let made = null; // the recovery key of a site just created, shown until the page is left

export async function sitesPage({ api, act, show, changed }) {
  const { sites, first } = await api('GET', '/sites');
  const current = input('', { type: 'password', autocomplete: 'current-password' });
  const confirmed = () => current.value || (say('Enter your own password below the list first.', true), current.focus(), false);
  const showKey = (id, domain) => {
    if (!confirmed()) return;
    act(async () => {
      made = { domain, key: (await call(api, '/sites/key', { id, current: current.value })).recoveryKey };
      await show('sites');
    }, '', false);
  };
  const rename = (id, now) => {
    const name = prompt('New name for the site', now)?.trim();
    if (name && name !== now) act(async () => {
      await call(api, `/sites/${id}/name`, { name });
      changed(); // the header's selector
      await show('sites');
    }, '', false);
  };
  const rows = [
    [h('b', null, `${firstName(first)} (Admin)`), first.domains.join(', '), first.hostname, '', 'Running', 'Full access',
      h('div', { class: 'actions' }, button('Open', () => act(() => openSite(api, ''), '', false)),
        button('Rename', () => rename('main', firstName(first))),
        button('Recovery key', () => showKey('', first.domains[0] ?? first.hostname)))],
    ...sites.map(s => [s.name, s.domain, s.hostname, String(s.mailboxes ?? ''),
      h('span', { class: s.running ? '' : 'danger-text' }, s.running ? 'Running' : 'Not running: see the logs'),
      s.locked ? 'Manage only' : 'Full access',
      h('div', { class: 'actions' }, s.running && button('Open', () => act(() => openSite(api, s.id), '', false)),
        button('Rename', () => rename(s.id, s.name)),
        s.running && !s.locked && button('Make manage only', () => {
          if (confirmed() && confirm(`Give up access to the mail of ${s.domain}? You will not be able to turn this back on.`))
            act(() => call(api, `/sites/${s.id}/lock`, { current: current.value }), `You can no longer open the mail of ${s.domain}.`);
        }),
        s.running && !s.locked && button('Recovery key', () => showKey(s.id, s.domain)),
        button('Remove', () => {
          if (confirmed() && confirm(`Stop serving ${s.domain}? Its mail stops at once. The data is set aside on the server, not erased.`))
            act(async () => {
              const { moved } = await call(api, `/sites/${s.id}/delete`, { current: current.value });
              changed(); // the header's selector
              await show('sites');
              say(`${s.domain} is no longer served. Its data is in ${moved}.`);
            }, '', false);
        }, 'danger'))])
  ];

  const name = input('', { required: true, maxLength: 60 });
  const domain = input('', { required: true, placeholder: 'example.com', autocomplete: 'off' });
  const host = input('', { required: true, placeholder: 'mail.example.com', autocomplete: 'off' });
  domain.addEventListener('input', () => { if (!host.dataset.typed) host.value = domain.value ? 'mail.' + domain.value : ''; });
  host.addEventListener('input', () => host.dataset.typed = '1');
  const admin = input('', { required: true, autocomplete: 'off' });
  const secret = password();
  secret.required = true;
  const only = box(false);
  const create = () => {
    if (only.checked && !confirm('Create this site without access to its mail? You will not be able to turn this back on.')) return;
    act(async () => {
      const { recoveryKey } = await call(api, '/sites', { name: name.value, domain: domain.value, hostname: host.value,
        adminName: admin.value, adminPassword: secret.value, manageOnly: only.checked });
      made = { domain: domain.value, key: recoveryKey };
      changed();
      await show('sites');
    }, '', false);
  };

  const key = made && panel(`Recovery key for ${made.domain}`,
    h('p', null, 'Keep this somewhere safe, away from the server. It is needed to open this site\'s database, and its backups, on another computer.'),
    h('p', null, h('code', null, made.key)),
    h('div', { class: 'actions' }, button('I have kept it', () => { made = null; show('sites'); }, 'primary')));
  return [
    key,
    panel('Sites', h('p', { class: 'muted' }, 'Each site has its own mail domain, encrypted database, certificate, settings, backups and administrators. ' +
      'The one marked (Admin) is the first: upgrades, modules, the network ports and the sites themselves are changed only there.'),
      table(['Name', 'Domain', 'Server name', 'Mailboxes', 'State', 'Your access', ''], rows),
      field('Your password', current, 'Needed to see a recovery key, remove a site or give up access to it.')),
    panel('Add a site', form(create, 'Create site',
      field('Name', name),
      field('Mail domain', domain),
      field('Server name', host, 'Point this name, and autodiscover for the domain, at this server. The domain\'s MX record names it too.'),
      field('Site administrator', admin, 'Signs in at the server name of the site and looks after it.'),
      field('Administrator\'s password', secret, 'At least 8 characters. Ask them to change it at once.'),
      check('Manage only: I will not be able to open this site\'s mail', only),
      h('p', { class: 'muted' }, 'With manage only you can still handle certificates, DNS, backups and removing the site, and this can never be turned back on. ' +
        'It is a rule of this software: whoever administers the server itself could still reach the data, and passwords you set beforehand stay valid until changed.')))
  ];
}
