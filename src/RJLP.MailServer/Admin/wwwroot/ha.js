// Server → High availability: a second server which holds a copy of everything and can take over.
import { h, say, button, field, password, panel, form } from './ui.js';

let watching = null;

const states = {
  None: 'No standby server',
  Disconnected: 'The standby cannot be reached',
  Copying: 'Copying to the standby',
  InSync: 'The standby has everything',
  Replaced: 'The standby has taken over from this server'
};

export async function haPage(api, act, refresh) {
  const d = await api('GET', '/ha');
  clearTimeout(watching);
  if (d.link !== 'None') watching = setTimeout(() => location.hash === '#ha' && refresh(), 5000);
  const page = h('div', null);

  if (d.link !== 'None') {
    const good = d.link === 'InSync';
    page.append(panel('Standby server',
      h('p', null, h('strong', null, states[d.link]), d.address ? ` (${d.address}, port ${d.port})` : ''),
      d.lastSync && h('p', { class: 'muted' }, `Last confirmed ${new Date(d.lastSync).toLocaleString()}`),
      !good && d.problem && h('p', { class: 'warning-text' }, d.problem),
      !d.accepting && h('p', { class: 'warning-text' }, d.link === 'Replaced'
        ? 'Mail is not taken or sent here. To use this computer again, make it the standby of the new main server.'
        : 'Mail is not being taken, so that none can be lost. Senders keep it and try again.'),
      d.alone && h('p', { class: 'warning-text' }, 'Carrying on without the standby, as you chose. Mail accepted now exists on this computer only until the standby is back.'),
      d.notCopied.length > 0 && h('p', { class: 'warning-text' }, `Not copied, being outside the server's folders: ${d.notCopied.join(', ')}`),
      h('div', { class: 'row' },
        !good && d.everInSync && !d.alone && d.link !== 'Replaced' && button('Carry on without the standby', () => {
          if (confirm('Mail accepted while the standby is away is lost if this computer fails before it returns. Carry on?'))
            act(() => api('POST', '/ha/alone'), 'Mail is being taken again');
        }, 'danger'),
        button('Remove the standby', () => {
          const warning = d.link === 'Replaced'
            ? 'Another computer has taken over. If this one is put back to work while that one runs, mail is split between the two. Continue?'
            : 'Stop copying to the standby?';
          if (confirm(warning)) act(() => api('DELETE', '/ha'), 'Removed');
        }, d.link === 'Replaced' ? 'danger' : null))));
    // A replaced server can go back to work as the standby of the one that replaced it.
    if (d.link !== 'Replaced') return [page];
  }

  if (d.tookOver) page.append(panel(null, h('p', null, 'This server took over from another. Add a new standby to be protected again.')));

  const address = h('input', { required: true, placeholder: 'standby.example.com' });
  const code = h('textarea', { required: true, rows: 3, spellcheck: false });
  if (d.link === 'None') page.append(panel('Add a standby server',
    h('p', null, 'On the second computer, install the server, open this page and choose "Make this server the standby". Then enter its address and the code it shows.'),
    h('p', { class: 'muted' }, 'The standby may be on the same network or anywhere on the internet. Only its one port needs to be reachable from here, and everything sent is encrypted. While it cannot be reached, mail is not taken, unless you choose to carry on without it.'),
    form(() => act(() => api('POST', '/ha/connect', { address: address.value, code: code.value }), 'Connecting'),
      'Connect', field('Standby address', address), field('Pairing code', code))));

  const takeover = password();
  takeover.required = true;
  takeover.minLength = 12;
  const port = h('input', { type: 'number', min: 1, max: 65535, value: 8460, required: true });
  const own = password();
  own.required = true;
  page.append(panel('Make this server the standby',
    h('p', null, 'This computer stops being a mail server: its mail ports close and what it holds is put aside. It receives a copy of the main server, and its administration page becomes a single page with a "Take over" button. Open the port below in its firewall.'),
    form(() => {
      if (!confirm('Make this server a standby? It will stop handling mail.')) return;
      act(async () => {
        const made = await api('POST', '/ha/standby', { takeoverPassword: takeover.value, port: Number(port.value), password: own.value });
        const box = h('textarea', { rows: 3, readOnly: true });
        box.value = made.code;
        page.replaceChildren(panel('This server is now the standby',
          h('p', null, 'Enter this pairing code on the main server. Keep the takeover password safe.'), box,
          h('p', { class: 'muted' }, 'The server is restarting. Reload this page in a few seconds to see the standby page.')));
        say('Restarting as a standby');
      }, null, false);
    }, 'Make this server the standby',
      field('Takeover password (at least 12 characters)', takeover), field('Port for the main server to connect to', port),
      field('Your administrator password', own))));
  return [page];
}
