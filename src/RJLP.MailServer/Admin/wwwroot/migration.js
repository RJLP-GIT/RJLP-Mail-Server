// People → Move mail in: copies mail from another server over IMAP.
import { h, button, field, input, box, check, select, panel, table, form } from './ui.js';

let watching = null;

export async function migrationPage(api, act, refresh) {
  const jobs = await api('GET', '/migrations');
  clearTimeout(watching);
  // Only while nothing is being typed, or the form would be emptied under the person's hands.
  const redraw = () => {
    if (location.hash !== '#migrate') return;
    if (document.activeElement?.matches('input, textarea, select')) watching = setTimeout(redraw, 4000);
    else refresh();
  };
  if (jobs.some(j => j.state === 'waiting' || j.state === 'copying')) watching = setTimeout(redraw, 4000);

  const host = input('', { required: true, placeholder: 'imap.oldhost.com' }), port = input('993', { type: 'number', min: 1, max: 65535 });
  const security = select([['ssl', 'SSL/TLS'], ['starttls', 'STARTTLS']], 'ssl');
  security.addEventListener('change', () => { port.value = security.value === 'ssl' ? '993' : '143'; });
  const any = box(false);
  const lines = h('textarea', { rows: 6, required: true, placeholder: 'sam@example.com, sam@example.com, their old password' });
  const start = () => act(async () => {
    const rows = lines.value.split('\n').map(l => l.trim()).filter(Boolean).map(line => {
      const [mailbox, login, ...rest] = line.split(',');
      return { mailbox: mailbox?.trim(), login: login?.trim(), password: rest.join(',').trim() };
    });
    await api('POST', '/migrations', { host: host.value.trim(), port: Number(port.value), security: security.value,
      acceptAnyCertificate: any.checked, rows });
  }, 'Copying has started.');

  return [
    panel('Copy mail from another server', h('p', { class: 'muted' },
      'Create the mailboxes here first. Mail and folders are copied; nothing changes on the old server. Run it again to pick up new mail, for example just before and just after you move the MX record. Contacts and calendars are imported separately, from files.'),
      form(start, 'Start copying', field('Old server', host), field('Encryption', security), field('Port', port),
        check('Accept the server\'s certificate even if it cannot be verified', any),
        field('Mailboxes', lines, 'One a line: mailbox here, sign-in on the old server, password. Passwords are not stored.'))),
    panel('Progress', jobs.length ? table(['Mailbox', 'From', 'State', 'Copied', 'Already here', 'Failed', 'Now', ''], jobs.map(j => [
      j.email, j.host, j.state, String(j.copied), String(j.skipped), String(j.failed), j.detail,
      (j.state === 'waiting' || j.state === 'copying') && button('Stop', () => act(() => api('DELETE', `/migrations/${j.id}`), 'Stopping.'))]))
      : h('p', { class: 'muted' }, 'Nothing has been copied since the server started.'))
  ];
}
