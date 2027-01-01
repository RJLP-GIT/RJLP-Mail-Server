// Server → Vulnerabilities: known security faults in what the server is built from, and how they get patched.
// All text reaches the page through text nodes.
import { h, say, button, field, panel, table, form } from './ui.js';

const kinds = { library: 'Library', runtime: 'Runtime', database: 'Database', clamav: 'Module', spamscanner: 'Module' };

let watching = null;
const open = new Set();   // the branches left open, kept while the page is redrawn

function node(key, summary, ...children) {
  const branch = h('details', null, h('summary', null, ...summary.filter(Boolean)), h('div', { class: 'tree-children' }, ...children.filter(Boolean)));
  branch.open = open.has(key);
  branch.addEventListener('toggle', () => branch.open ? open.add(key) : open.delete(key));
  return branch;
}

export async function vulnerabilityPage(api, act, refresh, go) {
  const d = await api('GET', '/vulnerabilities');
  clearTimeout(watching);
  if (d.cve.busy) watching = setTimeout(() => location.hash === '#cve' && refresh(), 5000);
  const components = d.report?.components ?? [];
  const affected = components.filter(c => c.findings.length > 0);
  const failed = components.filter(c => c.error);

  const partial = d.settings.cveOrg && (d.cve.busy || d.cve.incomplete);

  const unread = affected.filter(c => c.findings.some(f => !d.acknowledged[`${c.name}|${f.id}`]));
  const status = panel('Known vulnerabilities',
    !d.report ? h('p', { class: 'muted' }, 'Not checked yet. The first check runs a few minutes after the server starts.')
      : h('p', { class: unread.length ? 'danger-text' : failed.length || partial ? 'warning-text' : 'ok-text' },
        affected.length ? `${affected.length} of ${components.length} components have known vulnerabilities` +
          (unread.length ? '.' : ', all acknowledged.')
          : failed.length ? `Nothing found, but ${failed.length} of ${components.length} components could not be checked.`
            : partial ? 'Nothing found so far: the search of the official CVE list is not complete.'
              : `None known in any of ${components.length} components.`),
    d.report && h('p', { class: 'muted' }, `Last checked ${new Date(d.report.checked).toLocaleString()}`),
    d.settings.cveOrg && h('p', { class: d.cve.busy || !d.cve.incomplete ? 'muted' : 'warning-text' }, d.cve.status),
    h('div', { class: 'actions' }, button('Check now', async e => {
      e.target.disabled = true;
      say('Asking the vulnerability databases…');
      await act(() => api('POST', '/vulnerabilities/check'), 'Checked.');
    }, 'primary')));

  // The parts inside the server itself: ask whether their makers have something newer.
  const inside = affected.some(c => c.kind !== 'clamav' && c.kind !== 'spamscanner')
    ? await api('GET', '/vulnerabilities/updates') : null;
  const running = inside?.job && ['waiting', 'running'].includes(inside.job.state);
  if (running) watching = setTimeout(() => location.hash === '#cve' && refresh(), 5000);

  const remedy = c => {
    if (c.kind === 'clamav' || c.kind === 'spamscanner') return [
      d.helper && button('Update now', () => act(() => api('POST', `/modules/${c.kind}/update`), 'Update started. Progress is shown under Modules.'), 'primary'),
      button('Open Modules', () => go('modules'))];
    const offer = inside.offers.find(o => o.name === c.name);
    const release = button('Install a newer server release', () => go('updates'));
    if (running) return [h('p', { class: 'muted' }, 'An update is being installed. The server restarts when it is ready.'), release];
    if (!offer?.version) return [h('p', { class: 'muted' }, offer?.note ?? ''), release];
    if (!inside.available) return [h('p', { class: 'muted' }, `${offer.note} Updating from here is not set up: run the install script once.`), release];
    const password = h('input', { type: 'password', autocomplete: 'current-password', required: true });
    return [h('p', { class: 'muted' }, `${offer.note} The server restarts, and the old files are put back if it does not answer.`),
      form(() => act(() => api('POST', '/vulnerabilities/update', { name: c.name, password: password.value }), 'Update started.'),
        `Update ${c.name} now`, field('Your password', password)), release];
  };
  const failure = inside?.job?.state === 'failed' &&
    panel('The last update failed', h('p', { class: 'warning-text' }, 'The previous files are in use.'), h('pre', null, inside.job.log));
  // A tree: component, then severity, then the findings, with what was acknowledged in a branch of its own.
  const known = (c, f) => d.acknowledged[`${c.name}|${f.id}`];
  const acknowledge = (c, ids, undo) => () => act(() => api('POST', '/vulnerabilities/acknowledge', { name: c.name, ids, undo }),
    undo ? 'Brought back.' : 'Acknowledged.');
  const rank = ['critical', 'high', 'medium', 'low', 'unrated'];
  const level = f => rank.includes(f.severity) ? f.severity : 'unrated';
  const leaf = (c, f) => {
    const ack = known(c, f);
    return h('div', { class: 'tree-leaf' },
      h('a', { href: f.url, target: '_blank', rel: 'noreferrer' }, f.id),
      h('span', null, f.summary, h('span', { class: 'muted' }, ` — ${f.fixed ? 'fixed in ' + f.fixed : 'no fix listed'}`),
        ack && h('span', { class: 'muted' }, `. ${level(f)}; acknowledged by ${ack.by}, ${new Date(ack.at).toLocaleDateString()}`)),
      button(ack ? 'Undo' : 'Acknowledge', acknowledge(c, [f.id], !!ack)));
  };
  const branches = affected.map(c => {
    const fresh = c.findings.filter(f => !known(c, f)), old = c.findings.filter(f => known(c, f));
    const counts = rank.map(r => [r, fresh.filter(f => level(f) === r)]).filter(([, list]) => list.length);
    return node(c.name, [h('strong', null, `${c.name} ${c.version}`), ' ',
      fresh.length ? h('span', { class: 'danger-text' }, counts.map(([r, list]) => `${list.length} ${r}`).join(', '))
        : h('span', { class: 'muted' }, 'all acknowledged'),
      old.length > 0 && fresh.length > 0 && h('span', { class: 'muted' }, ` (${old.length} acknowledged)`)],
      h('div', { class: 'tree-actions' }, ...remedy(c).filter(Boolean),
        fresh.length > 0 && button(`Acknowledge all ${fresh.length}`, () => {
          if (confirm(`Acknowledge all ${fresh.length} findings of ${c.name}? This stops the warnings; it does not fix them.`))
            acknowledge(c, fresh.map(f => f.id), false)();
        })),
      ...counts.map(([r, list]) => node(`${c.name}/${r}`, [`${r[0].toUpperCase()}${r.slice(1)} (${list.length})`], ...list.map(f => leaf(c, f)))),
      old.length > 0 && node(`${c.name}/acknowledged`, [h('span', { class: 'muted' }, `Acknowledged (${old.length})`)],
        h('div', { class: 'tree-actions' }, button('Undo all', acknowledge(c, old.map(f => f.id), true))),
        ...old.map(f => leaf(c, f))));
  });
  const found = affected.length > 0 && panel('Findings',
    h('p', { class: 'muted' }, 'Open a component to see its findings. Acknowledging one stops its warnings; it does not fix it. Anything published later warns again.'),
    h('div', { class: 'tree' }, ...branches));

  const check = h('input', { type: 'checkbox', checked: d.settings.check });
  const cveOrg = h('input', { type: 'checkbox', checked: d.settings.cveOrg });
  const patch = h('select', null, [['security', 'When it has a known vulnerability'], ['all', 'Whenever its maker releases a new version'], ['off', 'Never']]
    .map(([value, label]) => h('option', { value, selected: value === d.settings.patch }, label)));
  const settings = panel('Automatic checking and patching',
    !d.helper && h('p', { class: 'warning-text' }, 'Modules cannot be updated by themselves here: the module helper is not set up. Run the install script again to add it.'),
    form(() => act(() => api('PUT', '/vulnerabilities', { check: check.checked, patch: patch.value, cveOrg: cveOrg.checked }), 'Saved.'), 'Save',
      h('label', { class: 'check' }, check, ' Check every day'),
      h('label', { class: 'check' }, cveOrg, ' Also search the official CVE list (cve.org). The first time downloads about 700 MB.'),
      field('Update ClamAV and Spam Scanner by themselves', patch,
        'Only for modules installed from these pages or their install scripts. Mail waits while ClamAV is being replaced.')),
    h('p', { class: 'muted' }, 'A library, SQLite or the .NET runtime with a known fault can be updated from this page once its maker has released a newer package; it is downloaded from nuget.org and installed by the upgrade helper. Only names and version numbers are sent to osv.dev and nvd.nist.gov. The CVE list is downloaded from GitHub and searched here.'));

  const all = panel('Everything checked', table(['Component', 'Kind', 'Version', 'Newest', 'Result'], components.map(c => [
    c.name, kinds[c.kind], c.version, c.latest ?? '',
    h('span', { class: c.findings.length ? 'danger-text' : c.error ? 'warning-text' : 'ok-text' },
      c.findings.length ? `${c.findings.length} known` : c.error ?? 'None known')])));

  return [status, failure, found, settings, components.length > 0 && all].filter(Boolean);
}
