// Server → Updates: what is running, what is published, and installing a package from GitHub or from a file.
import { h, say, button, field, password, panel, form } from './ui.js';

// Sends the chosen file as it is: a package is too large to put inside JSON. This is done with XMLHttpRequest
// because fetch does not say how much has been sent.
function upload(file, sent) {
  return new Promise((resolve, reject) => {
    const request = new XMLHttpRequest();
    request.open('POST', '/api/upgrade/upload');
    request.setRequestHeader('X-Admin-Request', '1');
    request.setRequestHeader('Content-Type', 'application/octet-stream');
    request.upload.onprogress = e => e.lengthComputable && sent(Math.round(100 * e.loaded / e.total));
    request.onload = () => {
      let data = null;
      try { data = JSON.parse(request.responseText); } catch { /* not every refusal is JSON */ }
      if (request.status >= 200 && request.status < 300) resolve(data);
      else reject(new Error(data?.error || `Request failed (${request.status})`));
    };
    request.onerror = () => reject(new Error('The upload was cut off.'));
    request.send(file);
  });
}

// What the page shows while the server is being replaced. It goes away and comes back, and asks to sign in again.
let watching = null;
let arrived = false; // a package has just come in: bring its install box into view

export async function upgradePage(api, act, refresh) {
  const d = await api('GET', '/upgrade');
  const busy = d.job && ['waiting', 'running'].includes(d.job.state);
  clearTimeout(watching);
  if (busy) watching = setTimeout(() => location.hash === '#updates' && refresh(), 5000);

  const file = h('input', { type: 'file', accept: '.zip,.gz', required: true });
  const secret = password();
  secret.required = true;
  const working = (message, work) => act(async () => { say(message); await work(); });

  const bar = h('progress', { max: 100, value: 0, ariaLabel: 'Upload progress' }), doing = h('span', { class: 'muted', role: 'status' });
  const meter = h('div', { class: 'backup-progress' }, bar, doing);
  meter.hidden = true;
  let sending = false;
  const send = async () => {
    if (sending) return;
    sending = true;
    meter.hidden = false;
    bar.value = 0;
    doing.textContent = 'Uploading';
    await act(async () => {
      await upload(file.files[0], percent => {
        bar.value = percent;
        doing.textContent = percent < 100 ? `Uploading: ${percent}%` : 'Checking the package…';
      });
      arrived = true;
    });
    sending = false;
    meter.hidden = true;
  };

  const released = d.latest
    ? [h('p', null, d.latest.newer ? `Version ${d.latest.version} is available.` : `This is the newest release (${d.latest.version}).`),
      d.latest.notes && h('details', null, h('summary', null, 'What changed'), h('pre', { class: 'log' }, d.latest.notes)),
      d.latest.newer && d.latest.downloadable && button(`Download ${d.latest.version}`,
        () => working('Downloading. This can take a few minutes.', async () => { await api('POST', '/upgrade/download'); arrived = true; }), 'primary')]
    : [h('p', { class: 'muted' }, 'Releases have not been looked for yet.')];

  const install = d.staged && !busy && panel(`Install version ${d.staged.version}`,
    h('p', null, 'The server stops for a short while. Its program and data are copied first, and the old version is put back if the new one does not answer. Make a backup too.'),
    h('p', { class: 'muted' }, `SHA-256 ${d.staged.sha256}`),
    d.available
      ? form(() => confirm(`Install version ${d.staged.version} now?`) &&
        act(() => api('POST', '/upgrade/apply', { sha256: d.staged.sha256, password: secret.value })),
        'Install now', field('Your password', secret))
      : h('p', { class: 'warning-text' }, 'This computer is not set up to install from here: run the install script from the package on the server.'));
  if (install && arrived) {
    arrived = false;
    setTimeout(() => { install.scrollIntoView({ block: 'start' }); secret.focus({ preventScroll: true }); });
  }

  return [
    install,
    panel('This server', h('p', null, `Version ${d.current} (${d.platform}).`),
      !d.available && h('p', { class: 'warning-text' },
        'Upgrading from here is not set up on this computer. Run the install script of this version once. Docker installations are upgraded by rebuilding the image.')),
    d.job && panel('Last upgrade',
      h('p', { class: d.job.state === 'failed' ? 'danger-text' : null },
        { waiting: `Waiting to install ${d.job.version}…`, running: `Installing ${d.job.version}. The server restarts; you will be asked to sign in again.`,
          ok: `Version ${d.job.version} was installed.`, failed: `Installing ${d.job.version} failed. The previous version was kept or put back.` }[d.job.state]),
      d.job.log && h('pre', { class: 'log' }, d.job.log)),
    panel('From GitHub', h('p', { class: 'muted' }, `Releases of ${d.repository}.`),
      d.error && h('p', { class: 'warning-text' }, d.error), ...released,
      button('Check now', () => working('Checking…', () => api('GET', '/upgrade?check=true')))),
    panel('From a file', h('p', { class: 'muted' }, `The release package for this computer: rjlp-mail-server-<version>-${d.platform}${d.platform.startsWith('win') ? '.zip' : '.tar.gz'}. Only install packages you trust: what is in them runs with full control of this computer.`),
      form(send, 'Upload', field('Package', file)), meter)
  ].filter(Boolean);
}
