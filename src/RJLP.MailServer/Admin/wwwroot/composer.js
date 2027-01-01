// The webmail's message form: recipients, formatted text, attachments, the draft kept while writing, and
// sending now or later.
import { richEditor, addressField, quotation } from './compose.js';

const mentionsAttachment = /\battach(ed|ment|ments|ing)?\b/i;

// Builds the form for draft "d" once. "context" supplies: ui, me, senders (mailboxes that may be sent as),
// undoSeconds(), current(d) (is this draft still open), saved(oldId, newId), sent(result) and closed(oldId).
export function composer(context, d) {
  const { ui, me, senders } = context;
  const { h, api, act, button, field, input, select, readFile, size, say } = ui;

  // A forwarded message's files are taken from the mailbox it is in, so it is sent from there.
  const fixed = !!(d.forward || d.replyTo || d.draftId);
  // Each mailbox, and each of its aliases, written "number" or "number alias".
  const choices = senders.filter(m => !fixed || m.id === Number(d.from))
    .flatMap(m => [[String(m.id), m.email], ...(m.aliases ?? []).map(a => [`${m.id} ${a}`, a])]);
  const from = select(choices, d.alias ? `${d.from} ${d.alias}` : String(d.from));
  from.disabled = choices.length < 2;
  const fromId = () => Number(from.value.split(' ')[0]), fromAlias = () => from.value.split(' ')[1] ?? null;
  const to = addressField(ui, me.id, 'To', d.to, 'Start typing a name. Separate addresses with commas.');
  const cc = addressField(ui, me.id, 'Cc', d.cc), bcc = addressField(ui, me.id, 'Bcc', d.bcc);
  const subject = input(d.subject);
  const importance = select([['', 'Normal'], ['high', 'High'], ['low', 'Low']], d.importance ?? '');

  const receipt = h('input', { type: 'checkbox', checked: !!d.receipt });
  const delivered = h('input', { type: 'checkbox', checked: !!d.delivered });

  // ---- attachments ----
  // Files chosen, dropped or pasted and not yet held by the draft.
  let chosen = [];
  let draftId = d.draftId ?? null, attached = d.draftId ? d.carried : null, finished = false, saved = null, work = Promise.resolve();
  const removed = new Set();
  const picker = h('input', { type: 'file', multiple: true });
  const attachedList = h('div', { class: 'chips' });
  const chip = (text, label, remove) => h('span', { class: 'chip' }, text,
    remove && h('button', { type: 'button', ariaLabel: `Remove ${label}`, onclick: remove }, '×'));
  const drawAttached = () => attachedList.replaceChildren(
    ...(attached
      ? attached.filter(f => !removed.has(f.index)).map(f => chip(f.name, f.name, () => { removed.add(f.index); drawAttached(); }))
      : (d.carried ?? []).map(name => chip(name))),
    ...chosen.map(file => chip(`${file.name} (${size(file.size)})`, file.name, () => { chosen = chosen.filter(f => f !== file); drawAttached(); })));
  // Files too big to attach are stored on the server and go as a link in the text. Links belong to the writer.
  const linking = api('GET', `/users/${me.id}/files`).catch(() => ({ enabled: false }));
  const share = async file => {
    const limits = await linking;
    status.textContent = `Uploading ${file.name}…`;
    try {
      const response = await fetch(`/mail/api/users/${me.id}/files?${new URLSearchParams({ name: file.name })}`,
        { method: 'POST', headers: { 'X-Admin-Request': '1', 'Content-Type': 'application/octet-stream' }, body: file });
      const data = response.headers.get('content-type')?.includes('json') ? await response.json() : null;
      if (!response.ok) throw new Error(data?.error || `Request failed (${response.status})`);
      linked++;
      const link = h('a', null, data.name);
      link.setAttribute('href', data.url);
      const until = new Date(data.expires).toLocaleDateString();
      rich.insert(h('div', null, 'Download ', link, ` (${size(data.size)}, until ${until})`).outerHTML);
      // Plain text has no links, so the address itself has to be there.
      if (!rich.content().html?.includes(data.url) && !rich.content().text.includes(data.url))
        rich.insert(h('div', null, data.url).outerHTML);
      status.textContent = `${file.name} will go as a link that works for ${limits.days} days.`;
    } catch (error) {
      status.textContent = '';
      say(`${file.name}: ${error.message}`, true);
    }
  };
  let sharing = Promise.resolve(), linked = 0;
  const attach = async files => {
    const limits = await linking;
    const large = limits.enabled ? files.filter(f => f.size > limits.overMb * 1048576) : [];
    chosen.push(...files.filter(f => !large.includes(f)));
    drawAttached();
    for (const file of large) sharing = sharing.then(() => share(file));
  };
  picker.addEventListener('change', () => { attach([...picker.files]); picker.value = ''; });
  drawAttached();

  // ---- the text ----
  // A saved draft already has its signature; a new message gets the one chosen in settings.
  const signature = select([['', 'No signature']], '');
  const template = select([['', 'Insert a template…']], '');
  let snippets = [], company = null;
  const chosenSignature = () => signature.value === 'company' ? company.html : snippets.find(s => String(s.id) === signature.value)?.html ?? '';
  const loaded = api('GET', `/users/${me.id}/snippets`).then(found => {
    snippets = found.items;
    company = found.company;
    if (company) signature.append(h('option', { value: 'company' }, `${company.name} (company)`));
    for (const s of snippets) (s.kind === 'signature' ? signature : template).append(h('option', { value: String(s.id) }, s.name));
    const wanted = d.draftId ? 0 : d.replyTo || d.forward ? found.choice.reply : found.choice.new;
    const own = snippets.find(s => s.id === wanted && s.kind === 'signature');
    // Their own choice wins; otherwise the company's, on a message not yet started.
    if (own) signature.value = String(own.id);
    else if (company && !d.draftId && (company.onReplies || !(d.replyTo || d.forward))) signature.value = 'company';
    signature.hidden = !company && !snippets.some(s => s.kind === 'signature');
    template.hidden = !snippets.some(s => s.kind === 'template');
    return chosenSignature();
  }).catch(() => '');
  const rich = richEditor(ui, {
    initial: d.html ? '' : d.text, html: d.html, quoted: d.quote ? quotation(h, d.quote) : null, signature: loaded, attach
  });
  signature.addEventListener('change', () => rich.setSignature(chosenSignature()));
  template.addEventListener('change', () => {
    const chosenTemplate = snippets.find(s => String(s.id) === template.value);
    template.value = '';
    if (!chosenTemplate) return;
    if (!subject.value) subject.value = chosenTemplate.subject;
    rich.insert(chosenTemplate.html);
  });
  signature.setAttribute('aria-label', 'Signature');
  template.setAttribute('aria-label', 'Template');

  // ---- the draft ----
  const status = h('span', { class: 'muted', role: 'status' });
  const fields = () => ({ to: to.input.value, cc: cc.input.value, bcc: bcc.input.value, importance: importance.value,
    receipt: receipt.checked, delivered: delivered.checked, subject: subject.value, ...rich.content() });
  const snapshot = () => JSON.stringify([fields(), chosen.map(f => `${f.name}/${f.size}`), [...removed]]);
  const payload = async files => ({ ...fields(), from: fromAlias(), replyTo: d.replyTo ?? null, forward: d.forward ?? null, draft: draftId, remove: [...removed],
    attachments: await Promise.all(files.map(async f => ({ name: f.name, data: await readFile(f, true) }))) });

  // Drafts live in the owner's own mailbox, so there are none while writing as someone else.
  const save = asked => work = work.then(async () => {
    if (finished || fromId() !== me.id) {
      if (asked && !finished) status.textContent = 'Drafts are kept only for your own mailbox.';
      return;
    }
    const now = snapshot();
    if (!asked && now === saved) return;
    const files = [...chosen];
    const result = await api('POST', `/users/${me.id}/mail/draft`, await payload(files));
    context.saved(draftId, result.id);
    draftId = result.id;
    // The draft is in this mailbox now; another of its addresses may still be chosen.
    for (const option of from.querySelectorAll('option')) option.disabled = Number(option.value.split(' ')[0]) !== fromId();
    attached = result.attachments.filter(f => !f.inline);
    removed.clear();
    // Files now held by the draft must not be uploaded again.
    chosen = chosen.filter(f => !files.includes(f));
    drawAttached();
    saved = snapshot();
    status.textContent = `Draft saved ${new Date().toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' })}`;
  }).catch(error => { status.textContent = `Draft not saved: ${error.message}`; });

  // Nothing is saved until something is changed, so opening and closing a new message leaves nothing behind.
  loaded.then(() => setTimeout(() => { saved ??= snapshot(); }));
  const timer = setInterval(() => {
    if (!context.current(d)) return clearInterval(timer);
    if (saved !== null) save(false);
  }, 15000);

  // ---- sending ----
  const send = sendAt => {
    const files = attached ? attached.filter(f => !removed.has(f.index)).length : (d.carried ?? []).length;
    if (!files && !chosen.length && !linked && (mentionsAttachment.test(subject.value) || mentionsAttachment.test(rich.ownText())) &&
      !confirm('Your message mentions an attachment, but nothing is attached. Send it anyway?')) return;
    let result;
    act(async () => {
      finished = true;
      try {
        await sharing; // a large file must be in the text before it goes
        await work;
        result = await api('POST', `/users/${fromId()}/mail/send`,
          { ...await payload([...chosen]), sendAt: sendAt ?? null, delay: sendAt ? null : context.undoSeconds() });
      } catch (error) { finished = false; throw error; }
    }, '', false).then(() => { if (result) context.sent({ pending: result.pending, scheduled: !!sendAt, draftId }); });
  };

  const later = input('', { type: 'datetime-local' });
  later.setAttribute('aria-label', 'Send at');
  const scheduling = h('details', { class: 'later' }, h('summary', null, 'Send later'),
    h('div', { class: 'actions' }, later, button('Schedule', () => {
      const at = new Date(later.value);
      if (!later.value || at <= new Date()) return say('Choose a time in the future.', true);
      send(at.toISOString());
    }, 'primary')));

  const discard = () => {
    if (draftId && !confirm('Delete this draft?')) return;
    let gone = false;
    act(async () => {
      finished = true;
      try {
        await work;
        if (draftId) await api('POST', `/users/${me.id}/mail/messages/${draftId}`, { action: 'delete' });
        gone = true;
      } catch (error) { finished = false; throw error; }
    }, '', false).then(() => { if (gone) context.closed(draftId); });
  };

  // Keeps what was written before the form goes out of sight.
  d.flush = () => saved !== null && !finished ? save(false) : work;
  // Saves even if nothing was changed, for carrying on in another window. Returns the draft's number.
  d.keep = async () => { await save(true); return draftId; };
  d.dirty = () => saved !== null && snapshot() !== saved;
  d.title = () => subject.value.trim() || (d.draftId ? 'Draft' : 'New message');

  const form = h('form', { class: 'compose-form', onsubmit: e => { e.preventDefault(); send(); } },
    choices.length > 1 && field('From', from), to.node, cc.node, bcc.node, field('Subject', subject),
    h('div', { class: 'compose-options' }, field('Importance', importance), h('label', { class: 'check' }, receipt, 'Ask for a read receipt'), h('label', { class: 'check' }, delivered, 'Ask for a delivery receipt')),
    h('div', { class: 'picks' }, signature, template), rich.node,
    field('Attach files', picker, 'You can also drop files anywhere on this message.'), attachedList,
    h('div', { class: 'actions' }, h('button', { class: 'primary send', title: 'Send (Ctrl+Enter)' }, 'Send'), scheduling,
      button('Save draft', () => save(true), 'draft'), button('Discard', discard, 'danger'), status));
  const node = h('article', { class: 'composing' }, form);
  node.addEventListener('keydown', e => {
    if (e.key === 'Enter' && (e.ctrlKey || e.metaKey)) { e.preventDefault(); send(); }
  });
  node.addEventListener('dragover', e => { if (e.dataTransfer.types.includes('Files')) e.preventDefault(); });
  node.addEventListener('drop', e => {
    if (!e.dataTransfer.files.length) return;
    e.preventDefault();
    attach([...e.dataTransfer.files]);
  });
  return node;
}
