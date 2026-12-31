import { readFileSync, writeFileSync } from 'fs';
const raw = readFileSync('CHANGELOG.md', 'utf8'); const s = raw.replace(/\r\n/g, '\n');
const a = s.indexOf('## 2.0.1\n'), b = s.indexOf('## 2.0.0\n'), c = s.indexOf('## 1.1.4\n');
if (a < 0 || b < a || c < b) throw new Error('unexpected layout');
let now = s.slice(a, b), before = s.slice(b, c);
const cut = (text, from, to) => { const i = text.indexOf(from), j = text.indexOf(to, i + from.length); if (i < 0) throw new Error('missing ' + from); return text.slice(i, j < 0 ? undefined : j); };
const going = cut(before, '**Going back to 1.x:**', '### Sites');
let features = before.slice(before.indexOf('### Sites'));
const untested = features.indexOf('### Not yet tested'); if (untested >= 0) features = features.slice(0, untested);
now = now.replace('Sites, encryption and backups are described under 2.0.0.\n', going.trimEnd() + '\n')
  .replace('Fixes for upgrading from 1.x, and more colour. Use this instead of 2.0.0.',
    'Several mail domains on one server, each kept completely apart, with encrypted databases, more colour and a\nreliable upgrade from 1.x. Replaces 2.0.0.\n\n**Confirmed working:** upgrading from 1.x, upgrading a Docker installation, and new installations.');
now = now.trimEnd() + '\n\n' + features.trimEnd() + '\n\n';
const old = '## 2.0.0\n\nWithdrawn: upgrading from 1.x could fail. Use 2.0.1, which includes everything that was in this version.\n\n';
const out = s.slice(0, a) + now + old + s.slice(c);
writeFileSync('CHANGELOG.md', raw.includes('\r\n') ? out.replace(/\n/g, '\r\n') : out);
