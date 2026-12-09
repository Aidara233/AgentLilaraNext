/* Where each signal record goes on the graph, and what it connects to.

   This is the pure half of the signals page: records in, geometry out, no DOM. The renderer beside it
   (render.js) only draws what this decided, so the layout can be reasoned about without a browser — and
   the existing asset test parses it as a module and checks its imports like any other file.

   Three deliberate differences from the trace view this was modelled on (AgentLilaraProject's
   log-trace.js), each because the data here is different:

   - It pairs an "open" row with a "close" row to measure a span. Our records are written once, when
     the work ends, and carry DurationMs — so a row is the interval [at - duration, at], and the bar is
     drawn from the row boundary where that interval started. There is no in-flight state to show: an
     operation that has not finished has not written a record yet (docs/15 says so on the page).
   - Its lanes are scopes chosen at emit time. Ours are the addresses that appear in from/to, and the
     writers spell the same participant in several ways ("session", a session id, "pkg@target"). They
     are normalised here, once, so the columns do not drift between pages.
   - Its slot assignment watches open/close while rows arrive. Ours overlaps intervals, so a lane's
     slots come from interval overlap: two things that were in flight at the same time never share a
     row slot and never hide each other. */

/** Row height in pixels. Must equal the row height in trace.css, or the graph and the text stop lining up. */
export const ROW_HEIGHT = 22;
/** Horizontal room for one concurrent slot inside a lane. Mirrored in trace.css. */
export const SLOT_WIDTH = 14;
/** Room on each side of a lane's slots, so a node never touches the lane border. */
export const COLUMN_PADDING = 14;
/** A lane narrower than this is unreadable, and a lane wider than it needs is wasted scroll. */
export const MIN_COLUMN_WIDTH = 132;
/** Beyond five overlapping things in one lane, the sixth shares the last slot rather than growing the column. */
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

/**
 * Turns the records the action returned into rows, lanes and edges.
 *
 * rows    : one per record, in the order the server sent them (which is sequence order, oldest first)
 * lanes   : the columns, with their pixel position already decided
 * edges   : parent → child, by row index; a parent outside this page is counted, not invented
 */
export function layout(records) {
  const list = Array.isArray(records) ? records : [];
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
      sequence: Number(record.sequence ?? 0),
      // Rounded to the millisecond: the server already rounded to one decimal, and sub-millisecond
      // ordering would only add noise to a 22-pixel row.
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
      startRow: rows.length,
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
    // A lane that stars in a "to" position is a destination as well as a source: the columns keep the
    // records that arrive there too, otherwise an arrow would point off the edge of the graph.
    if (to && to !== laneKey) {
      const arrived = lanes.get(to) ?? (() => {
        const made = { key: to, label: laneLabel(to), priority: priorityOf(record.group), group: row.group, rows: [] };
        lanes.set(to, made);
        return made;
      })();
      arrived.priority = Math.min(arrived.priority, priorityOf(record.group));
    }
  }

  // Rows in the same lane are ordered by when they finished, which is already the order of the array;
  // the slot assignment only needs the intervals to be monotonic in "end", and they are.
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

  // Where an arrow points. A "to" that names a lane nobody else used would be an arrow off the edge;
  // the lane exists (it was created while reading the records), so this is only a lookup.
  for (const row of rows) {
    row.toIndex = row.to === null ? -1 : (laneIndexByKey.get(row.to) ?? -1);
  }

  // The bar of a record starts at the row boundary of the moment it began: the last row that had
  // finished before it did. Binary search, because a page of two thousand records is not unusual.
  for (const row of rows) row.startRow = startRowOf(rows, row.start);

  let orphaned = 0;
  for (const row of rows) {
    const parentId = row.record.parent ? String(row.record.parent) : '';
    if (!parentId) continue;
    const parent = byId.get(parentId);
    if (!parent) {
      // Rotation, a filter, or a MinLevel drop. A row whose upstream is not on the page is a root as
      // far as this page can tell — and the page says how many of those there are rather than drawing
      // an edge into nothing.
      orphaned += 1;
      continue;
    }
    row.parentIndex = parent.index;
    parent.children.push(row.index);
  }

  return {
    rows,
    lanes: columns,
    width: x,
    height: rows.length * ROW_HEIGHT,
    orphaned,
    // The earliest start and the latest end, which is what "this page covers 09:12:01–09:12:04" means.
    span: rows.length === 0
      ? null
      : { from: Math.min(...rows.map((row) => row.start)), to: Math.max(...rows.map((row) => row.end)) }
  };
}

/** How many slots a lane needs: the largest number of intervals that were open at the same moment. */
function assignSlots(laneRows) {
  // Per slot, when the last interval placed there ended. A slot is reusable once its interval is over.
  const freeAt = [];
  for (const row of laneRows) {
    let slot = freeAt.findIndex((end) => end <= row.start);
    if (slot < 0) slot = freeAt.length;
    freeAt[slot] = row.end;
    row.slot = Math.min(slot, MAX_SLOTS - 1);
  }
  return Math.max(1, Math.min(MAX_SLOTS, freeAt.length));
}

/** The index of the last row that had finished at or before `moment`; 0 when the moment predates the page. */
function startRowOf(rows, moment) {
  let low = 0;
  let high = rows.length;
  while (low < high) {
    const middle = (low + high) >> 1;
    if (rows[middle].end <= moment) low = middle + 1;
    else high = middle;
  }
  const found = Math.max(0, low - 1);
  return found;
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
