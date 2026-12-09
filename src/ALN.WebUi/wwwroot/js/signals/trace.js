/* Where each signal record goes on the graph, and what it connects to.

   This is the pure half of the signals page: records in, geometry out, no DOM. The renderer beside it
   (render.js) only draws what this decided, so the layout can be reasoned about without a browser — and
   the existing asset test parses it as a module and checks its imports like any other file.

   The single most important rule here: a span's two ends share one slot. That is what makes the vertical
   line straight and the graph readable. It is possible because the log now says which records are openings
   and which are closings (docs/15): an open takes a slot in its lane, a close gives it back at exactly the
   same x, and a point lands in the deepest slot that is still open.

   Records that are neither (the great majority) draw no vertical line at all: a point has no duration, and
   pretending otherwise was the previous version's problem. */

/** Row height in pixels. Must equal the row height in trace.css, or the graph and the text stop lining up. */
export const ROW_HEIGHT = 22;
/** Horizontal room for one concurrent slot inside a lane. Mirrored in trace.css. */
export const SLOT_WIDTH = 14;
/** Room on each side of a lane's slots, so a node never touches the lane border. */
export const COLUMN_PADDING = 14;
/** A lane narrower than this is unreadable, and a lane wider than it needs is wasted scroll. */
export const MIN_COLUMN_WIDTH = 132;
/** Beyond five spans open at once in one lane, the sixth shares the last slot rather than growing the column. */
export const MAX_SLOTS = 5;

/* Groups in the order they read best from left to right: what came in, who was woken, what was asked
   of a model, what a module said. Unknown groups sort after these, alphabetically — a new group shows
   up at the edge of the graph instead of in the middle of it. */
const GROUP_ORDER = [
  'queue', 'session', 'graph', 'event', 'script', 'dispatch', 'capability',
  'model', 'module', 'channel', 'adapter', 'kernel', 'net', 'ssh', 'web',
  'command', 'schedule', 'prompt', 'coin', 'rice', 'control'
];

const UNNAMED = '（未署名）';
const OPEN = 'open';
const CLOSE = 'close';

export function priorityOf(group) {
  const index = GROUP_ORDER.indexOf(String(group ?? ''));
  return index < 0 ? GROUP_ORDER.length : index;
}

/** "" and "  " are the same answer — nobody signed it — and both become one visible lane, not two. */
function keyOf(value) {
  const text = String(value ?? '').trim();
  return text.length === 0 ? null : text;
}

/**
 * What to print in a column header. "adapter.file#work" is an address; its reader wants "work" and the
 * full thing on hover. A package address ("aln.documents@adapter.file#work") wants the package.
 */
export function laneLabel(key) {
  if (!key) return UNNAMED;
  const beforeAt = key.includes('@') ? key.slice(0, key.indexOf('@')) : key;
  const hash = beforeAt.indexOf('#');
  return hash >= 0 ? beforeAt.slice(hash + 1) : beforeAt;
}

function timeOf(value) {
  if (typeof value === 'number') return value;
  const parsed = Date.parse(String(value ?? ''));
  return Number.isNaN(parsed) ? 0 : parsed;
}

/** Older files and other writers have no type; they are points, which is what they always were. */
function typeOf(record) {
  const type = String(record.type ?? 'point');
  return type === OPEN || type === CLOSE ? type : 'point';
}

/**
 * Turns the records the action returned into rows, lanes, spans and edges.
 *
 * options.openIds : the ids signals.open reports as unclosed, so a span missing its close can be shown as
 *                   "still running" (in the index) rather than "never closed" (the process is gone).
 * options.nowMs   : where "now" is, for the age of an unclosed span.
 *
 * rows   : one per record, in the order the server sent them (sequence order, oldest first)
 * lanes  : the columns, with their pixel position already decided
 * spans  : open id → { openIndex, closeIndex (-1 when unclosed), ageMs, status }
 * edges  : parent → child by row index; a parent outside this page is counted, not invented
 */
export function layout(records, options = {}) {
  const list = Array.isArray(records) ? records : [];
  const nowMs = typeof options.nowMs === 'number' ? options.nowMs : Date.now();
  const liveIds = options.openIds instanceof Set ? options.openIds : new Set(options.openIds ?? []);
  const rows = [];
  const lanes = new Map();
  const byId = new Map();

  for (const record of list) {
    const at = timeOf(record.at);
    const duration = Number(record.durationMs ?? 0);
    const from = keyOf(record.from) ?? keyOf(record.group) ?? null;
    const to = keyOf(record.to);
    // A module's note has a source and nothing else: it lands in its own lane and sends no arrow.
    const laneKey = from ?? to ?? UNNAMED;
    const row = {
      index: rows.length,
      record,
      id: String(record.id ?? ''),
      parentId: record.parent ? String(record.parent) : '',
      sequence: Number(record.sequence ?? 0),
      type: typeOf(record),
      start: at - Math.max(0, duration),
      end: at,
      duration,
      lane: laneKey,
      from,
      to,
      outcome: String(record.outcome ?? ''),
      level: String(record.level ?? ''),
      group: String(record.group ?? ''),
      mechanism: String(record.mechanism ?? ''),
      slot: 0,
      laneIndex: -1,
      parentIndex: -1,
      children: []
    };
    rows.push(row);
    if (row.id) byId.set(row.id, row);

    let lane = lanes.get(laneKey);
    if (!lane) {
      lane = { key: laneKey, label: laneLabel(laneKey), priority: priorityOf(record.group), group: row.group, rows: [] };
      lanes.set(laneKey, lane);
    }
    lane.rows.push(row);
    lane.priority = Math.min(lane.priority, priorityOf(record.group));
    // A lane that appears in a "to" position is a destination as well as a source: the columns keep the
    // records that arrive there too, otherwise an arrow would point off the edge of the graph.
    if (to && to !== laneKey && !lanes.has(to)) {
      lanes.set(to, { key: to, label: laneLabel(to), priority: priorityOf(record.group), group: row.group, rows: [] });
    }
  }

  const ordered = [...lanes.values()].sort((left, right) =>
    left.priority - right.priority || left.label.localeCompare(right.label, 'zh-Hans-CN'));

  const columns = [];
  let x = 0;
  for (const lane of ordered) {
    const slots = assignSlots(lane.rows);
    const width = Math.max(MIN_COLUMN_WIDTH, slots * SLOT_WIDTH + COLUMN_PADDING * 2);
    lane.slotCount = slots;
    lane.width = width;
    lane.x = x;
    x += width;
    columns.push(lane);
  }

  let laneIndex = 0;
  const laneIndexByKey = new Map();
  for (const lane of columns) {
    for (const row of lane.rows) row.laneIndex = laneIndex;
    laneIndexByKey.set(lane.key, laneIndex);
    laneIndex += 1;
  }
  for (const row of rows) {
    row.toIndex = row.to === null ? -1 : (laneIndexByKey.get(row.to) ?? -1);
  }

  // ---- spans: pairing, and what an unclosed one means ----

  const spans = new Map();
  for (const row of rows) {
    if (row.type === OPEN) {
      spans.set(row.id, {
        id: row.id,
        openIndex: row.index,
        closeIndex: -1,
        laneIndex: row.laneIndex,
        slot: row.slot,
        start: row.start,
        ageMs: 0,
        status: '',
        lastInsideIndex: -1
      });
    } else if (row.type === CLOSE && row.parentId) {
      const span = spans.get(row.parentId);
      // A close whose open is not on this page (rotated away) is still a close: it settles something older.
      if (span) {
        span.closeIndex = row.index;
        span.end = row.end;
        row.start = span.start;
      }
    }
  }
  for (const span of spans.values()) {
    if (span.closeIndex >= 0) continue;
    span.ageMs = Math.max(0, nowMs - span.start);
    // live: this process still holds it open, so the work may simply be running. never-closed: the close is
    // never coming — the process that owed it is gone. Two different facts, drawn differently.
    span.status = liveIds.has(span.id) ? 'live' : 'never-closed';
  }

  // ---- the tree ----

  let orphaned = 0;
  for (const row of rows) {
    if (!row.parentId) continue;
    const parent = byId.get(row.parentId);
    if (!parent) {
      orphaned += 1;
      continue;
    }
    row.parentIndex = parent.index;
    parent.children.push(row.index);
  }

  // The last record written inside a span: the answer to "where did it stop". Counted per span, oldest first.
  for (const span of spans.values()) {
    let best = -1;
    for (const row of rows) {
      if (row.index <= span.openIndex) continue;
      if (span.closeIndex >= 0 && row.index >= span.closeIndex) continue;
      if (!isInside(rows, row, span.id)) continue;
      if (best < 0 || row.sequence > rows[best].sequence) best = row.index;
    }
    span.lastInsideIndex = best;
  }

  const unclosed = [...spans.values()]
    .filter((span) => span.closeIndex < 0)
    .sort((left, right) => right.ageMs - left.ageMs);

  return {
    rows,
    lanes: columns,
    spans,
    unclosed,
    width: x,
    height: rows.length * ROW_HEIGHT,
    // One row past the last record: where "still open" reaches, and where the graph stops.
    tail: rows.length,
    orphaned,
    span: rows.length === 0
      ? null
      : { from: Math.min(...rows.map((row) => row.start)), to: Math.max(...rows.map((row) => row.end)) }
  };
}

/** True when `row` sits inside the span opened as `spanId`, by walking its parents up to that span. */
function isInside(rows, row, spanId) {
  let current = row;
  const visited = new Set();
  while (current.parentIndex >= 0) {
    if (current.parentId === spanId) return true;
    if (visited.has(current.parentIndex)) return false;
    visited.add(current.parentIndex);
    current = rows[current.parentIndex];
  }
  return current.id === spanId;
}

/**
 * Slots per lane, driven by the span pair rather than by interval overlap:
 *   open  → takes the first free slot, and keeps it until its close
 *   close → gives back the slot its open took, so both ends of the line share one x
 *   point → the deepest slot still open, because that is where it happened
 * Without the pair this can only guess, and a guessed pair draws a slanted line.
 */
function assignSlots(laneRows) {
  const active = new Map();
  let used = 1;
  for (const row of laneRows) {
    if (row.type === OPEN) {
      let slot = 0;
      while (slot < MAX_SLOTS && [...active.values()].includes(slot)) slot += 1;
      row.slot = Math.min(slot, MAX_SLOTS - 1);
      active.set(row.id, row.slot);
      used = Math.max(used, row.slot + 1);
    } else if (row.type === CLOSE) {
      const slot = active.get(row.parentId);
      row.slot = slot === undefined ? 0 : slot;
      active.delete(row.parentId);
    } else {
      row.slot = active.size === 0 ? 0 : Math.max(...active.values());
    }
  }
  return Math.min(MAX_SLOTS, used);
}

/** X of a row's node, in graph pixels. */
export function nodeX(lanes, row) {
  const lane = lanes[row.laneIndex];
  if (!lane) return COLUMN_PADDING;
  const slotsWidth = lane.slotCount * SLOT_WIDTH;
  const start = lane.x + COLUMN_PADDING + (lane.width - COLUMN_PADDING * 2 - slotsWidth) / 2;
  return start + row.slot * SLOT_WIDTH + SLOT_WIDTH / 2;
}

/** Y of a row's node: the bottom edge of its 22-pixel band, where the record was written. */
export function nodeY(row) {
  return row.index * ROW_HEIGHT + ROW_HEIGHT / 2;
}

/** Ancestors of a row, nearest first. Used by the hover highlight; stops on a cycle rather than looping. */
export function ancestorsOf(rows, row) {
  const seen = [];
  const visited = new Set([row.index]);
  let current = row;
  while (current.parentIndex >= 0 && !visited.has(current.parentIndex)) {
    current = rows[current.parentIndex];
    visited.add(current.index);
    seen.push(current.index);
  }
  return seen;
}

/** Descendants of a row, breadth first. Same cycle defence: a malformed parent chain cannot hang the page. */
export function descendantsOf(rows, row) {
  const seen = [];
  const queue = [...row.children];
  const visited = new Set([row.index]);
  while (queue.length > 0) {
    const index = queue.shift();
    if (visited.has(index)) continue;
    visited.add(index);
    seen.push(index);
    queue.push(...rows[index].children);
  }
  return seen;
}

/** True when the record crossed lanes, which is the only case where an arrow has length. */
export function crossesLanes(row) {
  return row.laneIndex >= 0 && row.toIndex >= 0 && row.toIndex !== row.laneIndex;
}

/** How long an unclosed span has been open, in the same units the text pane prints. */
export function ageText(ms) {
  const value = Number(ms);
  if (!Number.isFinite(value) || value < 0) return '—';
  if (value < 1000) return `${Math.round(value)} ms`;
  if (value < 60_000) return `${(value / 1000).toFixed(1)} s`;
  if (value < 3_600_000) return `${Math.floor(value / 60_000)}m ${Math.floor((value % 60_000) / 1000)}s`;
  return `${Math.floor(value / 3_600_000)}h ${Math.floor((value % 3_600_000) / 60_000)}m`;
}
