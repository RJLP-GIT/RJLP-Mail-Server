// Builds the three PDF documents in docs/pdf from the sources beside this file.
//   node build.mjs [user|admin|technical]
// Needs Microsoft Edge (Windows). The technical document is made from ../../../TECHNICAL.md, so it needs no
// editing of its own; the pictures come from screenshots.mjs.
import { spawn } from 'node:child_process';
import { readFileSync, writeFileSync, rmSync, mkdtempSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { fileURLToPath, pathToFileURL } from 'node:url';

const here = fileURLToPath(new URL('.', import.meta.url));
const read = name => readFileSync(here + name, 'utf8').replace(/\r\n/g, '\n');
const version = read('../../../src/RJLP.MailServer/RJLP.MailServer.csproj').match(/<Version>([^<]+)</)[1];
const date = new Date().toLocaleDateString('en-GB', { day: 'numeric', month: 'long', year: 'numeric' });

// ---- a Markdown converter for what these documents use ----
const escape = t => t.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;');
const slug = t => t.toLowerCase().replace(/[`*]/g, '').replace(/[^\p{L}\p{N}\- _]/gu, '').replace(/ /g, '-');
function inline(text) {
  const code = [];
  let t = text.replace(/`([^`]+)`/g, (_, c) => `\u0001${code.push(escape(c)) - 1}\u0001`);
  t = escape(t)
    .replace(/&lt;(https?:\/\/[^\s]+?)&gt;/g, '<a href="$1">$1</a>')
    .replace(/\[([^\]]+)\]\(([^)]+)\)/g, (_, label, to) => /^(#|https?:)/.test(to) ? `<a href="${to}">${label}</a>` : label)
    .replace(/\*\*(.+?)\*\*/g, '<strong>$1</strong>')
    .replace(/(^|[^\w*])\*(?!\s)([^*]+?)\*(?![\w*])/g, '$1<em>$2</em>');
  return t.replace(/\u0001(\d+)\u0001/g, (_, i) => `<code>${code[i]}</code>`);
}
const item = /^(\s*)([-*]|\d+\.)\s+(.*)$/;
const starts = line => /^(#{1,6} |```|\||>|<svg|!\[)/.test(line) || item.test(line);

function convert(source, headings) {
  const lines = source.split('\n'), out = [], used = new Map();
  for (let i = 0; i < lines.length;) {
    const line = lines[i];
    let m;
    if (!line.trim()) i++;
    else if (line.startsWith('```')) {
      const body = [];
      for (i++; i < lines.length && !lines[i].startsWith('```'); i++) body.push(lines[i]);
      i++;
      out.push(`<pre><code>${escape(body.join('\n'))}</code></pre>`);
    } else if (line.startsWith('<svg')) {
      const body = [];
      do body.push(lines[i]); while (!lines[i++].includes('</svg>'));
      out.push(`<div class="diagram">${body.join('\n')}</div>`);
    } else if ((m = line.match(/^(#{1,6}) (.*)$/))) {
      const level = m[1].length, text = m[2];
      let id = slug(text);
      const seen = used.get(id) ?? 0;
      used.set(id, seen + 1);
      if (seen) id += `-${seen}`;
      headings.push({ level, id, html: inline(text) });
      out.push(`<h${level} id="${id}">${inline(text)}</h${level}>`);
      i++;
    } else if ((m = line.match(/^!\[([^\]]*)\]\(([^)]+)\)(?:\{(\d+%)\})?$/))) {
      out.push(`<figure><img src="${pathToFileURL(here + m[2]).href}" alt="${escape(m[1])}"${m[3] ? ` style="width:${m[3]}"` : ''}><figcaption>${inline(m[1])}</figcaption></figure>`);
      i++;
    } else if (line.startsWith('|')) {
      const rows = [];
      for (; i < lines.length && lines[i].trim().startsWith('|'); i++)
        rows.push(lines[i].trim().slice(1, -1).split(/(?<!\\)\|/).map(c => c.trim().replace(/\\\|/g, '|')));
      const [head, , ...body] = rows;
      const row = (cells, tag) => `<tr>${cells.map(c => `<${tag}>${inline(c)}</${tag}>`).join('')}</tr>`;
      out.push(`<table>${head.some(Boolean) ? `<thead>${row(head, 'th')}</thead>` : ''}<tbody>${body.map(r => row(r, 'td')).join('')}</tbody></table>`);
    } else if (line.startsWith('>')) {
      const body = [];
      for (; i < lines.length && lines[i].startsWith('>'); i++) body.push(lines[i].replace(/^> ?/, ''));
      out.push(`<blockquote>${convert(body.join('\n'), [])}</blockquote>`);
    } else if (item.test(line)) {
      // A list runs until a line that is neither an item nor indented under one.
      const block = [];
      for (; i < lines.length; i++) {
        if (lines[i].trim() && (item.test(lines[i]) || /^\s/.test(lines[i]))) block.push(lines[i]);
        else if (!lines[i].trim() && /^(\s+\S|\s*([-*]|\d+\.)\s)/.test(lines[i + 1] ?? '')) block.push('');
        else break;
      }
      out.push(list(block));
    } else {
      const body = [line];
      for (i++; i < lines.length && lines[i].trim() && !starts(lines[i]); i++) body.push(lines[i]);
      out.push(`<p>${inline(body.join(' '))}</p>`);
    }
  }
  return out.join('\n');
}

function list(block) {
  const items = [];
  const [, indent, marker] = block[0].match(item);
  for (const line of block) {
    const m = line.match(item);
    if (m && m[1].length === indent.length) items.push({ first: m[3], rest: [], width: m[0].length - m[3].length });
    else items.at(-1).rest.push(line.slice(Math.min(items.at(-1).width, line.length - line.trimStart().length)));
  }
  const tag = /\d/.test(marker) ? 'ol' : 'ul';
  const start = tag === 'ol' && parseInt(marker) > 1 ? ` start="${parseInt(marker)}"` : '';
  return `<${tag}${start}>${items.map(({ first, rest }) => {
    // Wrapped lines belong to the item's own text; anything else under it is a block of its own.
    let n = 0;
    while (n < rest.length && rest[n].trim() && !starts(rest[n].trimStart())) n++;
    return `<li>${inline([first, ...rest.slice(0, n)].join(' '))}${n < rest.length ? convert(rest.slice(n).join('\n'), []) : ''}</li>`;
  }).join('')}</${tag}>`;
}

// ---- the documents ----
function technical() {
  // The technical reference, without its own title and contents, with the introduction in front of it.
  const reference = read('../../../TECHNICAL.md').replace(/^# .*\n/, '').replace(/\n## Contents\n[\s\S]*?(?=\n## )/, '\n');
  const before = reference.indexOf('\n## ');
  // The guides the reference points to follow it as appendices, their headings one level down.
  const appendices = [['high-availability', 'Appendix A: High availability'], ['outlook-desktop', 'Appendix B: Outlook for Windows'], ['emergency-recovery', 'Appendix C: Emergency recovery']];
  let text = read('technical-intro.md') + '\n# Reference\n\n' + reference.slice(before);
  for (const [name, title] of appendices) {
    const linked = new RegExp(`\\[[^\\]]*\\]\\(docs/${name}\\.md\\)`, 'g');
    text = text.replace(linked, title.split(':')[0]);
    text += `\n\n# ${title}\n\n` + read(`../../${name}.md`).replace(/^# .*\n/, '');
  }
  return text.replaceAll('[HTTP API](docs/api.md)', 'HTTP API (docs/api.md in the project)');
}
const documents = {
  user: { title: 'User Guide', about: 'Mail, calendar and contacts on your phone, in Outlook and in the browser', file: 'RJLP-Mail-Server-User-Guide', source: () => read('user-guide.md'), depth: 2 },
  admin: { title: 'Administration Guide', about: 'Installing, going live and looking after the server', file: 'RJLP-Mail-Server-Administration-Guide', source: () => read('admin-guide.md'), depth: 2 },
  technical: { title: 'Server Technical Document', about: 'Architecture, protocols, configuration, security and recovery', file: 'RJLP-Mail-Server-Technical-Document', source: technical, depth: 2 }
};

function page({ title, about, source, depth }) {
  const headings = [];
  const body = convert(source(), headings);
  const contents = headings.filter(h => h.level <= depth).map(h => `<li class="l${h.level}"><a href="#${h.id}">${h.html}</a></li>`).join('');
  return `<!doctype html><html lang="en"><head><meta charset="utf-8"><title>RJLP-Mail Server ${title}</title><style>
@page { size: A4; margin: 18mm 17mm 20mm;
  @bottom-left { content: "RJLP-Mail Server ${version}  ·  ${title}"; font: 8.5pt "Segoe UI", sans-serif; color: #777; }
  @bottom-right { content: counter(page); font: 8.5pt "Segoe UI", sans-serif; color: #777; } }
@page :first { margin: 0; @bottom-left { content: none; } @bottom-right { content: none; } }
* { box-sizing: border-box; -webkit-print-color-adjust: exact; print-color-adjust: exact; }
body { margin: 0; font: 10.5pt/1.5 "Segoe UI", sans-serif; color: #1b1b1b; }
.cover { height: 297mm; display: flex; flex-direction: column; break-after: page; }
.cover .band { background: #0072c6; color: #fff; padding: 70mm 22mm 24mm; }
.cover h1 { font-size: 34pt; line-height: 1.15; margin: 0 0 4mm; font-weight: 600; border: 0; color: #fff; break-before: auto; padding: 0; }
.cover .product { font-size: 14pt; margin: 0 0 10mm; opacity: .9; }
.cover .about { font-size: 13pt; margin: 0; }
.cover .foot { margin-top: auto; padding: 0 22mm 20mm; color: #555; font-size: 10pt; }
.contents { break-after: page; }
.contents h2 { margin-top: 0; }
.contents ul { list-style: none; padding: 0; margin: 0; }
.contents a { color: inherit; text-decoration: none; }
.contents .l1 { font-weight: 600; margin-top: 3mm; color: #0072c6; }
.contents .l2 { padding-left: 6mm; line-height: 1.6; }
h1 { font-size: 20pt; font-weight: 600; color: #0072c6; border-bottom: 2px solid #0072c6; padding-bottom: 2mm; margin: 0 0 5mm; break-before: page; break-after: avoid; }
h2 { font-size: 14pt; font-weight: 600; margin: 7mm 0 3mm; break-after: avoid; }
h3 { font-size: 11.5pt; font-weight: 600; margin: 5mm 0 2mm; break-after: avoid; }
p, li { orphans: 3; widows: 3; }
p { margin: 0 0 3mm; }
ul, ol { margin: 0 0 3mm; padding-left: 6mm; }
li { margin-bottom: 1mm; }
a { color: #0072c6; text-decoration: none; }
code { font-family: Consolas, monospace; font-size: 9.5pt; background: #f2f2f2; border-radius: 2px; padding: 0 2px; overflow-wrap: anywhere; }
pre { background: #f5f5f5; border-left: 3px solid #0072c6; padding: 3mm 4mm; margin: 0 0 4mm; break-inside: avoid; white-space: pre-wrap; overflow-wrap: anywhere; }
pre code { background: none; padding: 0; font-size: 8.8pt; }
table { width: 100%; border-collapse: collapse; margin: 0 0 4mm; font-size: 9.5pt; }
th, td { border: 1px solid #d5d5d5; padding: 1.4mm 2.4mm; text-align: left; vertical-align: top; }
th { background: #eef5fc; font-weight: 600; }
tr { break-inside: avoid; }
thead { display: table-header-group; }
blockquote { margin: 0 0 4mm; padding: 3mm 4mm 0.1mm; background: #fff8e5; border-left: 3px solid #d89b00; break-inside: avoid; }
figure { margin: 2mm 0 5mm; text-align: center; break-inside: avoid; }
figure img { max-width: 100%; max-height: 98mm; border: 1px solid #ccc; }
figcaption { font-size: 8.5pt; color: #666; margin-top: 1mm; }
.diagram { margin: 2mm 0 5mm; break-inside: avoid; }
.diagram svg { width: 100%; height: auto; }
</style></head><body>
<section class="cover"><div class="band"><p class="product">RJLP-Mail Server</p><h1>${title}</h1><p class="about">${about}</p></div>
<div class="foot">Version ${version} · ${date}<br>Copyright © 2026 Ryan L. Free software under the GNU General Public License, version 2 or later.<br>Exchange ActiveSync is a Microsoft technology; this project is independent and not endorsed by Microsoft.</div></section>
<nav class="contents"><h2>Contents</h2><ul>${contents}</ul></nav>
${body}
</body></html>`;
}

// ---- printing ----
const sleep = ms => new Promise(r => setTimeout(r, ms));
const scratch = mkdtempSync(`${tmpdir()}/rjlp-docs-`);
const port = 19340;
const edge = spawn('C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe', ['--headless=new', `--remote-debugging-port=${port}`,
  `--user-data-dir=${scratch}/edge`, '--no-first-run', '--allow-file-access-from-files', 'about:blank'], { stdio: 'ignore' });
try {
  let tab;
  for (let i = 0; i < 80 && !tab; i++) { await sleep(200); tab = (await fetch(`http://127.0.0.1:${port}/json`).then(r => r.json()).catch(() => [])).find(t => t.type === 'page'); }
  const socket = new WebSocket(tab.webSocketDebuggerUrl);
  await new Promise(r => socket.onopen = r);
  const waiting = new Map(); let next = 1;
  socket.onmessage = e => { const m = JSON.parse(e.data); waiting.get(m.id)?.(m); waiting.delete(m.id); };
  const cdp = (method, params = {}) => new Promise((resolve, reject) => { const id = next++; waiting.set(id, m => m.error ? reject(new Error(m.error.message)) : resolve(m.result)); socket.send(JSON.stringify({ id, method, params })); });
  await cdp('Page.enable');
  const wanted = process.argv[2] ? [process.argv[2]] : Object.keys(documents);
  for (const name of wanted) {
    const document = documents[name];
    const html = `${scratch}/${name}.html`;
    writeFileSync(html, page(document));
    await cdp('Page.navigate', { url: pathToFileURL(html).href });
    await sleep(500);
    const { result } = await cdp('Runtime.evaluate', { awaitPromise: true, returnByValue: true, expression:
      `new Promise(r => { const done = () => r({ missing: [...document.images].filter(i => !i.naturalWidth).map(i => i.alt),
        broken: [...document.querySelectorAll('a[href^="#"]')].map(a => a.getAttribute('href').slice(1)).filter(id => !document.getElementById(id)) });
        document.readyState === 'complete' ? done() : addEventListener('load', done); })` });
    if (result.value.missing.length || result.value.broken.length) console.log(name, 'problems:', JSON.stringify(result.value));
    const { data } = await cdp('Page.printToPDF', { preferCSSPageSize: true, printBackground: true, generateDocumentOutline: true, generateTaggedPDF: true, transferMode: 'ReturnAsBase64' });
    const pdf = Buffer.from(data, 'base64');
    writeFileSync(`${here}../${document.file}.pdf`, pdf);
    console.log(`${document.file}.pdf  ${(pdf.length / 1024 / 1024).toFixed(1)} MB  ${(pdf.toString('latin1').match(/\/Type\s*\/Page\b/g) ?? []).length} pages`);
  }
  await cdp('Browser.close').catch(() => {});
} finally {
  edge.kill();
  await sleep(800);
  try { rmSync(scratch, { recursive: true, force: true }); } catch { /* Edge may still hold a file */ }
  setTimeout(() => process.exit(), 200);
}
