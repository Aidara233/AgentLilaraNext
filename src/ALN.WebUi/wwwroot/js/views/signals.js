/* Signals: the completed flow, as a graph and as words.

   What this page can and cannot show is decided by what the core writes down, not by the drawing:

   - a record is written once, when the work ends, so the graph is a waterfall of finished things. An
     operation still running has not written anything yet — there is no in-flight line to draw, and
     inventing one would be the page telling a story the log never told.
   - a row whose parent is not in the window (filtered, rotated away, or dropped by MinLevel) is drawn as
     a root with a mark, and the count of those is in the footer. It is not silently re-parented.
   - the window is in memory: ten thousand records by default. Older pages come from the same window via
     the sequence cursor, so once something has rotated out, "load older" stops. It says so when the
     window is empty rather than pretending it reached the beginning.

   The step filter is a server question (a run can be older than one page); everything else — group,
   level, failures — narrows what is already loaded, so a chip does not cost a round trip. */

import { h, clear, badge, clock, duration, kv } from '../ui.js';
import { layout, ancestorsOf, descendantsOf, ROW_HEIGHT } from '../signals/trace.js';
import { createGraph, createText } from '../signals/render.js';

const LIMITS = [200, 500, 1000, 2000];
const LEVELS = [
  ['all', '全部级别'],
  ['info', 'Info 及以上'],
  ['warn', 'Warn 及以上'],
  ['error', '只有 Error'],
];
const FAILED = /fail|denied|crashed|timeout/i;

/* Kept across re-mounts: navigating away and back should not lose which run somebody was reading, and a
   live tick never re-mounts at all (main.js calls the tick this page returns). */
const state = {
  step: '',
  limit: 500,
  level: 'all',
  hidden: new Set(),
  onlyFailed: false,
  paused: false,
  autoscroll: true,
  selectedId: '',
};

export const signals = {
  id: 'signals',
  title: '信号',
  wide: true,
  full: true,
  hint: '完成时刻的瀑布：每条记录都是它结束时写下的，箭头是它去了哪里，竖线是它花了多久。',

  async mount(root, ctx) {
    if (!ctx.allowed('signals.recent')) {
      root.append(ctx.noPermission('signals.recent'));
      return;
    }

    let records = [];
    let bounds = { first: 0, last: 0, earlier: 0, later: 0, matched: 0, window: 0 };
    let layoutResult = layout([]);
    let groups = [];
    let hoverIndex = -1;
    // ---- panes ----

    const graphPane = h('div', { class: 'trace-graph' });
    const textPane = h('div', { class: 'trace-text' });
    const detailPane = h('div', { class: 'trace-detail' });
    const graph = createGraph(graphPane, { onSelect: select, onHover: hover });
    const text = createText(textPane, { onSelect: select });

    const foot = h('div', { class: 'trace-foot' });

    // ---- toolbar ----

    const stepSelect = h('select', { onchange: (event) => { state.step = event.currentTarget.value; void reload(); } });
    const levelSelect = h('select', {
      onchange: (event) => { state.level = event.currentTarget.value; render(); },
    }, LEVELS.map(([value, label]) => h('option', { value, text: label })));
    levelSelect.value = state.level;

    const limitSelect = h('select', {
      onchange: (event) => { state.limit = Number(event.currentTarget.value); void reload(); },
    }, LIMITS.map((value) => h('option', { value: String(value), text: `${value} 条` })));
    limitSelect.value = String(state.limit);

    const chips = h('div', { class: 'trace-chips' });
    const failedToggle = h('input', {
      type: 'checkbox',
      checked: state.onlyFailed,
      onchange: (event) => { state.onlyFailed = event.currentTarget.checked; render(); },
    });
    const pausedToggle = h('input', {
      type: 'checkbox',
      checked: state.paused,
      onchange: (event) => { state.paused = event.currentTarget.checked; },
    });
    const autoscrollToggle = h('input', {
      type: 'checkbox',
      checked: state.autoscroll,
      onchange: (event) => { state.autoscroll = event.currentTarget.checked; },
    });

    const olderButton = h('button', {
      class: 'act', type: 'button', text: '更早', title: '按序号游标往前翻一页',
      onclick: () => void older(),
    });
    const reloadButton = h('button', { class: 'act', type: 'button', text: '刷新', onclick: () => void reload() });
    const newestButton = h('button', {
      class: 'act', type: 'button', text: '最新', title: '回到底部并保持自动滚动',
      onclick: () => { state.autoscroll = true; autoscrollToggle.checked = true; graph.scrollToEnd(); text.scrollToEnd(); },
    });

    const toolbar = h('div', { class: 'trace-toolbar' },
      h('span', { class: 'field-label', text: '激活' }), stepSelect,
      h('span', { class: 'field-label', text: '级别' }), levelSelect,
      h('span', { class: 'field-label', text: '窗口' }), limitSelect,
      chips,
      h('label', { class: 'trace-chip' }, failedToggle, '只看失败'),
      h('label', { class: 'trace-chip' }, pausedToggle, '暂停'),
      h('label', { class: 'trace-chip' }, autoscrollToggle, '自动滚底'),
      h('div', { class: 'spacer' }),
      olderButton, newestButton, reloadButton);

    root.append(h('div', { class: 'trace-page' },
      toolbar,
      h('div', { class: 'trace-panes' }, graphPane, textPane, detailPane),
      foot));

    // ---- scroll sync ----

    // Both panes have the same geometry (a 24px sticky header over 22px rows), so the whole vertical
    // state is one number. Guarded, because setting scrollTop fires the other pane's handler.
    let syncing = false;
    graph.scroller.addEventListener('scroll', () => {
      if (syncing) return;
      syncing = true;
      text.scroller.scrollTop = graph.scroller.scrollTop;
      syncing = false;
    });
    text.scroller.addEventListener('scroll', () => {
      if (syncing) return;
      syncing = true;
      graph.scroller.scrollTop = text.scroller.scrollTop;
      syncing = false;
    });

    // ---- reading ----

    async function reload() {
      const args = { limit: state.limit };
      if (state.step) args.step = state.step;
      const page = await ctx.api.invoke('signals.recent', args);
      records = page?.records ?? [];
      bounds = {
        first: records.length > 0 ? records[0].sequence : 0,
        last: records.length > 0 ? records[records.length - 1].sequence : 0,
        earlier: page?.earlier ?? 0,
        later: page?.later ?? 0,
        matched: page?.matched ?? records.length,
        window: page?.window ?? records.length,
      };
      await loadSteps();
      render();
      if (state.autoscroll) {
        graph.scrollToEnd();
        text.scrollToEnd();
      }
    }

    async function older() {
      const before = records.length > 0 ? records[0].sequence : 0;
      if (!before) return;
      const args = { limit: state.limit, before };
      if (state.step) args.step = state.step;
      const page = await ctx.api.invoke('signals.recent', args);
      const added = page?.records?.length ?? 0;
      if (added === 0) {
        ctx.notify('窗口里没有更早的记录了。', 'bad');
        return;
      }
      records = [...page.records, ...records];
      bounds.first = records[0].sequence;
      bounds.earlier = page.earlier ?? 0;
      render();
      // Keep the row under the reader's eye where it was: the page grew above it by `added` rows.
      graph.scroller.scrollTop += added * ROW_HEIGHT;
      text.scroller.scrollTop += added * ROW_HEIGHT;
    }

    async function loadSteps() {
      const listed = await ctx.api.invoke('signals.steps', { limit: 50 });
      const steps = listed?.steps ?? [];
      const keep = state.step;
      clear(stepSelect);
      stepSelect.append(h('option', { value: '', text: '最近事件（全部激活）' }));
      for (const step of steps) {
        const ending = step.failures > 0 ? ` · ${step.failures} 失败` : '';
        stepSelect.append(h('option', {
          value: step.id,
          text: `${clock(step.at)} · ${step.name || step.from || '—'} · ${step.records} 条${ending}`,
        }));
      }
      // The selected run may have rotated out of the window; the empty option is then the honest choice.
      if (keep && [...stepSelect.options].some((option) => option.value === keep)) stepSelect.value = keep;
      else if (keep) state.step = '';
    }

    // ---- filtering and layout (client side, over what is loaded) ----

    function levelRank(level) {
      const value = String(level ?? '').toLowerCase();
      if (value === 'error') return 3;
      if (value === 'warn') return 2;
      if (value === 'debug') return 0;
      return 1;
    }

    function passes(record) {
      if (state.hidden.has(record.group)) return false;
      if (state.onlyFailed && !FAILED.test(String(record.outcome ?? ''))) return false;
      if (state.level !== 'all' && levelRank(record.level) < levelRank(state.level)) return false;
      return true;
    }

    function renderChips() {
      clear(chips);
      for (const group of groups) {
        const on = !state.hidden.has(group.name);
        chips.append(h('label', { class: `trace-chip${on ? ' on' : ''}` },
          h('input', {
            type: 'checkbox',
            checked: on,
            onchange: (event) => {
              if (event.currentTarget.checked) state.hidden.delete(group.name);
              else state.hidden.add(group.name);
              render();
            },
          }),
          group.name,
          h('span', { class: 'n', text: String(group.count) })));
      }
    }

    function render() {
      const visible = records.filter(passes);
      layoutResult = layout(visible);
      graph.setLayout(layoutResult);
      text.setLayout(layoutResult);

      // The chips count everything loaded, not what survived the filter: "this group has 40 records and
      // none of them are currently shown" is information, and hiding it would leave a page that looks
      // empty with no way to tell why.
      const counts = new Map();
      for (const record of records) {
        const key = record.group || '—';
        counts.set(key, (counts.get(key) ?? 0) + 1);
      }
      groups = [...counts.entries()].map(([name, count]) => ({ name, count }));
      renderChips();

      const selected = state.selectedId
        ? layoutResult.rows.find((row) => row.id === state.selectedId)
        : null;
      showDetail(selected ?? (hoverIndex >= 0 ? layoutResult.rows[hoverIndex] : null));

      // Keep the highlight: a locked row keeps its own branch lit while the pointer is elsewhere.
      const anchor = selected ?? (hoverIndex >= 0 ? layoutResult.rows[hoverIndex] : null);
      highlight(anchor);

      foot.replaceChildren(
        h('span', { text: `${visible.length} / ${records.length} 条显示` }),
        h('span', { text: `窗口 ${bounds.window} 条 · 更早还有 ${bounds.earlier} 条` }),
        h('span', { text: `车道 ${layoutResult.lanes.length} · 缺上游 ${layoutResult.orphaned}` }),
        layoutResult.span
          ? h('span', { text: `覆盖 ${clock(new Date(layoutResult.span.from).toISOString())}–${clock(new Date(layoutResult.span.to).toISOString())}` })
          : h('span', { text: '窗口里没有记录' }),
        h('span', {
          class: 'hint',
          style: 'margin:0',
          text: '图只画已结束的操作：一条记录在它结束时才写下，所以飞行中的请求不在这张图上。',
        }));
    }

    function highlight(anchorRow) {
      if (!anchorRow) {
        graph.setHighlight([]);
        text.setHighlight([]);
        return;
      }
      const set = [anchorRow.index, ...ancestorsOf(layoutResult.rows, anchorRow),
        ...descendantsOf(layoutResult.rows, anchorRow)];
      graph.setHighlight(set);
      text.setHighlight(set);
    }

    function select(index) {
      const row = layoutResult.rows[index];
      if (!row) return;
      state.selectedId = row.id;
      render();
      // Where the row ended up after the re-layout (a filter can move it), then make it visible again.
      const again = layoutResult.rows.find((candidate) => candidate.id === state.selectedId);
      if (again) {
        graph.reveal(again.index);
        text.reveal(again.index);
      }
    }

    function hover(index) {
      if (index === hoverIndex) return;
      hoverIndex = index;
      const row = index >= 0 ? layoutResult.rows[index] : null;
      // A hover only previews: without a locked row, moving off it puts the page back to normal.
      if (!state.selectedId) {
        highlight(row);
        showDetail(row);
      }
    }

    function showDetail(row) {
      clear(detailPane);
      if (!row) {
        detailPane.append(
          h('div', { class: 'placeholder', text: '点击一行查看它的字段、上游和下游。' }),
          h('p', { class: 'hint' }, '竖线是耗时：从那一行开始，到这条记录写下为止。箭头是去向，模块自己的记录没有去向。'),
          h('p', { class: 'hint' },
            '这张图只画已经结束的操作——一条记录是它结束时才写下的，所以一个还卡在模型请求上的会话，在图上是一片安静，不是一根没闭合的线。'),
          h('p', { class: 'hint' },
            '左边有黄条的行，是它的上游不在这一页里（被过滤、被级别挡掉，或者已经滚出内存窗口）。它们按根画，不会被接到别人身上。'),
          h('p', { class: 'hint' },
            '「更早」翻的是内存窗口（默认一万条）里的游标；超出窗口的记录这一页取不到，也不会假装取到。'));
        return;
      }
      const record = row.record;
      const locked = state.selectedId === row.id;
      detailPane.append(
        h('h3', { text: record.name || '（无名记录）' }),
        kv([
          ['时间', clock(record.at)],
          ['级别', badge(record.level ?? '—', levelKind(record.level))],
          ['分组', record.group ?? '—'],
          ['机制', record.mechanism || '—'],
          ['从', record.from || '—'],
          ['到', record.to || '—'],
          ['结果', badge(record.outcome ?? '—', FAILED.test(String(record.outcome ?? '')) ? 'bad' : 'ok')],
          ['耗时', duration(record.durationMs)],
          ['步骤', record.step ?? '—'],
          ['序号', String(record.sequence ?? '—')],
          ['id', record.id ?? '—'],
          ['父', record.parent ?? '（这一页里没有上游）'],
        ]));

      const links = h('div', { class: 'trace-links' });
      if (row.parentIndex >= 0) {
        links.append(h('button', { class: 'act', type: 'button', text: '上游', onclick: () => select(row.parentIndex) }));
      }
      for (const child of row.children.slice(0, 6)) {
        links.append(h('button', {
          class: 'act', type: 'button', text: `下游 ${clock(layoutResult.rows[child].record.at)}`,
          onclick: () => select(child),
        }));
      }
      if (row.children.length > 6) links.append(h('span', { class: 'hint', text: `另有 ${row.children.length - 6} 个下游` }));
      if (locked) {
        links.append(h('button', {
          class: 'act danger', type: 'button', text: '取消锁定',
          onclick: () => { state.selectedId = ''; render(); },
        }));
      }
      detailPane.append(links);

      if (record.detail) detailPane.append(h('pre', { text: JSON.stringify(record.detail, null, 2) }));
    }

    // ---- live ----

    async function tick() {
      if (state.paused) return;
      const last = records.length > 0 ? records[records.length - 1].sequence : 0;
      const args = { limit: 1000, after: last };
      if (state.step) args.step = state.step;
      const page = await ctx.api.invoke('signals.recent', args);
      const fresh = page?.records ?? [];
      if (fresh.length === 0) {
        await loadSteps();
        return;
      }
      records = [...records, ...fresh];
      bounds.last = records[records.length - 1].sequence;
      bounds.window = page.window ?? bounds.window;
      await loadSteps();
      render();
      if (state.autoscroll) {
        graph.scrollToEnd();
        text.scrollToEnd();
      }
    }

    await reload();

    return {
      tick,
      dispose() {
        // Nothing to stop: the tick lives in the shell's timer, and this page owns no handle. Saying so
        // is the point — a disposer that does nothing is better than one that pretends to.
        state.selectedId = '';
      },
    };
  },
};

function levelKind(level) {
  const value = String(level ?? '').toLowerCase();
  if (value === 'error') return 'bad';
  if (value === 'warn') return 'warn';
  return 'info';
}
