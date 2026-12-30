// Writing mail: address boxes that suggest contacts, and the formatted editor used for messages and signatures.
//
// The page's content security policy forbids style attributes, so formatting uses presentational elements and
// attributes only. Anything loaded into the editor is rebuilt from a list of allowed elements first: a signature
// is written by a mailbox owner but may be shown to an administrator.

const fonts = ['Arial', 'Calibri', 'Courier New', 'Georgia', 'Segoe UI', 'Tahoma', 'Times New Roman', 'Verdana'];
const sizes = [['1', 'Very small'], ['2', 'Small'], ['3', 'Normal'], ['4', 'Large'], ['5', 'Larger'], ['6', 'Huge']];
const maxImage = 2 * 1024 * 1024;

const allowed = {
  div: ['align'], p: ['align'], h1: ['align'], h2: ['align'], h3: ['align'], blockquote: [], pre: [], br: [], hr: [], span: [],
  b: [], strong: [], i: [], em: [], u: [], s: [], strike: [], sub: [], sup: [], font: ['face', 'size', 'color'], a: ['href'],
  ul: [], ol: [], li: ['align'], img: ['src', 'alt', 'width', 'height'],
  table: ['border', 'cellpadding', 'cellspacing', 'width', 'align', 'bgcolor'], thead: [], tbody: [], tr: ['bgcolor'],
  td: ['colspan', 'rowspan', 'width', 'align', 'valign', 'bgcolor'], th: ['colspan', 'rowspan', 'width', 'align', 'valign', 'bgcolor']
};
const discarded = ['script', 'style', 'template', 'iframe', 'object', 'embed', 'svg', 'math', 'head', 'title'];
const acceptable = {
  href: value => /^(https?:|mailto:)/i.test(value),
  src: value => /^data:image\/(png|jpeg|gif);base64,[a-z0-9+/=]+$/i.test(value)
};

// "#rrggbb" from the ways mail programs write a colour, or null for anything else.
function colour(value) {
  const text = (value ?? '').trim().toLowerCase();
  if (/^#[0-9a-f]{6}$/.test(text) || /^[a-z]{3,20}$/.test(text) && text !== 'inherit' && text !== 'transparent') return text;
  const short = /^#([0-9a-f])([0-9a-f])([0-9a-f])$/.exec(text);
  if (short) return `#${short[1]}${short[1]}${short[2]}${short[2]}${short[3]}${short[3]}`;
  const parts = /^rgb\(\s*(\d{1,3})\s*,\s*(\d{1,3})\s*,\s*(\d{1,3})\s*\)$/.exec(text);
  return parts ? '#' + parts.slice(1).map(n => Math.min(255, +n).toString(16).padStart(2, '0')).join('') : null;
}

// The nearest of the seven sizes a font element has, for a size in points or pixels; "3" is normal.
function fontSize(value) {
  const match = /^([\d.]+)(px|pt)$/i.exec(value ?? '');
  if (!match) return null;
  const px = match[2].toLowerCase() === 'pt' ? match[1] * 4 / 3 : Number(match[1]);
  const size = px <= 11 ? '1' : px <= 13 ? '2' : px <= 17 ? '3' : px <= 21 ? '4' : px <= 28 ? '5' : '6';
  return size === '3' ? null : size;
}

// Keeps the look of someone else's layout by turning their inline styles into the elements allowed here.
function restyle(node, element) {
  const style = {};
  for (const part of (node.getAttribute('data-style') ?? '').split(';')) {
    const at = part.indexOf(':');
    if (at > 0) style[part.slice(0, at).trim().toLowerCase()] = part.slice(at + 1).replace(/!important/i, '').trim();
  }
  const align = /^(left|center|right)$/i.exec(style['text-align'] ?? '')?.[1];
  if (align && allowed[element.localName].includes('align')) element.setAttribute('align', align.toLowerCase());
  const back = colour(style['background-color'] ?? style.background);
  if (back && allowed[element.localName].includes('bgcolor')) element.setAttribute('bgcolor', back);
  const width = /^(\d{1,4})(px|%)$/i.exec(style.width ?? '');
  if (width && allowed[element.localName].includes('width')) element.setAttribute('width', width[2] === '%' ? `${width[1]}%` : width[1]);
  if (element.localName === 'img' || ['table', 'tbody', 'thead', 'tr', 'ul', 'ol'].includes(element.localName)) return element;

  // Wraps what will be inside the element, innermost last.
  let inner = element;
  const wrap = (name, attributes = {}) => {
    const added = document.createElement(name);
    for (const [key, value] of Object.entries(attributes)) added.setAttribute(key, value);
    inner.append(added);
    inner = added;
  };
  const text = colour(style.color), face = style['font-family']?.split(',')[0].replace(/["']/g, '').trim();
  const size = fontSize(style['font-size']);
  if (text || face || size) wrap('font', { ...(text ? { color: text } : {}), ...(face ? { face } : {}), ...(size ? { size } : {}) });
  if (/^(bold|bolder|[6-9]00)$/i.test(style['font-weight'] ?? '')) wrap('b');
  if (/italic/i.test(style['font-style'] ?? '')) wrap('i');
  if (/underline/i.test(style['text-decoration'] ?? '')) wrap('u');
  return inner;
}

// A copy of some HTML holding only what is allowed. Parsing this way runs nothing and loads nothing.
// With "styles", common inline styles are kept too, and a picture that is not carried in the page leaves its
// description behind.
export function clean(html, { styles = false } = {}) {
  // Style attributes are renamed before parsing: the page's security policy would report each one as blocked.
  const inert = (html ?? '').replace(/<style\b[\s\S]*?<\/style>/gi, '')
    .replace(/<[a-z][^>]*>/gi, tag => tag.replace(/(\s)style(\s*=)/gi, '$1data-style$2'));
  const source = new DOMParser().parseFromString(inert, 'text/html').body;
  const copy = (from, to) => {
    for (const node of from.childNodes) {
      if (node.nodeType === Node.TEXT_NODE) to.append(node.textContent);
      if (node.nodeType !== Node.ELEMENT_NODE) continue;
      const name = node.localName;
      if (discarded.includes(name)) continue;
      if (!Object.hasOwn(allowed, name)) { copy(node, to); continue; }
      const element = document.createElement(name);
      for (const attribute of allowed[name]) {
        const value = node.getAttribute(attribute);
        if (value != null && (acceptable[attribute]?.(value) ?? true)) element.setAttribute(attribute, value);
      }
      if (name === 'img' && !element.hasAttribute('src')) {
        if (styles && node.getAttribute('alt')) to.append(`[${node.getAttribute('alt')}]`);
        continue;
      }
      copy(node, styles ? restyle(node, element) : element);
      to.append(element);
    }
  };
  const result = document.createElement('div');
  copy(source, result);
  return result;
}

const lines = (h, text) => (text ?? '').split('\n').map(line => h('div', null, line || h('br')));

// The message being answered or forwarded, as it appears below the reply: who wrote it, then its own layout.
export function quotation(h, { head, html, text, forward }) {
  const content = html ? [...clean(html, { styles: true }).childNodes] : lines(h, text);
  return h('div', null, head.map(line => h('div', null, line)), forward ? [h('div', null, h('br')), content] : h('blockquote', null, content));
}

// An editor for formatted text. "initial" is plain text; "html" is formatted text (such as a stored signature);
// "quoted" is the message being answered; "signature" resolves to HTML to add above it. "attach" is given files
// that are dropped or pasted and do not belong in the text.
export function richEditor(ui, { initial = '', html = null, quoted = null, signature = null, attach = null, rows = 14 } = {}) {
  const { h, button, say } = ui;
  const editor = h('div', { class: 'editor', contentEditable: 'true', role: 'textbox', ariaMultiLine: 'true', ariaLabel: 'Message text' });
  if (html) editor.append(...clean(html).childNodes);
  else {
    if (initial) editor.append(...lines(h, initial));
    else editor.append(h('div', null, h('br')));
    if (quoted) editor.append(h('div', null, h('br')), quoted);
  }

  // The signature is kept in one block, so that choosing another replaces it.
  let block = null;
  const setSignature = value => {
    const next = value ? h('div', null, h('div', null, h('br')), [...clean(value).childNodes]) : null;
    if (block?.parentNode === editor) { if (next) block.replaceWith(next); else block.remove(); }
    else if (next) editor.insertBefore(next, quoted?.parentNode === editor ? quoted : null);
    block = next;
  };
  signature?.then(value => { if (value) setSignature(value); }).catch(() => {});

  // Choosing from a list or a colour picker takes the selection away, so the last one in the editor is kept.
  let saved = null;
  const remember = () => {
    const selection = getSelection();
    if (selection.rangeCount && editor.contains(selection.anchorNode)) saved = selection.getRangeAt(0).cloneRange();
  };
  for (const name of ['keyup', 'mouseup', 'input', 'blur']) editor.addEventListener(name, remember);
  const restore = () => {
    editor.focus();
    if (!saved || !editor.contains(saved.startContainer)) return;
    getSelection().removeAllRanges();
    getSelection().addRange(saved);
  };
  const run = (command, value) => {
    restore();
    document.execCommand('styleWithCSS', false, false);
    document.execCommand(command, false, value);
    remember();
  };
  const inside = selector => {
    let node = getSelection().anchorNode;
    if (node?.nodeType !== Node.ELEMENT_NODE) node = node?.parentElement;
    const found = node?.closest(selector);
    return found && found !== editor && editor.contains(found) ? found : null;
  };

  const isPicture = file => /^image\/(png|jpeg|gif)$/.test(file.type) && file.size <= maxImage;
  const addPicture = file => {
    const reader = new FileReader();
    reader.onload = () => {
      if (!acceptable.src(reader.result)) return say('That is not a PNG, JPEG or GIF picture.', true);
      const image = h('img', { alt: file.name });
      image.setAttribute('src', reader.result);
      run('insertHTML', image.outerHTML);
    };
    reader.readAsDataURL(file);
  };
  // Pictures go into the text; anything else is attached.
  const take = files => {
    const others = files.filter(file => !isPicture(file));
    files.filter(isPicture).forEach(addPicture);
    if (!others.length) return;
    if (attach) attach(others);
    else say('Only PNG, JPEG or GIF pictures up to 2 MB can be put in the text.', true);
  };

  editor.addEventListener('paste', e => {
    e.preventDefault();
    const files = [...e.clipboardData.files];
    // Spreadsheets and word processors offer a picture of the copied text as well; the text is what is wanted.
    const text = e.clipboardData.getData('text/plain');
    if (files.length && !text) take(files);
    else document.execCommand('insertText', false, text);
  });
  // Web content dropped in would bypass the checks above, so only files are accepted.
  editor.addEventListener('dragover', e => e.preventDefault());
  editor.addEventListener('drop', e => {
    e.preventDefault();
    e.stopPropagation();
    if (!e.dataTransfer.files.length) return;
    const point = document.caretRangeFromPoint?.(e.clientX, e.clientY);
    if (point && editor.contains(point.startContainer)) saved = point;
    take([...e.dataTransfer.files]);
  });

  // Buttons must not take the selection from the editor when pressed.
  const tool = (label, work, title) => {
    const node = button(label, work);
    node.title = title ?? label;
    node.addEventListener('mousedown', e => e.preventDefault());
    return node;
  };
  const choose = (label, options, work) => {
    const node = h('select', { ariaLabel: label, title: label },
      h('option', { value: '' }, label), options.map(([value, text]) => h('option', { value }, text)));
    node.addEventListener('change', () => { if (node.value) work(node.value); node.value = ''; });
    return node;
  };
  const color = h('input', { type: 'color', title: 'Text colour', ariaLabel: 'Text colour', value: '#1f4e9a' });
  color.addEventListener('change', () => run('foreColor', color.value));

  const align = side => {
    restore();
    let block = inside('div,p,li,td,th,h1,h2,h3');
    if (!block) { document.execCommand('formatBlock', false, 'div'); block = inside('div,p,li,td,th,h1,h2,h3'); }
    block?.setAttribute('align', side);
  };
  const link = () => {
    const address = prompt('Link address (https:// or mailto:)') ?? '';
    if (!acceptable.href(address)) { if (address) say('A link must start with https://, http:// or mailto:.', true); return; }
    restore();
    if (getSelection().isCollapsed) run('insertHTML', h('a', { href: address }, address).outerHTML);
    else run('createLink', address);
  };

  const cell = () => h('td', null, h('br'));
  const addTable = () => {
    const answer = prompt('Table size: rows x columns', '3x3');
    if (!answer) return;
    const size = /^\s*(\d{1,2})\s*[x×*,]\s*(\d{1,2})\s*$/i.exec(answer);
    if (!size || !+size[1] || !+size[2] || +size[1] > 50 || +size[2] > 20) { say('Enter a size such as 3x4, up to 50 rows and 20 columns.', true); return; }
    const table = h('table', null, h('tbody', null, Array.from({ length: +size[1] }, () => h('tr', null, Array.from({ length: +size[2] }, cell)))));
    table.setAttribute('border', '1');
    table.setAttribute('cellpadding', '6');
    table.setAttribute('cellspacing', '0');
    run('insertHTML', table.outerHTML + '<div><br></div>');
  };
  const addRow = () => {
    const row = inside('tr');
    if (row) row.after(h('tr', null, Array.from({ length: row.cells.length }, cell)));
    else say('Put the cursor in a table first.', true);
  };
  const addColumn = () => {
    const current = inside('td,th');
    if (!current) return say('Put the cursor in a table first.', true);
    const index = current.cellIndex;
    for (const row of current.closest('table').rows) (row.cells[index] ?? row.cells[row.cells.length - 1]).after(cell());
  };
  const removeRow = () => {
    const row = inside('tr');
    if (!row) return say('Put the cursor in a table first.', true);
    const table = row.closest('table');
    row.remove();
    if (!table.rows.length) table.remove();
  };
  const removeColumn = () => {
    const current = inside('td,th');
    if (!current) return say('Put the cursor in a table first.', true);
    const table = current.closest('table'), index = current.cellIndex;
    for (const row of [...table.rows]) row.cells[index]?.remove();
    if (![...table.rows].some(row => row.cells.length)) table.remove();
  };

  const picture = h('input', { type: 'file', accept: 'image/png,image/jpeg,image/gif', hidden: true });
  picture.addEventListener('change', () => {
    const file = picture.files[0];
    picture.value = '';
    if (!file) return;
    if (file.size > maxImage) return say('Pictures in the text are limited to 2 MB. Attach larger ones instead.', true);
    addPicture(file);
  });

  const group = (...children) => h('span', { class: 'tool-group' }, children);
  const tools = h('div', { class: 'toolbar', role: 'toolbar', ariaLabel: 'Formatting' },
    group(choose('Font', fonts.map(f => [f, f]), v => run('fontName', v)), choose('Size', sizes, v => run('fontSize', v)),
      choose('Style', [['div', 'Normal'], ['h1', 'Heading 1'], ['h2', 'Heading 2'], ['h3', 'Heading 3'], ['blockquote', 'Quote'], ['pre', 'Fixed width']],
        v => run('formatBlock', v))),
    group(tool('B', () => run('bold'), 'Bold (Ctrl+B)'), tool('I', () => run('italic'), 'Italic (Ctrl+I)'),
      tool('U', () => run('underline'), 'Underline (Ctrl+U)'), tool('S', () => run('strikeThrough'), 'Strikethrough'), color),
    group(tool('• List', () => run('insertUnorderedList'), 'Bulleted list'), tool('1. List', () => run('insertOrderedList'), 'Numbered list'),
      tool('Left', () => align('left'), 'Align left'), tool('Centre', () => align('center'), 'Align centre'),
      tool('Right', () => align('right'), 'Align right')),
    group(tool('Link', link, 'Insert link'), tool('Picture', () => picture.click(), 'Insert picture'),
      tool('Line', () => run('insertHorizontalRule'), 'Horizontal line'),
      choose('Table', [['new', 'Insert table…'], ['row', 'Add row below'], ['column', 'Add column to the right'], ['norow', 'Delete row'],
        ['nocolumn', 'Delete column']], v => { restore(); ({ new: addTable, row: addRow, column: addColumn, norow: removeRow, nocolumn: removeColumn })[v](); })),
    group(tool('Clear', () => { run('removeFormat'); run('unlink'); }, 'Clear formatting'), tool('Undo', () => run('undo')), tool('Redo', () => run('redo'))),
    picture);

  const plain = h('textarea', { rows, ariaLabel: 'Message text', hidden: true });
  const formatted = h('div', null, tools, editor);
  const toggle = button('Plain text', () => {
    if (formatted.hidden) {
      editor.replaceChildren(...lines(h, plain.value));
    } else {
      if (editor.querySelector('b,i,u,s,strike,font,table,img,a,ul,ol,h1,h2,h3') && !confirm('Formatting and pictures will be lost. Continue?')) return;
      plain.value = editor.innerText;
    }
    formatted.hidden = !formatted.hidden;
    plain.hidden = !plain.hidden;
    toggle.textContent = formatted.hidden ? 'Formatted text' : 'Plain text';
  });

  return {
    node: h('div', { class: 'compose-body' }, formatted, plain, toggle),
    content: () => {
      if (formatted.hidden) return { text: plain.value };
      const result = clean(editor.innerHTML);
      return { text: editor.innerText, html: result.innerHTML };
    },
    setSignature: value => {
      if (formatted.hidden) say('Switch to formatted text to change the signature.', true);
      else setSignature(value);
    },
    // Puts a saved reply where the cursor is.
    insert: value => {
      if (formatted.hidden) { plain.value = clean(value).textContent + plain.value; return; }
      if (!saved) { editor.prepend(...clean(value).childNodes); return; }
      run('insertHTML', clean(value).innerHTML);
    },
    // What the writer typed: not the signature, and not the message being answered.
    ownText: () => {
      if (formatted.hidden) return plain.value.split('\n').filter(line => !line.startsWith('>')).join('\n').split(/^-{5,} ?Forwarded/m)[0];
      const skip = new Set([block, quoted]);
      const read = node => node.nodeType === Node.TEXT_NODE ? node.textContent
        : skip.has(node) || node.localName === 'blockquote' ? '' : [...node.childNodes].map(read).join(' ');
      return read(editor).split(/-{5,} ?Forwarded/)[0];
    },
    focus: () => editor.focus(),
    // For storing a signature: nothing at all if the editor holds only blank lines.
    html: () => editor.innerText.trim() || editor.querySelector('img,table,hr') ? clean(editor.innerHTML).innerHTML : ''
  };
}

// Where the address being typed starts: after the last comma or semicolon that is not inside a quoted name.
function lastAddress(value) {
  let quoted = false, start = 0;
  for (let i = 0; i < value.length; i++) {
    if (value[i] === '"') quoted = !quoted;
    else if (!quoted && (value[i] === ',' || value[i] === ';')) start = i + 1;
  }
  return start;
}

// An address box for several recipients that suggests contacts, mailboxes and lists while one is typed.
export function addressField(ui, userId, label, value, help) {
  const { h, api, input, field } = ui;
  const box = input(value, { type: 'text', autocomplete: 'off' });
  const list = h('div', { class: 'completions', role: 'listbox', hidden: true });
  let found = [], active = 0, timer, latest = 0;

  const close = () => { clearTimeout(timer); latest++; found = []; list.hidden = true; list.replaceChildren(); };
  const pick = choice => {
    const start = lastAddress(box.value);
    box.value = `${box.value.slice(0, start)}${start ? ' ' : ''}${choice.value}, `;
    close();
    box.focus();
  };
  const draw = () => {
    list.replaceChildren(...found.map((f, i) => h('button', {
      type: 'button', role: 'option', ariaSelected: String(i === active), tabIndex: -1,
      onmousedown: e => e.preventDefault(), onclick: () => pick(f)
    }, h('strong', null, f.name || f.address), f.name && h('small', null, f.role ? `${f.address} · ${f.role}` : f.address))));
    list.hidden = !found.length;
  };
  box.addEventListener('input', () => {
    close();
    const text = box.value.slice(lastAddress(box.value)).trim();
    if (!text) return;
    const mine = latest;
    timer = setTimeout(async () => {
      const result = await api('GET', `/users/${userId}/addresses?q=${encodeURIComponent(text)}`).catch(() => []);
      if (mine !== latest) return;
      found = result;
      active = 0;
      draw();
    }, 150);
  });
  box.addEventListener('keydown', e => {
    if (!found.length) return;
    if (e.key === 'ArrowDown' || e.key === 'ArrowUp') active = (active + (e.key === 'ArrowDown' ? 1 : found.length - 1)) % found.length;
    else if (e.key === 'Enter' || e.key === 'Tab') pick(found[active]);
    else if (e.key === 'Escape') close();
    else return;
    e.preventDefault();
    if (found.length) draw();
  });
  box.addEventListener('blur', close);
  return { node: h('div', { class: 'address' }, field(label, box, help), list), input: box };
}
