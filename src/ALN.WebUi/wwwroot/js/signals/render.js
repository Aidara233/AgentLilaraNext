/* The two panes that show a signal page: the graph (SVG) and the aligned text beside it.

   Both render only the rows near the viewport. Two thousand records at 22 pixels is 44,000 pixels of
   scroll, and an SVG with two thousand circles redrawn every five seconds is how a page becomes the
   reason somebody stops opening it. The layout they draw is decided in trace.js; nothing here computes
   geometry of its own beyond the pixels of a given row.

   No innerHTML anywhere, on purpose: a signal detail is text the core produced, and the asset test
   fails the build if a module reaches for the shortcut (WebUiAssetsTests.ModulesNeverAssignInnerHtml).
   SVG is built with createElementNS and text with textContent. */

import { h, clear, clock, duration } from '../ui.js';
import { ROW_HEIGHT, nodeX, nodeY, crossesLanes } from './trace.js';

/** Rows rendered above and below the viewport. Enough that a fast scroll does not show a gap. */
const BUFFER = 30;
const SVG_NS = 'http://www.w3.org/2000/svg';

function shape(tag, attrs) {
  const node = document.createElementNS(SVG_NS, tag);
  for (const [key, value] of Object.entries(attrs ?? {})) {
    if (value === null || value === undefined) continue;
    if (key === 'class') node.setAttribute('class', value);
    else node.setAttribute(key, String(value));
  }
  return node;
}

/** Every outcome on the wire gets a shape, because colour alone is a claim somebody cannot read. */
function kindOf(outcome) {
  const value = String(outcome ?? '');
  if (/^ok$|completed|changed|stored|allowed/.test(value)) return 'ok';
  if (/failed|crashed|denied/.test(value)) return 'bad';
  if (/timeout|retrying/.test(value)) return 'waiting';
  if (/truncated/.test(value)) return 'truncated';
  if (/cancel|skip|empty|disabled|guessed|unreadable/.test(value)) return 'quiet';
  return 'other';
}

function levelClass(level) {
  const value = String(level ?? '').toLowerCase();
  if (value === 'error') return 'lvl-error';
  if (value === 'warn') return 'lvl-warn';
  if (value === 'debug') return 'lvl-debug';
  return 'lvl-info';
}

/**
 * The graph pane. `setLayout` decides the size and the lane headers; `paint` draws what is visible;
 * `setHighlight` dims everything that is neither an ancestor nor a descendant of the row under the
 * hand, which is the only way a fork in a dense page can be followed with the eye.
 */
export function createGraph(root, { onSelect, onHover } = {}) {
  const head = h('div', { class: 'trace-head' });
  const body = h('div', { class: 'trace-body' });
  root.append(body);

  const svg = shape('svg', { class: 'trace-svg' });
  const statics = shape('g', { class: 'trace-static' });
  const content = shape('g', { class: 'trace-content' });
  svg.append(statics, content);
  // The lane header sits inside the scrolling body rather than above it: sticky keeps it on top
  // while scrolling down, and it moves sideways with the graph instead of needing a second scroll bar.
  body.append(head, svg);

  let layout = null;
  let drawn = { first: -1, last: -1 };
  let litIndexes = [];

  function setLayout(next) {
    layout = next;
    drawn = { first: -1, last: -1 };
    clear(statics);
    clear(content);

    withAttribute(svg, 'width', String(next.width || 1));
    withAttribute(svg, 'height', String(Math.max(next.height, 1)));

    clear(head);
    for (const lane of next.lanes) {
      head.append(h('div', {
        class: 'trace-lane',
        style: `left:${lane.x}px;width:${lane.width}px`,
        title: `${lane.key}\n${lane.group}`,
      }, h('span', { class: 'trace-lane-name', text: lane.label }),
      h('span', { class: 'trace-lane-count', text: String(lane.rows.length) })));
    }
    head.style.width = `${next.width}px`;
    head.style.height = '24px';

    // Column bodies and separators are the only static part: they cost nothing to keep and they make
    // the horizontal scroll legible when the rows below are moving.
    for (let index = 0; index < next.lanes.length; index += 1) {
      const lane = next.lanes[index];
      if (index % 2 === 1) {
        statics.append(shape('rect', {
          x: lane.x, y: 0, width: lane.width, height: Math.max(next.height, 1),
          class: 'trace-column-body'
        }));
      }
      if (index < next.lanes.length - 1) {
        statics.append(shape('line', {
          x1: lane.x + lane.width, y1: 0, x2: lane.x + lane.width, y2: Math.max(next.height, 1),
          class: 'trace-column-separator'
        }));
      }
    }
    paint(true);
  }

  function paint(force = false) {
    if (!layout) return;
    const top = Math.max(0, body.scrollTop - (head.offsetHeight || 24));
    const height = body.clientHeight || 320;
    const first = Math.max(0, Math.floor(top / ROW_HEIGHT) - BUFFER);
    const last = Math.min(layout.rows.length, Math.ceil((top + height) / ROW_HEIGHT) + BUFFER);
    if (!force && first === drawn.first && last === drawn.last) return;
    drawn = { first, last };

    clear(content);
    const lanes = layout.lanes;

    // 1. The duration bars. A record was written once, when it ended, and carries how long it took —
    //    so its bar runs from the row boundary where that time started down to its own row. Clamped to
    //    the painted range: a bar that begins above the viewport continues off-screen, and the tick at
    //    the top says so rather than pretending the work started there.
    for (let index = first; index < last; index += 1) {
      const row = layout.rows[index];
      if (row.startRow >= index) continue;
      const x = nodeX(lanes, row);
      const fromRow = Math.max(row.startRow, first);
      const bar = shape('line', {
        x1: x, y1: fromRow * ROW_HEIGHT, x2: x, y2: nodeY(row),
        class: `trace-bar ${levelClass(row.level)}`
      });
      bar.setAttribute('data-row', String(index));
      content.append(bar);
      if (row.startRow < first) {
        content.append(shape('line', {
          x1: x - 3, y1: fromRow * ROW_HEIGHT, x2: x + 3, y2: fromRow * ROW_HEIGHT,
          class: 'trace-bar-continues'
        }));
      }
    }

    // 2. The arrows: who asked whom. Only records that name a different destination get one; a module
    //    note has nobody to point at and stays a node in its own lane.
    for (let index = first; index < last; index += 1) {
      const row = layout.rows[index];
      if (!crossesLanes(row)) continue;
      const y = nodeY(row);
      const x1 = nodeX(lanes, row);
      const x2 = nodeX(lanes, { ...row, laneIndex: row.toIndex, slot: 0 });
      const tip = x1 < x2 ? x2 - 5 : x2 + 5;
      const arrow = shape('line', {
        x1, y1: y, x2: tip, y2: y, class: `trace-arrow ${levelClass(row.level)}`
      });
      const arrowHead = shape('path', {
        d: `M ${tip + (x1 < x2 ? 5 : -5)} ${y} l ${x1 < x2 ? -5 : 5} -3 l 0 6 z`,
        class: `trace-arrow-head ${levelClass(row.level)}`
      });
      arrow.setAttribute('data-row', String(index));
      arrowHead.setAttribute('data-row', String(index));
      content.append(arrow, arrowHead);
    }

    // 3. The tree, only along what the pointer is on: a parent and its child are often far apart in
    //    time, and drawing every one of them turns the page into a web nobody can read.
    for (const index of litIndexes) {
      const row = layout.rows[index];
      if (!row || row.parentIndex < 0) continue;
      const parentVisible = row.parentIndex >= first && row.parentIndex < last;
      const childVisible = index >= first && index < last;
      // Both ends off-screen would be a line the reader cannot place; one end is enough to follow it.
      if (!parentVisible && !childVisible) continue;
      const parent = layout.rows[row.parentIndex];
      content.append(shape('line', {
        x1: nodeX(lanes, parent), y1: nodeY(parent),
        x2: nodeX(lanes, row), y2: nodeY(row),
        class: 'trace-tree-edge'
      }));
    }

    // 4. The nodes.
    for (let index = first; index < last; index += 1) {
      const row = layout.rows[index];
      const x = nodeX(lanes, row);
      const y = nodeY(row);
      const kind = kindOf(row.outcome);
      let node;
      if (kind === 'bad') {
        node = shape('path', { d: `M ${x} ${y - 4} l 4 4 l -4 4 l -4 -4 z`, class: `trace-node ${levelClass(row.level)}` });
      } else if (kind === 'waiting') {
        node = shape('circle', { cx: x, cy: y, r: 4, class: `trace-node trace-node-hollow ${levelClass(row.level)}` });
      } else if (kind === 'truncated') {
        node = shape('path', { d: `M ${x - 4} ${y + 3} l 4 -7 l 4 7 z`, class: `trace-node ${levelClass(row.level)}` });
      } else if (kind === 'quiet') {
        node = shape('circle', { cx: x, cy: y, r: 3, class: 'trace-node trace-node-quiet' });
      } else {
        node = shape('circle', { cx: x, cy: y, r: 3.5, class: `trace-node ${levelClass(row.level)}` });
      }
      node.setAttribute('data-row', String(index));
      node.setAttribute('data-id', row.id);
      content.append(node);
    }

    mark();
  }

  /** Applies the current highlight to what is drawn; a repaint after this keeps the tree edges. */
  function mark() {
    if (!layout) return;
    for (const element of content.querySelectorAll('[data-row]')) {
      const index = Number(element.getAttribute('data-row'));
      const isLit = litIndexes.includes(index);
      element.classList.toggle('lit', isLit);
    }
    content.classList.toggle('trace-content-dim', litIndexes.length > 0);
  }

  function setHighlight(indexes) {
    litIndexes = Array.isArray(indexes) ? indexes : [];
    mark();
    // The edges belong to the highlight, so a change means a repaint of the visible band.
    paint(true);
  }

  function indexAt(event) {
    const target = event.target;
    const value = target?.getAttribute?.('data-row');
    return value === null || value === undefined ? -1 : Number(value);
  }

  function nearestRow(event) {
    if (!layout) return -1;
    const rect = svg.getBoundingClientRect();
    const offset = event.clientY - rect.top;
    const index = Math.floor(offset / ROW_HEIGHT);
    return index < 0 || index >= layout.rows.length ? -1 : index;
  }

  svg.addEventListener('click', (event) => {
    const index = indexAt(event);
    if (index >= 0) onSelect?.(index);
    else {
      const nearby = nearestRow(event);
      if (nearby >= 0) onSelect?.(nearby);
    }
  });
  svg.addEventListener('mousemove', (event) => {
    const index = indexAt(event) >= 0 ? indexAt(event) : nearestRow(event);
    onHover?.(index);
  });
  svg.addEventListener('mouseleave', () => onHover?.(-1));
  body.addEventListener('scroll', () => paint());

  return {
    element: root,
    scroller: body,
    setLayout,
    paint,
    setHighlight,
    /** Scrolls so a row is visible without centring it: a live page must not jump under a reader. */
    reveal(index) {
      if (!layout) return;
      const top = index * ROW_HEIGHT + (head.offsetHeight || 24);
      const visible = body.clientHeight;
      if (top < body.scrollTop || top > body.scrollTop + visible - ROW_HEIGHT) {
        body.scrollTop = Math.max(0, top - visible / 2);
      }
    },
    scrollToEnd() {
      body.scrollTop = body.scrollHeight;
    },
    get atEnd() {
      return body.scrollTop + body.clientHeight >= body.scrollHeight - ROW_HEIGHT;
    }
  };
}

/**
 * The text pane: the same rows, in the same order, at the same height. It is not a second opinion about
 * the data — it is the readable form of the same row, and the page scrolls the two together.
 */
export function createText(root, { onSelect } = {}) {
  const head = h('div', { class: 'trace-text-head' },
    h('span', { text: '时间' }),
    h('span', { text: '车道' }),
    h('span', { text: '名称' }),
    h('span', { text: '机制' }),
    h('span', { text: '结果' }),
    h('span', { text: '耗时' }));
  const body = h('div', { class: 'trace-text-body' });
  const spacer = h('div', { class: 'trace-text-spacer' });
  const layer = h('div', { class: 'trace-text-layer' });
  // The header lives inside the scroller, exactly like the graph's, so the two panes can be kept in
  // step by copying one scrollTop into the other instead of correcting for a header height each time.
  body.append(head, spacer, layer);
  root.append(body);

  let layout = null;
  let drawn = { first: -1, last: -1 };
  let litIndexes = [];

  function setLayout(next) {
    layout = next;
    drawn = { first: -1, last: -1 };
    clear(layer);
    spacer.style.height = `${Math.max(next.height, 1) + (head.offsetHeight || 24)}px`;
    paint(true);
  }

  function paint(force = false) {
    if (!layout) return;
    const top = Math.max(0, body.scrollTop - (head.offsetHeight || 24));
    const height = body.clientHeight || 320;
    const first = Math.max(0, Math.floor(top / ROW_HEIGHT) - BUFFER);
    const last = Math.min(layout.rows.length, Math.ceil((top + height) / ROW_HEIGHT) + BUFFER);
    if (!force && first === drawn.first && last === drawn.last) return;
    drawn = { first, last };

    clear(layer);
    for (let index = first; index < last; index += 1) {
      const row = layout.rows[index];
      const line = h('div', {
        class: `trace-text-row ${levelClass(row.level)}${row.parentIndex < 0 && row.record.parent ? ' orphan' : ''}`,
        style: `top:${index * ROW_HEIGHT + (head.offsetHeight || 24)}px;height:${ROW_HEIGHT}px`,
        'data-row': String(index),
      },
      h('span', { class: 'trace-time', text: clock(row.record.at) }),
      h('span', { class: 'trace-lane-cell', text: layout.lanes[row.laneIndex]?.label ?? '—' }),
      h('span', { class: 'trace-name', text: String(row.record.name ?? '') }),
      h('span', { class: 'trace-mech', text: row.mechanism || '—' }),
      h('span', { class: 'trace-outcome', text: row.outcome || '—' }),
      h('span', { class: 'trace-dur', text: duration(row.duration) }));
      line.addEventListener('click', () => onSelect?.(index));
      layer.append(line);
    }
    mark();
  }

  function mark() {
    for (const element of layer.querySelectorAll('[data-row]')) {
      element.classList.toggle('lit', litIndexes.includes(Number(element.getAttribute('data-row'))));
    }
    layer.classList.toggle('trace-content-dim', litIndexes.length > 0);
  }

  function setHighlight(indexes) {
    litIndexes = Array.isArray(indexes) ? indexes : [];
    mark();
  }

  body.addEventListener('scroll', () => paint());

  return {
    element: root,
    scroller: body,
    setLayout,
    paint,
    setHighlight,
    reveal(index) {
      if (!layout) return;
      const top = index * ROW_HEIGHT + (head.offsetHeight || 24);
      const visible = body.clientHeight;
      if (top < body.scrollTop || top > body.scrollTop + visible - ROW_HEIGHT) {
        body.scrollTop = Math.max(0, top - visible / 2);
      }
    },
    scrollToEnd() {
      body.scrollTop = body.scrollHeight;
    }
  };
}

function withAttribute(node, name, value) {
  node.setAttribute(name, value);
}
