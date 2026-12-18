namespace Meterist.Core.Reporting;

/// <summary>
/// The style and the one inline script of the evaluator report. The script has no external resource, no network call and no storage: it
/// filters and sorts the rows already in the page and draws a turn's timeline from the step data in a <c>data-steps</c> attribute. Nothing it
/// shows is put into the page as markup: every value goes in with <c>textContent</c> or as a style number.
/// </summary>
public static class TurnReportAssets
{
    public const string Css = """
        :root {
          color-scheme: light dark;
          --series-1: #257de0; --series-2: #f47230; --series-3: #00b894; --series-4: #f2a600;
          --series-5: #ee7fac; --series-6: #008a17; --series-7: #6a4ce2; --series-8: #ec4647;
          --s-several: #6b6f76; --s-other: #9a9da3; --s-none: #cfd1d4;
          --grid-match: #6a4ce2; --grid-differ: #f2a600;
        }
        @media (prefers-color-scheme: dark) {
          :root:where(:not([data-theme="light"])) {
            --series-1: #338ced; --series-2: #e76624; --series-3: #00a888; --series-4: #d28e05;
            --series-5: #e24d8b; --series-6: #0aac23; --series-7: #9887ef; --series-8: #eb6263;
            --s-several: #9aa0a8; --s-other: #6f737a; --s-none: #474b52;
            --grid-match: #9887ef; --grid-differ: #d28e05;
          }
        }
        :root[data-theme="dark"] {
          --series-1: #338ced; --series-2: #e76624; --series-3: #00a888; --series-4: #d28e05;
          --series-5: #e24d8b; --series-6: #0aac23; --series-7: #9887ef; --series-8: #eb6263;
          --s-several: #9aa0a8; --s-other: #6f737a; --s-none: #474b52;
          --grid-match: #9887ef; --grid-differ: #d28e05;
        }
        /* The shared report is a reading column; this one is a working table, so it uses the window with a narrow margin. Prose stays readable. */
        .page { max-width: none; padding: 28px 16px 48px; }
        .page .audit-intro, .page .small-note, .page .privacy-banner { max-width: 125ch; }
        .privacy-banner { border: 2px solid #b3261e; background: #fdecea; color: #410e0b; padding: 0.75rem 1rem; margin: 1rem 0; border-radius: 6px; }
        .prompt { white-space: pre-wrap; word-break: break-word; min-width: 14rem; max-width: 40rem; font-size: 0.85em; }
        .chain .call, td.logged { white-space: nowrap; }
        td, th { vertical-align: top; }
        details summary { cursor: pointer; color: var(--text-dim); }
        details.user-group { margin: 1.25rem 0; border-top: 1px solid var(--line); padding-top: 0.5rem; }
        details.user-group > summary { font-size: 1.05em; color: inherit; }

        .swatch { display: inline-block; width: 10px; height: 10px; border-radius: 2px; margin-right: 6px; vertical-align: baseline; }
        .legend { display: flex; flex-wrap: wrap; gap: 4px 16px; font-size: 12.5px; color: var(--text-dim); }
        .legend-item { white-space: nowrap; }
        svg.daymix { width: 100%; max-width: 1300px; height: auto; }
        svg.daymix .grid { stroke: var(--line); stroke-width: 1; }
        svg.daymix .baseline { stroke: var(--line-strong); stroke-width: 1; }
        svg.daymix text.axis { fill: var(--text-dim); font-size: 11px; font-family: var(--font-body); }
        svg.daymix g:focus { outline: 2px solid var(--text-dim); outline-offset: 2px; }
        details.mix-table { margin-top: 6px; }

        table.routing td.cell-match { background: color-mix(in srgb, var(--grid-match) calc(14% + var(--p) * 50%), transparent); }
        table.routing td.cell-differ { background: color-mix(in srgb, var(--grid-differ) calc(14% + var(--p) * 50%), transparent); }
        table.routing td.cell-mixed { background: color-mix(in srgb, var(--s-several) calc(10% + var(--p) * 30%), transparent); }
        .swatch-match { background: color-mix(in srgb, var(--grid-match) 55%, transparent); }
        .swatch-differ { background: color-mix(in srgb, var(--grid-differ) 55%, transparent); }
        .swatch-mixed { background: color-mix(in srgb, var(--s-several) 35%, transparent); }
        td.time-cell { white-space: nowrap; }

        .filter-bar { display: flex; flex-wrap: wrap; gap: 8px 12px; align-items: end; margin: 12px 0; padding: 10px 12px; border: 1px solid var(--line); border-radius: 6px; background: var(--bg-elevated); position: sticky; top: 0; z-index: 2; }
        .filter-bar label { display: flex; flex-direction: column; gap: 2px; font-size: 11px; text-transform: uppercase; letter-spacing: 0.04em; color: var(--text-dim); }
        .filter-bar input[type=date] { font: inherit; font-size: 13px; color: var(--text); background: var(--bg); border: 1px solid var(--line-strong); border-radius: 4px; padding: 3px 6px; color-scheme: light dark; }
        .filter-bar input[type=search], .filter-bar select { font: inherit; font-size: 13px; color: var(--text); background: var(--bg); border: 1px solid var(--line-strong); border-radius: 4px; padding: 4px 6px; max-width: 16rem; }
        .filter-bar input[type=search] { min-width: 14rem; }
        .filter-bar .check { flex-direction: row; align-items: center; gap: 6px; text-transform: none; letter-spacing: 0; font-size: 13px; color: var(--text); }
        .filter-bar button { font: inherit; font-size: 13px; padding: 4px 10px; border: 1px solid var(--line-strong); border-radius: 4px; background: var(--bg); color: var(--text); cursor: pointer; }
        .filter-status { font-size: 13px; color: var(--text-dim); margin-left: auto; align-self: center; }
        th button.sort { all: unset; cursor: pointer; text-decoration: underline dotted; }
        th button.sort:focus-visible { outline: 2px solid var(--text-dim); }
        th button.sort[data-dir="asc"]::after { content: " \25B2"; font-size: 0.8em; }
        th button.sort[data-dir="desc"]::after { content: " \25BC"; font-size: 0.8em; }

        button.tl-toggle { all: unset; cursor: pointer; display: inline-block; width: 1.4em; color: var(--text-dim); }
        button.tl-toggle:focus-visible { outline: 2px solid var(--text-dim); border-radius: 3px; }
        tr.timeline-row > td { padding: 6px 10px 14px 28px; background: var(--bg-elevated); border-bottom: 1px solid var(--line); }
        .timeline { display: flex; flex-direction: column; gap: 3px; font-size: 12.5px; position: sticky; left: 0; width: min(2400px, calc(100vw - 112px)); }
        .tl-head { color: var(--text-dim); margin-bottom: 4px; }
        .tl-legend { display: flex; flex-wrap: wrap; gap: 4px 14px; color: var(--text-dim); margin-bottom: 4px; }
        .tl-row { display: grid; grid-template-columns: minmax(12rem, 22rem) 1fr; gap: 10px; align-items: center; }
        .tl-label { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
        .tl-track { position: relative; height: 18px; border-left: 1px solid var(--line-strong); }
        .tl-bar { position: absolute; top: 2px; height: 14px; min-width: 2px; border-radius: 0 4px 4px 0; overflow: hidden; }
        .tl-note { position: absolute; top: 0; line-height: 18px; font-size: 11.5px; color: var(--text-dim); white-space: nowrap; }
        .short { color: var(--accent-ink); }
        .thin-tag { display: inline-block; margin-top: 2px; padding: 0 5px; border: 1px solid var(--line-strong); border-radius: 3px; font-size: 11.5px; color: var(--text-dim); white-space: nowrap; }
        .tl-note-in { display: block; padding: 0 6px; line-height: 14px; font-size: 11px; color: #fff; white-space: nowrap; }
        .tl-axis .tl-track { height: 16px; border-left: none; }
        .tl-tick { position: absolute; top: 0; font-size: 11px; color: var(--text-dim); transform: translateX(-50%); white-space: nowrap; }
        .tl-tick.first { transform: none; }
        .tl-tick.last { transform: translateX(-100%); }
        .k-m { background: var(--series-1); } .k-t { background: var(--series-2); } .k-c { background: var(--series-3); } .k-s { background: var(--series-7); } .k-o { background: var(--s-other); }
        """;

    public const string Script = """
        (function () {
          'use strict';
          var root = document.getElementById('turns-root');
          if (!root) { return; }

          var bodies = Array.prototype.slice.call(root.querySelectorAll('tbody.turn'));
          var days = Array.prototype.slice.call(root.querySelectorAll('.day-block')).map(function (d) {
            return { el: d, rows: Array.prototype.slice.call(d.querySelectorAll('tbody.turn')) };
          });
          var groups = Array.prototype.slice.call(root.querySelectorAll('details.user-group')).map(function (g) {
            return { el: g, days: days.filter(function (d) { return g.contains(d.el); }), open0: g.open };
          });

          var userRows = new Map();
          Array.prototype.forEach.call(root.querySelectorAll('tr[data-user-row]'), function (r) { userRows.set(r.getAttribute('data-user-row'), r); });

          var q = document.getElementById('f-search');
          var selects = {
            user: document.getElementById('f-user'),
            model: document.getElementById('f-model'),
            mode: document.getElementById('f-mode'),
            state: document.getElementById('f-state'),
            run: document.getElementById('f-run')
          };
          var differs = document.getElementById('f-differs');
          var shortOnly = document.getElementById('f-short');
          var thinOnly = document.getElementById('f-thin');
          var fromDay = document.getElementById('f-from');
          var toDay = document.getElementById('f-to');
          var status = document.getElementById('f-status');
          var clear = document.getElementById('f-clear');
          var timer = null;

          function apply() {
            var text = q.value.trim().toLowerCase();
            var want = {};
            // The dates are UTC calendar days, both ends included: a turn is kept if its time falls from the start of the first day up to the end of the last.
            var lo = dayStart(fromDay.value), hi = dayStart(toDay.value);
            hi = hi === null ? null : hi + 86400000;
            var active = text !== '' || differs.checked || shortOnly.checked || thinOnly.checked || lo !== null || hi !== null;
            Object.keys(selects).forEach(function (k) {
              want[k] = selects[k].value;
              if (want[k] !== '') { active = true; }
            });

            var shown = 0;
            bodies.forEach(function (tb) {
              var d = tb.dataset;
              var ok = (want.user === '' || d.user === want.user) &&
                       (want.model === '' || d.model === want.model) &&
                       (want.mode === '' || d.mode === want.mode) &&
                       (want.state === '' || d.state === want.state) &&
                       (want.run === '' || d.run === want.run) &&
                       (!differs.checked || d.differs === '1') &&
                       (!shortOnly.checked || d.short === '1') &&
                       (!thinOnly.checked || d.thin === '1') &&
                       (lo === null || Number(d.time) >= lo) &&
                       (hi === null || Number(d.time) < hi);
              if (ok && text !== '') {
                if (tb._s === undefined) { tb._s = (d.user + ' ' + tb.rows[0].textContent).toLowerCase(); }
                ok = tb._s.indexOf(text) !== -1;
              }
              tb.hidden = !ok;
              if (ok) { shown++; }
            });

            days.forEach(function (d) {
              d.el.hidden = !d.rows.some(function (r) { return !r.hidden; });
            });
            groups.forEach(function (g) {
              var any = g.days.some(function (d) { return !d.el.hidden; });
              g.el.hidden = !any;
              g.el.open = active ? any : g.open0;
            });

            status.textContent = 'Showing ' + shown.toLocaleString() + ' of ' + bodies.length.toLocaleString() + ' turns';
            refreshCounts();
          }

          function fmt(n) { return n.toLocaleString('en-US'); }

          function stamp(ms) {
            var iso = new Date(ms).toISOString();
            return iso.slice(0, 10) + ' ' + iso.slice(11, 16);
          }

          // The Users table, each user's heading and each day's heading count only the turns the filters leave showing.
          function refreshCounts() {
            var per = new Map();
            bodies.forEach(function (tb) {
              if (tb.hidden) { return; }
              var d = tb.dataset, t = Number(d.time);
              var u = per.get(d.user);
              if (!u) { u = { n: 0, days: new Set(), convs: new Set(), lo: Infinity, hi: -Infinity }; per.set(d.user, u); }
              u.n++;
              u.days.add(new Date(t).toISOString().slice(0, 10));
              if (d.conv) { u.convs.add(d.conv); }
              if (t < u.lo) { u.lo = t; }
              if (t > u.hi) { u.hi = t; }
            });

            userRows.forEach(function (row, key) {
              var u = per.get(key);
              row.hidden = !u;
              if (!u) { return; }
              row.querySelector('.u-turns').textContent = fmt(u.n);
              row.querySelector('.u-days').textContent = fmt(u.days.size);
              row.querySelector('.u-convs').textContent = u.convs.size > 0 ? fmt(u.convs.size) : '-';
              row.querySelector('.u-first').textContent = stamp(u.lo);
              row.querySelector('.u-last').textContent = stamp(u.hi);
            });

            groups.forEach(function (g) {
              var u = per.get(g.el.getAttribute('data-user'));
              var stats = g.el.querySelector('.g-stats');
              if (!u || !stats) { return; }
              stats.textContent = fmt(u.n) + ' turn(s) on ' + fmt(u.days.size) + ' day(s)' + (u.convs.size > 0 ? ' in ' + fmt(u.convs.size) + ' conversation(s)' : '');
            });

            days.forEach(function (d) {
              var count = d.el.querySelector('.d-count');
              if (count) { count.textContent = fmt(d.rows.filter(function (r) { return !r.hidden; }).length); }
            });
          }

          function dayStart(value) {
            var m = /^(\d{4})-(\d{2})-(\d{2})$/.exec(value || '');
            return m ? Date.UTC(Number(m[1]), Number(m[2]) - 1, Number(m[3])) : null;
          }

          function later() {
            if (timer) { clearTimeout(timer); }
            timer = setTimeout(apply, 150);
          }

          q.addEventListener('input', later);
          Object.keys(selects).forEach(function (k) { selects[k].addEventListener('change', apply); });
          differs.addEventListener('change', apply);
          shortOnly.addEventListener('change', apply);
          thinOnly.addEventListener('change', apply);
          fromDay.addEventListener('change', apply);
          toDay.addEventListener('change', apply);
          clear.addEventListener('click', function () {
            q.value = '';
            Object.keys(selects).forEach(function (k) { selects[k].value = ''; });
            differs.checked = false;
            shortOnly.checked = false;
            thinOnly.checked = false;
            fromDay.value = '';
            toDay.value = '';
            apply();
          });

          // Sorting: a day's turns are reordered by a number kept on each turn.
          root.addEventListener('click', function (e) {
            var b = e.target.closest ? e.target.closest('button.sort') : null;
            if (b) {
              var table = b.closest('table');
              var key = b.getAttribute('data-key');
              var dir = b.getAttribute('data-dir') === 'asc' ? 'desc' : 'asc';
              Array.prototype.forEach.call(table.querySelectorAll('button.sort'), function (x) { x.removeAttribute('data-dir'); });
              b.setAttribute('data-dir', dir);
              var rows = Array.prototype.slice.call(table.querySelectorAll('tbody.turn'));
              rows.sort(function (a, c) {
                var x = Number(a.dataset[key]), y = Number(c.dataset[key]);
                return dir === 'asc' ? x - y : y - x;
              });
              rows.forEach(function (r) { table.appendChild(r); });
              return;
            }

            var t = e.target.closest ? e.target.closest('button.tl-toggle') : null;
            if (t) { toggle(t); }
          });

          function toggle(button) {
            var tb = button.closest('tbody.turn');
            var row = tb.querySelector('tr.timeline-row');
            var open = row.hidden;
            row.hidden = !open;
            button.setAttribute('aria-expanded', open ? 'true' : 'false');
            button.textContent = open ? '\u25BE' : '\u25B8';
            if (open && !row.getAttribute('data-built')) {
              build(tb, row.querySelector('.timeline'));
              row.setAttribute('data-built', '1');
            }
          }

          var KIND = { m: 'model call', t: 'tool', c: 'connector', s: 'search', o: 'other' };

          function el(tag, cls, text) {
            var n = document.createElement(tag);
            if (cls) { n.className = cls; }
            if (text !== undefined) { n.textContent = text; }
            return n;
          }

          function secs(ms) { return (ms / 1000).toFixed(1) + ' s'; }

          function build(tb, host) {
            var steps = [];
            try { steps = JSON.parse(tb.dataset.steps || '[]'); } catch (err) { steps = []; }
            var total = Number(tb.dataset.total) || 1;

            var inCalls = 0;
            steps.forEach(function (s) { if (s[0] === 'm' && s[3] >= 0) { inCalls += s[3]; } });
            var turnMs = Number(tb.dataset.secs);
            var coverage = turnMs > 0 ? ' Recorded model calls cover ' + Math.min(100, Math.round(inCalls / turnMs * 100)) + '% of the turn (' + (inCalls / 1000).toFixed(1) + ' s of ' + (turnMs / 1000).toFixed(1) + ' s); the rest is time inside no recorded model call.' : '';
            host.appendChild(el('div', 'tl-head',
              'Turn ' + (turnMs >= 0 ? (turnMs / 1000).toFixed(1) + ' s' : '(length unknown)') +
              ' \u00B7 ' + steps.length + ' step(s). Bars start where the step started, relative to the start of the turn.' + coverage));

            var legend = el('div', 'tl-legend');
            Object.keys(KIND).forEach(function (k) {
              var item = el('span');
              var sw = el('span', 'swatch k-' + k);
              item.appendChild(sw);
              item.appendChild(document.createTextNode(KIND[k]));
              legend.appendChild(item);
            });
            host.appendChild(legend);

            var axis = el('div', 'tl-row tl-axis');
            axis.appendChild(el('div'));
            var track = el('div', 'tl-track');
            [0, 0.25, 0.5, 0.75, 1].forEach(function (f) {
              var tick = el('span', 'tl-tick' + (f === 0 ? ' first' : f === 1 ? ' last' : ''), secs(total * f));
              tick.style.left = (f * 100) + '%';
              track.appendChild(tick);
            });
            axis.appendChild(track);
            host.appendChild(axis);

            steps.forEach(function (s) {
              var kind = s[0], name = s[1], start = s[2], dur = s[3];
              var row = el('div', 'tl-row');
              var label = el('div', 'tl-label');
              label.appendChild(el('span', 'swatch k-' + kind));
              label.appendChild(document.createTextNode(name));
              label.title = KIND[kind] + ': ' + name;
              row.appendChild(label);

              var tr = el('div', 'tl-track');
              if (start >= 0 && dur >= 0) {
                var left = Math.min(start / total * 100, 100);
                var width = Math.max(dur / total * 100, 0.3);
                var bar = el('div', 'tl-bar k-' + kind);
                bar.style.left = left + '%';
                bar.style.width = Math.min(width, 100 - left) + '%';
                tr.appendChild(bar);
                var note = secs(dur);
                if (kind === 'm') {
                  if (s[4] !== null && s[5] !== null) { note += ' \u00B7 ' + Number(s[4]).toLocaleString() + ' in / ' + Number(s[5]).toLocaleString() + ' out'; }
                  if (s[6]) { note += ' \u00B7 ended: ' + s[6]; }
                }
                // The note goes beside the bar where there is room, and inside it when the bar is long and fills the track.
                var end = left + Math.min(width, 100 - left);
                if (end <= 68) {
                  var after = el('span', 'tl-note', note);
                  after.style.left = end + '%';
                  after.style.marginLeft = '6px';
                  tr.appendChild(after);
                } else if (left >= 32) {
                  var before = el('span', 'tl-note', note);
                  before.style.right = (100 - left) + '%';
                  before.style.marginRight = '6px';
                  tr.appendChild(before);
                } else {
                  bar.appendChild(el('span', 'tl-note-in', note));
                }
              } else {
                tr.appendChild(el('span', 'tl-note', 'no timing'));
              }
              row.appendChild(tr);
              host.appendChild(row);
            });
          }

          apply();
        })();
        """;
}
