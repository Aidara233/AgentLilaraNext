/* The two panes that show a signal page: the graph (SVG) and the aligned text beside it.

   Both render only the rows near the viewport. Two thousand records at 22 pixels is 44,000 pixels of scroll,
   and an SVG with two thousand circles redrawn every five seconds is how a page becomes the reason somebody
   stops opening it. The layout they draw is decided in trace.js; nothing here computes geometry of its own
   beyond the pixels of a given row.

   What is drawn, and why:
   - a span is one straight vertical line from its open to its close, at the slot both ends share;
   - a span with no close runs a DASHED line to "now" — the strip one row past the last record — with its age
     printed beside it. That line is the whole point of the page: something is still running, or nobody will
     ever close it (the process that owed the close is gone);
   - a point is a small node and nothing else: it has no duration, and pretending it did was the old bug.

   No innerHTML anywhere, on purpose: a signal detail is text the core produced, and the asset test fails the
   build if a module reaches for the shortcut (WebUiAssetsTests.ModulesNeverAssignInnerHtml). SVG is built with
   createElementNS and text with textContent. */

import { h, clear, clock, duration } from '../ui.js';
import { ROW_HEIGHT, nodeX, nodeY, crossesLanes, ageText } from './trace.js';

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

/** The node a row draws. Three kinds of record, three shapes, and the shape says what happened. */
function nodeFor(row, x, y) {
  if (row.type === 'open') {
    // An opening is hollow: it has started and not ended. The root of an activation gets a second ring, which
    // is the one mark that says "a new signal began here" rather than "something continued".
    const ring = shape('circle', { cx: x, cy: y, r: 4.5, class: `trace-node trace-node-open ${levelClass(row.level)}` });
    if (row.parentIndex < 0) {
      const outer = shape('circle', { cx: x, cy: y, r: 7, class: 'trace-node-ring' });
      return [outer, ring];
    }
    return [ring];
  }
  const kind = kindOf(row.outcome);
  if (row.type === 'close') {
    if (kind === 'bad') return [shape('path', { d: `M ${x} ${y - 4} l 4 4 l -4 4 l -4 -4 z`, class: `trace-node trace-node-close ${levelClass(row.level)}` })];
    if (kind === 'waiting') return [shape('circle', { cx: x, cy: y, r: 4, class: `trace-node trace-node-hollow ${levelClass(row.level)}` })];
    if (kind === 'truncated') return [shape('path', { d: `M ${x - 4} ${y + 3} l 4 -7 l 4 7 z`, class: `trace-node trace-node-close ${levelClass(row.level)}` })];
    return [shape('circle', { cx: x, cy: y, r: 3.5, class: `trace-node trace-node-close ${levelClass(row.level)}` })];
  }
  if (kind === 'bad') return [shape('path', { d: `M ${x} ${y - 3} l 3 3 l -3 3 l -3 -3 z`, class: `trace-node trace-node-point ${levelClass(row.level)}` })];
  if (kind === 'waiting') return [shape('circle', { cx: x, cy: y, r: 3, class: 'trace-node trace-node-hollow' })];
  if (kind === 'quiet') return [shape('circle', { cx: x, cy: y, r: 2.5, class: 'trace-node trace-node-quiet' })];
  return [shape('circle', { cx: x, cy: y, r: 3, class: `trace-node trace-node-point ${levelClass(row.level)}` })];
}

/**
 * The graph pane. `setLayout` decides the size and the lane headers; `paint` draws what is visible;
 * `setHighlight` dims everything that is neither an ancestor nor a descendant of the row under the hand,
 * which is the only way a fork in a dense page can be followed with the eye.
 */
export function createGraph(root, { onSelect, onHover } = {}) {
  const head = h('div', { class: 'trace-head' });
  const body = h('div', { class: 'trace-body' });
  root.append(body);

  const svg = shape('svg', { class: 'trace-svg' });
  const statics = shape('g', { class: 'trace-static' });
  const content = shape('g', { class: 'trace-content' });
  svg.append(statics, content);
  // The lane header sits inside the scrolling body rather than above it: sticky keeps it on top while scrolling
  // down, and it moves sideways with the graph instead of needing a second scroll bar.
  body.append(head, svg);

  let layout = null;
  let drawn = { first: -1, last: -1 };
  let litIndexes = [];

  function setLayout(next) {
    layout = next;
    drawn = { first: -1, last: -1 };
    clear(statics);
    clear(content);

    svg.setAttribute('width', String(next.width || 1));
    svg.setAttribute('height', String(Math.max(next.height, 1)));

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

    // Column bodies and separators are the only static part: they cost nothing to keep and they make the
    // horizontal scroll legible when the rows below are moving.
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
    // The header is sticky inside the scroller, so the rows start that far down the content.
    const top = Math.max(0, body.scrollTop - (head.offsetHeight || 24));
    const height = body.clientHeight || 320;
    const first = Math.max(0, Math.floor(top / ROW_HEIGHT) - BUFFER);
    const last = Math.min(layout.rows.length, Math.ceil((top + height) / ROW_HEIGHT) + BUFFER);
    if (!force && first === drawn.first && last === drawn.last) return;
    drawn = { first, last };

    clear(content);
    const lanes = layout.lanes;
    const firstY = first * ROW_HEIGHT;
    const lastY = last * ROW_HEIGHT;

    // 1. The spans. One straight line per pair, at the slot both ends share; a span with no close runs a dashed
    //    line down to "now" and prints how long it has been open. That dashed line is what somebody opens this
    //    page to find.
    for (const span of layout.spans.values()) {
      const openRow = layout.rows[span.openIndex];
      if (!openRow) continue;
      const x = nodeX(lanes, openRow);
      const topY = nodeY(openRow);
      const bottomRow = span.closeIndex >= 0 ? layout.rows[span.closeIndex] : null;
      const bottomY = bottomRow ? nodeY(bottomRow) : layout.tail * ROW_HEIGHT;
      if (bottomY < firstY || topY > lastY) continue;

      if (bottomRow) {
        const line = shape('line', {
          x1: x, y1: topY, x2: x, y2: bottomY, class: `trace-span ${levelClass(openRow.level)}`
        });
        line.setAttribute('data-row', String(span.openIndex));
        content.append(line);
      } else {
        // Two kinds of unclosed: still running here (live) and never coming back (the process that owed the
        // close is gone). They are drawn differently because they mean different things.
        const line = shape('line', {
          x1: x, y1: topY, x2: x, y2: bottomY,
          class: `trace-span trace-span-unclosed ${span.status === 'live' ? 'live' : 'gone'}`
        });
        line.setAttribute('data-row', String(span.openIndex));
        content.append(line);
        if (topY <= lastY) {
          const label = shape('text', {
            x: x + 7, y: bottomY - 4, class: `trace-age ${span.status === 'live' ? 'live' : 'gone'}`
          });
          label.textContent = `${span.status === 'live' ? '未合拢' : '没合拢（结束未写下）'} ${ageText(span.ageMs)}`;
          content.append(label);
        }
      }
    }

    // 2. The arrows: who asked whom, with a tick on the destination lane so the arrowhead points at something
    //    rather than at empty space.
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
      const arrival = shape('rect', {
        x: x2 - 2, y: y - 2, width: 4, height: 4, class: 'trace-arrival'
      });
      arrow.setAttribute('data-row', String(index));
      arrowHead.setAttribute('data-row', String(index));
      arrival.setAttribute('data-row', String(index));
      content.append(arrow, arrowHead, arrival);
    }

    // 3. The tree, only along what the pointer is on: a parent and its child are often far apart in time, and
    //    drawing every one of them turns the page into a web nobody can read.
    for (const index of litIndexes) {
      const row = layout.rows[index];
      if (!row || row.parentIndex < 0) continue;
      const parentVisible = row.parentIndex >= first && row.parentIndex < last;
      const childVisible = index >= first && index < last;
      if (!parentVisible && !childVisible) continue;
      const parent = layout.rows[row.parentIndex];
      content.append(shape('line', {
        x1: nodeX(lanes, parent), y1: nodeY(parent),
        x2: nodeX(lanes, row), y2: nodeY(row),
        class: 'trace-tree-edge'
      }));
    }

    // 4. The nodes, and the "now" strip: the line one row past the last record, which is where an unclosed span
    //    reaches. Naming it keeps "the graph ends here" from being read as "it ended".
    for (let index = first; index < last; index += 1) {
      const row = layout.rows[index];
      const x = nodeX(lanes, row);
      const y = nodeY(row);
      for (const node of nodeFor(row, x, y)) {
        node.setAttribute('data-row', String(index));
        node.setAttribute('data-id', row.id);
        content.append(node);
      }
    }
    if (layout.rows.length > 0 && layout.tail >= first && layout.tail <= last) {
      const y = layout.tail * ROW_HEIGHT;
      content.append(shape('line', { x1: 0, y1: y, x2: layout.width, y2: y, class: 'trace-now' }));
      const label = shape('text', { x: 6, y: y + 12, class: 'trace-now-label' });
      label.textContent = '此刻';
      content.append(label);
    }

    mark();
  }

  /** Applies the current highlight to what is drawn; a repaint after this keeps the tree edges. */
  function mark() {
    if (!layout) return;
    for (const element of content.querySelectorAll('[data-row]')) {
      const index = Number(element.getAttribute('data-row'));
      element.classList.toggle('lit', litIndexes.includes(index));
    }
    content.classList.toggle('trace-content-dim', litIndexes.length > 0);
  }

  function setHighlight(indexes) {
    litIndexes = Array.isArray(indexes) ? indexes : [];
    mark();
    // The edges and the unclosed labels belong to the highlight, so a change means a repaint of the visible band.
    paint(true);
  }

  function indexAt(event) {
    const value = event.target?.getAttribute?.('data-row');
    return value === null || value === undefined ? -1 : Number(value);
  }

  function nearestRow(event) {
    if (!layout) return -1;
    const rect = svg.getBoundingClientRect();
    const index = Math.floor((event.clientY - rect.top) / ROW_HEIGHT);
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
      const position = index * ROW_HEIGHT + (head.offsetHeight || 24);
      const visible = body.clientHeight;
      if (position < body.scrollTop || position > body.scrollTop + visible - ROW_HEIGHT) {
        body.scrollTop = Math.max(0, position - visible / 2);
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
 * The text pane: the same rows, in the same order, at the same height. It is not a second opinion about the
 * data — it is the readable form of the same row, and the page scrolls the two together.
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
  // The header lives inside the scroller, exactly like the graph's, so the two panes can be kept in step by
  // copying one scrollTop into the other instead of correcting for a header height each time.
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
      // The kind is a glyph, not a colour: an opening (hollow), a close (filled), a point (dot). Same reading in
      // black and white, and the line prefixes the name so the eye can follow a pair down the column.
      const mark = row.type === 'open' ? '▷' : row.type === 'close' ? '■' : '·';
      // An open row has no duration of its own: what it has is whether it was ever closed, and if not, for how long.
      const span = row.type === 'open' ? layout.spans.get(row.id) : null;
      const tail = row.type === 'open'
        ? (span && span.closeIndex >= 0 ? '—' : `未合拢 ${ageText(span?.ageMs ?? 0)}`)
        : duration(row.duration);
      const line = h('div', {
        class: `trace-text-row ${levelClass(row.level)} ${row.type}${
          row.parentIndex < 0 && row.record.parent ? ' orphan' : ''}`,
        style: `top:${index * ROW_HEIGHT + (head.offsetHeight || 24)}px;height:${ROW_HEIGHT}px`,
        'data-row': String(index),
      },
      h('span', { class: 'trace-time', text: clock(row.record.at) }),
      h('span', { class: 'trace-lane-cell', text: layout.lanes[row.laneIndex]?.label ?? '—' }),
      h('span', { class: 'trace-name', text: `${mark} ${String(row.record.name ?? '')}` }),
      h('span', { class: 'trace-mech', text: row.mechanism || '—' }),
      h('span', { class: 'trace-outcome', text: row.outcome || '—' }),
      h('span', { class: 'trace-dur', text: tail }));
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
      const position = index * ROW_HEIGHT + (head.offsetHeight || 24);
      const visible = body.clientHeight;
      if (position < body.scrollTop || position > body.scrollTop + visible - ROW_HEIGHT) {
        body.scrollTop = Math.max(0, position - visible / 2);
      }
    },
    scrollToEnd() {
      body.scrollTop = body.scrollHeight;
    }
  };
}
