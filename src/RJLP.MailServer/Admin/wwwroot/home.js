// The Home page's control panel: every page the signed-in administrator may open, as icons in groups,
// with a box that narrows them to what is being looked for.
import { h, input } from './ui.js';
import { icon } from './frame.js';

// groups: [title, drawing, [{ title, about, drawing, words, open }]]. "words" is more that a tile can be found by.
export function tiles(groups) {
  const find = input('', { type: 'search', class: 'tile-find', placeholder: 'Find a page or setting', ariaLabel: 'Find a page or setting' });
  const none = h('p', { class: 'muted' }, 'Nothing matches.');
  none.hidden = true;
  const cards = groups.map(([title, drawing, entries]) => {
    const items = entries.map(entry => ({
      text: [title, entry.title, entry.about, ...entry.words].join(' ').toLowerCase(),
      node: h('button', { type: 'button', class: 'tile', onclick: entry.open }, icon(entry.drawing),
        h('span', null, h('b', null, entry.title), h('small', null, entry.about)))
    }));
    return { items, node: h('section', { class: 'tile-group' }, h('h2', null, icon(drawing), title),
      h('div', { class: 'tiles' }, items.map(item => item.node))) };
  });
  find.addEventListener('input', () => {
    const words = find.value.toLowerCase().split(/\s+/).filter(Boolean);
    for (const card of cards) {
      for (const item of card.items) item.node.hidden = !words.every(word => item.text.includes(word));
      card.node.hidden = card.items.every(item => item.node.hidden);
    }
    none.hidden = !cards.every(card => card.node.hidden);
  });
  find.addEventListener('keydown', e => {
    if (e.key !== 'Enter') return;
    cards.flatMap(card => card.items).find(item => !item.node.hidden)?.node.click();
  });
  return [find, none, ...cards.map(card => card.node)];
}
