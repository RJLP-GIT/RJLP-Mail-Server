// The calendar as a month, a week or a day, used by the administration pages and webmail.
import { monthView, occursOn, blank } from './mailbox.js';

let view = 'month';        // 'month', 'week' or 'day'
let shown = new Date();    // a day in the week or day on screen

const hourHeight = 40;     // pixels an hour takes in the week and day views
const startOfDay = d => new Date(d.getFullYear(), d.getMonth(), d.getDate());
const plusDays = (d, n) => new Date(d.getFullYear(), d.getMonth(), d.getDate() + n);
const clock = d => d.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' });

// "open" is called with an item that is clicked, or with { id: null, data: { start, end } } for an empty time.
export function calendarView(ui, items, open, redraw, itemMenu) {
  const { h, button, panel } = ui;
  const choose = (name, label) => {
    const node = button(label, () => { view = name; redraw(); }, view === name ? 'primary' : null);
    node.ariaPressed = String(view === name);
    return node;
  };
  const switcher = h('div', { class: 'actions calendar-views' }, choose('day', 'Day'), choose('week', 'Week'), choose('month', 'Month'));
  if (view === 'month') return h('div', null, switcher, monthView(ui, items, open, redraw, itemMenu));

  const first = view === 'day' ? startOfDay(shown) : plusDays(shown, -((shown.getDay() + 6) % 7));
  const days = Array.from({ length: view === 'day' ? 1 : 7 }, (_, i) => plusDays(first, i));
  const move = step => { shown = plusDays(shown, step * days.length); redraw(); };
  const label = view === 'day' ? first.toLocaleDateString([], { weekday: 'long', day: 'numeric', month: 'long', year: 'numeric' })
    : `${first.toLocaleDateString([], { day: 'numeric', month: 'short' })} – ${days[6].toLocaleDateString([], { day: 'numeric', month: 'short', year: 'numeric' })}`;

  const entry = (item, text) => {
    const node = h('button', { type: 'button', class: `event cat-${(item.data.category || 'none').toLowerCase().replace(/[^a-z]/g, '')}`, title: text, onclick: e => { e.stopPropagation(); open(item); },
      ondblclick: e => e.stopPropagation() }, text);
    if (itemMenu) node.menu = itemMenu(item);
    return node;
  };
  const allDay = days.map(day => {
    const create = () => open(blank(day, true));
    const node = h('div', { class: 'whole', title: 'Double-click to add an all-day appointment', ondblclick: create },
      items.filter(item => item.data.allDay && occursOn(item.data, day)).map(item => entry(item, item.data.subject)));
    if (itemMenu) node.menu = () => [['New all-day appointment here', create]];
    return node;
  });

  const columns = days.map(day => {
    // Each timed appointment on this day, as minutes from midnight. A repeat keeps its time of day.
    const blocks = items.filter(item => !item.data.allDay && occursOn(item.data, day)).map(item => {
      const start = new Date(item.data.start), end = new Date(item.data.end), length = end - start;
      const at = item.data.repeat === 'none'
        ? Math.round((start - day) / 60000) : start.getHours() * 60 + start.getMinutes();
      const from = Math.max(0, at), to = Math.min(1440, at + Math.round(length / 60000));
      return { item, from, to: Math.max(to, from + 20) };
    }).sort((a, b) => a.from - b.from || b.to - a.to);

    // Appointments that overlap share the width.
    let group = [], lanes = [], until = 0;
    const settle = () => group.forEach(b => b.of = lanes.length);
    for (const block of blocks) {
      if (block.from >= until) { settle(); group = []; lanes = []; }
      let lane = lanes.findIndex(end => end <= block.from);
      if (lane < 0) lane = lanes.length;
      lanes[lane] = block.to;
      block.lane = lane;
      group.push(block);
      until = Math.max(until, block.to);
    }
    settle();

    // The half hour under the pointer.
    const slot = e => Math.floor((e.clientY - column.getBoundingClientRect().top) / (hourHeight / 2)) * 30;
    const create = minutes => {
      const start = new Date(day.getFullYear(), day.getMonth(), day.getDate(), 0, minutes);
      open({ id: null, data: { start: start.toISOString(), end: new Date(+start + 1800000).toISOString() } });
    };
    const column = h('div', {
      class: 'hours' + (day.toDateString() === new Date().toDateString() ? ' today' : ''),
      title: 'Double-click an empty time to add an appointment',
      ondblclick: e => create(slot(e))
    }, blocks.map(block => {
      const start = new Date(block.item.data.start);
      const node = entry(block.item, `${clock(start)} ${block.item.data.subject}`);
      node.style.top = `${block.from / 60 * hourHeight}px`;
      node.style.height = `${(block.to - block.from) / 60 * hourHeight - 1}px`;
      node.style.left = `${block.lane / block.of * 100}%`;
      node.style.width = `${100 / block.of}%`;
      return node;
    }));
    column.style.height = `${24 * hourHeight}px`;
    if (itemMenu) column.menu = e => {
      const minutes = slot(e);
      return [[`New appointment at ${clock(new Date(2000, 0, 1, 0, minutes))}`, () => create(minutes)]];
    };
    return column;
  });

  const scale = h('div', { class: 'scale' }, Array.from({ length: 24 }, (_, n) => {
    const mark = h('span', null, clock(new Date(2000, 0, 1, n)));
    mark.style.height = `${hourHeight}px`;
    return mark;
  }));
  const grid = h('div', { class: 'timegrid' }, scale, columns);
  const heads = h('div', { class: 'timehead' }, h('span'), days.map(day =>
    h('b', null, day.toLocaleDateString([], { weekday: 'short', day: 'numeric' }))), h('span', { class: 'muted' }, 'All day'), allDay);
  for (const node of [grid, heads]) node.style.gridTemplateColumns = `4rem repeat(${days.length}, minmax(0, 1fr))`;
  const scroller = h('div', { class: 'timescroll' }, grid);
  // The working day is in view to begin with.
  requestAnimationFrame(() => { scroller.scrollTop = 7 * hourHeight; });

  return h('div', null, switcher, panel(label,
    h('div', { class: 'actions' }, button('Previous', () => move(-1)), button('Today', () => { shown = new Date(); redraw(); }),
      button('Next', () => move(1))), heads, scroller));
}
