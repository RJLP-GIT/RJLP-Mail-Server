// Looking after the scanner modules, under Settings. All text reaches the page through text nodes.
import { h, say, button, field, panel, table, readFile } from './ui.js';

const names = { clamav: 'ClamAV', spamscanner: 'Spam Scanner' };
const doing = { start: 'starting', stop: 'stopping', restart: 'restarting', install: 'installing', update: 'updating',
  remove: 'removing', signatures: 'updating signatures', logs: 'reading the log', 'cloudflare-on': 'changing lookups', 'cloudflare-off': 'changing lookups' };

// Draws into "area", and keeps it current while a job runs. "redraw" rebuilds the whole page, for when settings changed.
export async function modulesArea(area, { api, act, redraw, full }) {
  let latest = null;      // newest releases, once asked for
  let watching = null;    // the job being waited for
  let timer = null;

  const load = async () => {
    clearTimeout(timer);
    let data;
    try { data = await api('GET', '/modules'); } catch (error) { say(error.message, true); return; }
    if (!area.isConnected) return;
    const busy = data.job && ['waiting', 'running'].includes(data.job.state);
    // A finished job may have switched a module on; the settings above must show that.
    if (watching && data.job?.id === watching && !busy && data.job.state === 'ok'
      && ['install', 'update', 'remove'].includes(data.job.action)) return redraw();
    watching = busy ? data.job.id : null;
    draw(data, busy);
    if (busy) timer = setTimeout(load, 3000);
  };

  // Asks for something to be done, then shows how it goes.
  const ask = (module, action, question) => async () => {
    if (question && !confirm(question)) return;
    await act(() => api('POST', `/modules/${module}/${action}`), '', false);
    await load();
  };
  const use = (module, on) => () => act(() => api('POST', `/modules/${module}/${on ? 'enable' : 'disable'}`),
    on ? `${names[module]} is now used.` : `${names[module]} is no longer used.`);

  const facts = rows => table(['', ''], rows.map(([label, value, cls]) => [label, h('span', { class: cls }, value)]));

  function status(key, module, helper) {
    const state = module.state;
    const rows = [['Used for mail', module.enabled ? 'Yes' : 'No', module.enabled ? 'ok-text' : 'muted']];
    if (helper) rows.push(['Installed here', state.installed === 'yes' ? 'Yes, as a module'
      : state.installed === 'external' || module.version ? 'Not as a module (installed some other way)' : 'No'],
    ['Service', state.installed !== 'yes' ? 'Not managed here' : state.running ? 'Running' : 'Stopped',
      state.installed === 'yes' && !state.running ? 'warning-text' : null]);
    rows.push(['Answering', module.version ? `Yes: ${key === 'clamav' ? module.version : `version ${module.version}`}` : 'No',
      module.version ? 'ok-text' : module.enabled ? 'danger-text' : 'muted']);
    if (latest) rows.push(['Newest release', latest[key] ?? 'Could not be asked']);
    return facts(rows);
  }

  function service(key, module, helper, busy) {
    const installed = helper && module.state.installed === 'yes';
    const all = [
      module.enabled ? button('Stop using it', use(key, false)) : module.version && button('Use it', use(key, true), 'primary'),
      full && helper && !installed && !module.version && button('Install', ask(key, 'install', key === 'clamav'
        ? 'Download and install ClamAV? It needs about 3 GB of memory and a few hundred MB of signatures.'
        : 'Download and install Spam Scanner? It is under the Business Source License 1.1: you may not offer spam detection to others as a commercial service.'), 'primary'),
      installed && !module.state.running && button('Start', ask(key, 'start')),
      installed && module.state.running && button('Stop', ask(key, 'stop', module.enabled && key === 'clamav'
        ? 'While ClamAV is stopped, mail cannot be checked and senders are asked to try again later (unless unchecked mail is accepted). Stop it?'
        : `Stop ${names[key]}?`)),
      installed && button('Restart', ask(key, 'restart')),
      full && installed && button('Update', ask(key, 'update', key === 'clamav' ? 'Install the newest ClamAV?'
        : 'Install the newest Spam Scanner release? It is checked against the checksum GitHub publishes.')),
      installed && button('Show log', ask(key, 'logs')),
      full && installed && button('Remove', ask(key, 'remove', `Remove ${names[key]} from this computer and stop using it?`), 'danger')
    ].filter(Boolean);
    for (const node of all) node.disabled = busy;
    return h('div', { class: 'actions' }, all);
  }

  function clamav(data, busy) {
    const module = data.clamav, out = h('pre', { class: 'log-text', hidden: true });
    const installed = data.helper && module.state.installed === 'yes';
    const signatures = installed && button('Download new signatures', ask('clamav', 'signatures'));
    if (signatures) signatures.disabled = busy;
    return panel('ClamAV', status('clamav', module, data.helper), service('clamav', module, data.helper, busy),
      signatures && h('div', { class: 'actions' }, signatures),
      module.version && h('div', { class: 'actions' },
        button('Reload signatures', () => act(() => api('POST', '/modules/clamav/reload'), 'The scanner is reading its signatures again.', false)),
        button('Statistics', () => act(async () => {
          out.textContent = (await api('GET', '/modules/clamav/stats')).stats;
          out.hidden = false;
        }, '', false)),
        module.enabled && button('Send the test virus', () => act(async () => {
          const result = await api('POST', '/antivirus/test');
          say(`The scanner works: it reported ${result.found}.`);
        }, '', false))),
      out);
  }

  function spamscanner(data, busy) {
    const module = data.spamscanner;
    const installed = data.helper && module.state.installed === 'yes';
    const lookups = installed && module.state.cloudflare !== null && button(
      module.state.cloudflare ? 'Stop Cloudflare link lookups' : 'Allow Cloudflare link lookups',
      ask('spamscanner', module.state.cloudflare ? 'cloudflare-off' : 'cloudflare-on',
        module.state.cloudflare ? null : 'The names in links of incoming mail will be sent to Cloudflare to be checked. Allow this?'));
    if (lookups) lookups.disabled = busy;
    return panel('Spam Scanner', status('spamscanner', module, data.helper), service('spamscanner', module, data.helper, busy),
      lookups && h('div', { class: 'actions' }, lookups),
      module.version && module.enabled && tester(module));
  }

  // Tries a message on the filter, or teaches it with one.
  function tester(module) {
    const file = h('input', { type: 'file', accept: '.eml,.txt' });
    const text = h('textarea', { rows: 6, placeholder: 'Or paste a whole message, headers first' });
    const out = h('div');
    const sample = async () => {
      // Files are sent as they are; pasted text gets the line endings mail has.
      if (file.files[0]) return readFile(file.files[0], true);
      if (!text.value.trim()) throw new Error('Choose or paste a message.');
      const bytes = new TextEncoder().encode(text.value.replace(/\r?\n/g, '\r\n'));
      return btoa(Array.from(bytes, b => String.fromCharCode(b)).join(''));
    };
    const score = () => act(async () => {
      const result = await api('POST', '/modules/spamscanner/scan', { data: await sample() });
      out.replaceChildren(h('p', { class: result.junk ? 'warning-text' : 'ok-text' },
        `Score ${result.score}; junk from ${result.threshold}. This message would ${result.junk ? 'go to Junk Email' : 'be delivered'}.`),
      result.tests.length ? table(['Test', 'Score', 'Meaning'], result.tests.map(t => [t.name, String(t.score), t.description])) : '');
    }, '', false);
    const teach = kind => () => act(async () => api('POST', '/modules/spamscanner/learn', { data: await sample(), kind }),
      'Learned. It takes such messages into account from now on.', false);
    return h('div', null, h('h3', null, 'Try a message, or teach the filter'), field('Message file (.eml)', file), text,
      h('div', { class: 'actions' }, button('Score it', score),
        module.canLearn && button('This is spam', teach('spam')), module.canLearn && button('This is good mail', teach('ham'))),
      !module.canLearn && h('p', { class: 'muted' }, 'To teach the filter, install or update the Spam Scanner module with this version.'),
      out);
  }

  function jobPanel(job) {
    if (!job) return null;
    const busy = ['waiting', 'running'].includes(job.state);
    return panel(`Last job: ${doing[job.action] ?? job.action} ${names[job.module]}`,
      h('p', { class: busy ? 'muted' : job.state === 'ok' ? 'ok-text' : 'danger-text', role: 'status' },
        busy ? 'Working. This can take several minutes; you may leave the page.' : job.state === 'ok' ? 'Finished.' : 'Failed.'),
      job.log && h('pre', { class: 'log-text' }, job.log.trim()));
  }

  function draw(data, busy) {
    area.replaceChildren(...[
      !data.helper && panel(null, h('p', { class: 'warning-text' },
        'Installing, starting and stopping modules from here needs the module helper, which the install script sets up. Without it you can still switch modules on and off and use everything they offer over the network.')),
      jobPanel(data.job),
      clamav(data, busy),
      spamscanner(data, busy),
      h('div', { class: 'actions' }, button('Check for newer versions', () => act(async () => {
        latest = await api('GET', '/modules/latest');
        await load();
      }, '', false)), button('Refresh status', load))
    ].filter(Boolean));
  }

  area.replaceChildren(h('p', { class: 'muted' }, 'Asking the scanners…'));
  await load();
}
