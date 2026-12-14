'use strict';
/* Battery Monitor dashboard. Talks to the host with chrome.webview.postMessage({id, op, args})
   and receives {id, ok, data | error}. All data comes from the service through the host. */

const $ = s => document.querySelector(s), $$ = s => [...document.querySelectorAll(s)];
const esc = s => String(s ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));

/* ---------- host bridge ---------- */
const pending = new Map();
let seq = 0;
if (window.chrome?.webview) {
  chrome.webview.addEventListener('message', e => {
    const m = e.data, p = pending.get(m?.id);
    if (!p) return;
    pending.delete(m.id);
    m.ok ? p.res(m.data) : p.rej(new Error(m.error || 'failed'));
  });
}
// Ops that open a Windows file dialog wait for the user, so they have no timeout.
const NO_TIMEOUT = new Set(['export_csv', 'pick_program']);
function call(op, args = {}) {
  return new Promise((res, rej) => {
    if (!window.chrome?.webview) { rej(new Error('no_host')); return; }
    const id = ++seq;
    pending.set(id, { res, rej });
    chrome.webview.postMessage({ id, op, args });
    if (!NO_TIMEOUT.has(op)) setTimeout(() => { if (pending.delete(id)) rej(new Error('timeout')); }, 20000);
  });
}
/* Writes HTML only when it changed, so live regions are not re-announced on every redraw. */
function setHtml(el, html) { if (el && el.innerHTML !== html) el.innerHTML = html; }
/* Re-renders host's contents and puts keyboard focus back on the same control, found by its data attributes. */
const FOCUS_KEYS = ['data-act', 'data-key', 'data-pid', 'data-t', 'data-yes', 'data-no', 'data-open', 'data-goto', 'data-prot'];
function keepFocus(host, render) {
  const a = document.activeElement;
  const sel = a && host.contains(a) && a !== host
    ? FOCUS_KEYS.filter(k => a.hasAttribute(k)).map(k => `[${k}="${CSS.escape(a.getAttribute(k))}"]`).join('') : '';
  render();
  if (sel) host.querySelector(sel)?.focus();
}
/* One polite live region for the results of actions (they appear inside tables that re-render). */
function announce(msg) { const n = $('#announce'); if (n) { n.textContent = ''; setTimeout(() => { n.textContent = msg; }, 50); } }

/* ---------- formatting ---------- */
const pad = n => String(n).padStart(2, '0');
const hm = t => { const d = new Date(t); return pad(d.getHours()) + ':' + pad(d.getMinutes()); };
/* First number cell of a Statement row: the name's dotted leader carries on through it up to the number. */
const ldCell = v => `<td class="r ldc"><div class="ldr"><span>${v}</span></div></td>`;
const dayLabel = t => new Date(t).toLocaleDateString('en-GB', { weekday: 'short', day: 'numeric', month: 'short' });
const fmtWh = mwh => { const v = Math.abs(mwh) / 1000; return (v < .05 ? 0 : v).toFixed(1) + ' Wh'; };
const fmtW = mw => (Math.abs(mw) / 1000).toFixed(1) + ' W';
const fmtMem = b => b >= 1073741824 ? (b / 1073741824).toFixed(1) + ' GB' : b >= 1048576 ? Math.round(b / 1048576) + ' MB' : b > 0 ? Math.round(b / 1024) + ' KB' : '–';
function fmtDur(sec) {
  sec = Math.round(sec);
  if (sec < 60) return sec <= 0 ? '–' : sec + ' s';
  const m = Math.round(sec / 60), h = Math.floor(m / 60);
  return h > 0 ? `${h} h ${pad(m % 60)} m` : `${m} m`;
}
const fmtLeft = min => { const m = Math.round(min), h = Math.floor(m / 60); return '~' + (h > 0 ? `${h} h ${pad(m % 60)} m` : `${m} m`); };
const iso = t => new Date(t).toISOString();
const errText = e => e?.message === 'service_unavailable' ? 'The Battery Monitor service did not answer. Retry in a moment; if this keeps happening, check that the service is running.'
  : e?.message === 'no_host' ? 'This page only works inside the Battery Monitor window.'
  : e?.message === 'timeout' ? 'The service did not answer in time.' : 'Something went wrong: ' + (e?.message || 'unknown error') + '.';

/* The service answers a failed request with {ok:false,message}; an alert list must be an array. */
function alertList(al) {
  if (al == null) return [];
  if (Array.isArray(al)) return al;
  throw new Error(al.message || 'The service could not list alerts');
}

/* ---------- state ---------- */
const S = {
  view: 'statement', range: 'day', anchor: null, len: 12 * 3600e3, fast: [], fastApps: {}, dom: [0, 1], now: Date.now(), end: Date.now(),
  series: [], sleeps: [], sel: null, stmt: null, status: null, alerts: [],
  open: new Set(), confirm: null, done: {}, suspended: new Set(),
  procs: null, apF: 'all', apOpen: new Set(), apSel: null,
  slDays: 7, slData: null, ru: null, prot: new Set(), protBuilt: new Set(), protUser: new Set(),
};
const loaded = {};
let fontsReady = false;
document.fonts?.ready.then(() => { fontsReady = true; if (S.view === 'statement') drawBal(); });

const skelRows = (n, cols) => Array.from({ length: n }, (_, i) =>
  `<tr class="skel"><td colspan="${cols}"><span class="sk" style="width:${70 - i * 9}%"></span></td></tr>`).join('');

function showError(sel, e, retry) {
  const host = $(sel);
  host.innerHTML = `<div class="errbox" role="alert"><svg class="i"><use href="#i-warn"/></svg><div><b>No data</b><p>${esc(errText(e))}</p><button class="btn" data-retry>Retry</button></div></div>`;
  host.querySelector('[data-retry]').onclick = () => { host.innerHTML = ''; retry(); };
}
const clearError = sel => { $(sel).innerHTML = ''; };

/* ---------- navigation ---------- */
function show(v) {
  if (!$('#v-' + v)) return;
  S.view = v;
  $$('.view').forEach(x => x.classList.toggle('on', x.id === 'v-' + v));
  $$('.nav button').forEach(b => { if (b.dataset.v === v) b.setAttribute('aria-current', 'page'); else b.removeAttribute('aria-current'); });
  window.scrollTo(0, 0);
  if (v === 'statement') { drawBal(); if (!loaded.statement && !S.loadingStmt) loadStatement(true); }
  if (v === 'apps') { loadProcs(!S.procs); sysTick(); }
  if (v === 'sleep') { loadSleep(!S.slData); }
  if (v === 'rules') { loadRules(!S.ru); }
  if (v === 'health') { loadHealth(!S.he); }
  if (v === 'charging') { loadCharging(!S.ch); }
  if (v === 'startup') { loadStartup(!S.su.data); }
  if (v === 'reports') { loadReports(!S.re.list); }
  if (v === 'storage') { loadStorage(); setDomain(); if (!loaded.sgChart) loadStorageChart(true); else drawSg(); }
}
$$('.nav button').forEach(b => b.onclick = () => show(b.dataset.v));

/* ---------- live status (top bar, Balance now, Notices) ---------- */
async function refreshLive() {
  try {
    const [st, al] = await Promise.all([call('status'), call('alerts', { sinceUtc: iso(Date.now() - 24 * 3600e3) })]);
    S.status = st;
    try { S.alerts = alertList(al); } catch { S.alerts = []; } // alerts are secondary: don't blank the dashboard if they are refused
    renderLive(null);
  } catch (e) {
    S.status = null;
    renderLive(e);
  }
}
function renderLive(err) {
  const st = S.status;
  const dot = $('#live-dot'), txt = $('#live-text'), live = $('#live');
  if (err) {
    dot.classList.add('off'); txt.textContent = 'Service not running'; txt.className = 'live-err';
    live.title = errText(err);
    $('#now-pct').textContent = '–'; $('#now-state').textContent = 'no data';
    $('#now-gauge').style.inset = '0 100% 0 0';
    $('#now-draw').textContent = '–'; $('#now-left').textContent = '–'; $('#now-left-k').textContent = 'Time left at this rate'; $('#now-limit').innerHTML = ''; $('#now-cap').textContent = '–'; $('#now-whatif').innerHTML = '';
    $('#notices').innerHTML = `<div class="notice"><svg class="i"><use href="#i-warn"/></svg><div><b>Service not running</b><p>Notices appear when the service is running.</p></div></div>`;
    return;
  }
  dot.classList.remove('off'); txt.className = '';
  const upd = st ? new Date(st.updatedUtc).getTime() : 0;
  const stale = st && Date.now() - upd > 120e3;
  txt.textContent = st ? (stale ? 'Last sample ' + hm(upd) : 'Live · ' + hm(upd)) : 'Waiting for a sample';
  live.title = st ? 'Latest sample ' + new Date(upd).toLocaleTimeString() : 'The service has not taken a sample yet';

  if (st) {
    $('#now-pct').textContent = st.percent >= 0 ? st.percent + '%' : '?%';
    const sp = st.speed || {}, state = sp.state || (st.onAc ? ((st.rateMw ?? 0) > 0 ? 'charging' : 'on AC') : 'discharging');
    const lim = sp.limitPct;
    $('#now-state').textContent = { charging: 'charging', held: 'charging paused', full: 'full', weak_charger: 'on charger, still dropping', discharging: 'on battery' }[state] || (st.onAc ? 'on AC' : 'on battery');
    $('#now-gauge').style.inset = `0 ${100 - Math.max(0, st.percent)}% 0 0`;
    const mw = sp.speedMw ?? st.rateMw;
    $('#now-draw').innerHTML = mw == null ? '–' : `<span class="${mw > 0 ? 'cr' : ''}">${mw < 0 ? '−' : mw > 0 ? '+' : ''}${fmtW(mw)}</span>` +
      (sp.pctPerHour != null && mw !== 0 ? ` <span class="hint nw">${sp.pctPerHour > 0 ? '+' : '−'}${Math.abs(sp.pctPerHour).toFixed(0)}&nbsp;%/h</span>` : '');
    let lk = 'Time left at this rate', lv = st.timeLeftMinutes != null ? fmtLeft(st.timeLeftMinutes) : (st.onAc ? 'on AC' : '–');
    if (state === 'charging') { lk = sp.targetPct && sp.targetPct < 100 ? `To ${sp.targetPct}% (charge limit)` : 'To full'; lv = sp.minutesToTarget != null ? fmtLeft(sp.minutesToTarget) : '–'; }
    else if (state === 'held') { lk = 'Charging'; lv = 'paused at ' + st.percent + '%'; }
    else if (state === 'full') { lk = 'Charging'; lv = 'done'; }
    else if (state === 'weak_charger') { lk = 'Time left at this rate'; lv = st.remainingMwh && mw < 0 ? fmtLeft(st.remainingMwh / -mw * 60) : '–'; }
    $('#now-left-k').textContent = lk;
    $('#now-left').textContent = lv;
    $('#now-limit').innerHTML =
      state === 'held' ? `<p class="hint" style="margin-top:6px">The charge limit (set in Lenovo Vantage) stops charging at about ${lim ?? st.percent}% to slow battery wear. The laptop now runs straight off the charger and the battery rests, so the level may slip a point or two. Charging starts again only after the charge falls lower.</p>`
      : state === 'weak_charger' ? `<p class="hint" style="margin-top:6px;color:var(--debit-ink);font-weight:600">The charger is plugged in but the battery is still going down: the laptop uses more than the charger gives. The charger may be too weak (under 65 W), faulty, or loosely connected.</p>`
      : state === 'charging' && sp.targetPct < 100 ? `<p class="hint" style="margin-top:6px">Charging stops at ${sp.targetPct}% (charge limit). It slows down near the top, so the last few percent take longer.</p>`
      : '';
    $('#now-cap').textContent = st.remainingMwh != null && st.fullMwh ? `${(st.remainingMwh / 1000).toFixed(1)} of ${(st.fullMwh / 1000).toFixed(1)} Wh` : '–';
    const wi = (st.whatIf || []).filter(w => w.gainMinutes >= 1).slice(0, 3);
    $('#now-whatif').innerHTML = st.onAc ? '' : wi.length
      ? wi.map(w => `<div class="row"><span>Closing ${esc(friendly(w.name))} <span class="hint nw">${w.watts.toFixed(1)}&nbsp;W</span></span><span class="v cr">adds ${fmtGain(w.gainMinutes)}</span></div>`).join('')
        + '<p class="hint">Estimates from the last 10 minutes.</p>'
      : '<p class="hint">Closing-an-app estimates appear after 2 minutes on battery.</p>';
  }
  renderNotices();
}
// The controller reads 0-300 when the fan is stopped or turning too slowly to measure (it was heard running while a 0 showed).
const fmtRpm = v => v < 500 ? 'very slow or off' : v.toLocaleString('en') + ' RPM';
// CPU temperature and fan speed in Balance now, every 2 s while the dashboard is visible (the battery figures stay at 10 s).
// Needs PawnIO: the row stays hidden without a reading. Red from the heat alert's limit.
let nowTempBusy = false;
async function nowTempTick() {
  if (document.hidden || nowTempBusy) return;
  nowTempBusy = true;
  try {
    if (!S.rules) S.rules = await call('rules_get').catch(() => null);
    const sn = await call('sensors').catch(() => null), tc = sn?.state === 'ok' ? sn.tempC : null;
    $('#now-temp-row').hidden = tc == null;
    if (tc != null) {
      const hotAt = S.rules?.heatAlertC ?? 90;
      $('#now-temp').innerHTML = `<span${tc >= hotAt ? ' style="color:var(--debit-ink)"' : ''}>${tc.toFixed(2)} °C</span>` +
        (sn.packageW != null ? ` <span class="hint nw">${sn.packageW.toFixed(1)}&nbsp;W</span>` : '');
      $('#now-temp-row').title = `CPU package temperature and power, every 2 s. The heat alert counts ${hotAt} °C as hot.`;
    }
    $('#now-fan-row').hidden = sn?.fanRpm == null;
    if (sn?.fanRpm != null) $('#now-fan').textContent = fmtRpm(sn.fanRpm);
  } finally { nowTempBusy = false; }
}
const alertTitle = a => {
  switch (a.kind) {
    case 'stuck': return `${a.name} may be stuck`;
    case 'drain': return 'Battery draining fast';
    case 'charge_high': return 'Charged to ' + (/\d+%/.exec(a.message)?.[0] ?? 'the alert level');
    case 'battery_low': return 'Battery low';
    case 'autokill': return a.message.startsWith('Could not') ? `Could not stop ${a.name}` : `Auto-killed ${a.name}`;
    case 'saver': return a.message.startsWith('Battery saver off') ? 'Battery saver off' : 'Battery saver on';
    case 'unexpected_wake': return 'Unexpected wake';
    case 'summary': return "Today's battery summary";
    case 'unusual': return /^Draining [\d.]+× your usual/.exec(a.message)?.[0] ?? 'Unusual battery drain';
    case 'charging_habit': return 'Charging habit';
    case 'weekly': return 'Weekly battery report';
    case 'heat': return 'CPU running hot';
    case 'unclean_shutdown': return 'Laptop shut down without warning';
    case 'system_restart': return a.name === 'Windows Update' ? 'Windows Update restarted the laptop' : 'Windows restarted the laptop';
    default: return 'Battery Monitor';
  }
};
const alertHot = k => ['stuck', 'drain', 'unusual', 'battery_low', 'unexpected_wake', 'autokill', 'heat', 'unclean_shutdown', 'system_restart'].includes(k);
/* Repeats of the same kind and name within 24 h become one entry: the latest alert plus a count. */
function collapseAlerts(list) {
  const out = [], seen = new Map();
  for (const a of [...list].sort((x, y) => y.utc.localeCompare(x.utc))) {
    const k = a.kind + '|' + (a.name || '').toLowerCase(), t = Date.parse(a.utc), first = seen.get(k);
    if (first && first.t - t <= 864e5) { first.a.count++; continue; }
    a.count = 1; seen.set(k, { a, t }); out.push(a);
  }
  return out;
}
function renderNotices() {
  const al = collapseAlerts(S.alerts.map(a => ({ ...a })));
  $('#notices').innerHTML = al.length ? al.slice(0, 5).map(a => `
    <div class="notice${alertHot(a.kind) ? ' hot' : ''}"><svg class="i"><use href="#${alertHot(a.kind) ? 'i-warn' : 'i-info'}"/></svg><div><b>${esc(alertTitle(a))}</b><p>${esc(a.message)} · ${a.count > 1 ? `${a.count} times, latest ` : ''}${hm(new Date(a.utc).getTime())}</p>
    ${a.kind === 'stuck' || a.kind === 'autokill' ? `<div class="acts"><button class="btn" data-goto="${esc(a.name)}">Show process</button></div>` : ''}</div></div>`).join('')
    : `<div class="notice"><svg class="i"><use href="#i-info"/></svg><div><b>Nothing flagged</b><p>No alerts in the last 24 hours.</p></div></div>`;
  if (S.view === 'statement' && S.stmt) renderStmt();
}
$('#notices').addEventListener('click', e => {
  const g = e.target.closest('[data-goto]');
  if (g) { $('#ap-q').value = g.dataset.goto; show('apps'); renderApps(); }
});

/* ---------- statement: period and chart ---------- */
/* The period is a range kind (hour, day, week, custom) plus an anchor: null means "ends now" (live);
   otherwise the end of a rolling period, or for Day any time inside that calendar day. */
const LEN = { hour: 3600e3, week: 7 * 864e5 };
const isLive = () => S.anchor == null;
const spanLen = () => S.dom[1] - S.dom[0];
const lenText = ms => ms % 864e5 === 0 && ms >= 2 * 864e5 ? `${ms / 864e5} days` : ms % 3600e3 === 0 ? `${ms / 3600e3} h` : fmtDur(ms / 1000);
function setDomain() {
  const now = Date.now(); S.now = now;
  if (S.range === 'day') {
    const d = new Date(S.anchor ?? now); d.setHours(0, 0, 0, 0);
    const e = new Date(d); e.setDate(e.getDate() + 1);
    S.dom = [d.getTime(), e.getTime()];
  } else {
    const end = S.anchor ?? now;
    S.dom = [end - (S.range === 'custom' ? S.len : LEN[S.range]), end];
  }
  S.end = Math.min(now, S.dom[1]);
  $('#st-next').disabled = $('#st-live').disabled = isLive();
  $('#st-prev').disabled = S.dom[0] < now - 366 * 864e5;
  $$('#st-seg button').forEach(x => x.setAttribute('aria-pressed', x.dataset.r === S.range));
  $('#st-custom').textContent = (S.range === 'custom' ? lenText(S.len) : 'Custom') + ' ▾';
  $('#sg-next').disabled = $('#sg-now').disabled = isLive();
  $('#sg-prev').disabled = $('#st-prev').disabled;
  $$('#sg-seg button').forEach(x => x.setAttribute('aria-pressed', x.dataset.r === S.range));
}
const SNAP = () => spanLen() <= 2 * 3600e3 ? 60e3 : spanLen() <= 2 * 864e5 ? 900e3 : 3600e3;
function setPeriod(range, anchor, len) {
  S.range = range; S.anchor = anchor ?? null; if (len) S.len = len;
  S.sel = null; S.confirm = null; S.sgSel = null;
  // One period for both tabs: the one on screen loads now, the other when it is shown.
  if (S.view === 'storage') { loaded.statement = false; setDomain(); loadStorageChart(true); }
  else { loaded.sgChart = false; loadStatement(true); }
}
function stepPeriod(dir) {
  const now = Date.now();
  if (S.range === 'day') {
    const d = new Date(S.dom[0]); d.setDate(d.getDate() + dir);
    const today = new Date(now); today.setHours(0, 0, 0, 0);
    setPeriod('day', d.getTime() >= today.getTime() ? null : d.getTime());
  } else {
    const end = S.dom[1] + dir * spanLen();
    setPeriod(S.range, end >= now - 1000 ? null : end);
  }
}
$('#st-prev').onclick = () => stepPeriod(-1);
$('#st-next').onclick = () => stepPeriod(1);
$('#st-live').onclick = () => setPeriod(S.range);
function pickOpen(open) {
  $('#st-pick').hidden = !open; $('#st-custom').setAttribute('aria-expanded', open);
  if (!open) return;
  const loc = t => { const d = new Date(t - new Date(t).getTimezoneOffset() * 60e3); return d.toISOString().slice(0, 16); };
  $('#st-from').value = loc(S.dom[0]); $('#st-to').value = loc(S.end);
  $('#st-pick-msg').classList.remove('fast-note');
}
$$('#st-seg button').forEach(b => b.onclick = () => {
  if (b.dataset.r === 'custom') { pickOpen($('#st-pick').hidden); return; }
  pickOpen(false);
  setPeriod(b.dataset.r);
});
$$('#st-pick [data-len]').forEach(b => b.onclick = () => { pickOpen(false); setPeriod('custom', null, +b.dataset.len * 3600e3); });
$('#st-pick [data-yday]').onclick = () => { pickOpen(false); const d = new Date(); d.setHours(0, 0, 0, 0); d.setDate(d.getDate() - 1); setPeriod('day', d.getTime()); };
$('#st-pick-x').onclick = () => pickOpen(false);
$('#st-go').onclick = () => {
  const a = Date.parse($('#st-from').value), b = Math.min(Date.parse($('#st-to').value), Date.now());
  const msg = $('#st-pick-msg');
  if (!(a < b) || b - a < 5 * 60e3) { msg.textContent = 'Pick a From time at least 5 minutes before To.'; msg.classList.add('fast-note'); return; }
  pickOpen(false);
  setPeriod('custom', b >= Date.now() - 60e3 ? null : b, b - a);
};

let loadToken = 0;
async function loadStatement(initial) {
  S.loadingStmt = true;
  const tok = ++loadToken;
  setDomain();
  if (initial) {
    $('#stmt-body').innerHTML = skelRows(6, 6);
    clearError('#st-error');
  }
  try {
    const [series, sleeps, temps] = await Promise.all([
      call('battery_series', { fromUtc: iso(S.dom[0]), toUtc: iso(spanTo()), maxPoints: 700 }),
      // sleep_sessions lists sleeps that start after fromUtc, so ask from 3 days earlier and keep the ones that
    // overlap the period: a night's sleep that began yesterday still covers this morning.
    call('sleep_sessions', { fromUtc: iso(S.dom[0] - 3 * 864e5), toUtc: iso(spanTo()) }),
    // saved CPU temperature and power (needs the PawnIO driver; an empty list without it)
    call('sensor_series', { fromUtc: iso(S.dom[0]), toUtc: iso(spanTo()), maxPoints: 700 }).catch(() => null),
    ]);
    if (tok !== loadToken) return;
    S.temps = (temps?.points || []).map(p => ({ t: Date.parse(p[0]), c: p[1], w: p[2] }));
    S.series = (series.points || []).map(p => ({ t: Date.parse(p[0]), pct: p[1], rate: p[2], ac: p[3] }));
    S.sleeps = (sleeps || []).map(s => ({ a: Date.parse(s.sleepUtc), b: Date.parse(s.resumeUtc), lost: s.percentLost }))
      .filter(s => s.b > S.dom[0] && s.a < S.dom[1]);
    updateTitle();
    drawBal();
    await loadItems(tok);
    loadScreen();
    clearError('#st-error');
  } catch (e) {
    if (tok !== loadToken) return;
    S.series = []; S.stmt = null; S.temps = [];
    drawBal();
    $('#stmt-body').innerHTML = '';
    $('#span-box').innerHTML = '<div class="hint">No data.</div>';
    showError('#st-error', e, () => loadStatement(true));
  } finally {
    if (tok === loadToken) { loaded.statement = true; S.loadingStmt = false; }
  }
}
const spanTo = () => isLive() ? S.now + 60e3 : S.end;
async function loadItems(tok = loadToken) {
  const a = S.sel ? S.sel[0] : S.dom[0], b = S.sel ? S.sel[1] : spanTo();
  // The live process list says which apps in the statement still run (ended ones get no Suspend/Kill).
  const [stmt, now] = await Promise.all([call('statement', { fromUtc: iso(a), toUtc: iso(b) }), call('processes_now').catch(() => null)]);
  if (tok !== loadToken) return;
  if (stmt?.ok === false) throw new Error(stmt.message || 'The service could not build the statement');
  S.stmt = stmt;
  if (now?.processes) { S.procs = now.processes; S.procsAt = Date.now(); }
  updateTitle();
  renderStmt();
  renderSpanBox();
}
function updateTitle() {
  const whole = !S.sel;
  const [a, b] = S.sel || [S.dom[0], S.end];
  $('#st-title').textContent = periodTitle();
  $('#st-range').textContent = spanLen() > 2 * 864e5 && whole ? `${dayLabel(a)} – ${dayLabel(b)}` : `${hm(a)} – ${b === S.dom[1] && S.range === 'day' ? '24:00' : hm(b)}`;
  $('#sel-reset').hidden = whole;
  const net = pctAt(a) != null && pctAt(b) != null ? pctAt(a) - pctAt(b) : null;
  const st = S.stmt;
  const dur0 = x => fmtDur(x) === '–' ? '0 m' : fmtDur(x);
  // The service counts time asleep as covered (recordedSeconds includes it); split it out so the line reads plainly.
  const [ca, cb] = S.sel || [S.dom[0], Math.min(S.end, S.now)];
  const asleep = S.sleeps.reduce((p, sl) => p + Math.max(0, Math.min(sl.b, cb) - Math.max(sl.a, ca)), 0) / 1000;
  const awake = st ? Math.max(0, st.recordedSeconds - asleep) : 0;
  const cov = st && st.periodSeconds > 0
    ? (asleep >= 60 ? ` · Recorded ${dur0(awake)} awake and ${dur0(asleep)} asleep, of ${dur0(st.periodSeconds)}` : ` · Recorded ${dur0(st.recordedSeconds)} of ${dur0(st.periodSeconds)}`) : '';
  const low = !!st && st.periodSeconds >= 300 && st.recordedSeconds < 0.9 * st.periodSeconds;
  const cn = $('#cov-note'); cn.hidden = !low;
  cn.textContent = low ? "The monitor wasn't running for part of this period, so the totals are low." : '';
  let hot = null;
  for (const p of S.temps || []) if (p.c != null && p.t >= a && p.t <= b && (!hot || p.c > hot.c)) hot = p;
  const cpuTxt = hot ? ` · CPU up to ${hot.c.toFixed(2)} °C at ${hm(hot.t)}` : '';
  setHtml($('#sel-text'), (whole ? '<b>Whole period</b>' + cov + (st ? ` · ${fmtWh(st.drainedMwh + st.sleptMwh)} drawn` : '')
    : `<b>${hm(a)} – ${hm(b)}</b>${cov}${net != null ? ` · ${net >= 0 ? net.toFixed(0) + '% net drain' : '+' + (-net).toFixed(0) + '% net gain'}` : ''}${st ? ` · ${fmtWh(st.drainedMwh + st.sleptMwh)} drawn${st.chargedMwh > 50 ? ` · +${fmtWh(st.chargedMwh)} charged` : ''}` : ''}`) + cpuTxt);
}
function periodTitle() {
  const [a, b] = S.dom;
  if (S.range === 'day') return dayLabel(a);
  if (isLive()) return S.range === 'hour' ? 'Last hour' : S.range === 'week' ? 'Last 7 days' : `Last ${lenText(S.len)}`;
  return new Date(a).toDateString() === new Date(b - 1).toDateString() ? dayLabel(a) : `${dayLabel(a)} – ${dayLabel(b)}`;
}
function pctAt(t) {
  const s = S.series;
  if (!s.length) return null;
  if (t <= s[0].t) return s[0].pct;
  for (let i = 1; i < s.length; i++) if (t <= s[i].t) { const a = s[i - 1], b = s[i]; return a.pct + (b.pct - a.pct) * (t - a.t) / Math.max(1, b.t - a.t); }
  return s[s.length - 1].pct;
}

/* Fast drain: on battery and drawing more than FAST_PCT_H % of the full charge per hour (empty in under 2 h).
   Runs of such samples (gaps up to 2 min, at least 2 min long) are drawn red and named by their top apps. */
const FAST_PCT_H = 50;
function fastRuns() {
  const thr = (S.status?.fullMwh || 56420) * FAST_PCT_H / 100, pts = S.series, runs = [];
  let cur = null;
  for (let i = 0; i < pts.length; i++) {
    const p = pts[i];
    if (p.ac || p.rate == null || -p.rate < thr) continue;
    if (cur && p.t - cur.b <= 120e3) { cur.b = p.t; cur.sum += -p.rate; cur.n++; continue; }
    const prev = pts[i - 1];
    cur = { a: prev && !prev.ac && p.t - prev.t <= 120e3 ? prev.t : p.t, b: p.t, sum: -p.rate, n: 1 };
    runs.push(cur);
  }
  return runs.filter(r => r.b - r.a >= 120e3 && r.n >= 2)
    .map(r => ({ a: r.a, b: r.b, w: r.sum / r.n / 1000, drop: Math.max(0, (pctAt(r.a) ?? 0) - (pctAt(r.b) ?? 0)), key: r.a + '|' + r.b }));
}
async function loadFastApps() {
  for (const r of S.fast) {
    if (S.fastApps[r.key] !== undefined) continue;
    S.fastApps[r.key] = null; // pending
    try {
      const st = await call('statement', { fromUtc: iso(r.a), toUtc: iso(r.b) });
      const tot = st.apps.reduce((p, x) => p + x.energyMwh, 0);
      S.fastApps[r.key] = [...st.apps].sort((x, y) => y.energyMwh - x.energyMwh)
        .filter((x, i) => i === 0 || x.energyMwh >= .15 * tot).slice(0, 3).map(x => x.name);
    } catch { S.fastApps[r.key] = []; }
    if (S.view === 'statement') { drawBal(); renderFastNote(); }
  }
}
function renderFastNote() {
  const n = $('#fast-note'), r = [...S.fast].sort((x, y) => y.b - x.b)[0];
  n.hidden = !r;
  if (!r) { n.innerHTML = ''; return; }
  const apps = S.fastApps[r.key];
  const more = S.fast.length > 1 ? ` ${S.fast.length} fast stretches in this period; latest shown.` : '';
  setHtml(n, `<b>Fast drain ${hm(r.a)} – ${hm(r.b)}</b> · ${r.w.toFixed(0)} W average · −${r.drop.toFixed(0)}% in ${fmtDur((r.b - r.a) / 1000)}` +
    (apps ? (apps.length ? ` · mostly ${esc(apps.join(', '))}` : '') : ' · finding the apps…') +
    `. <button class="link" id="fast-sel">Itemise this stretch</button>${more}`);
  $('#fast-sel').onclick = () => { S.sel = [r.a, r.b]; applySel(); };
}
const fastAt = t => S.fast.find(r => r.a <= t && t <= r.b);

/* balance line */
const BH = 210, PADL = 34, PADT = 12, PADB = 26;
let PADR = 12; // wider when the CPU temperature axis is drawn on the right
/* CPU temperature line: its own scale on the right, TMIN–TMAX °C */
const TMIN = 30, TMAX = 110;
const ty = c => PADT + (BH - PADT - PADB) * (TMAX - Math.min(TMAX, Math.max(TMIN, c))) / (TMAX - TMIN);
const hasTemps = () => (S.temps || []).some(p => p.c != null);
let BW = 900;
const bsvg = $('#bal');
const bx = t => PADL + (BW - PADL - PADR) * (t - S.dom[0]) / (S.dom[1] - S.dom[0]);
const by = p => PADT + (BH - PADT - PADB) * (100 - p) / 100;
function drawBal() {
  if (!$('#v-statement').classList.contains('on')) return;
  BW = bsvg.clientWidth || 900;
  PADR = hasTemps() ? 44 : 12;
  $('#lg-heat').hidden = !hasTemps();
  bsvg.setAttribute('viewBox', `0 0 ${BW} ${BH}`);
  const css = getComputedStyle(document.documentElement);
  const ink = css.getPropertyValue('--ink'), cr = css.getPropertyValue('--credit'), db = css.getPropertyValue('--debit'),
    mu = css.getPropertyValue('--ink-3'), hair = css.getPropertyValue('--hair');
  let s = `<defs><pattern id="hatch" width="6" height="6" patternUnits="userSpaceOnUse" patternTransform="rotate(45)"><line x1="0" y1="0" x2="0" y2="6" stroke="${ink}" stroke-width="1" opacity=".22"/></pattern></defs>`;
  for (const p of [0, 25, 50, 75, 100]) s += `<line x1="${PADL}" x2="${BW - PADR}" y1="${by(p)}" y2="${by(p)}" stroke="${hair}"/><text x="${PADL - 6}" y="${by(p) + 4}" font-size="11" text-anchor="end" fill="${mu}">${p}</text>`;

  // x axis ticks
  const [d0, d1] = S.dom;
  if (d1 - d0 <= 2 * 864e5) {
    // ticks on round local times, at most about 8 of them; midnight shows the day except on the Day view
    const st = [10, 15, 30, 60, 120, 180, 240, 360, 720].map(m => m * 60e3).find(x => (d1 - d0) / x <= 8) || 720 * 60e3;
    const m0 = new Date(d0); m0.setHours(0, 0, 0, 0);
    for (let t = m0.getTime() + Math.ceil((d0 - m0.getTime()) / st) * st; t <= d1; t += st) {
      const anc = t - d0 < st * .3 ? 'start' : d1 - t < st * .3 ? 'end' : 'middle';
      const mid = new Date(t).getHours() === 0 && new Date(t).getMinutes() === 0 && S.range !== 'day';
      if (mid) s += `<line x1="${bx(t)}" x2="${bx(t)}" y1="${PADT}" y2="${BH - PADB}" stroke="${hair}"/>`;
      s += `<text x="${bx(t)}" y="${BH - 8}" font-size="11" text-anchor="${anc}" fill="${mu}">${mid ? dayLabel(t).replace(/ \w+$/, '') : hm(t)}</text>`;
    }
  } else {
    const d = new Date(d0); d.setHours(0, 0, 0, 0);
    for (let t = d.getTime() + 86400e3; t < d1; t += 86400e3) s += `<line x1="${bx(t)}" x2="${bx(t)}" y1="${PADT}" y2="${BH - PADB}" stroke="${hair}"/><text x="${bx(t)}" y="${BH - 8}" font-size="11" text-anchor="middle" fill="${mu}">${dayLabel(t).replace(/ \w+$/, '')}</text>`;
  }

  const pts = S.series;
  if (pts.length < 2) {
    s += `<text x="${BW / 2}" y="${BH / 2}" text-anchor="middle" font-size="13" fill="${mu}">${S.stmt || loaded.statement ? 'Not enough samples in this period yet.' : 'Loading the balance line'}</text>`;
    bsvg.innerHTML = s; S.fast = []; renderFastNote(); return;
  }

  // sleeps (hatch)
  for (const sl of S.sleeps) {
    const a = Math.max(sl.a, d0), b = Math.min(sl.b, d1);
    if (b <= a) continue;
    const w = bx(b) - bx(a);
    s += `<rect x="${bx(a)}" y="${PADT}" width="${Math.max(1, w)}" height="${BH - PADT - PADB}" fill="url(#hatch)"/>`;
    if (w > 110) s += `<text x="${bx(a) + 4}" y="${PADT + 14}" font-size="11" fill="${mu}">Asleep ${fmtDur((sl.b - sl.a) / 1000)} · −${Math.max(0, sl.lost)}%</text>`;
  }
  // selection
  if (S.sel) s += `<rect x="${bx(S.sel[0])}" y="${PADT}" width="${Math.max(1, bx(S.sel[1]) - bx(S.sel[0]))}" height="${BH - PADT - PADB}" fill="var(--sel)" stroke="${cr}" stroke-dasharray="3 3"/>`;

  // fast-drain bands (behind the line) with a label naming the top apps where there is room
  S.fast = fastRuns();
  let labelEnd = -1;
  for (const r of S.fast) {
    const x0 = bx(r.a), w = Math.max(3, bx(r.b) - x0);
    s += `<rect x="${x0}" y="${PADT}" width="${w}" height="${BH - PADT - PADB}" fill="${db}" opacity=".13"><title>Fast drain ${hm(r.a)} – ${hm(r.b)}, ${r.w.toFixed(0)} W. Click to itemise.</title></rect>`;
    // short label in the chart; the apps are in the hover readout and the note under the chart
    const label = `Fast ${r.w.toFixed(0)} W`;
    const tw = label.length * 6.4, lx = Math.min(Math.max(x0 + w / 2 - tw / 2, PADL + 2), BW - PADR - tw);
    if (lx > labelEnd + 8) { s += `<text x="${lx}" y="${PADT + 30}" font-size="11" font-weight="600" fill="${db}">${esc(label)}</text>`; labelEnd = lx + tw; }
  }
  // line segments: thick green on AC, ink while draining, red in a fast drain; break across long gaps with no sleep
  const gap = Math.max(10 * 60e3, 4 * (d1 - d0) / 700);
  // CPU temperature behind the battery line, with its °C axis on the right; broken where readings stop (asleep, no driver)
  if (hasTemps()) {
    const heat = css.getPropertyValue('--heat');
    for (const c of [40, 60, 80, 100]) s += `<text x="${BW - PADR + 6}" y="${ty(c) + 4}" font-size="11" fill="${heat}">${c}°</text>`;
    let run = [];
    const flush = () => { if (run.length > 1) s += `<polyline points="${run.join(' ')}" fill="none" stroke="${heat}" stroke-width="1.5" stroke-linejoin="round" opacity=".9"/>`; run = []; };
    let prevT = null;
    for (const p of S.temps) {
      if (p.c == null || p.t < d0 || p.t > d1) { flush(); prevT = null; continue; }
      if (prevT != null && p.t - prevT > gap) flush();
      run.push(`${bx(p.t).toFixed(1)},${ty(p.c).toFixed(1)}`);
      prevT = p.t;
    }
    flush();
  }
  let jumpEnd = -1;
  for (let i = 1; i < pts.length; i++) {
    const a = pts[i - 1], b = pts[i];
    const slept = S.sleeps.some(sl => sl.a < b.t && sl.b > a.t);
    if (b.t - a.t > gap && !slept) continue;
    // Gauge jump: 5 % or more within 2 min while awake can't be real charge or drain (max ~0.5 % per 30 s here).
    // It is the battery re-estimating itself, e.g. snapping to 100 % when it reports full. Drawn dashed, not as charge.
    if (!slept && b.t - a.t <= 120e3 && Math.abs(b.pct - a.pct) >= 5) {
      const x = bx(b.t), d = b.pct - a.pct;
      s += `<line x1="${x}" y1="${by(a.pct)}" x2="${x}" y2="${by(b.pct)}" stroke="${mu}" stroke-width="1.5" stroke-dasharray="3 3"><title>The battery's gauge jumped from ${a.pct}% to ${b.pct}% at ${hm(b.t)}. No charge moved: the battery re-estimated its level${b.pct === 100 ? ' when it reported itself full' : ''}.</title></line>`;
      const lbl = `gauge ${d > 0 ? '+' : '−'}${Math.abs(d)}%`, tw = lbl.length * 6.2, ly = by((a.pct + b.pct) / 2) + 4;
      if (x - 6 - tw > jumpEnd + 8) { s += `<text x="${x - 6}" y="${ly}" text-anchor="end" font-size="11" fill="${mu}">${lbl}</text>`; jumpEnd = x; }
      continue;
    }
    const ac = a.ac && b.ac, fast = !ac && S.fast.some(r => r.a <= a.t && b.t <= r.b);
    s += `<line x1="${bx(a.t)}" y1="${by(a.pct)}" x2="${bx(b.t)}" y2="${by(b.pct)}" stroke="${ac ? cr : fast ? db : ink}" stroke-width="${ac || fast ? 3.5 : 2}" stroke-linecap="round"/>`;
  }

  // forecast to empty (only when the period extends past now)
  const last = pts[pts.length - 1], stt = S.status;
  if (isLive() && stt && !stt.onAc && stt.timeLeftMinutes != null && d1 > last.t + 60e3) {
    const emptyT = Date.now() + stt.timeLeftMinutes * 60e3, endT = Math.min(emptyT, d1);
    const endP = last.pct * (1 - (endT - last.t) / Math.max(1, emptyT - last.t));
    s += `<line x1="${bx(last.t)}" y1="${by(last.pct)}" x2="${bx(endT)}" y2="${by(Math.max(0, endP))}" stroke="${mu}" stroke-width="2" stroke-dasharray="5 4"/>`;
    const sameDay = new Date(emptyT).toDateString() === new Date().toDateString();
    s += `<text x="${bx(endT) - 6}" y="${by(Math.max(0, endP)) - 8}" text-anchor="end" font-size="11" fill="${mu}">empty ~${hm(emptyT)}${sameDay ? '' : ' tomorrow'}</text>`;
  }

  // lowest point
  let low = pts[0];
  for (const p of pts) if (p.pct < low.pct) low = p;
  if (low !== last && low.pct < 100) {
    const anchor = bx(low.t) > BW - 160 ? 'end' : 'start', dx = anchor === 'end' ? -10 : 10;
    s += `<circle cx="${bx(low.t)}" cy="${by(low.pct)}" r="5" fill="${db}"/><text x="${bx(low.t) + dx}" y="${by(low.pct) + 18}" text-anchor="${anchor}" font-size="12" font-weight="600" fill="${db}">Lowest ${low.pct}% at ${hm(low.t)}</text>`;
  }
  // now marker
  const fresh = Date.now() - last.t < 5 * 60e3;
  const lx = bx(last.t), la = lx > BW - 110 ? 'end' : 'start';
  // above the dot, unless that would run off the top of the chart (near 100 %)
  const ly = by(last.pct) - 9 < PADT + 10 ? by(last.pct) + 20 : by(last.pct) - 9;
  s += `<circle cx="${lx}" cy="${by(last.pct)}" r="5.5" fill="var(--paper)" stroke="${ink}" stroke-width="2.5"/><text x="${lx + (la === 'end' ? -9 : 9)}" y="${ly}" text-anchor="${la}" font-size="12" font-weight="600" fill="${ink}">${last.pct}% ${fresh ? 'now' : 'at ' + hm(last.t)}</text>`;
  s += '<g id="bal-hov" pointer-events="none"></g>';
  bsvg.innerHTML = s;
  renderFastNote();
  loadFastApps();
  bsvg.setAttribute('aria-label', `Battery balance, ${periodTitle()}. Lowest point ${low.pct} percent at ${hm(low.t)}. ${fresh ? 'Now' : 'Latest'} ${last.pct} percent.`);
}
addEventListener('resize', drawBal);

let drag = null;
const tAt = e => {
  const r = bsvg.getBoundingClientRect();
  const t = S.dom[0] + ((e.clientX - r.left) * BW / r.width - PADL) / (BW - PADL - PADR) * (S.dom[1] - S.dom[0]);
  const sn = SNAP();
  return Math.max(S.dom[0], Math.min(S.end, Math.round(t / sn) * sn));
};
let moved = false;
bsvg.addEventListener('pointerdown', e => { drag = tAt(e); moved = false; bsvg.setPointerCapture(e.pointerId); });
/* Hover readout: a guide line, a dot on the nearest sample and a label with time, percent and draw.
   Inside a sleep it names the sleep instead. Hidden while dragging a selection. */
function hoverAt(e) {
  const g = $('#bal-hov');
  if (!g) return;
  const r = bsvg.getBoundingClientRect(), x = (e.clientX - r.left) * BW / r.width;
  if (drag !== null || x < PADL || x > BW - PADR || !S.series.length) { g.innerHTML = ''; return; }
  const t = S.dom[0] + (x - PADL) / (BW - PADL - PADR) * (S.dom[1] - S.dom[0]);
  const css = getComputedStyle(document.documentElement), ink = css.getPropertyValue('--ink'), mu = css.getPropertyValue('--ink-3');
  const sl = S.sleeps.find(z => z.a <= t && t <= z.b);
  let near = null;
  for (const p of S.series) if (!near || Math.abs(p.t - t) < Math.abs(near.t - t)) near = p;
  // a sample counts only if it is close in time (a few pixels' worth or 2 minutes)
  const close = near && Math.abs(near.t - t) <= Math.max(120e3, 8 * (S.dom[1] - S.dom[0]) / (BW - PADL - PADR));
  let label, px = x, py = null;
  if (close && !sl) {
    const w = near.rate == null ? null : Math.abs(near.rate) / 1000;
    const draw = near.ac ? (near.rate > 0 ? `charging +${w.toFixed(1)} W` : 'on AC') : w != null ? `drawing ${w.toFixed(1)} W` : '';
    const fr = !near.ac && fastAt(near.t);
    const fa = fr && S.fastApps[fr.key];
    let cpu = null;
    for (const p of S.temps || []) if (!cpu || Math.abs(p.t - near.t) < Math.abs(cpu.t - near.t)) cpu = p;
    const cpuTxt = cpu && Math.abs(cpu.t - near.t) <= 120e3 && cpu.c != null ? ` · CPU ${cpu.c.toFixed(2)} °C${cpu.w != null ? ' ' + cpu.w.toFixed(1) + ' W' : ''}` : '';
    label = `${hm(near.t)} · ${near.pct}%${draw ? ' · ' + draw : ''}${cpuTxt}${fr ? ' · fast drain' + (fa?.length ? ': ' + fa.slice(0, 2).join(', ') : '') : ''}`;
    px = bx(near.t); py = by(near.pct);
  } else if (sl) label = `Asleep ${hm(sl.a)} – ${hm(sl.b)} · −${Math.max(0, sl.lost)}%`;
  else label = `${hm(t)} · no samples`;
  const tw = label.length * 6.4 + 16, tx = Math.min(Math.max(px + 10, PADL), BW - PADR - tw);
  const ty = py != null && py > PADT + 40 ? py - 34 : PADT + 4;
  g.innerHTML = `<line x1="${px}" x2="${px}" y1="${PADT}" y2="${BH - PADB}" stroke="${mu}" stroke-dasharray="2 3"/>` +
    (py != null ? `<circle cx="${px}" cy="${py}" r="4" fill="${ink}"/>` : '') +
    `<rect x="${tx}" y="${ty}" width="${tw}" height="24" rx="2" fill="var(--paper)" stroke="${ink}" stroke-width="1"/>` +
    `<text x="${tx + 8}" y="${ty + 16}" font-size="12" fill="${ink}" style="font-variant-numeric:tabular-nums">${esc(label)}</text>`;
}
bsvg.addEventListener('pointerleave', () => { const g = $('#bal-hov'); if (g) g.innerHTML = ''; });
bsvg.addEventListener('pointermove', e => {
  if (drag === null) { hoverAt(e); return; }
  const t = tAt(e);
  if (Math.abs(t - drag) >= SNAP()) { moved = true; S.sel = [Math.min(drag, t), Math.max(drag, t)]; drawBal(); }
});
bsvg.addEventListener('pointerup', e => {
  if (drag === null) return;
  drag = null;
  if (!moved) { // a click (no drag) on a red band itemises that fast-drain stretch
    const r = bsvg.getBoundingClientRect(), x = (e.clientX - r.left) * BW / r.width;
    const f = fastAt(S.dom[0] + (x - PADL) / (BW - PADL - PADR) * spanLen());
    if (f) { S.sel = [f.a, f.b]; applySel(); return; }
  }
  if (S.sel) applySel();
});
['pointercancel', 'lostpointercapture'].forEach(ev => bsvg.addEventListener(ev, () => { drag = null; }));
function applySel() { S.confirm = null; updateTitle(); drawBal(); loadItems().catch(e => showError('#st-error', e, () => loadItems())); }
$('#sel-reset').onclick = () => { S.sel = null; applySel(); };
bsvg.tabIndex = 0;
bsvg.addEventListener('keydown', e => { // keyboard alternative: arrows move a window along the period, Escape resets
  if (!['ArrowLeft', 'ArrowRight', 'Escape'].includes(e.key)) return;
  e.preventDefault();
  if (e.key === 'Escape') { S.sel = null; applySel(); return; }
  const win = spanLen() <= 2 * 3600e3 ? 10 * 60e3 : spanLen() <= 2 * 864e5 ? 3600e3 : 86400e3;
  let a = S.sel ? S.sel[0] : S.end - win;
  a += (e.key === 'ArrowLeft' ? -1 : 1) * (S.sel ? win : 0);
  a = Math.max(S.dom[0], Math.min(S.end - win, a));
  S.sel = [a, a + win]; applySel();
});


/* ---------- statement table ---------- */
const OTHER_AFTER = 14;
const rerender = () => { if (S.stmt) renderStmt(); if (S.procs) renderApps(); if (S.view === 'rules' && S.ru) { renderProtYours(); if (S.pick?.open) renderPickList(); } };

function renderStmt() {
  const st = S.stmt, tb = $('#stmt-body');
  if (!st) return;
  const flagged = new Set(S.alerts.map(a => a.name.toLowerCase()));
  const lines = [];
  // On AC the whole span: no battery energy to split, but the apps still ran. Rank them by CPU time instead.
  const cpuMode = !(st.drainedMwh + st.sleptMwh > 0) && st.apps.some(a => a.cpuSeconds > 0);
  const apps = cpuMode ? [...st.apps].filter(a => a.cpuSeconds > 0).sort((a, b) => b.cpuSeconds - a.cpuSeconds) : st.apps;
  for (const a of apps.slice(0, OTHER_AFTER))
    lines.push({ id: a.key, name: a.name, exe: a.key, v: a.energyMwh, run: a.runtimeSeconds, cpu: a.cpuSeconds, chip: a.chipMwh || 0, kids: a.children, kind: 'app',
      meta: a.children.length > 1 ? a.children.length + ' processes' : '' });
  const rest = apps.slice(OTHER_AFTER);
  if (rest.length) lines.push({ id: '_others', name: `${rest.length} other apps`, v: rest.reduce((p, a) => p + a.energyMwh, 0), kind: 'others',
    kids: rest.map(a => ({ name: a.name, v: a.energyMwh, cpu: a.cpuSeconds, chip: a.chipMwh || 0 })), cpu: rest.reduce((p, a) => p + a.cpuSeconds, 0),
    chip: rest.reduce((p, a) => p + (a.chipMwh || 0), 0) });
  if (cpuMode) { renderStmtCpu(lines, st, flagged); return; }
  lines.push({ id: '_base', name: 'Screen & system', meta: 'fixed 30% estimate', v: st.baselineMwh, kind: 'base' });
  if (Math.abs(st.unattributedMwh) >= 50) lines.push({ id: '_unat', name: 'Not attributed', meta: 'no process used CPU', v: st.unattributedMwh, kind: 'unat' });
  if (st.sleptMwh > 0) lines.push({ id: '_sleep', name: 'Asleep', meta: 'hardware and wakes', v: st.sleptMwh, kind: 'sleep' });
  // Apps first (largest first), then the shared rows (screen & system, not attributed, asleep), so the list answers
  // "which app used the battery" before the fixed system share.
  const rank = l => l.kind === 'app' ? 0 : l.kind === 'others' ? 1 : 2;
  lines.sort((a, b) => rank(a) - rank(b) || b.v - a.v);

  const total = st.drainedMwh + st.sleptMwh;
  if (!(total > 0) && !lines.some(l => l.v > 0)) {
    tb.innerHTML = `<tr><td colspan="7" class="empty">${st.chargedMwh > 0 ? 'Nothing was drawn from the battery in this span. It was charging the whole time.' : 'No energy was recorded in this span yet.'}</td></tr>`;
    if (st.chargedMwh > 0) tb.innerHTML += `<tr class="credit"><td>Charged from the wall</td><td></td><td></td><td class="r">+${fmtWh(st.chargedMwh)}</td><td></td><td></td><td></td></tr>`;
    return;
  }

  // shares that add to exactly 100% (largest remainder)
  for (const l of lines) { l.ex = total > 0 ? Math.max(0, l.v) / total * 100 : 0; l.sh = Math.floor(l.ex); l.rv = Math.round(l.v / 100) / 10; }
  { const left = 100 - lines.reduce((p, l) => p + l.sh, 0); [...lines].sort((a, b) => (b.ex - b.sh) - (a.ex - a.sh)).slice(0, Math.max(0, left)).forEach(l => l.sh++); }
  const totR = Math.round(total / 100) / 10, rdiff = Math.round((totR - lines.reduce((p, l) => p + l.rv, 0)) * 10) / 10;
  const max = Math.max(...lines.map(l => l.v), 1);

  // Battery column: what each line cost in battery percent. When the span only drained, the gauge's own drop is split
  // by share, so the lines add up to the drop shown above ("35% net drain"). With charging in the span the net drop
  // means nothing, so it falls back to energy ÷ full capacity.
  const [pa, pb] = S.sel || [S.dom[0], S.end];
  const drop = pctAt(pa) != null && pctAt(pb) != null ? pctAt(pa) - pctAt(pb) : null;
  const full = S.status?.fullMwh;
  const byGauge = drop > 0 && st.chargedMwh < 50 && total > 0;
  const pts = v => byGauge ? Math.max(0, v) / total * drop : full ? Math.max(0, v) / full * 100 : null;
  const ptsCell = v => { const p = pts(v); return `<td class="r">${p == null ? '–' : p < 0.05 ? '<0.1%' : '−' + p.toFixed(1) + '%'}</td>`; };
  const totPts = byGauge ? drop : full ? total / full * 100 : null;

  let h = '';
  for (const l of lines) {
    const isApp = l.kind === 'app', open = S.open.has(l.id) && l.kids;
    // ended: the live process list is fresh and has no process of this app (so no Stuck flag and no buttons)
    const { ended, running } = liveOf(l);
    const flag = isApp && !ended && flagged.has(l.exe);
    const name = l.kids
      ? `<button class="tog" aria-expanded="${!!open}" data-t="${esc(l.id)}" data-s="stmt"><svg class="i"><use href="#i-chev"/></svg>${esc(l.name)}</button>`
      : `<span class="tog" style="padding-left:22px">${esc(l.name)}</span>`;
    const tag = (flag ? '<span class="tag elev">Stuck</span>' : l.meta ? `<span class="meta">${esc(l.meta)}</span>` : '') + runTag(running);
    const exe = isApp && l.name.toLowerCase() !== l.exe ? `<span class="meta">${esc(l.exe)}</span>` : '';
    const acts = stmtActs(l, ended);
    h += `<tr class="${flag ? 'flag' : ''}"><td class="name"><div class="lead">${name}${exe}${tag}</div></td>${ldCell(l.run ? fmtDur(l.run) : '–')}<td class="r">${l.cpu ? fmtDur(l.cpu) : '–'}</td><td class="r">${l.v < 0 ? '−' : ''}${fmtWh(l.v)}</td><td class="r"><span class="shbar" style="width:${Math.max(2, Math.max(0, l.v) / max * 60)}px"></span>${l.sh}%</td>${ptsCell(l.v)}<td class="r">${acts}</td></tr>`;
    if (S.confirm?.scope === 'stmt' && S.confirm.key === l.id) h += confirmRow(7);
    // A process list fetched in the last minute tells which listed PIDs have ended since (only then: an old list would
    // wrongly call newer processes ended).
    const live = S.procs && Date.now() - (S.procsAt || 0) < 60000 ? new Set(S.procs.map(p => p.pid)) : null;
    if (open) for (let k of l.kids) {
      if (l.kind !== 'others' && live && !live.has(k.pid)) k = { ...k, serviceNames: k.serviceNames ? k.serviceNames + ' · ended' : 'ended' };
      if (l.kind === 'others') { h += `<tr class="sub"><td class="name"><div class="lead">${esc(k.name)}</div></td><td></td><td></td><td class="r">${fmtWh(k.v)}</td><td class="r">${total > 0 ? Math.round(k.v / total * 100) : 0}%</td>${ptsCell(k.v)}<td></td></tr>`; continue; }
      h += `<tr class="sub"><td class="name"><div class="lead">${esc(k.name)} ${k.pid}${k.serviceNames ? `<span class="meta">${esc(k.serviceNames)}</span>` : ''}</div></td>${ldCell(fmtDur(k.runtimeSeconds))}<td class="r">${k.cpuSeconds ? fmtDur(k.cpuSeconds) : '–'}</td><td class="r">${fmtWh(k.energyMwh)}</td><td class="r">${total > 0 ? Math.round(k.energyMwh / total * 100) : 0}%</td>${ptsCell(k.energyMwh)}<td></td></tr>`;
    }
  }
  if (rdiff) h += `<tr class="sub"><td class="name">Rounding</td><td></td><td></td><td class="r">${rdiff > 0 ? '+' : '−'}${Math.abs(rdiff).toFixed(1)} Wh</td><td></td><td></td><td></td></tr>`;
  if (st.chargedMwh >= 50) h += `<tr class="credit"><td>Charged from the wall</td><td></td><td></td><td class="r">+${fmtWh(st.chargedMwh)}</td><td></td><td></td><td></td></tr>`;
  h += `<tr class="tot"><td>Total drawn from battery (measured)</td><td></td><td></td><td class="r">${totR.toFixed(1)} Wh</td><td class="r">100%</td><td class="r">${totPts == null ? '–' : '−' + totPts.toFixed(totPts >= 10 ? 0 : 1) + '%'}</td><td></td></tr>`;
  keepFocus(tb, () => { tb.innerHTML = h; });
}

/* Whether a statement app still runs, from a live process list under 90 s old (else unknown: neither flag). */
function liveOf(l) {
  if (l.kind !== 'app' || !S.procs || Date.now() - (S.procsAt || 0) >= 90000) return { ended: false, running: 0 };
  const n = S.procs.filter(p => p.name.toLowerCase() === l.exe).length;
  return { ended: n === 0, running: n };
}
const runTag = n => n ? `<span class="run" title="${n === 1 ? 'Its process is' : n + ' of its processes are'} running now (live process list).">Running now</span>` : '';
function stmtActs(l, ended) {
  if (l.kind !== 'app') return '';
  if (isProt(l.exe)) return `<span class="noact" title="${isBuiltProt(l.exe) ? 'Part of Windows or Battery Monitor; never suspended or stopped.' : 'On your protected list. Unprotect it in Processes or Rules.'}">Protected</span>`;
  const d = S.done[l.id];
  if (d) return `<span class="done${d.bad ? ' bad' : ''}">${esc(d.msg)}</span>`;
  if (ended) return `<span class="noact" title="None of its processes is running now. The row shows what it used in this period.">Ended</span>`;
  return `<div class="acts"><button class="btn" data-act="${S.suspended.has(l.id) ? 'resume' : 'suspend'}" data-key="${esc(l.id)}" data-name="${esc(l.name)}">${S.suspended.has(l.id) ? 'Resume' : 'Suspend'}</button><button class="btn kill" data-act="kill" data-key="${esc(l.id)}" data-name="${esc(l.name)}">Kill</button></div>`;
}
/* The span was on AC throughout: the charger powered the laptop, so no energy can be measured per app. Rows are ranked
   by CPU time, Share is the share of CPU time, and Energy and Battery say why they are empty. */
function renderStmtCpu(lines, st, flagged) {
  const tb = $('#stmt-body');
  const total = lines.reduce((p, l) => p + (l.cpu || 0), 0);
  for (const l of lines) { l.ex = total > 0 ? l.cpu / total * 100 : 0; l.sh = Math.floor(l.ex); }
  { const left = 100 - lines.reduce((p, l) => p + l.sh, 0); [...lines].sort((a, b) => (b.ex - b.sh) - (a.ex - a.sh)).slice(0, Math.max(0, left)).forEach(l => l.sh++); }
  const max = Math.max(...lines.map(l => l.cpu || 0), 1);
  const ac0 = '<td class="r"><span class="noact" title="On AC the charger powers the laptop. Windows reports only what goes into the battery, not what the laptop draws, so there is no measured energy to split.">on AC</span></td>';
  // With the PawnIO sensors, the CPU chip's own energy is measured on AC too and split by CPU time (an estimate).
  const chipTot = lines.reduce((p, l) => p + (l.chip || 0), 0), hasChip = chipTot >= 1;
  const chipCell = v => hasChip ? `<td class="r"><span title="Estimated share of the CPU chip's measured energy (by CPU time). Screen and other parts are not included.">≈ ${fmtWh(v || 0)}</span></td>` : ac0;
  let h = `<tr class="cpunote"><td colspan="7">${hasChip
    ? "On AC for this whole span, so the battery measured nothing. Energy here is each app's share of the CPU chip's own measured energy, by CPU time (an estimate; screen and other parts not included). Share is their share of CPU time."
    : "On AC for this whole span, so energy can't be measured per app. These apps ran while it charged, ranked by CPU time; Share is their share of CPU time."}</td></tr>`;
  for (const l of lines) {
    const isApp = l.kind === 'app', open = S.open.has(l.id) && l.kids;
    const { ended, running } = liveOf(l);
    const flag = isApp && !ended && flagged.has(l.exe);
    const name = l.kids
      ? `<button class="tog" aria-expanded="${!!open}" data-t="${esc(l.id)}" data-s="stmt"><svg class="i"><use href="#i-chev"/></svg>${esc(l.name)}</button>`
      : `<span class="tog" style="padding-left:22px">${esc(l.name)}</span>`;
    const tag = (flag ? '<span class="tag elev">Stuck</span>' : l.meta ? `<span class="meta">${esc(l.meta)}</span>` : '') + runTag(running);
    const exe = isApp && l.name.toLowerCase() !== l.exe ? `<span class="meta">${esc(l.exe)}</span>` : '';
    h += `<tr class="${flag ? 'flag' : ''}"><td class="name"><div class="lead">${name}${exe}${tag}</div></td>${ldCell(l.run ? fmtDur(l.run) : '–')}<td class="r">${l.cpu ? fmtDur(l.cpu) : '–'}</td>${chipCell(l.chip)}<td class="r"><span class="shbar" style="width:${Math.max(2, (l.cpu || 0) / max * 60)}px"></span>${l.sh}%</td><td class="r">–</td><td class="r">${stmtActs(l, ended)}</td></tr>`;
    if (S.confirm?.scope === 'stmt' && S.confirm.key === l.id) h += confirmRow(7);
    const live = S.procs && Date.now() - (S.procsAt || 0) < 60000 ? new Set(S.procs.map(p => p.pid)) : null;
    if (open) for (let k of [...l.kids].sort((a, b) => (b.cpuSeconds ?? b.cpu ?? 0) - (a.cpuSeconds ?? a.cpu ?? 0))) {
      if (l.kind === 'others') { h += `<tr class="sub"><td class="name"><div class="lead">${esc(k.name)}</div></td><td></td><td class="r">${k.cpu ? fmtDur(k.cpu) : '–'}</td><td></td><td class="r">${total > 0 ? Math.round(k.cpu / total * 100) : 0}%</td><td></td><td></td></tr>`; continue; }
      if (live && !live.has(k.pid)) k = { ...k, serviceNames: k.serviceNames ? k.serviceNames + ' · ended' : 'ended' };
      h += `<tr class="sub"><td class="name"><div class="lead">${esc(k.name)} ${k.pid}${k.serviceNames ? `<span class="meta">${esc(k.serviceNames)}</span>` : ''}</div></td>${ldCell(fmtDur(k.runtimeSeconds))}<td class="r">${k.cpuSeconds ? fmtDur(k.cpuSeconds) : '–'}</td><td></td><td class="r">${total > 0 ? Math.round(k.cpuSeconds / total * 100) : 0}%</td><td></td><td></td></tr>`;
    }
  }
  if (st.chargedMwh >= 50) h += `<tr class="credit"><td>Charged from the wall</td><td></td><td></td><td class="r">+${fmtWh(st.chargedMwh)}</td><td></td><td></td><td></td></tr>`;
  h += `<tr class="tot"><td>Total CPU time</td><td></td><td class="r">${fmtDur(total)}</td><td class="r">${hasChip ? '≈ ' + fmtWh(chipTot) + ' chip' : '0.0 Wh'}</td><td class="r">100%</td><td class="r">–</td><td></td></tr>`;
  keepFocus(tb, () => { tb.innerHTML = h; });
}

function renderSpanBox() {
  const st = S.stmt;
  if (!st) return;
  const [a, b] = S.sel || [S.dom[0], S.end];
  const net = pctAt(a) != null && pctAt(b) != null ? pctAt(a) - pctAt(b) : null;
  const row = (k, v, cls = '') => `<div class="row"><span>${k}</span><span class="v ${cls}">${v}</span></div>`;
  $('#span-box').innerHTML =
    row('Drawn, measured', fmtWh(st.drainedMwh)) +
    row('Lost while asleep', st.sleptMwh > 0 ? fmtWh(st.sleptMwh) : '0.0 Wh') +
    row('Charged', st.chargedMwh >= 50 ? '+' + fmtWh(st.chargedMwh) : '0.0 Wh', st.chargedMwh >= 50 ? 'cr' : '') +
    row('Net change', net == null ? '–' : (net > 0 ? '−' : net < 0 ? '+' : '') + Math.abs(net).toFixed(0) + '%', net > 0 ? 'db' : net < 0 ? 'cr' : '') +
    row('Screen & system share', st.drainedMwh > 0 ? Math.round(st.baselineMwh / st.drainedMwh * 100) + '% of drawn' : '–');
}

/* ---------- inline confirm and actions (shared by both tables) ---------- */
function confirmRow(cols) {
  const c = S.confirm;
  const ids = c.pids.map(x => x.pid);
  return `<tr class="confirm"><td colspan="${cols}"><div class="box" style="border:0;background:none;padding:0"><span>Stop <b>${esc(c.name)}</b> (${ids.length === 1 ? 'PID ' + ids[0] : 'running now: PIDs ' + ids.join(', ')})? Anything unsaved in it is lost. It can't be undone.</span><button class="btn kill" style="margin-left:0" data-yes>Stop process</button><button class="btn" data-no>Cancel</button></div></td></tr>`;
}
/* The targets as {pid, name}: the name goes with each action, so a PID reused by another program is refused. */
async function pidsFor(t) {
  if (t.pid) {
    const p = (S.procs || []).find(x => x.pid === t.pid);
    return [{ pid: t.pid, name: p ? p.name : null }];
  }
  const r = await call('processes_now');
  S.procs = r.processes; S.procsAt = Date.now();
  return r.processes.filter(p => p.name.toLowerCase() === t.key).map(p => ({ pid: p.pid, name: p.name }));
}
function flash(key, msg, bad) {
  S.done[key] = { msg, bad };
  announce(msg);
  rerender();
  setTimeout(() => { delete S.done[key]; rerender(); }, 8000);
}
const ENDED = /has already ended/;
async function runAct(act, pids) {
  const res = [];
  for (const t of pids) res.push(await call(act, t.name ? { pid: t.pid, name: t.name } : { pid: t.pid }));
  if (pids.length === 1) return { ok: res[0].ok, msg: ENDED.test(res[0].message) ? 'It had already ended' : res[0].message };
  const ok = res.filter(r => r.ok).length, ended = res.filter(r => !r.ok && ENDED.test(r.message)).length;
  const bad = res.find(r => !r.ok && !ENDED.test(r.message));
  const verb = act === 'kill' ? 'stopped' : act === 'suspend' ? 'suspended' : 'resumed';
  if (!ok && ended === pids.length) return { ok: false, msg: 'They had already ended' };
  const parts = [`${ok} of ${pids.length} ${verb}`];
  if (ended) parts.push(`${ended} had already ended`);
  return { ok: ok > 0 || !bad, msg: parts.join(', ') + (bad ? ': ' + bad.message : '') };
}
async function onAct(scope, el) {
  const t = { key: el.dataset.key, pid: el.dataset.pid ? +el.dataset.pid : null, name: el.dataset.name };
  const id = t.pid ? 'p' + t.pid : t.key, act = el.dataset.act;
  try {
    const pids = await pidsFor(t);
    if (!pids.length) { flash(id, 'Not running now', true); return; }
    if (act === 'kill') { S.confirm = { scope, key: id, name: t.name, pids }; rerender(); $('[data-yes]')?.focus(); return; }
    const r = await runAct(act, pids);
    if (r.ok) act === 'suspend' ? S.suspended.add(id) : S.suspended.delete(id);
    flash(id, r.msg, !r.ok);
  } catch (e) { flash(id, errText(e), true); }
}
async function onYes() {
  const c = S.confirm; S.confirm = null;
  if (!c) return; // a second click on Stop process after the first one
  try {
    const r = await runAct('kill', c.pids);
    flash(c.key, r.msg, !r.ok);
    if (S.view === 'apps') loadProcs(false);
  } catch (e) { flash(c.key, errText(e), true); }
}
function tableClick(scope, e) {
  const t = e.target.closest('[data-t]');
  if (t) { const set = scope === 'stmt' ? S.open : S.apOpen; set.has(t.dataset.t) ? set.delete(t.dataset.t) : set.add(t.dataset.t); rerender(); return true; }
  const a = e.target.closest('[data-act]');
  if (a) { onAct(scope, a); return true; }
  if (e.target.closest('[data-yes]')) { onYes(); return true; }
  if (e.target.closest('[data-no]')) { S.confirm = null; rerender(); return true; }
  return false;
}
$('#stmt-body').addEventListener('click', e => tableClick('stmt', e));

/* ---------- processes ---------- */
async function loadProcs(initial) {
  if (initial) { $('#ap-body').innerHTML = skelRows(8, 7); clearError('#ap-error'); }
  try {
    const r = await call('processes_now');
    S.procs = r.processes; S.procsAt = Date.now(); S.procsUpd = Date.parse(r.updatedUtc) || Date.now();
    $('#n-apps').textContent = S.procs.length;
    clearError('#ap-error');
    renderApps();
  } catch (e) {
    S.procs = null; $('#ap-body').innerHTML = ''; $('#ap-sel').innerHTML = '<h2 class="cap">Selected</h2><div class="hint">No data.</div>';
    showError('#ap-error', e, () => loadProcs(true));
  } finally { loaded.apps = true; }
}
const normProt = x => String(x || '').toLowerCase().replace(/\.exe$/, '');
/* Why a process row offers no Suspend/Kill, as a short grey label (with a tooltip); '' when the buttons apply.
   The tray is never elevated, so the service refuses processes owned by SYSTEM, another user or an elevated token. */
const noActs = (name, kids) => {
  const lab = (t, tip) => `<span class="noact" title="${esc(tip)}">${t}</span>`;
  if (isBuiltProt(name)) return lab('Protected', 'Part of Windows or Battery Monitor. It is never suspended or stopped, so Windows and this app keep working. This cannot be changed.');
  if (isProt(name)) return `<span class="noact" title="On your protected list. Unprotect it to allow Suspend and Kill.">Protected</span><button class="link unprot" data-prot="0" data-exe="${esc(normProt(name))}" data-fk="${esc(String(name).toLowerCase())}">Unprotect</button>`;
  if (kids.every(p => p.service)) return lab('Windows service', 'Services are started and stopped by Windows. To keep one from starting, use Startup.');
  if (kids.every(p => p.elevated)) return lab('Admin only', 'This runs as administrator, SYSTEM or another user. Battery Monitor can only suspend or stop your own processes.');
  return '';
};
const isProt = n => { n = normProt(n); return !!n && (n.startsWith('batterymonitor') || S.prot.has(n)); };
/* Built in = Windows itself and Battery Monitor: never changeable. The rest of S.prot is the user's own list (rules.json). */
const isBuiltProt = n => { n = normProt(n); return !!n && (n.startsWith('batterymonitor') || S.protBuilt.has(n)); };
function setProtSets(r) {
  S.protBuilt = new Set((r.builtInProtected || []).map(normProt));
  S.protUser = new Set((r.config?.extraProtected || []).map(normProt));
  S.prot = new Set([...S.protBuilt, ...S.protUser]);
}
/* Adds or removes one program on the user's protected list and saves the rules straight away. */
let protQueue = Promise.resolve();
function setProtected(exe, on, flashKey) {
  // One at a time: each change reads the rules and writes them back, so two quick clicks must not overlap.
  const run = protQueue.then(() => setProtectedNow(exe, on, flashKey));
  protQueue = run.catch(() => {});
  return run;
}
async function setProtectedNow(exe, on, flashKey) {
  const n = normProt(exe);
  try {
    const r = await call('rules_get');
    const cfg = r.config, list = cfg.extraProtected || (cfg.extraProtected = []);
    const i = list.findIndex(x => normProt(x) === n);
    if (on && i < 0) list.push(n + '.exe');
    if (!on && i >= 0) list.splice(i, 1);
    const res = await call('rules_set', { rules: cfg });
    S.rules = null; // Balance now re-reads the heat limit
    if (!res.ok) {
      const inRule = res.errors.some(e => /^(autoKill|batterySaver)/.test(e.field));
      flash(flashKey, inRule ? 'It is in an auto-kill or battery-saver rule. Remove it there in Rules first.' : res.errors.map(e => e.message).join(' '), true);
      return false;
    }
    setProtSets({ builtInProtected: r.builtInProtected, config: res.config });
    // Keep the Rules view in step. Only the protected list changes, so other unsaved edits there stay as they are,
    // and a later Save sends the new list.
    if (S.ru) {
      S.ru.saved.extraProtected = [...res.config.extraProtected];
      S.ru.draft.extraProtected = [...res.config.extraProtected];
      if (S.view === 'rules') renderProtYours();
    }
    flash(flashKey, on ? 'Protected' : 'Unprotected');
    return true;
  } catch (e) { flash(flashKey, errText(e), true); return false; }
}
async function loadProt() {
  try {
    const r = await call('rules_get');
    setProtSets(r);
    rerender();
  } catch { /* leave the list empty; the service still refuses protected processes */ }
}
// On AC the battery measures nothing; with the PawnIO sensors the CPU chip's share is shown instead (estimate).
const CHIP_TIP = "On AC: this app's share of the CPU chip's measured power, by CPU time (estimate). Screen and other parts are not included.";
const pw = (mw, chip) => !S.status?.onAc ? fmtW(mw) : chip > 0 ? `<span title="${CHIP_TIP}">${fmtW(chip)} chip</span>` : '–';
const FILTERS = { all: 'All', app: 'Apps', background: 'Background', service: 'Services', hidden: 'Hidden', elevated: 'Elevated' };
function groupProcs(list) {
  const m = new Map();
  for (const p of list) {
    const k = p.name.toLowerCase();
    let g = m.get(k);
    if (!g) m.set(k, g = { key: k, name: p.name, display: p.displayName, kids: [], cpu: 0, mem: 0, pw: 0, chip: 0 });
    g.kids.push(p); g.cpu += p.cpuPercent; g.mem += p.workingSetBytes; g.pw += p.powerMw; g.chip += p.chipMw || 0;
  }
  const ac = S.status?.onAc;
  return [...m.values()].sort((a, b) => (ac ? b.chip - a.chip : b.pw - a.pw) || b.cpu - a.cpu);
}
const tagsFor = kids => {
  const any = f => kids.some(p => p[f]);
  return [any('app') ? '<span class="tag">App</span>' : '', any('background') ? '<span class="tag">Background</span>' : '',
    any('service') ? '<span class="tag svc">Service</span>' : '', any('hidden') && !any('app') ? '<span class="tag hid">Hidden</span>' : '',
    any('elevated') ? '<span class="tag elev">Elevated</span>' : ''].filter(Boolean).join(' ');
};
function renderApps() {
  const all = S.procs;
  if (!all) return;
  const q = $('#ap-q').value.trim().toLowerCase();
  $$('#ap-chips .chip').forEach(c => {
    const f = c.dataset.f, n = f === 'all' ? all.length : all.filter(p => p[f]).length;
    c.textContent = `${FILTERS[f]} ${n}`;
    c.setAttribute('aria-pressed', f === S.apF);
  });
  const rows = all.filter(p => (S.apF === 'all' || p[S.apF]) &&
    (!q || `${p.name} ${p.displayName} ${p.pid} ${p.serviceNames || ''}`.toLowerCase().includes(q)));
  const gs = groupProcs(rows);
  if (!S.apSel || !gs.some(g => g.key === S.apSel)) S.apSel = gs[0]?.key ?? null;

  let h = '';
  for (const g of gs) {
    const multi = g.kids.length > 1, open = S.apOpen.has(g.key);
    const why = noActs(g.key, g.kids);
    const d = S.done[g.key];
    const acts = d ? `<span class="done${d.bad ? ' bad' : ''}">${esc(d.msg)}</span>` : why ? why :
      `<div class="acts"><button class="btn" data-act="${S.suspended.has(g.key) ? 'resume' : 'suspend'}" data-key="${esc(g.key)}" data-name="${esc(g.display)}">${S.suspended.has(g.key) ? 'Resume' : 'Suspend'}</button><button class="btn kill" data-act="kill" data-key="${esc(g.key)}" data-name="${esc(g.display)}">Kill</button></div>`;
    const nm = multi
      ? `<button class="tog" aria-expanded="${open}" data-t="${esc(g.key)}" data-s="apps"><svg class="i"><use href="#i-chev"/></svg>${esc(g.display)}</button>`
      : `<span class="tog" style="padding-left:22px">${esc(g.display)}</span>`;
    const exe = g.display.toLowerCase() !== g.key ? `<span class="meta">${esc(g.name)}</span>` : '';
    h += `<tr class="pick${S.apSel === g.key ? ' sel' : ''}" data-sel="${esc(g.key)}"><td class="name"><div class="lead">${nm}${exe}${multi ? `<span class="meta">${g.kids.length} processes</span>` : ''}</div></td><td class="tags">${tagsFor(g.kids)}</td><td class="r">${multi ? '–' : g.kids[0].pid}</td><td class="r">${g.cpu.toFixed(1)}%</td><td class="r">${fmtMem(g.mem)}</td><td class="r"><b>${pw(g.pw, g.chip)}</b></td><td class="r">${acts}</td></tr>`;
    if (S.confirm?.scope === 'apps' && S.confirm.key === g.key) h += confirmRow(7);
    if (open) for (const p of g.kids) {
      const dd = S.done['p' + p.pid];
      const pwhy = noActs(p.name, [p]);
      const pa = dd ? `<span class="done${dd.bad ? ' bad' : ''}">${esc(dd.msg)}</span>` : pwhy ? pwhy :
        `<div class="acts"><button class="btn" data-act="${S.suspended.has('p' + p.pid) ? 'resume' : 'suspend'}" data-pid="${p.pid}" data-name="${esc(p.name)}">${S.suspended.has('p' + p.pid) ? 'Resume' : 'Suspend'}</button><button class="btn kill" data-act="kill" data-pid="${p.pid}" data-name="${esc(p.name)} ${p.pid}">Kill</button></div>`;
      h += `<tr class="sub"><td class="name"><div class="lead">${esc(p.name)} ${p.pid}${p.serviceNames ? `<span class="meta">${esc(p.serviceNames)}</span>` : ''}</div></td><td class="tags">${tagsFor([p])}</td><td class="r">${p.pid}</td><td class="r">${p.cpuPercent.toFixed(1)}%</td><td class="r">${fmtMem(p.workingSetBytes)}</td><td class="r">${pw(p.powerMw, p.chipMw)}</td><td class="r">${pa}</td></tr>`;
      if (S.confirm?.scope === 'apps' && S.confirm.key === 'p' + p.pid) h += confirmRow(7);
    }
  }
  { const host = $('#ap-body'); keepFocus(host, () => { host.innerHTML = h; }); }
  $('#ap-empty').hidden = gs.length > 0;
  const at = S.procsUpd ? new Date(S.procsUpd).toLocaleTimeString('en-GB') : '';
  $('#ap-live').innerHTML = `<span class="dot ap-dot"></span>Live · ${all.length} processes running · sampled ${at}, refreshes every 10 s${S.status?.onAc ? (all.some(p => p.chipMw > 0) ? " · on AC, so Power now is each app's share of the CPU chip's power (est.)" : ' · on AC, so Power now is not measured per process') : ''}`;
  renderSel(gs.find(g => g.key === S.apSel));
}
function renderSel(g) {
  const box = $('#ap-sel');
  if (!g) { box.innerHTML = '<h2 class="cap">Selected</h2><div class="hint">Select a process to see its details.</div>'; return; }
  const k = g.kids[0], byPid = new Map(S.procs.map(p => [p.pid, p]));
  const parent = byPid.get(k.parentPid);
  const svcs = [...new Set(g.kids.flatMap(p => (p.serviceNames || '').split(',').filter(Boolean)))];
  const pids = g.kids.map(p => p.pid);
  const kv = (a, b) => `<span class="muted">${a}</span><span style="overflow-wrap:anywhere">${b}</span>`;
  box.innerHTML = `<h2 class="cap">Selected · ${esc(g.name)}</h2><div class="kv" style="font-size:var(--t-sm);row-gap:6px">
    ${kv('Program', esc(g.display))}${kv('Path', esc(k.path || 'not readable'))}
    ${kv(pids.length > 1 ? 'PIDs' : 'PID', pids.slice(0, 8).join(', ') + (pids.length > 8 ? ` and ${pids.length - 8} more` : ''))}
    ${kv('Parent', parent ? `${esc(parent.name)} (${parent.pid})` : k.parentPid ? `gone (${k.parentPid})` : '–')}
    ${svcs.length ? kv('Services', esc(svcs.join(', '))) : ''}
    ${kv('CPU', g.cpu.toFixed(1) + '%')}${kv('Memory', fmtMem(g.mem))}${kv('Power now', S.status?.onAc ? (g.chip > 0 ? `${fmtW(g.chip)} CPU chip share (est.)` : 'not attributed on AC') : `<span class="${g.pw >= 1000 ? 'pill-bad' : ''}">${fmtW(g.pw)} (est.)</span>`)}
    ${kv('Type', tagsFor(g.kids))}
    ${kv('Protection', isBuiltProt(g.key) ? 'Built in, cannot be changed' : isProt(g.key)
      ? `On your list <button class="btn" data-prot="0" data-exe="${esc(normProt(g.key))}">Unprotect</button>`
      : `Not protected <button class="btn" data-prot="1" data-exe="${esc(normProt(g.key))}">Protect</button>`)}</div>
    ${S.done['prot:' + normProt(g.key)] ? `<p class="done${S.done['prot:' + normProt(g.key)].bad ? ' bad' : ''}" style="margin-top:6px">${esc(S.done['prot:' + normProt(g.key)].msg)}</p>` : ''}
    <p class="hint" style="margin-top:6px">A protected program is never suspended or stopped: not from here, the tray, auto-kill or battery saver. Manage the list in Rules.</p>`;
}
$('#ap-body').addEventListener('click', e => {
  const pb = e.target.closest('[data-prot]');
  if (pb) { e.stopPropagation(); setProtected(pb.dataset.exe, pb.dataset.prot === '1', pb.dataset.fk || pb.dataset.exe); return; }
  if (tableClick('apps', e)) return;
  const r = e.target.closest('[data-sel]');
  if (r) { S.apSel = r.dataset.sel; renderApps(); }
});
$('#ap-sel').addEventListener('click', e => {
  const pb = e.target.closest('[data-prot]');
  if (pb) setProtected(pb.dataset.exe, pb.dataset.prot === '1', 'prot:' + pb.dataset.exe);
});
$('#ap-q').oninput = renderApps;
$$('#ap-chips .chip').forEach(c => c.onclick = () => { S.apF = c.dataset.f; renderApps(); });
$('#ap-clear').onclick = () => { $('#ap-q').value = ''; S.apF = 'all'; renderApps(); };

/* ---------- live system (Processes view) ---------- */
// Readings come from the tray itself (performance counters in the signed-in session), every 2 s while the view is open.
const SYS_N = 60;
S.sys = { h: { cpu: [], mem: [], gpu: [], disk: [], net: [], temp: [], pkg: [], fan: [] }, last: null, sens: null, busy: false };
const fmtRate = b => b == null ? '–' : b >= 1048576 ? (b / 1048576).toFixed(1) + ' MB/s' : b >= 1024 ? Math.round(b / 1024) + ' KB/s' : Math.round(b) + ' B/s';
function spark(arr, max) {
  const W = 100, H = 22, n = arr.length;
  if (n < 2) return `<svg class="spark" viewBox="0 0 ${W} ${H}" preserveAspectRatio="none" aria-hidden="true"></svg>`;
  const m = max ?? Math.max(...arr, 1);
  const pts = arr.map((v, i) => `${((SYS_N - n + i) / (SYS_N - 1) * W).toFixed(1)},${(H - 1 - Math.min(1, (v ?? 0) / m) * (H - 2)).toFixed(1)}`).join(' ');
  return `<svg class="spark" viewBox="0 0 ${W} ${H}" preserveAspectRatio="none" aria-hidden="true"><polyline points="${pts}" fill="none" stroke="currentColor" stroke-width="1.2" vector-effect="non-scaling-stroke"/></svg>`;
}
function renderSys() {
  const d = S.sys.last, h = S.sys.h;
  if (!d) return;
  const pct = v => v == null ? '–' : Math.round(v) + '%';
  const st = S.status;
  const bat = !st ? '–' : st.onAc ? (st.rateMw > 0 ? `charging +${fmtW(st.rateMw)}` : 'on AC') : st.rateMw ? `drawing ${fmtW(st.rateMw)}` : 'on battery';
  const up = d.uptimeSeconds, upTxt = up >= 86400 ? `${Math.floor(up / 86400)} d ${Math.floor(up % 86400 / 3600)} h` : fmtDur(up);
  const metric = (k, v, sub, arr, max) => `<div class="sysm"><div class="row"><span>${k}</span><span class="v">${v}</span></div>${sub ? `<div class="hint">${sub}</div>` : ''}${spark(arr, max)}</div>`;
  $('#sys-body').innerHTML =
    metric('CPU', pct(d.cpuPercent), d.cpuGhz != null ? `${d.cpuGhz.toFixed(2)} GHz (base ${d.cpuBaseGhz.toFixed(2)}) · ${d.cores} cores, ${d.threads} threads` : `${d.cores} cores, ${d.threads} threads`, h.cpu, 100) +
    metric('Memory', d.memTotalBytes ? `${fmtMem(d.memUsedBytes)} of ${fmtMem(d.memTotalBytes)}` : '–', d.memTotalBytes ? `${Math.round(d.memUsedBytes / d.memTotalBytes * 100)}% in use${d.commitLimitBytes ? ` · committed ${fmtMem(d.commitUsedBytes)} of ${fmtMem(d.commitLimitBytes)}` : ''}` : '', h.mem, 100) +
    metric('GPU', pct(d.gpuPercent), 'busiest engine type, as Task Manager shows it', h.gpu, 100) +
    metric('Disk', pct(d.diskActivePercent), `read ${fmtRate(d.diskReadBps)} · write ${fmtRate(d.diskWriteBps)}`, h.disk, 100) +
    metric('Network', `↓ ${fmtRate(d.netDownBps)}`, `up ${fmtRate(d.netUpBps)}`, h.net) +
    sensorsHtml(d, metric) +
    `<div class="row"><span>Battery</span><span class="v">${st ? st.percent + '% · ' : ''}${bat}</span></div>` +
    startHtml(d, upTxt);
}
/* CPU temperature, power and clocks come from the service (LibreHardwareMonitorLib through the PawnIO driver). */
const ghz = m => m == null ? '–' : (m / 1000).toFixed(2) + ' GHz';
function sensorsHtml(d, metric) {
  const s = S.sys.sens, h = S.sys.h;
  if (!s || s.state !== 'ok') {
    const why = s?.state === 'no_driver'
      ? `${esc(s.note)} <button class="link" id="get-pawnio">Get PawnIO from its official site</button> and install it; readings appear here within a minute.`
      : s?.note ? esc(s.note) : d.tempNote ? esc(d.tempNote) : '';
    return `<div class="row"><span>CPU temperature</span><span class="v">${d.tempC != null ? d.tempC.toFixed(2) + ' °C' : s ? 'not available' : '…'}</span></div>` +
      (why ? `<div class="hint">${why}</div>` : '');
  }
  const hot = Math.max(...h.temp.filter(v => v > 0), s.tempC ?? 0);
  const word = s.tempC >= 90 ? ' · hot: the CPU slows itself down near its limit' : '';
  const cores = s.cores.length ? `<table class="cores"><thead><tr><th>Core</th><th class="r">Clock</th><th class="r">Effective</th><th class="r">Power</th></tr></thead><tbody>` +
    s.cores.map(c => `<tr><td>#${c.n}</td><td class="r">${ghz(c.clockMhz)}</td><td class="r">${ghz(c.effectiveMhz)}</td><td class="r">${c.powerW != null ? c.powerW.toFixed(1) + ' W' : '–'}</td></tr>`).join('') +
    `</tbody></table>` : '';
  return metric('CPU temperature', s.tempC != null ? s.tempC.toFixed(2) + ' °C' : '–', `hottest in the last 2 min ${hot.toFixed(2)} °C${word}`, h.temp, 105) +
    (s.fanRpm != null ? metric('Fan speed', fmtRpm(s.fanRpm), 'from the laptop’s embedded controller', h.fan) : '') +
    metric('CPU power', s.packageW != null ? s.packageW.toFixed(1) + ' W' : '–',
      `whole chip · clock ${ghz(s.avgClockMhz)} set, ${ghz(s.avgEffectiveMhz)} effective (the average over idle moments)`, h.pkg) +
    cores;
}
/* "Up since boot" alone misleads: with Fast Startup, Shut down hibernates Windows, so its uptime runs on for days.
   Show when the laptop last started or woke, then the Windows figure with what it means. */
function startHtml(d, upTxt) {
  const t = d.lastStartUtc ? Date.parse(d.lastStartUtc) : null;
  const how = { full: 'full start', fast_startup: 'started (Fast Startup)', hibernate: 'resumed from hibernation', sleep: 'woke from sleep', start: 'started' }[d.lastStartKind] || 'started';
  const when = t == null ? null : new Date(t).toDateString() === new Date().toDateString() ? hm(t) : `${dayLabel(t)} ${hm(t)}`;
  const since = Date.now() - d.uptimeSeconds * 1000;
  return (when ? `<div class="row"><span>On since</span><span class="v">${when} · ${fmtDur((Date.now() - t) / 1000)}</span></div><div class="hint">Last ${how}.</div>` : '') +
    `<div class="row"><span>Windows running</span><span class="v">${upTxt}</span></div>` +
    `<div class="hint">Since the last Restart, ${dayLabel(since)} ${hm(since)}. Shut down with Fast Startup, hibernate and sleep don't reset it.</div>`;
}
async function sysTick() {
  if (S.view !== 'apps' || document.hidden || S.sys.busy) return;
  S.sys.busy = true;
  try {
    const [d, sens] = await Promise.all([call('system_now'),
      call('sensors').catch(e => ({ state: 'error', note: errText(e), cores: [] }))]);
    S.sys.sens = sens;
    if (sens.state === 'ok') {
      for (const [k, v] of [['temp', sens.tempC], ['pkg', sens.packageW], ['fan', sens.fanRpm]]) { S.sys.h[k].push(v ?? 0); if (S.sys.h[k].length > SYS_N) S.sys.h[k].shift(); }
    }
    const h = S.sys.h, push = (k, v) => { h[k].push(v ?? 0); if (h[k].length > SYS_N) h[k].shift(); };
    if (d.cpuPercent != null) { // the first reading has no rates yet
      push('cpu', d.cpuPercent); push('gpu', d.gpuPercent);
      push('mem', d.memTotalBytes ? d.memUsedBytes / d.memTotalBytes * 100 : 0);
      push('disk', d.diskActivePercent); push('net', (d.netDownBps ?? 0) + (d.netUpBps ?? 0));
    }
    S.sys.last = d;
    renderSys();
  } catch (e) {
    $('#sys-body').innerHTML = `<div class="hint">${esc(errText(e))}</div>`;
  } finally { S.sys.busy = false; }
}
$('#sys-box').addEventListener('click', async e => {
  if (e.target.closest('#get-pawnio')) { call('open_pawnio').catch(() => {}); return; }
  const b = e.target.closest('[data-tool]');
  if (!b) return;
  try {
    const r = await call('open_tool', { tool: b.dataset.tool });
    $('#sys-msg').textContent = r.ok ? '' : r.message;
  } catch (err) { $('#sys-msg').textContent = errText(err); }
});

/* ---------- storage ---------- */
// Live disk activity comes from an event trace the service runs only while this view polls it (it stops 20 s after);
// the space scan runs only when asked. Drive health is cheap and refreshed every 10 s while the view is open.
S.sg = { st: null, live: null, space: null, path: null, busy: false, tick: 0, msg: '' };
const fmtBytes = b => b == null ? '–' : b >= 1e12 ? (b / 1e12).toFixed(2) + ' TB' : b >= 1e9 ? (b / 1e9).toFixed(1) + ' GB' : b >= 1e6 ? (b / 1e6).toFixed(0) + ' MB' : b >= 1e3 ? (b / 1e3).toFixed(0) + ' KB' : Math.round(b) + ' B';
// Long paths keep their start (drive, top folder) and their end (the file name); the middle becomes …
const shortPath = (p, n = 90) => p.length <= n ? p : p.slice(0, 28) + '…' + p.slice(-(n - 29));
const fmtGb = g => g == null ? '–' : g >= 1000 ? (g / 1000).toFixed(1) + ' TB' : g.toFixed(0) + ' GB';
async function loadStorage() {
  clearError('#sg-error');
  try {
    const [st, sp] = await Promise.all([call('storage'), call('space_get').catch(e => ({ state: 'error', note: errText(e), folders: [], largestFiles: [] }))]);
    S.sg.st = st; S.sg.space = sp;
    renderDrives(); renderSpace();
  } catch (e) { showError('#sg-error', e, loadStorage); }
  loaded.storage = true;
  storageTick();
}
async function storageTick() {
  if (S.view !== 'storage' || document.hidden || S.sg.busy) return;
  S.sg.busy = true;
  try {
    const t = ++S.sg.tick;
    const jobs = [call('disk_live').catch(e => ({ state: 'error', note: errText(e), apps: [], files: [] }))];
    if (S.sg.space?.state === 'running') jobs.push(call('space_get').then(sp => { S.sg.space = sp; renderSpace(); }).catch(() => {}));
    if (t % 5 === 0) jobs.push(call('storage').then(st => { S.sg.st = st; renderDrives(); }).catch(() => {}));
    const [live] = await Promise.all(jobs);
    S.sg.live = live;
    renderDiskLive();
  } finally { S.sg.busy = false; }
}
function renderDrives() {
  const st = S.sg.st;
  if (!st) return;
  const row = (k, v, cls = '') => `<div class="row"><span>${k}</span><span class="v ${cls}">${v}</span></div>`;
  $('#sg-drives').innerHTML = '<h2 class="cap">Drive health</h2>' + (st.drives.length ? st.drives.map(d => {
    const hot = d.tempC != null && d.warnTempC != null && d.tempC >= d.warnTempC;
    const worn = d.lifePct != null && d.lifePct <= 20;
    return `<h3 class="sub-cap">${esc(d.name)}</h3>` +
      row('Temperature', d.tempC != null ? d.tempC.toFixed(2) + ' °C' : '–', hot ? 'db' : '') +
      (d.warnTempC ? `<div class="hint">Warning at ${d.warnTempC} °C, critical at ${d.critTempC ?? '–'} °C</div>` : '') +
      row('Life left', d.lifePct != null ? Math.round(d.lifePct) + '%' : '–', worn ? 'db' : '') +
      (d.sparePct != null ? row('Spare blocks', Math.round(d.sparePct) + '%') : '') +
      row('Written, lifetime', fmtGb(d.writtenGb)) + row('Read, lifetime', fmtGb(d.readGb)) +
      (d.powerOnHours != null ? row('Powered on', `${Math.round(d.powerOnHours).toLocaleString('en-GB')} h${d.powerOnCount != null ? ` · ${Math.round(d.powerOnCount).toLocaleString('en-GB')} starts` : ''}`) : '') +
      '<p class="hint">From the drive\'s own SMART report. Life left falls as the drive wears with writing.</p>';
  }).join('') : `<p class="hint">${esc(st.note || 'No drive reported its health.')}</p>`);
  $('#sg-vols').innerHTML = '<h2 class="cap">Drives</h2>' + st.volumes.map(v => {
    const used = v.totalBytes - v.freeBytes, pct = v.totalBytes ? used / v.totalBytes * 100 : 0;
    return `<div class="row"><span>${esc(v.name)}${v.label ? ' ' + esc(v.label) : ''}</span><span class="v ${pct >= 90 ? 'db' : ''}">${fmtBytes(v.freeBytes)} free of ${fmtBytes(v.totalBytes)}</span></div>` +
      `<div class="vbar"><i style="width:${pct.toFixed(1)}%" class="${pct >= 90 ? 'full' : ''}"></i></div>`;
  }).join('');
}
function renderDiskLive() {
  const l = S.sg.live, host = $('#sg-live');
  if (!l) return;
  if (l.state !== 'ok') {
    host.innerHTML = `<p class="hint">${l.state === 'starting' ? 'Starting to watch the disk…' : esc(l.note || 'Not available.')}</p>`;
    return;
  }
  const rate = b => b >= 1 ? fmtBytes(b) + '/s' : '–';
  const apps = l.apps.filter(a => a.readBps + a.writeBps >= 1);
  const files = l.files.filter(f => f.readBps + f.writeBps >= 1);
  host.innerHTML =
    `<p class="lbl">Last ${Math.round(l.windowSeconds)} s · read ${rate(l.readBps)} · write ${rate(l.writeBps)} · refreshes every 2 s. Watching runs only while this tab is open.</p>` +
    `<div class="tblwrap"><table class="sgt"><thead><tr><th scope="col">App</th><th scope="col" class="r">Read</th><th scope="col" class="r">Write</th></tr></thead><tbody>` +
    (apps.length ? apps.slice(0, 8).map(a => `<tr><td>${esc(a.name)}${a.pid > 4 ? `<span class="meta"> ${a.pid}</span>` : ''}</td><td class="r">${rate(a.readBps)}</td><td class="r">${rate(a.writeBps)}</td></tr>`).join('')
      : '<tr><td colspan="3" class="muted">The disk is quiet.</td></tr>') + '</tbody></table></div>' +
    `<div class="tblwrap"><table class="sgt" style="margin-top:var(--s4)"><thead><tr><th scope="col">File</th><th scope="col">By</th><th scope="col" class="r">Read</th><th scope="col" class="r">Write</th></tr></thead><tbody>` +
    (files.length ? files.slice(0, 15).map(f => `<tr><td class="path" title="${esc(f.path)}">${esc(shortPath(f.path))}</td><td class="nw">${esc(f.app)}</td><td class="r">${rate(f.readBps)}</td><td class="r">${rate(f.writeBps)}</td></tr>`).join('')
      : '<tr><td colspan="4" class="muted">No file reached the disk in this time.</td></tr>') + '</tbody></table></div>' +
    '<p class="note">Physical disk reads and writes, as Resource Monitor shows them. Reads served from memory never reach the disk and are not listed. Writes Windows saves later are credited to the app that opened the file.</p>';
}
function renderSpace() {
  const sp = S.sg.space, host = $('#sg-space');
  if (!sp) return;
  const vols = S.sg.st?.volumes || [];
  const btns = vols.map(v => `<button class="btn" data-scan="${esc(v.name)}"${sp.state === 'running' ? ' disabled' : ''}>Scan ${esc(v.name)}</button>`).join('');
  const intro = '<p class="hint">A scan reads every folder on the drive once. It takes a few minutes of disk and CPU work, so run it on the charger. Nothing runs until you press Scan.</p>';
  if (sp.state === 'running') {
    host.innerHTML = `<p class="lbl"><b>Scanning ${esc(sp.drive)}</b> · ${sp.filesSeen.toLocaleString('en-GB')} files, ${fmtBytes(sp.bytesSeen)} of ${fmtBytes(sp.totalBytes - sp.freeBytes)} used · ${fmtDur((Date.now() - Date.parse(sp.startedUtc)) / 1000)}</p>` +
      `<div class="vbar"><i style="width:${Math.min(100, sp.totalBytes > sp.freeBytes ? sp.bytesSeen / (sp.totalBytes - sp.freeBytes) * 100 : 0).toFixed(1)}%"></i></div>` +
      `<p class="hint path">${esc(sp.current || '')}</p><div class="acts" style="justify-content:flex-start"><button class="btn" data-scan="cancel">Stop scan</button></div>`;
    return;
  }
  if (sp.state === 'none' || !sp.folders?.length) {
    host.innerHTML = intro + `<div class="acts" style="justify-content:flex-start">${btns}</div>` + (sp.note ? `<p class="hint">${esc(sp.note)}</p>` : '') + (S.sg.msg ? `<p class="hint">${esc(S.sg.msg)}</p>` : '');
    return;
  }
  const byParent = new Map();
  for (const f of sp.folders) { const k = (f.parent || '').toLowerCase(); if (!byParent.has(k)) byParent.set(k, []); byParent.get(k).push(f); }
  const root = sp.folders.find(f => !f.parent);
  const cur = sp.folders.find(f => f.path.toLowerCase() === (S.sg.path || root?.path || '').toLowerCase()) || root;
  // top-level folders are always kept by the scan; hide the empty or tiny ones (under 1 MB) here
  const kids = (byParent.get(cur.path.toLowerCase()) || []).filter(k => k.bytes >= 1e6).sort((a, b) => b.bytes - a.bytes);
  const shown = kids.reduce((p, k) => p + k.bytes, 0);
  const crumbs = []; for (let f = cur; f; f = sp.folders.find(x => x.path.toLowerCase() === (f.parent || '').toLowerCase())) crumbs.unshift(f);
  const used = sp.totalBytes - sp.freeBytes;
  const max = Math.max(...kids.map(k => k.bytes), 1);
  host.innerHTML =
    `<p class="lbl">${esc(sp.drive)} scanned ${dayLabel(Date.parse(sp.finishedUtc))} ${hm(Date.parse(sp.finishedUtc))}${sp.state === 'cancelled' ? ' (stopped early, so sizes are low)' : ''} · ${sp.filesSeen.toLocaleString('en-GB')} files, ${fmtBytes(sp.bytesSeen)} found of ${fmtBytes(used)} used${used - sp.bytesSeen > 1e9 ? ` (the rest is Windows' own: restore points, file tables)` : sp.bytesSeen - used > 1e9 ? `. More is found than is used because Windows lists some files in several folders (hard links, mostly in WinSxS) and compressed files count at full size` : ''}</p>` +
    `<div class="acts" style="justify-content:flex-start">${btns}</div>` +
    `<nav class="crumbs" aria-label="Folder">${crumbs.map((f, i) => i === crumbs.length - 1 ? `<b>${esc(f.path.split('\\').filter(Boolean).pop() || f.path)}</b>` : `<button class="link" data-go="${esc(f.path)}">${esc(f.path.split('\\').filter(Boolean).pop() || f.path)}</button>`).join(' › ')} · ${fmtBytes(cur.bytes)}</nav>` +
    `<div class="tblwrap"><table class="sgt"><thead><tr><th scope="col">Folder</th><th scope="col" class="r">Size</th><th scope="col" class="r">Files</th><th scope="col" class="r"><span class="sr">Open</span></th></tr></thead><tbody>` +
    (kids.length ? kids.map(k => {
      const deeper = byParent.has(k.path.toLowerCase());
      const nm = esc(k.path.split('\\').pop());
      return `<tr><td>${deeper ? `<button class="link" data-go="${esc(k.path)}">${nm}</button>` : nm}</td><td class="r"><span class="shbar" style="width:${Math.max(2, k.bytes / max * 80)}px"></span>${fmtBytes(k.bytes)}</td><td class="r">${k.files.toLocaleString('en-GB')}</td><td class="r"><button class="btn rm" data-open="${esc(k.path)}">Show</button></td></tr>`;
    }).join('') : '<tr><td colspan="4" class="muted">No folder here is 100 MB or more.</td></tr>') +
    (cur.bytes - shown > 1e6 ? `<tr><td class="muted">Files here and smaller folders</td><td class="r">${fmtBytes(cur.bytes - shown)}</td><td></td><td></td></tr>` : '') +
    '</tbody></table></div>' +
    `<h3 class="sub-cap" style="margin-top:var(--s5)">Largest files on ${esc(sp.drive)}</h3>` +
    `<div class="tblwrap"><table class="sgt"><tbody>${sp.largestFiles.slice(0, 25).map(f => `<tr><td class="path" title="${esc(f.path)}">${esc(shortPath(f.path))}</td><td class="r">${fmtBytes(f.bytes)}</td><td class="r nw">${dayLabel(Date.parse(f.modifiedUtc))}</td><td class="r"><button class="btn rm" data-open="${esc(f.path)}">Show</button></td></tr>`).join('')}</tbody></table></div>` +
    '<p class="note">Folders of 100 MB or more are listed. Links and junctions are not followed; OneDrive files kept only online count as 0. Windows shares some files between folders (WinSxS), so those can look bigger than they are. Show opens File Explorer at the item; nothing is deleted from here.</p>' +
    (S.sg.msg ? `<p class="hint">${esc(S.sg.msg)}</p>` : '');
}
$('#v-storage').addEventListener('click', async e => {
  const go = e.target.closest('[data-go]'), sc = e.target.closest('[data-scan]'), op = e.target.closest('[data-open]');
  if (go) { S.sg.path = go.dataset.go; renderSpace(); return; }
  if (op) { try { const r = await call('open_path', { path: op.dataset.open }); S.sg.msg = r.ok ? '' : r.message; } catch (err) { S.sg.msg = errText(err); } renderSpace(); return; }
  if (sc) {
    try {
      const r = await call('space_scan', { path: sc.dataset.scan });
      S.sg.msg = r.ok ? '' : r.message;
      if (r.ok && sc.dataset.scan !== 'cancel') S.sg.path = null;
      S.sg.space = await call('space_get');
    } catch (err) { S.sg.msg = errText(err); }
    renderSpace();
  }
});

/* ---------- storage over time ---------- */
// Used space per drive, sampled with the battery (every 30 s), drawn as the change since the start of the period so
// small growth is visible. Dragging across it itemises the span: drives, apps (bytes read and written) and files
// (from the NTFS change journal). The period is the Statement's.
S.sgMode = 'all'; S.sgOnly = null; S.sgDrive = null; S.sgSel = null; S.sgSeries = null; S.sgStmt = null;
const SGH = 210, SGPL = 64, SGPR = 12, SGPT = 12, SGPB = 26;
let SGW = 900, sgDrag = null, sgMoved = false, sgTok = 0;
const sgsvg = $('#sgc');
const sgColors = () => { const c = getComputedStyle(document.documentElement); return ['--ink', '--credit', '--heat', '--debit', '--ink-3'].map(v => c.getPropertyValue(v)); };
const fmtDelta = b => (b > 0 ? '+' : b < 0 ? '−' : '') + fmtBytes(Math.abs(b));
async function loadStorageChart(initial) {
  const tok = ++sgTok;
  setDomain();
  $('#sg-title').textContent = periodTitle();
  try {
    const [ser] = await Promise.all([call('storage_series', { fromUtc: iso(S.dom[0]), toUtc: iso(spanTo()), maxPoints: 700 })]);
    if (tok !== sgTok) return;
    S.sgSeries = (ser.drives || []).map(d => ({ drive: d.drive, total: d.totalBytes, pts: d.points.map(p => ({ t: Date.parse(p[0]), used: p[1] })) }));
    loaded.sgChart = true;
    drawSg();
    await loadSgItems(tok);
  } catch (e) { if (initial) showError('#sg-error', e, () => loadStorageChart(true)); }
}
async function loadSgItems(tok = sgTok) {
  const [a, b] = S.sgSel || [S.dom[0], spanTo()];
  try {
    const st = await call('storage_statement', { fromUtc: iso(a), toUtc: iso(b), drive: S.sgDrive });
    if (tok !== sgTok) return;
    S.sgStmt = st;
    renderSgChange(); sgSelText();
  } catch (e) { $('#sg-change').innerHTML = `<p class="hint">${esc(errText(e))}</p>`; }
}
// The lines to draw: one for all drives together (summed at the same sample times), or one per drive.
function sgLines() {
  const ser = S.sgSeries || [];
  if (S.sgMode === 'drive') {
    const each = ser.map((d, i) => ({ key: d.drive, pts: d.pts, i }));
    const only = each.filter(l => l.key === S.sgOnly); // a drive picked in the legend is shown on its own
    return only.length ? only : each;
  }
  const m = new Map();
  for (const d of ser) for (const p of d.pts) { const k = Math.round(p.t / 5000); const e = m.get(k); if (e) { e.used += p.used; e.n++; } else m.set(k, { t: p.t, used: p.used, n: 1 }); }
  return [{ key: 'All drives', pts: [...m.values()].filter(p => p.n === ser.length).sort((x, y) => x.t - y.t), i: 0 }];
}
const sgx = t => SGPL + (SGW - SGPL - SGPR) * (t - S.dom[0]) / (S.dom[1] - S.dom[0]);
let sgy = v => 0;
function drawSg() {
  if (!$('#v-storage').classList.contains('on')) return;
  SGW = sgsvg.clientWidth || 900;
  sgsvg.setAttribute('viewBox', `0 0 ${SGW} ${SGH}`);
  const css = getComputedStyle(document.documentElement), mu = css.getPropertyValue('--ink-3'), hair = css.getPropertyValue('--hair'), cr = css.getPropertyValue('--credit');
  const cols = sgColors();
  const lines = sgLines().map(l => ({ ...l, base: l.pts[0]?.used ?? 0 }));
  const only = lines.length === 1 && lines[0].key === S.sgOnly ? S.sgOnly : null;
  setHtml($('#sg-keys'), S.sgMode === 'drive' ? (S.sgSeries || []).map((d, i) => `<button type="button" class="sgkey${only && only !== d.drive ? ' off' : ''}" data-drive="${esc(d.drive)}" aria-pressed="${only === d.drive}" title="${only === d.drive ? 'Show all drives' : `Show only ${esc(d.drive)}`}"><i class="sw" style="border-top:2px solid ${cols[i % cols.length]}"></i>${esc(d.drive)}</button>`).join('') : '');
  let s = '';
  const all = lines.flatMap(l => l.pts.map(p => p.used - l.base));
  if (!all.length) {
    sgsvg.innerHTML = `<text x="${SGW / 2}" y="${SGH / 2}" text-anchor="middle" font-size="13" fill="${mu}">${loaded.sgChart ? 'No disk space readings in this period yet. They are saved every 30 s from now on.' : 'Loading'}</text>`;
    return;
  }
  // y: change since the start of the period, scaled to the largest change (at least 10 MB either way)
  let lo = Math.min(0, ...all), hi = Math.max(0, ...all);
  const pad = Math.max(10e6, (hi - lo) * .1); lo -= pad; hi += pad;
  sgy = v => SGPT + (SGH - SGPT - SGPB) * (hi - v) / (hi - lo);
  const step = [1e6, 2e6, 5e6, 1e7, 2e7, 5e7, 1e8, 2e8, 5e8, 1e9, 2e9, 5e9, 1e10, 2e10, 5e10, 1e11].find(x => (hi - lo) / x <= 6) || 1e11;
  for (let v = Math.ceil(lo / step) * step; v <= hi; v += step)
    s += `<line x1="${SGPL}" x2="${SGW - SGPR}" y1="${sgy(v)}" y2="${sgy(v)}" stroke="${hair}"${v === 0 ? ' stroke-width="1.5"' : ''}/><text x="${SGPL - 6}" y="${sgy(v) + 4}" font-size="11" text-anchor="end" fill="${mu}">${v === 0 ? '0' : fmtDelta(v)}</text>`;
  // x ticks like the Statement
  const [d0, d1] = S.dom;
  const st = [10, 15, 30, 60, 120, 180, 240, 360, 720, 1440].map(m => m * 60e3).find(x => (d1 - d0) / x <= 8) || 1440 * 60e3;
  const m0 = new Date(d0); m0.setHours(0, 0, 0, 0);
  for (let t = m0.getTime() + Math.ceil((d0 - m0.getTime()) / st) * st; t <= d1; t += st) {
    const anc = t - d0 < st * .3 ? 'start' : d1 - t < st * .3 ? 'end' : 'middle';
    const mid = new Date(t).getHours() === 0 && new Date(t).getMinutes() === 0;
    s += `<text x="${sgx(t)}" y="${SGH - 8}" font-size="11" text-anchor="${anc}" fill="${mu}">${mid && S.range !== 'day' ? dayLabel(t).replace(/ \w+$/, '') : hm(t)}</text>`;
  }
  if (S.sgSel) s += `<rect x="${sgx(S.sgSel[0])}" y="${SGPT}" width="${Math.max(1, sgx(S.sgSel[1]) - sgx(S.sgSel[0]))}" height="${SGH - SGPT - SGPB}" fill="var(--sel)" stroke="${cr}" stroke-dasharray="3 3"/>`;
  const gap = Math.max(10 * 60e3, 4 * (d1 - d0) / 700);
  for (const l of lines) {
    const c = cols[l.i % cols.length];
    let run = [];
    const flush = () => { if (run.length > 1) s += `<polyline points="${run.join(' ')}" fill="none" stroke="${c}" stroke-width="2" stroke-linejoin="round"/>`; run = []; };
    let prev = null;
    for (const p of l.pts) { if (prev && p.t - prev.t > gap) flush(); run.push(`${sgx(p.t).toFixed(1)},${sgy(p.used - l.base).toFixed(1)}`); prev = p; }
    flush();
  }
  s += '<g id="sg-hov" pointer-events="none"></g>';
  sgsvg.innerHTML = s;
  sgsvg.setAttribute('aria-label', `Disk space used, change since ${hm(d0)}. ` + lines.map(l => `${l.key}: ${fmtDelta((l.pts.at(-1)?.used ?? l.base) - l.base)}`).join(', '));
}
const sgtAt = e => {
  const r = sgsvg.getBoundingClientRect();
  const t = S.dom[0] + ((e.clientX - r.left) * SGW / r.width - SGPL) / (SGW - SGPL - SGPR) * (S.dom[1] - S.dom[0]);
  const sn = SNAP();
  return Math.max(S.dom[0], Math.min(S.end, Math.round(t / sn) * sn));
};
sgsvg.addEventListener('pointerdown', e => { sgDrag = sgtAt(e); sgMoved = false; sgsvg.setPointerCapture(e.pointerId); });
sgsvg.addEventListener('pointermove', e => {
  if (sgDrag === null) { sgHover(e); return; }
  const t = sgtAt(e);
  if (Math.abs(t - sgDrag) >= SNAP()) { sgMoved = true; S.sgSel = [Math.min(sgDrag, t), Math.max(sgDrag, t)]; drawSg(); }
});
['pointercancel', 'lostpointercapture'].forEach(ev => sgsvg.addEventListener(ev, () => { sgDrag = null; }));
sgsvg.addEventListener('pointerup', () => {
  if (sgDrag === null) return;
  sgDrag = null;
  if (sgMoved) loadSgItems();
});
sgsvg.addEventListener('pointerleave', () => { const g = $('#sg-hov'); if (g) g.innerHTML = ''; });
function sgHover(e) {
  const g = $('#sg-hov');
  if (!g) return;
  const r = sgsvg.getBoundingClientRect(), x = (e.clientX - r.left) * SGW / r.width;
  if (x < SGPL || x > SGW - SGPR) { g.innerHTML = ''; return; }
  const t = S.dom[0] + (x - SGPL) / (SGW - SGPL - SGPR) * (S.dom[1] - S.dom[0]);
  const css = getComputedStyle(document.documentElement), ink = css.getPropertyValue('--ink'), mu = css.getPropertyValue('--ink-3');
  const parts = [];
  for (const l of sgLines()) {
    let near = null;
    for (const p of l.pts) if (!near || Math.abs(p.t - t) < Math.abs(near.t - t)) near = p;
    if (near && Math.abs(near.t - t) <= Math.max(120e3, 8 * (S.dom[1] - S.dom[0]) / (SGW - SGPL - SGPR)))
      parts.push(`${l.key} ${fmtDelta(near.used - l.pts[0].used)} (${fmtBytes(near.used)} used)`);
  }
  const label = `${hm(t)} · ${parts.length ? parts.join(' · ') : 'no reading'}`;
  const tw = label.length * 6.4 + 16, tx = Math.min(Math.max(x + 10, SGPL), SGW - SGPR - tw);
  g.innerHTML = `<line x1="${x}" x2="${x}" y1="${SGPT}" y2="${SGH - SGPB}" stroke="${mu}" stroke-dasharray="2 3"/>` +
    `<rect x="${tx}" y="${SGPT + 4}" width="${tw}" height="24" rx="2" fill="var(--paper)" stroke="${ink}"/><text x="${tx + 8}" y="${SGPT + 20}" font-size="12" fill="${ink}">${esc(label)}</text>`;
}
function sgSelText() {
  const st = S.sgStmt; if (!st) return;
  const [a, b] = S.sgSel || [S.dom[0], S.end];
  const net = st.drives.reduce((p, d) => p + (d.endUsed - d.startUsed), 0);
  setHtml($('#sg-sel-text'), `<b>${S.sgSel ? `${hm(a)} – ${hm(b)}` : 'Whole period'}</b> · all drives ${fmtDelta(net)}` +
    st.drives.map(d => ` · ${esc(d.drive)} ${fmtDelta(d.endUsed - d.startUsed)}`).join(''));
  $('#sg-sel-reset').hidden = !S.sgSel;
}
$('#sg-sel-reset').onclick = () => { S.sgSel = null; drawSg(); loadSgItems(); };
$$('#sg-mode button').forEach(b => b.onclick = () => {
  S.sgMode = b.dataset.m;
  $$('#sg-mode button').forEach(x => x.setAttribute('aria-pressed', x === b));
  drawSg();
});
$('#sg-keys').addEventListener('click', e => {
  const b = e.target.closest('[data-drive]');
  if (!b) return;
  const d = b.dataset.drive;
  S.sgOnly = S.sgOnly === d ? null : d;
  drawSg();
  [...$$('#sg-keys [data-drive]')].find(x => x.dataset.drive === d)?.focus();
});
$('#sg-prev').onclick = () => stepPeriod(-1);
$('#sg-next').onclick = () => stepPeriod(1);
$('#sg-now').onclick = () => setPeriod(S.range);
$$('#sg-seg button').forEach(b => b.onclick = () => setPeriod(b.dataset.r));
addEventListener('resize', () => { if (S.view === 'storage') drawSg(); });
function renderSgChange() {
  const st = S.sgStmt, host = $('#sg-change');
  if (!st) return;
  const cls = d => d > 0 ? 'up' : d < 0 ? 'down' : '';
  const drives = `<div class="tblwrap"><table class="sgt"><thead><tr><th scope="col">Drive</th><th scope="col" class="r">Used at start</th><th scope="col" class="r">Used at end</th><th scope="col" class="r">Change</th><th scope="col" class="r">Free now</th></tr></thead><tbody>` +
    (st.drives.length ? st.drives.map(d => `<tr><td>${esc(d.drive)}</td><td class="r">${fmtBytes(d.startUsed)}</td><td class="r">${fmtBytes(d.endUsed)}</td><td class="r ${cls(d.endUsed - d.startUsed)}"><b>${fmtDelta(d.endUsed - d.startUsed)}</b></td><td class="r">${fmtBytes(d.totalBytes - d.endUsed)}</td></tr>`).join('')
      : '<tr><td colspan="5" class="muted">No readings in this span.</td></tr>') + '</tbody></table></div>';
  const amax = Math.max(...st.apps.map(a => a.writeBytes), 1);
  const apps = `<h3 class="sub-cap" style="margin-top:var(--s5)">Apps reading and writing</h3><div class="tblwrap"><table class="sgt"><thead><tr><th scope="col">App</th><th scope="col" class="r">Written</th><th scope="col" class="r">Read</th></tr></thead><tbody>` +
    (st.apps.length ? st.apps.slice(0, 12).map(a => `<tr><td>${esc(a.name)}</td><td class="r"><span class="shbar" style="width:${Math.max(2, a.writeBytes / amax * 80)}px"></span>${fmtBytes(a.writeBytes)}</td><td class="r">${fmtBytes(a.readBytes)}</td></tr>`).join('')
      : '<tr><td colspan="3" class="muted">No app reads or writes recorded in this span yet.</td></tr>') + '</tbody></table></div>' +
    '<p class="note">Bytes each app asked Windows to read and write, on all drives together (files and devices; some network traffic can be included). Writing does not always grow a drive: most writes replace data already there.</p>';
  const chips = `<div class="chips sgdrv" role="group" aria-label="Drive"><button class="chip" aria-pressed="${!S.sgDrive}" data-drv="">All drives</button>` +
    (S.sgSeries || []).map(d => `<button class="chip" aria-pressed="${S.sgDrive === d.drive}" data-drv="${esc(d.drive)}">${esc(d.drive)}</button>`).join('') + '</div>';
  const what = k => k.split(',').map(x => ({ created: 'new', deleted: 'deleted', changed: 'changed' }[x] || x)).join(', ');
  const files = `<h3 class="sub-cap" style="margin-top:var(--s5)">Files that changed</h3>${chips}<div class="tblwrap"><table class="sgt"><thead><tr><th scope="col">File</th><th scope="col" class="r">Change</th><th scope="col" class="r">Size now</th><th scope="col" class="r">Writes</th><th scope="col">What</th><th scope="col" class="r"><span class="sr">Show</span></th></tr></thead><tbody>` +
    (st.files.length ? st.files.slice(0, 40).map(f => `<tr><td class="path" title="${esc(f.path)}">${esc(shortPath(f.path))}</td><td class="r ${cls(f.deltaBytes)}">${f.deltaBytes ? fmtDelta(f.deltaBytes) : '–'}</td><td class="r">${f.sizeBytes != null ? fmtBytes(f.sizeBytes) : '–'}</td><td class="r">${f.writes || '–'}</td><td class="nw">${what(f.kinds)}</td><td class="r">${f.kinds.includes('deleted') ? '' : `<button class="btn rm" data-open="${esc(f.path)}">Show</button>`}</td></tr>`).join('')
      : '<tr><td colspan="6" class="muted">No file changes recorded in this span yet. They are read from the drive\'s change journal every 30 s.</td></tr>') + '</tbody></table></div>' +
    '<p class="note">From each NTFS drive\'s change journal: files that grew or shrank by 64 KB or more, new or deleted files of that size, and files written 20 or more times in 30 s. Change compares sizes, so a file rewritten in place shows writes but little change. The journal does not record which app made a change.</p>';
  host.innerHTML = '<h2 class="sec">What changed</h2>' + drives + apps + files;
}
$('#sg-change').addEventListener('click', async e => {
  const c = e.target.closest('[data-drv]'), op = e.target.closest('[data-open]');
  if (c) { S.sgDrive = c.dataset.drv || null; loadSgItems(); return; }
  if (op) { try { const r = await call('open_path', { path: op.dataset.open }); if (!r.ok) alert(r.message); } catch { } }
});

/* ---------- sleep ---------- */
const FLAG_LOSS = 3; // percent lost in one night that is marked in rust
$$('#sl-seg button').forEach(b => b.onclick = () => {
  S.slDays = +b.dataset.d;
  $$('#sl-seg button').forEach(x => x.setAttribute('aria-pressed', x === b));
  loadSleep(true);
});
async function loadSleep(initial) {
  if (initial) { $('#sl-body').innerHTML = skelRows(4, 6); clearError('#sl-error'); }
  try {
    const now = Date.now(), from = S.slDays === 1 ? now - 86400e3 : (() => { const d = new Date(now - (S.slDays - 1) * 86400e3); d.setHours(0, 0, 0, 0); return d.getTime(); })();
    const r = await call('sleep_sessions', { fromUtc: iso(from), toUtc: iso(now + 60e3) });
    let days = null;
    try {
      const sr = await call('battery_series', { fromUtc: iso(from), toUtc: iso(now + 60e3), maxPoints: 2000 });
      days = new Set((sr.points || []).map(p => { const d = new Date(Date.parse(p[0])); d.setHours(0, 0, 0, 0); return d.getTime(); }));
    } catch { /* unknown: draw every day as having data */ }
    S.slData = { from, now, days, list: (r || []).map(s => ({ a: Date.parse(s.sleepUtc), b: Date.parse(s.resumeUtc), dur: s.durationSeconds, lost: s.percentLost, detail: s.detail })) };
    clearError('#sl-error');
    renderSleep();
  } catch (e) {
    S.slData = null; $('#sl-body').innerHTML = ''; $('#sleepbars').innerHTML = ''; $('#sl-note').textContent = '';
    showError('#sl-error', e, () => loadSleep(true));
  } finally { loaded.sleep = true; }
}
function renderSleep() {
  const { from, now, list, days } = S.slData;
  const sorted = [...list].sort((a, b) => b.a - a.a);
  $('#n-sleep').textContent = list.length ? `${list.length} ${S.slDays === 7 ? 'this wk' : S.slDays === 1 ? 'in 24 h' : 'in 30 d'}` : '';
  $('#sl-cap').textContent = `Sleep sessions, ${S.slDays === 1 ? 'last 24 hours' : 'last ' + S.slDays + ' days'}`;

  // table
  let h = '';
  for (const s of sorted) {
    const lost = s.lost, hrs = s.dur / 3600, perH = hrs > 0 ? lost / hrs : 0;
    const note = s.detail && !/^-?\d+% lost$/.test(s.detail) ? esc(s.detail) : '<span class="muted">–</span>';
    h += `<tr class="${lost >= FLAG_LOSS ? 'flag' : ''}"><td>${dayLabel(s.a)} · ${hm(s.a)}</td><td class="r">${fmtDur(s.dur)}</td><td class="r">${lost < 0 ? '+' + (-lost) : lost}%</td><td class="r">${perH.toFixed(1)}%/h</td><td>${dayLabel(s.b)} · ${hm(s.b)}</td><td>${note}</td></tr>`;
  }
  if (!sorted.length) h = `<tr><td colspan="6" class="empty">No sleep recorded in this period. A sleep appears here once the laptop has slept and woken while the service was running.</td></tr>`;
  else {
    const dur = sorted.reduce((p, s) => p + s.dur, 0), lost = sorted.reduce((p, s) => p + Math.max(0, s.lost), 0);
    h += `<tr class="tot"><td>This period</td><td class="r">${fmtDur(dur)}</td><td class="r">${lost}%</td><td class="r">${dur > 0 ? (lost / (dur / 3600)).toFixed(1) : '0.0'}%/h</td><td>${sorted.length} ${sorted.length === 1 ? 'sleep' : 'sleeps'}</td><td></td></tr>`;
  }
  $('#sl-body').innerHTML = h;
  $('#sl-note').textContent = `Sleeps come from Windows' sleep and wake events while the service is running; gaps between samples are only a fallback. Nights that lose ${FLAG_LOSS}% or more are marked in rust. Wake source is shown when Windows reported it.`;

  // per-night bars: one bar per local date, the percent lost by sleeps that began that date
  const nights = [];
  for (let d = new Date(from); d.getTime() <= now; d.setDate(d.getDate() + 1)) {
    const day0 = new Date(d); day0.setHours(0, 0, 0, 0);
    const k = day0.getTime();
    if (!nights.some(n => n.k === k)) nights.push({ k, label: day0, lost: 0, has: !days || days.has(k) });
  }
  for (const s of list) { const d = new Date(s.a); d.setHours(0, 0, 0, 0); const n = nights.find(x => x.k === d.getTime()); if (n) n.lost += Math.max(0, s.lost); }
  const mx = Math.max(FLAG_LOSS + 1, ...nights.map(n => n.lost)), n = nights.length;
  const gapX = n > 12 ? 6 : 30, bw = Math.min(110, (860 - (n - 1) * gapX) / n), x0 = 20;
  let s = `<defs><pattern id="sh" width="6" height="6" patternUnits="userSpaceOnUse" patternTransform="rotate(45)"><line x1="0" y1="0" x2="0" y2="6" stroke="var(--ink)" stroke-width="1" opacity=".35"/></pattern></defs><line x1="0" x2="900" y1="120" y2="120" stroke="var(--rule)"/>`;
  nights.forEach((nt, i) => {
    const x = x0 + i * (bw + gapX), hgt = nt.lost / mx * 90, hot = nt.lost >= FLAG_LOSS;
    if (!nt.has) {
      s += n > 12 ? `<text transform="translate(${x + bw / 2 + 4} 114) rotate(-90)" font-size="11" fill="var(--ink-3)">no data</text>`
        : `<text x="${x + bw / 2}" y="114" text-anchor="middle" font-size="12" fill="var(--ink-3)">no data</text>`;
      s += `<text x="${x + bw / 2}" y="138" text-anchor="middle" font-size="11" fill="var(--ink-3)">${n > 10 ? nt.label.getDate() : nt.label.toLocaleDateString('en-GB', { weekday: 'short' })}</text>`;
      return;
    }
    if (hgt > 0) s += `<rect x="${x}" y="${120 - hgt}" width="${bw}" height="${hgt}" fill="${hot ? 'var(--debit)' : 'url(#sh)'}" stroke="${hot ? 'var(--debit)' : 'var(--ink)'}" stroke-width="1"/>`;
    s += `<text x="${x + bw / 2}" y="${114 - hgt}" text-anchor="middle" font-size="12" font-weight="600" fill="${hot ? 'var(--debit-ink)' : 'var(--ink)'}">${nt.lost}%</text>`;
    s += `<text x="${x + bw / 2}" y="138" text-anchor="middle" font-size="11" fill="var(--ink-3)">${n > 10 ? nt.label.getDate() : nt.label.toLocaleDateString('en-GB', { weekday: 'short' })}</text>`;
  });
  const total = nights.reduce((p, x) => p + x.lost, 0), hotN = nights.filter(x => x.lost >= FLAG_LOSS).length;
  $('#sleepbars').innerHTML = s;
  const missing = nights.filter(x => !x.has).length;
  if (missing) $('#sl-note').textContent += ` No samples were recorded on ${missing} ${missing === 1 ? 'day' : 'days'} of this period: the monitor wasn't running, so those days show no data and the totals are low.`;
  $('#sleepbars').setAttribute('aria-label', `Percent lost per night over ${n} ${n === 1 ? 'day' : 'days'}: ${total} percent in total, ${hotN} ${hotN === 1 ? 'night' : 'nights'} at ${FLAG_LOSS} percent or more.`);
}

/* ---------- rules ---------- */
const clone = o => JSON.parse(JSON.stringify(o));
const getPath = (o, p) => p.split('.').reduce((a, k) => a?.[k], o);
function setPath(o, p, v) { const ks = p.split('.'), last = ks.pop(); ks.reduce((a, k) => a[k], o)[last] = v; }
const ruDirty = () => !!S.ru && JSON.stringify(S.ru.draft) !== JSON.stringify(S.ru.saved);
const ruErr = p => S.ru?.errors?.[p] ? `<span class="ferr" role="alert">${esc(S.ru.errors[p])}</span>` : '';
const ruBad = p => S.ru?.errors?.[p] ? ' bad' : '';
const numIn = (p, label, w) => `<input data-p="${p}" data-t="num" inputmode="decimal" value="${esc(getPath(S.ru.draft, p))}" aria-label="${esc(label)}"${w ? ` style="width:${w}px"` : ''} class="${ruBad(p).trim()}">`;
const txtIn = (p, label) => `<input class="txt${ruBad(p)}" data-p="${p}" data-t="text" value="${esc(getPath(S.ru.draft, p))}" aria-label="${esc(label)}" placeholder="program.exe" spellcheck="false" autocomplete="off">`;
const sw = (p, label) => `<button class="switch" role="switch" aria-checked="${!!getPath(S.ru.draft, p)}" aria-label="${esc(label)}" data-p="${p}" data-t="bool"><i></i></button>`;

async function loadRules(initial) {
  if (initial) clearError('#ru-error');
  try {
    const [r, al] = await Promise.all([call('rules_get'), call('alerts', { sinceUtc: iso(Date.now() - 7 * 86400e3) })]);
    S.rules = r;
    S.ruAlerts = alertList(al);
    const keep = S.ru && ruDirty();
    setProtSets(r);
    S.ru = { saved: r.config, saver: r.saver, builtin: r.builtInProtected, errors: keep ? S.ru.errors : {}, draft: keep ? S.ru.draft : clone(r.config) };
    clearError('#ru-error');
    renderRules();
  } catch (e) {
    S.ru = null; $('#ru-form').innerHTML = ''; $('#ru-aside').innerHTML = '';
    showError('#ru-error', e, () => loadRules(true));
  } finally { loaded.rules = true; }
}

function renderRules() {
  const d = S.ru.draft;
  const killRows = d.autoKill.map((k, i) => `<tr>
      <td>${txtIn(`autoKill.${i}.name`, 'Process name')}${ruErr(`autoKill.${i}.name`)}</td>
      <td><span class="field">Above ${numIn(`autoKill.${i}.cpuPercent`, 'CPU percent')} % CPU for ${numIn(`autoKill.${i}.minutes`, 'Minutes')} min</span></td>
      <td class="pill-bad">Stop it automatically</td>
      <td class="r">${sw(`autoKill.${i}.onBatteryOnly`, 'Only on battery')}</td>
      <td class="r"><button class="btn rm" data-act="rm" data-list="autoKill" data-i="${i}" aria-label="Remove rule for ${esc(k.name || 'this process')}">Remove</button></td></tr>`).join('');
  const susRows = d.batterySaver.suspend.map((n, i) => `<tr>
      <td>${txtIn(`batterySaver.suspend.${i}`, 'Program to suspend')}${ruErr(`batterySaver.suspend.${i}`)}</td>
      <td class="r"><button class="btn rm" data-act="rm" data-list="batterySaver.suspend" data-i="${i}" aria-label="Remove ${esc(n || 'this program')}">Remove</button></td></tr>`).join('');
  const row = (label, input, p, unit = '') => `<tr><td>${label}</td><td class="r"><span class="field">${input}<span class="u">${unit}</span></span>${p ? ruErr(p) : ''}</td></tr>`;

  $('#ru-form').innerHTML = `
    <h2 class="sec">Stuck processes</h2>
    <table>
      <thead><tr><th scope="col">Process</th><th scope="col">When</th><th scope="col">Then</th><th scope="col" class="r">On battery only</th><th scope="col" class="r"><span class="sr">Remove</span></th></tr></thead>
      <tbody>
        <tr><td>Any process</td><td><span class="field">Above ${numIn('stuckCpuPercent', 'Stuck CPU percent')} % CPU for ${numIn('stuckMinutes', 'Stuck minutes')} min</span>${ruErr('stuckCpuPercent')}${ruErr('stuckMinutes')}</td><td>Notify me</td><td class="r"><span class="hint">Always</span></td><td></td></tr>
        ${killRows}
      </tbody>
    </table>
    ${ruErr('autoKill')}
    <div class="acts" style="justify-content:flex-start;margin-top:var(--s3)"><button class="btn" data-act="add" data-list="autoKill">Add auto-kill rule</button></div>
    <p class="note">A listed process is stopped on its own when one copy averages that much CPU for that long. Protected programs are refused.</p>

    <h2 class="sec">When unplugged</h2>
    <table><tbody>
      <tr><td>Battery saver</td><td class="r"><span class="field">${sw('batterySaver.enabled', 'Battery saver on')}<span class="u"></span></span></td></tr>
      <tr><td>Switch power mode to best power efficiency, restore on AC</td><td class="r"><span class="field">${sw('batterySaver.switchPowerMode', 'Switch power mode')}<span class="u"></span></span></td></tr>
    </tbody></table>
    <table style="margin-top:var(--s3)"><caption>Suspended when unplugged, resumed when AC returns</caption><tbody>${susRows || '<tr><td colspan="2" class="muted">No programs listed.</td></tr>'}</tbody></table>
    ${ruErr('batterySaver.suspend')}
    <div class="acts" style="justify-content:flex-start;margin-top:var(--s3)"><button class="btn" data-act="add" data-list="batterySaver.suspend">Add program</button></div>

    <h2 class="sec">Alerts</h2>
    <table><tbody>
      ${row('Drain is faster than', numIn('drainAlertPctPerHour', 'Percent per hour'), 'drainAlertPctPerHour', '%/h')}
      ${row('Drain is unusual when it is', numIn('unusualDrainFactor', 'Times my usual drain'), 'unusualDrainFactor', '× my usual')}
      <tr><td>Tell me about unusual drain</td><td class="r"><span class="field">${sw('alertOnUnusualDrain', 'Alert on unusual drain')}<span class="u"></span></span></td></tr>
      ${row('Tell me when charging reaches', numIn('highChargePct', 'High charge percent'), 'highChargePct', '%')}
      ${row('Tell me when battery falls to', numIn('lowBatteryPct', 'Low battery percent'), 'lowBatteryPct', '%')}
      ${row('Daily summary at', `<input class="${ruBad('dailySummaryTime').trim()}" data-p="dailySummaryTime" data-t="text" value="${esc(d.dailySummaryTime)}" aria-label="Summary time, 24 hour" placeholder="21:00">`, 'dailySummaryTime', '')}
      <tr><td>Tell me when the CPU runs hot</td><td class="r"><span class="field">${sw('alertOnHeat', 'Alert on CPU heat')}<span class="u"></span></span></td></tr>
      ${row('CPU counts as hot at', numIn('heatAlertC', 'CPU heat limit in degrees Celsius'), 'heatAlertC', '°C')}
      ${row('for at least', numIn('heatMinutes', 'Minutes above the heat limit'), 'heatMinutes', 'min')}
      <tr><td>Unexpected wake (timer, network, or unknown source with the screen left off)</td><td class="r"><span class="field">${sw('alertOnUnexpectedWake', 'Alert on unexpected wake')}<span class="u"></span></span></td></tr>
    </tbody></table>
    <p class="note">Drain is measured over the last 15 minutes on battery. Unusual drain compares the last 30 minutes with the median for this hour of the week over the last 4 weeks, so it needs a few weeks of history first. The CPU heat alert needs every reading in that time at or above the limit, and the PawnIO driver for the temperature. Alerts raised by these rules are listed on the right, and reach the tray unless alerts are paused.</p>`;

  const sv = S.ru.saver, hist = [...(S.ruAlerts || [])].sort((a, b) => b.utc.localeCompare(a.utc)).slice(0, 10);
  $('#ru-aside').innerHTML = `
    <div class="box" id="ru-prot"><h2 class="cap">Protected programs</h2>
      <p class="hint" style="margin-bottom:var(--s3)">Never suspended or stopped: not by Suspend or Kill, the tray, auto-kill or battery saver.</p>
      <h3 class="sub-cap">Yours</h3>
      <div id="ru-yours"></div>
      <div id="ru-pick"></div>
      <h3 class="sub-cap" style="margin-top:var(--s4)">Built in · cannot be changed</h3>
      <div class="names">${S.ru.builtin.map(n => `<span class="tag">${esc(n)}</span>`).join('')}</div>
      <p class="hint">Windows itself (stopping these can crash or freeze the PC; Defender is guarded by Windows anyway), plus Battery Monitor.</p>
    </div>
    <div class="box"><h2 class="cap">Battery saver now</h2>
      ${sv.active ? `<div class="row"><span>Status</span><span class="v cr">On</span></div>
        <div class="row"><span>Suspended</span><span class="v">${sv.suspended.length ? esc(sv.suspended.map(x => `${x.name} (${x.pid})`).join(', ')) : 'none'}</span></div>
        <div class="row"><span>Power mode changed</span><span class="v">${sv.powerModeChanged ? 'yes' : 'no'}</span></div>`
        : `<div class="row"><span>Status</span><span class="v">Off</span></div><p class="hint">It switches on when you unplug, if it is enabled.</p>`}
    </div>
    <div class="box alist"><h2 class="cap">Recent alerts, last 7 days</h2>
      ${hist.length ? collapseAlerts(hist.map(a => ({ ...a }))).map(a => `<div class="row"><span><b>${esc(alertTitle(a))}</b><br><span class="hint">${esc(a.message)}${a.count > 1 ? ` · ${a.count} times` : ''}</span></span><span class="hint">${dayLabel(Date.parse(a.utc))} ${hm(Date.parse(a.utc))}</span></div>`).join('')
        : '<div class="hint" style="padding:4px 0">No alerts in the last 7 days.</div>'}
    </div>`;
  renderProtYours();
  renderPick();
  ruButtons();
}

/* ---------- protected programs: your list and the picker (both save at once) ---------- */
function renderProtYours() {
  const host = $('#ru-yours');
  if (!host || !S.ru) return;
  const list = S.ru.saved.extraProtected || [];
  const msg = S.done['yours'];
  host.innerHTML = (list.length ? list.map(n => `<div class="row"><span class="pname">${esc(n)}</span><button class="btn" data-unprot="${esc(normProt(n))}" aria-label="Unprotect ${esc(n)}">Unprotect</button></div>`).join('')
    : '<div class="hint" style="padding:4px 0">None. Every program that isn\'t built in can be suspended or stopped.</div>') +
    (msg ? `<p class="done${msg.bad ? ' bad' : ''}" style="margin-top:6px">${esc(msg.msg)}</p>` : '');
}
S.pick = { open: false, q: '', running: [], recent: [], loading: false, err: '' };
function renderPick() {
  const host = $('#ru-pick');
  if (!host) return;
  if (!S.pick.open) {
    host.innerHTML = `<div class="acts" style="justify-content:flex-start;margin-top:8px"><button class="btn" data-pk-open>Add program</button></div>
      <p class="hint" style="margin-top:6px">Changes here save at once. Protect / Unprotect in Processes does the same.</p>`;
    return;
  }
  host.innerHTML = `<div class="picker">
      <input class="search" id="pk-q" type="search" placeholder="Search programs" aria-label="Search programs to protect" value="${esc(S.pick.q)}" autocomplete="off" spellcheck="false">
      <div class="pk-list" id="pk-list" role="list"></div>
      <div class="pk-foot"><button class="btn" data-pk-browse>Browse for a program…</button><button class="link" data-pk-close>Done</button></div>
    </div>`;
  renderPickList();
}
function renderPickList() {
  const host = $('#pk-list');
  if (!host) return;
  if (S.pick.loading) { host.innerHTML = '<div class="hint" style="padding:6px 0">Loading programs…</div>'; return; }
  const q = S.pick.q.trim().toLowerCase();
  const match = a => !q || a.display.toLowerCase().includes(q) || a.exe.toLowerCase().includes(q);
  const row = a => {
    const n = normProt(a.exe), d = S.done['pk:' + n];
    const st = d ? `<span class="done${d.bad ? ' bad' : ''}">${esc(d.msg)}</span>`
      : isBuiltProt(n) ? '<span class="noact" title="Part of Windows or Battery Monitor; always protected.">Built in</span>'
      : S.protUser.has(n) ? '<span class="noact">Protected</span>'
      : `<button class="btn" data-pk-add="${esc(a.exe)}" aria-label="Protect ${esc(a.display)}">Protect</button>`;
    const meta = [a.display.toLowerCase() !== a.exe.toLowerCase() ? a.exe : '', a.count > 1 ? a.count + ' processes' : ''].filter(Boolean).join(' · ');
    return `<div class="pk-row" role="listitem"><span class="pk-name"><span>${esc(a.display)}</span>${meta ? `<span class="meta">${esc(meta)}</span>` : ''}</span>${st}</div>`;
  };
  const run = S.pick.running.filter(match), rec = S.pick.recent.filter(match);
  let h = '';
  if (run.length) h += `<h4 class="pk-cap">Running now</h4>` + run.map(row).join('');
  if (rec.length) h += `<h4 class="pk-cap">Used in the last 7 days</h4>` + rec.map(row).join('');
  if (!h) h = `<div class="hint" style="padding:6px 0">${S.pick.err ? esc(S.pick.err) : q ? 'No running or recent program matches. Use Browse for a program.' : 'No programs found.'}</div>`;
  host.innerHTML = h;
}
async function openPick() {
  Object.assign(S.pick, { open: true, q: '', loading: true, err: '', running: [], recent: [] });
  renderPick();
  $('#pk-q')?.focus();
  // The running list comes fast; the 7-day history (a week's statement) follows when it is ready.
  const stP = call('statement', { fromUtc: iso(Date.now() - 7 * 864e5), toUtc: iso(Date.now() + 60e3) }).catch(() => null);
  const m = new Map();
  try {
    const now = await call('processes_now');
    for (const p of now.processes) {
      const k = p.name.toLowerCase();
      const g = m.get(k) || m.set(k, { exe: p.name, display: p.displayName || p.name, count: 0, app: false, mem: 0 }).get(k);
      g.count++; g.app ||= !!p.app; g.mem += p.workingSetBytes || 0;
    }
    // Apps with a window first, then by memory, so the programs you use are near the top.
    S.pick.running = [...m.values()].sort((a, b) => (b.app - a.app) || b.mem - a.mem);
    S.pick.loading = false; renderPickList();
    const st = await stP;
    S.pick.recent = (st?.apps || []).filter(a => !m.has(a.key)).map(a => ({ exe: a.children?.[0]?.name || a.key, display: a.name, count: 0 }))
      .sort((a, b) => a.display.localeCompare(b.display));
  } catch (e) { S.pick.err = errText(e); }
  S.pick.loading = false;
  renderPickList();
}
async function pickAdd(exe) {
  await setProtected(exe, true, 'pk:' + normProt(exe));
  renderPickList();
}
$('#ru-aside').addEventListener('click', async e => {
  const t = e.target;
  if (t.closest('[data-pk-open]')) { openPick(); return; }
  if (t.closest('[data-pk-close]')) { S.pick.open = false; renderPick(); $('[data-pk-open]')?.focus(); return; }
  const add = t.closest('[data-pk-add]');
  if (add) { pickAdd(add.dataset.pkAdd); return; }
  if (t.closest('[data-pk-browse]')) {
    try {
      const r = await call('pick_program');
      if (r.cancelled) return;
      // show it at the top of the list with its status, then protect it
      if (!S.pick.running.some(a => a.exe.toLowerCase() === r.name.toLowerCase()))
        S.pick.recent.unshift({ exe: r.name, display: r.display || r.name, count: 0 });
      S.pick.q = r.name.replace(/\.exe$/i, ''); const qi = $('#pk-q'); if (qi) qi.value = S.pick.q;
      await pickAdd(r.name);
    } catch (err) { S.pick.err = errText(err); renderPickList(); }
    return;
  }
  const un = t.closest('[data-unprot]');
  if (un) { un.disabled = true; await setProtected(un.dataset.unprot, false, 'yours'); renderProtYours(); renderPickList(); }
});
$('#ru-aside').addEventListener('input', e => { if (e.target.id === 'pk-q') { S.pick.q = e.target.value; renderPickList(); } });
$('#ru-aside').addEventListener('keydown', e => { if (e.target.id === 'pk-q' && e.key === 'Escape') { S.pick.open = false; renderPick(); $('[data-pk-open]')?.focus(); } });

function ruButtons() {
  const dirty = ruDirty();
  $('#ru-save').disabled = !dirty; $('#ru-revert').disabled = !dirty;
}

function ruEdit(el) {
  const p = el.dataset.p, t = el.dataset.t;
  let v;
  if (t === 'bool') { v = el.getAttribute('aria-checked') !== 'true'; el.setAttribute('aria-checked', v); }
  else if (t === 'num') { v = parseFloat(String(el.value).replace(',', '.')); if (Number.isNaN(v)) v = 0; }
  else v = el.value;
  setPath(S.ru.draft, p, v);
  if (S.ru.errors[p]) { delete S.ru.errors[p]; el.classList.remove('bad'); el.parentElement.querySelector('.ferr')?.remove(); el.closest('td,div.row')?.querySelector('.ferr')?.remove(); }
  $('#ru-msg').textContent = '';
  ruButtons();
}
['#ru-form', '#ru-aside'].forEach(sel => {
  $(sel).addEventListener('input', e => { if (e.target.dataset?.p && e.target.dataset.t !== 'bool') ruEdit(e.target); });
  $(sel).addEventListener('click', e => {
    const sw = e.target.closest('.switch[data-p]');
    if (sw) { ruEdit(sw); return; }
    const b = e.target.closest('[data-act]');
    if (!b || !S.ru) return;
    const list = getPath(S.ru.draft, b.dataset.list);
    if (b.dataset.act === 'rm') list.splice(+b.dataset.i, 1);
    else list.push(b.dataset.list === 'autoKill' ? { name: '', cpuPercent: 50, minutes: 5, onBatteryOnly: true } : '');
    S.ru.errors = {};
    renderRules();
    if (b.dataset.act === 'add') $$(`#v-rules [data-p^="${b.dataset.list}."]`).pop()?.focus();
  });
});
$('#ru-revert').onclick = () => { S.ru.draft = clone(S.ru.saved); S.ru.errors = {}; $('#ru-msg').textContent = ''; clearError('#ru-error'); renderRules(); };
$('#ru-save').onclick = async () => {
  const btn = $('#ru-save'); btn.disabled = true; $('#ru-msg').textContent = 'Saving';
  try {
    const r = await call('rules_set', { rules: S.ru.draft });
    S.rules = null;
    if (r.ok) {
      S.ru.saved = r.config; S.ru.draft = clone(r.config); S.ru.errors = {};
      clearError('#ru-error'); $('#ru-msg').textContent = 'Saved. In effect now.';
      renderRules();
    } else {
      S.ru.errors = {}; const general = [];
      for (const x of r.errors) { if (x.field && !S.ru.errors[x.field]) S.ru.errors[x.field] = x.message; else general.push(x.message); }
      $('#ru-msg').textContent = '';
      renderRules();
      const missed = r.errors.filter(x => !x.field || !$(`#v-rules [data-p="${x.field}"]`)).map(x => x.message);
      $('#ru-error').innerHTML = `<div class="errbox" role="alert"><svg class="i"><use href="#i-warn"/></svg><div><b>Not saved</b><p>Fix the marked fields${missed.length ? ': ' + esc(missed.join(' ')) : '.'}</p></div></div>`;
    }
  } catch (e) {
    $('#ru-msg').textContent = '';
    showError('#ru-error', e, () => { clearError('#ru-error'); });
    ruButtons();
  }
};

/* ---------- health ---------- */
const friendly = n => { n = String(n).replace(/\.exe$/i, ''); return n.charAt(0).toUpperCase() + n.slice(1); };
const fmtGain = m => { m = Math.max(1, Math.round(m)); return '~' + (m >= 60 ? `${Math.floor(m / 60)} h ${pad(m % 60)} m` : `${m} min`); };
const fmtMwh = n => Math.round(n).toLocaleString('en-GB') + ' mWh';
const signed = (v, d = 1) => (v < 0 ? '−' : v > 0 ? '+' : '') + Math.abs(v).toFixed(d) + '%';
const monthLabel = m => new Date(m + '-15T12:00:00').toLocaleDateString('en-GB', { month: 'long', year: 'numeric' });
const monthShort = m => new Date(m + '-15T12:00:00').toLocaleDateString('en-GB', { month: 'short' });
const minsText = m => m >= 0.5 ? fmtDur(m * 60) : '0 m';
const hoursText = h => h >= 0.01 ? fmtDur(h * 3600) : '0 m';

function navHealth() {
  const he = S.he;
  // With a stale battery figure, the nav shows the app's own measurement instead (marked "~").
  $('#n-health').textContent = !he?.hasData ? '' : he.staleGauge && he.measured ? '~' + Math.round(he.measured.percentOfDesign) + '%'
    : Math.round(he.current.percentOfDesign) + '%';
}
async function loadHealth(initial) {
  if (initial) clearError('#he-error');
  try {
    S.he = await call('health');
    clearError('#he-error');
    renderHealth();
  } catch (e) {
    S.he = null; navHealth();
    $('#he-body').innerHTML = ''; $('#he-aside').innerHTML = '<h2 class="cap">Battery</h2><div class="hint">No data.</div>';
    showError('#he-error', e, () => loadHealth(true));
  } finally { loaded.health = true; }
}
function healthChart(ms) {
  const pts = ms.slice(-12);
  if (pts.length < 2) return '<p class="hint" style="padding:var(--s4) 0">The chart needs readings from at least two months.</p>';
  const W = 520, H = 180, x0 = 40, x1 = 506, y0 = 14, y1 = 150;
  const mi = m => +m.slice(0, 4) * 12 + +m.slice(5, 7);
  const a = mi(pts[0].month), b = mi(pts[pts.length - 1].month);
  const vals = pts.map(p => p.percentOfDesign);
  let lo = Math.floor(Math.min(...vals) - 1), hi = Math.ceil(Math.max(...vals) + 0.5);
  if (hi - lo < 4) lo = hi - 4;
  const X = m => x0 + (x1 - x0) * (b === a ? 0 : (mi(m) - a) / (b - a)), Y = v => y0 + (y1 - y0) * (hi - v) / (hi - lo);
  let s = '';
  for (let i = 0; i <= 4; i++) {
    const v = lo + (hi - lo) * i / 4;
    s += `<line x1="${x0}" x2="${x1}" y1="${Y(v)}" y2="${Y(v)}" stroke="var(--hair)"/><text x="${x0 - 6}" y="${Y(v) + 4}" font-size="11" text-anchor="end" fill="var(--ink-3)">${v.toFixed(0)}</text>`;
  }
  const step = pts.length > 8 ? 2 : 1;
  pts.forEach((p, i) => { if ((pts.length - 1 - i) % step === 0) s += `<text x="${X(p.month)}" y="${H - 10}" font-size="11" text-anchor="middle" fill="var(--ink-3)">${monthShort(p.month)}</text>`; });
  s += `<polyline fill="none" stroke="var(--ink)" stroke-width="2" stroke-linejoin="round" points="${pts.map(p => `${X(p.month).toFixed(1)},${Y(p.percentOfDesign).toFixed(1)}`).join(' ')}"/>`;
  const last = pts[pts.length - 1];
  s += `<circle cx="${X(last.month)}" cy="${Y(last.percentOfDesign)}" r="5" fill="var(--paper)" stroke="var(--ink)" stroke-width="2.5"/><text x="${X(last.month) - 9}" y="${Y(last.percentOfDesign) - 9}" text-anchor="end" font-size="12" font-weight="600" fill="var(--ink)">${last.percentOfDesign.toFixed(1)}%</text>`;
  const first = pts[0];
  return `<svg width="100%" height="180" viewBox="0 0 ${W} ${H}" role="img" aria-label="Capacity as a percent of design, from ${first.percentOfDesign.toFixed(1)} percent in ${monthLabel(first.month)} to ${last.percentOfDesign.toFixed(1)} percent in ${monthLabel(last.month)}">${s}</svg>`;
}
function renderHealth() {
  const he = S.he, body = $('#he-body'), aside = $('#he-aside');
  navHealth();
  if (!he.hasData) {
    body.innerHTML = `<div class="box later"><svg class="i"><use href="#i-info"/></svg><div><b>No battery report yet</b><p>The service asks Windows for its battery report once a day, and when it starts without one for today. ${he.error ? esc(he.error) : 'None has been read yet.'}</p></div></div>`;
    aside.innerHTML = '<h2 class="cap">Battery</h2><div class="hint">No details yet.</div>';
    return;
  }
  const c = he.current, ms = he.months;
  const row = (k, v, cls = '') => `<div class="row"><span>${k}</span><span class="v ${cls}">${v}</span></div>`;
  const lost = c.lostLast6MonthsPct;
  // The app's own measurement, and a warning when the battery's figure has stopped changing.
  const me = he.measured, sg = he.staleGauge;
  const staleBox = sg ? `<div class="box later" style="margin-top:var(--s5)"><svg class="i"><use href="#i-info"/></svg><div><b>The battery's own figure looks out of date</b>
    <p>Its full charge has stayed at ${fmtMwh(c.fullMwh)} since ${new Date(sg.since + 'T12:00:00').toLocaleDateString('en-GB', { day: 'numeric', month: 'short', year: 'numeric' })} (${sg.days} days${sg.cyclesThen != null ? `, ${sg.cyclesThen} → ${sg.cyclesNow} charge cycles` : ''}). Real batteries lose some capacity with use, so ${c.percentOfDesign.toFixed(0)}% is what the battery last learned, not what it holds now.${me ? ` This app's own measurement says about <b>${Math.round(me.percentOfDesign)}%</b>.` : ''}
    A calibration lets the battery relearn: charge to 100%, run it down to a few percent, charge again (on Lenovo: Vantage → Battery → Battery Gauge Reset).</p></div></div>` : '';
  const measuredRows = me
    ? row('<b>Measured by this app</b>', `about ${Math.round(me.percentOfDesign)}% (${fmtMwh(me.fullMwh)})`) +
      `<p class="hint" style="margin-top:var(--s1)">Rough estimate from ${me.runs} ${me.runs === 1 ? 'discharge' : 'discharges'} since ${dayLabel(Date.parse(me.fromUtc))}: ${fmtMwh(me.energyMwh)} drawn took ${me.percentUsed}% off the gauge. ${me.runs > 1
        ? (Math.round(me.lowPct) === Math.round(me.highPct) ? `Each discharge on its own gave about ${Math.round(me.lowPct)}%.` : `Each discharge on its own gave ${Math.round(me.lowPct)}–${Math.round(me.highPct)}%, so treat it as a range.`)
        : 'Only one discharge so far; more on battery will make it steadier.'}</p>`
    : row('Measured by this app', 'not enough yet') + '<p class="hint" style="margin-top:var(--s1)">Needs at least 30% of discharge on battery in the last 14 days, in runs of 5% or more.</p>';
  const table = [...ms].reverse().slice(0, 12).map(m => `<tr class="${m.changePct != null && m.changePct <= -1 ? 'flag' : ''}"><td>${monthLabel(m.month)}</td><td class="r">${fmtMwh(m.fullMwh)}</td><td class="r">${m.percentOfDesign.toFixed(1)}%</td><td class="r">${m.cycles ?? '–'}</td><td class="r">${m.changePct == null ? '–' : signed(m.changePct)}</td></tr>`).join('');
  body.innerHTML = `${staleBox}
    <div class="grid2" style="margin-top:var(--s5)">
      <div>${row(sg ? 'Capacity, battery\'s figure' : '<b>Capacity left</b>', c.percentOfDesign.toFixed(1) + '% of original')}
        ${measuredRows}
        ${row('Full charge now', fmtMwh(c.fullMwh))}
        ${row('Designed for', fmtMwh(c.designMwh))}
        ${row('Charge cycles', c.cycles ?? '–')}
        ${row('Change in the last 6 months', lost == null ? '–' : signed(lost), lost != null && lost < 0 ? 'db' : '')}
      </div>
      <div><h2 class="cap">Capacity, last ${Math.min(12, ms.length)} months</h2>${healthChart(ms)}</div>
    </div>
    <p class="note">${c.cycles != null ? `Windows reports ${c.cycles} charge cycles. ` : ''}Time spent at 100% on the charger speeds wear; see Charging.${lost == null ? ' The 6-month change needs a reading from 6 months ago.' : ''}</p>
    <h2 style="margin-top:var(--s6)">Readings</h2>
    <table class="tight"><caption class="sr">Last reading of each month</caption><thead><tr><th scope="col">Month</th><th scope="col" class="r">Full charge</th><th scope="col" class="r">Of design</th><th scope="col" class="r">Cycles</th><th scope="col" class="r">Change</th></tr></thead><tbody>${table}</tbody></table>
    <p class="note">Each month shows its last reading. Months before the service started come from the weekly history inside Windows' battery report. Rows that lost 1 point or more in a month are marked.</p>`;
  const rep = he.lastReportUtc ? Date.parse(he.lastReportUtc) : null;
  const today = rep && new Date(rep).toDateString() === new Date().toDateString();
  aside.innerHTML = `<h2 class="cap">Battery</h2>
    ${row('Model', esc(c.model || '–'))}${row('Manufacturer', esc(c.manufacturer || '–'))}${row('Chemistry', esc(c.chemistry || '–'))}
    ${row('Last report', rep ? (today ? 'Today ' : dayLabel(rep) + ' ') + hm(rep) : '–')}
    ${he.error ? `<p class="hint" style="margin-top:var(--s2)">The latest attempt failed: ${esc(he.error)}</p>` : ''}`;
}

/* ---------- charging ---------- */
S.chDays = 7;
$$('#ch-seg button').forEach(b => b.onclick = () => {
  S.chDays = +b.dataset.d;
  $$('#ch-seg button').forEach(x => x.setAttribute('aria-pressed', x === b));
  loadCharging(true);
});
async function loadCharging(initial) {
  if (initial) clearError('#ch-error');
  try {
    const [d, r] = await Promise.all([call('charging', { days: S.chDays }), call('rules_get').catch(() => null)]);
    S.ch = d; S.chRules = r?.config ?? null;
    clearError('#ch-error');
    renderCharging();
  } catch (e) {
    S.ch = null; $('#ch-body').innerHTML = ''; $('#ch-aside').innerHTML = '<h2 class="cap">Charge alerts</h2><div class="hint">No data.</div>';
    showError('#ch-error', e, () => loadCharging(true));
  } finally { loaded.charging = true; }
}
function histChart(d) {
  const W = 520, H = 190, x0 = 12, bw = 38, gap = 8, base = 150, top = 22;
  const mx = Math.max(0.5, ...d.histogram);
  let s = `<defs><pattern id="hh" width="6" height="6" patternUnits="userSpaceOnUse" patternTransform="rotate(45)"><line x1="0" y1="0" x2="0" y2="6" stroke="var(--ink)" stroke-width="1" opacity=".35"/></pattern></defs><line x1="0" x2="${W}" y1="${base}" y2="${base}" stroke="var(--rule)"/>`;
  d.histogram.forEach((h, i) => {
    const x = x0 + i * (bw + gap), hg = h / mx * (base - top), hot = d.recommend && i === 9;
    if (hg > 0.5) s += `<rect x="${x}" y="${base - hg}" width="${bw}" height="${hg}" fill="${hot ? 'var(--debit)' : 'url(#hh)'}" stroke="${hot ? 'var(--debit)' : 'var(--ink)'}" stroke-width="1"/>`;
    if (h >= 0.05) s += `<text x="${x + bw / 2}" y="${base - hg - 6}" text-anchor="middle" font-size="11" font-weight="600" fill="${hot ? 'var(--debit-ink)' : 'var(--ink)'}">${h >= 10 ? Math.round(h) : h.toFixed(1)}</text>`;
    s += `<text x="${x + bw / 2}" y="${base + 16}" text-anchor="middle" font-size="11" fill="var(--ink-3)">${i * 10}</text>`;
  });
  s += `<text x="${W / 2}" y="${H - 6}" text-anchor="middle" font-size="11" fill="var(--ink-3)">Charge level, % (hours in each band of 10)</text>`;
  const top1 = d.histogram.indexOf(Math.max(...d.histogram));
  return `<svg width="100%" height="190" viewBox="0 0 ${W} ${H}" role="img" aria-label="${mx > 0.5 ? `Most time is spent between ${top1 * 10} and ${top1 === 9 ? 100 : top1 * 10 + 9} percent` : 'No charge history yet'}">${s}</svg>`;
}
function renderCharging() {
  const d = S.ch, body = $('#ch-body');
  const wk = S.chDays === 7;
  const row = (k, v, cls = '') => `<div class="row"><span>${k}</span><span class="v ${cls}">${v}</span></div>`;
  if (!(d.dataHours > 0)) {
    body.innerHTML = `<div class="box later"><svg class="i"><use href="#i-info"/></svg><div><b>No charge history yet</b><p>The service records the charge level every few seconds. Habits appear here after it has been running for a while.</p></div></div>`;
    renderChargeAside();
    return;
  }
  const full = S.status?.fullMwh, pctH = mw => full ? ` · ${Math.round(mw / full * 100)} %/h` : '';
  const speed = d.avgChargeMw ? `${Math.round(d.avgChargeMw / 1000)} W${pctH(d.avgChargeMw)}${d.minutesTo90 ? ' · ' + fmtDur(d.minutesTo90 * 60) + ' to 90%' : ''}` : '–';
  const dspeed = d.avgDischargeMw ? `${(d.avgDischargeMw / 1000).toFixed(1)} W${pctH(d.avgDischargeMw)}${full ? ' · a full charge lasts ' + fmtDur(full / d.avgDischargeMw * 3600) : ''}` : '–';
  const limit = d.chargeLimitPct ? `stops at ${d.chargeLimitPct}%${d.hoursHeld >= 0.05 ? ' · paused there ' + hoursText(d.hoursHeld) : ''}` : 'not seen yet';
  const sess = d.sessions.map(s => `<tr class="${s.minutesAt95 >= 240 ? 'flag' : ''}"><td>${dayLabel(Date.parse(s.pluggedInUtc))} · ${hm(Date.parse(s.pluggedInUtc))}</td><td class="r">${s.fromPct}%</td><td class="r">${s.toPct}%</td><td class="r">${minsText(s.minutesOnCharger)}</td><td class="r">${minsText(s.minutesAt95)}</td></tr>`).join('')
    || `<tr><td colspan="5" class="empty">No charge sessions in this period.</td></tr>`;
  body.innerHTML = `
    <div class="grid2" style="margin-top:var(--s5)">
      <div>${row('<b>Plugged in at 95% or more</b>', hoursText(d.hoursAt95) + (wk ? ' this week' : ` in 30 days · ${hoursText(d.hoursAt95PerWeek)} a week`), d.recommend ? 'db' : '')}
        ${row('Deep drains below 10%', d.deepDrains)}
        ${row('Charge sessions', d.sessionCount)}
        ${row('Usual range', d.usualLowPct != null ? `${d.usualLowPct}% → ${d.usualHighPct}%` : '–')}
        ${row('Charging speed, average', speed)}
        ${row('Discharging speed, average', dspeed)}
        ${row('Charge limit', limit)}
      </div>
      <div><h2 class="cap">Time spent at each charge level</h2>${histChart(d)}</div>
    </div>
    <h2 style="margin-top:var(--s6)">Charge sessions</h2>
    <table class="tight"><caption class="sr">Charge sessions, ${wk ? 'last 7 days' : 'last 30 days'}</caption><thead><tr><th scope="col">Plugged in</th><th scope="col" class="r">From</th><th scope="col" class="r">To</th><th scope="col" class="r">On charger</th><th scope="col" class="r">At 95%+</th></tr></thead><tbody>${sess}</tbody></table>
    <p class="note">${d.sessionCount > d.sessions.length ? `Newest ${d.sessions.length} of ${d.sessionCount} sessions. ` : ''}Based on ${d.dataHours < 10 ? d.dataHours.toFixed(1) : Math.round(d.dataHours)} h of samples. Usual range is the 10th to 90th percentile of the charge while on battery. Sessions of 4 h or more at 95%+ are marked. Charging speed counts time below 90% while charging. Discharging speed counts time awake on battery, not sleep. The charge limit is the level where charging stopped while the charger stayed in; on this Lenovo it is set in Lenovo Vantage.${d.approxBeforeUtc ? ` Before ${dayLabel(Date.parse(d.approxBeforeUtc))} only hourly summaries exist: they count toward the hours and the bars, not the sessions, and are approximate.` : ''}</p>
    ${d.recommend ? `<div class="box" style="margin-top:var(--s6)"><h2 class="cap">Recommendation</h2><p>The laptop spends about ${Math.round(d.hoursAt95PerWeek)} h a week at 95% or more on the charger. Turning on <b>Conservation Mode</b> in Lenovo Vantage holds the charge at about 80% while plugged in and slows wear.</p></div>` : ''}`;
  renderChargeAside();
}
function renderChargeAside() {
  const r = S.chRules;
  $('#ch-aside').innerHTML = `<h2 class="cap">Charge alerts</h2>` + (r
    ? `<div class="row"><span>Tell me when charging reaches</span><span class="v">${r.highChargePct}%</span></div>
       <div class="row"><span>Tell me when battery falls to</span><span class="v">${r.lowBatteryPct}%</span></div>
       <p class="hint" style="margin-top:var(--s2)">A reminder about time at 95% or more is sent at most once a week.</p>
       <div class="acts" style="justify-content:flex-start;margin-top:var(--s3)"><button class="btn" id="ch-rules">Edit in Rules</button></div>`
    : '<div class="hint">Rules are not available.</div>');
  $('#ch-rules')?.addEventListener('click', () => show('rules'));
}

/* ---------- screen (Statement aside) ---------- */
async function loadScreen() {
  try {
    const d0 = new Date(); d0.setHours(0, 0, 0, 0);
    S.screen = await call('screen_split', { fromUtc: iso(d0), toUtc: iso(Date.now() + 60e3) });
    renderScreen();
  } catch (e) { $('#screen-box').innerHTML = '<div class="hint">No data.</div>'; }
}
function renderScreen() {
  const s = S.screen, box = $('#screen-box');
  if (!s) return;
  if (!s.known) { box.innerHTML = '<div class="hint">No screen events recorded yet. The tray app reports when the display turns on or off, so this fills in once it has been running.</div>'; return; }
  const row = (k, sec, mwh) => `<div class="row"><span>${k}</span><span class="v">${sec > 0 ? fmtDur(sec) + (mwh > 0 ? ' · ' + fmtWh(mwh) : '') : '–'}</span></div>`;
  box.innerHTML = row('Screen on', s.onSeconds, s.onMwh) + row('Screen off, awake', s.offAwakeSeconds, s.offAwakeMwh) + row('Asleep', s.asleepSeconds, s.asleepMwh)
    + '<p class="hint" style="margin-top:var(--s2)">Energy is measured at the battery, so time on AC adds time only. Time before the first screen event is left out.</p>';
}

/* ---------- startup ---------- */
S.su = { data: null, changes: [], confirm: null, msg: {} };
const stateText = s => ({ enabled: 'starts with Windows', disabled: 'off', Automatic: 'automatic start', AutomaticDelayed: 'automatic start, delayed', Manual: 'manual start' }[s] ?? s);
const kindTag = k => k === 'task' ? ' · scheduled task' : k === 'service' ? ' · service' : '';
const whenText = t => `${dayLabel(t)} · ${hm(t)}`;
async function loadStartup(initial) {
  if (initial) clearError('#su-error');
  try {
    const [d, ch] = await Promise.all([call('startup_list'), call('startup_changes').catch(() => [])]);
    S.su.data = d; S.su.changes = Array.isArray(ch) ? ch : [];
    clearError('#su-error');
    renderStartup();
  } catch (e) {
    S.su.data = null; $('#su-body').innerHTML = '';
    $('#su-aside').innerHTML = '<h2 class="cap">If you turn off the flagged items</h2><div class="hint">No data.</div>';
    showError('#su-error', e, () => loadStartup(true));
  } finally { loaded.startup = true; }
}
function suMsg(id) {
  const m = S.su.msg[id];
  return m ? `<div class="hint" role="status" style="${m.bad ? 'color:var(--debit-ink);font-weight:600' : 'color:var(--credit);font-weight:600'}">${esc(m.text)}</div>` : '';
}
function suConfirmRow(cols) {
  const c = S.su.confirm;
  const text = c.undo ? `Put <b>${esc(c.name)}</b> back to how it was (${esc(stateText(c.restore))})?`
    : c.enable ? `Turn <b>${esc(c.name)}</b> back on? It will start with Windows again.`
    : `Turn off <b>${esc(c.name)}</b>? It stays installed and nothing is deleted. You can turn it back on here.`;
  return `<tr class="confirm"><td colspan="${cols}"><div class="box" style="border:0;background:none;padding:0"><span>${text}</span><button class="btn pri" data-su-yes>${c.undo ? 'Put it back' : c.enable ? 'Turn on' : 'Turn off'}</button><button class="btn" data-su-no>Cancel</button></div></td></tr>`;
}
function renderStartup() {
  const d = S.su.data, c = S.su.confirm;
  if (!d) return;
  const rows = d.items.map(i => {
    const stateLabel = i.kind === 'service' ? (i.startType === 'AutomaticDelayed' ? 'Automatic, delayed' : 'Automatic') : i.enabled ? 'On' : 'Off';
    const btn = i.enabled
      ? `<button class="btn" data-su-id="${esc(i.id)}" data-en="0">Turn off</button>`
      : `<button class="btn" data-su-id="${esc(i.id)}" data-en="1">Turn on</button>`;
    const row = `<tr class="${i.flagged ? 'flag' : ''}${i.enabled ? '' : ' suoff'}"><td>${esc(i.name)}${i.detail ? `<div class="hint">${esc(i.detail)}</div>` : ''}${suMsg(i.id)}</td><td class="src">${esc(i.source)}</td>
      <td class="r">${i.energyMwh == null ? '–' : fmtWh(i.energyMwh)}</td><td class="r">${i.perDayMwh == null ? '–' : fmtWh(i.perDayMwh)}</td>
      <td class="r"><div class="stcell"><span class="${i.enabled ? '' : 'hint'}">${stateLabel}</span>${btn}</div></td></tr>`;
    return row + (c && !c.undo && c.id === i.id ? suConfirmRow(5) : '');
  }).join('') || `<tr><td colspan="5" class="empty">Nothing else starts with Windows.</td></tr>`;
  const hidden = `Windows items hidden: ${d.windowsHidden}` + (d.protectedHidden ? ` · Protected and Battery Monitor items hidden: ${d.protectedHidden}` : '');

  const now = Date.now();
  const changes = S.su.changes.map(ch => {
    const t = Date.parse(ch.utc), end = ch.undoneUtc ? Date.parse(ch.undoneUtc) : now;
    const off = ch.new === 'disabled' || ch.new === 'Manual';
    const saved = off && ch.perDayMwh != null ? '~' + fmtWh(ch.perDayMwh * Math.max(0, end - t) / 864e5) : '–';
    const what = ch.kind === 'service' ? `Start type: ${stateText(ch.prev)} → ${stateText(ch.new)}` : off ? 'Stopped starting with Windows' : 'Started with Windows again';
    const act = ch.undoneUtc ? `<span class="hint">${off ? 'Turned back on' : 'Turned back off'} ${esc(whenText(Date.parse(ch.undoneUtc)))}</span>`
      : `<button class="btn" data-su-undo="${ch.id}">${off ? 'Turn back on' : 'Turn back off'}</button>`;
    return `<tr><td>${esc(whenText(t))}</td><td>${esc(ch.name)}${esc(kindTag(ch.kind))}${suMsg(ch.itemId)}</td><td>${esc(what)}</td><td class="r">${saved}</td><td class="r">${act}</td></tr>`
      + (c && c.undo && c.changeId === ch.id ? suConfirmRow(5) : '');
  }).join('') || `<tr><td colspan="5" class="empty">No changes yet. Anything you turn off here is listed with a button to turn it back on.</td></tr>`;

  const b = d.lastBoot, bt = Date.parse(b.bootUtc), tm = b.timing;
  const secs = v => v < 60 ? `${Math.round(v)} s` : `${Math.floor(v / 60)} m ${String(Math.round(v % 60)).padStart(2, '0')} s`;
  const ready = tm && (tm.servicesSeconds != null || tm.signInSeconds != null)
    ? `<table><caption class="sr">How long the last boot took</caption><thead><tr><th scope="col">${esc(whenText(bt))}</th><th scope="col" class="r">Ready after</th></tr></thead><tbody>
      ${tm.servicesSeconds != null ? `<tr><td>Windows services started</td><td class="r">${secs(tm.servicesSeconds)}</td></tr>` : ''}
      ${tm.signInSeconds != null ? `<tr><td>You signed in <span class="meta">includes time at the sign-in screen</span></td><td class="r">${secs(tm.signInSeconds)}</td></tr>` : ''}
      </tbody></table>
      <p class="note">From the Windows System log, counted from the moment Windows started loading (firmware time before that is not included).</p>`
    : '';
  let boot;
  if (b.state === 'ok' && b.apps.length) {
    boot = `<table style="margin-top:var(--s4)"><caption class="sr">Energy in the first 10 minutes after boot</caption><thead><tr><th scope="col">${ready ? 'App' : esc(whenText(bt))}</th><th scope="col" class="r">Energy in first 10 min</th></tr></thead><tbody>
      ${b.apps.map(a => `<tr><td>${esc(a.name)}</td><td class="r">${fmtWh(a.energyMwh)}</td></tr>`).join('')}
      <tr><td><b>Total</b></td><td class="r"><b>${fmtWh(b.totalMwh)}</b></td></tr></tbody></table>
      <p class="note">Estimates, from the process samples taken while the laptop ran on battery. Boot time is from the system uptime.${now - bt < 600e3 ? ' The first 10 minutes are not over yet.' : ''}</p>`;
  } else {
    const why = b.state === 'no_data' ? 'The service was not running in the first minutes after this boot, so nothing was measured. Once it starts with Windows, each boot is listed here.'
      : b.state === 'on_ac' ? 'The laptop was on AC at this boot. Energy is only measured on battery.'
      : 'No process used measurable energy in the first 10 minutes.';
    boot = `<div class="box later" style="margin-top:var(--s3)"><svg class="i"><use href="#i-info"/></svg><div><b>Boot of ${esc(whenText(bt))}</b><p>${esc(why)}</p></div></div>`;
  }

  $('#su-body').innerHTML = `
    <div class="tblwrap"><table style="margin-top:var(--s5)"><caption class="sr">Startup items</caption>
      <thead><tr><th scope="col">Item</th><th scope="col">Starts from</th><th scope="col" class="r" aria-sort="descending">Energy, 7 days</th><th scope="col" class="r">Per day</th><th scope="col" class="r">At startup</th></tr></thead>
      <tbody id="su-rows">${rows}</tbody></table></div>
    <p class="est"><svg class="i"><use href="#i-info"/></svg>Turning an item off is reversible and nothing is deleted. Items for your account are changed by this app, the rest by the background service. Energy is an estimate for the program of the same name${d.daysOfData == null ? '; per-day figures need a few hours of data' : `; per day is the 7-day figure over ${d.daysOfData.toFixed(1)} days of data`}. ${esc(hidden)}.</p>
    <h2 style="margin-top:var(--s6)">Recent changes</h2>
    <table><caption class="sr">Recent changes</caption><thead><tr><th scope="col">When</th><th scope="col">Item</th><th scope="col">Change</th><th scope="col" class="r">Saved since</th><th scope="col" class="r"><span class="sr">Undo</span></th></tr></thead><tbody id="su-changes">${changes}</tbody></table>
    <h2 style="margin-top:var(--s6)">Last boot</h2>${ready}${boot}`;

  const fl = d.flaggedNames, extra = d.extraMinutesPerDay;
  $('#su-aside').innerHTML = `<h2 class="cap">If you turn off the flagged items</h2>
    ${fl.length ? `<div class="row"><span>More battery per day</span><span class="v ${extra != null ? 'cr' : ''}">${extra != null ? '+' + fmtGain(extra).replace('~', '') : '–'}</span></div>
    <div class="row"><span>Flagged items</span><span class="v" style="white-space:normal;text-align:right">${esc(fl.join(', '))}</span></div>
    <p class="hint" style="margin-top:var(--s2)">An estimate: their energy per day (${fmtWh(d.flaggedPerDayMwh)}) divided by your average discharge${d.avgDischargeW != null ? ` of ${d.avgDischargeW.toFixed(1)} W` : ' (not known yet)'}.</p>`
    : `<p class="muted" style="font-size:var(--t-sm)">Nothing flagged yet: no startup item has used a noticeable share of the battery.</p>
    <p class="hint" style="margin-top:var(--s2)">An item is flagged after a day of data, when it starts with Windows, has used at least 0.5 Wh in 7 days and is among the heaviest third by energy.</p>`}
    ${d.canChangeMachine ? '' : '<p class="hint" style="margin-top:var(--s2)">The service is running without administrator rights, so items for all users, scheduled tasks and services cannot be changed from here. Items for your account can.</p>'}`;
}
$('#v-startup').addEventListener('click', e => {
  const off = e.target.closest('[data-su-id]');
  if (off) {
    const i = S.su.data.items.find(x => x.id === off.dataset.suId);
    delete S.su.msg[i.id];
    S.su.confirm = { id: i.id, name: i.name, enable: off.dataset.en === '1', perDay: i.perDayMwh };
    renderStartup(); $('[data-su-yes]')?.focus(); return;
  }
  const un = e.target.closest('[data-su-undo]');
  if (un) {
    const ch = S.su.changes.find(x => x.id === +un.dataset.suUndo);
    delete S.su.msg[ch.itemId];
    S.su.confirm = { undo: true, changeId: ch.id, id: ch.itemId, name: ch.name, restore: ch.prev };
    renderStartup(); $('[data-su-yes]')?.focus(); return;
  }
  if (e.target.closest('[data-su-no]')) { S.su.confirm = null; renderStartup(); return; }
  if (e.target.closest('[data-su-yes]')) suDo();
});
async function suDo() {
  const c = S.su.confirm; S.su.confirm = null;
  try {
    const r = await call('startup_set', c.undo ? { changeId: c.changeId } : { id: c.id, enabled: c.enable, name: c.name, perDayMwh: c.perDay ?? null });
    S.su.msg[c.id] = { text: r.message, bad: !r.ok };
    await loadStartup(false);
  } catch (e) { S.su.msg[c.id] = { text: errText(e), bad: true }; renderStartup(); }
  setTimeout(() => { delete S.su.msg[c.id]; if (S.view === 'startup' && !S.su.confirm) renderStartup(); }, 12000);
}

/* ---------- reports ---------- */
S.re = { list: null, sel: null, summary: null, rules: null };
async function loadReports(initial) {
  if (initial) clearError('#re-error');
  try {
    const [l, r] = await Promise.all([call('reports_list'), call('rules_get').catch(() => null)]);
    S.re.list = l; S.re.rules = r?.config ?? null;
    if (!S.re.sel || !l.reports.some(x => x.path === S.re.sel)) { S.re.sel = l.reports[0]?.path ?? null; S.re.summary = l.latest ?? null; }
    clearError('#re-error');
    renderReports();
  } catch (e) {
    S.re.list = null; $('#re-body').innerHTML = '';
    $('#re-aside').innerHTML = '<h2 class="cap">Past reports</h2><div class="hint">No data.</div>';
    showError('#re-error', e, () => loadReports(true));
  } finally { loaded.reports = true; }
}
function weekChart(days) {
  const W = 520, H = 180, x0 = 12, bw = 56, gap = 18, base = 140, top = 24;
  const mx = Math.max(0.1, ...days.map(d => d.wh));
  let s = `<defs><pattern id="wh" width="6" height="6" patternUnits="userSpaceOnUse" patternTransform="rotate(45)"><line x1="0" y1="0" x2="0" y2="6" stroke="var(--ink)" stroke-width="1" opacity=".35"/></pattern></defs><line x1="0" x2="${W}" y1="${base}" y2="${base}" stroke="var(--rule)"/>`;
  days.forEach((d, i) => {
    const x = x0 + i * (bw + gap), hg = d.wh / mx * (base - top);
    if (hg > 0.5) s += `<rect x="${x}" y="${base - hg}" width="${bw}" height="${hg}" fill="url(#wh)" stroke="var(--ink)" stroke-width="1"/>`;
    s += `<text x="${x + bw / 2}" y="${base - hg - 6}" text-anchor="middle" font-size="11" font-weight="600" fill="var(--ink)">${d.wh.toFixed(1)}</text><text x="${x + bw / 2}" y="${base + 16}" text-anchor="middle" font-size="11" fill="var(--ink-3)">${esc(d.label)}</text>`;
  });
  return `<svg width="100%" height="180" viewBox="0 0 ${W} ${H}" role="img" aria-label="Energy drawn from the battery on each day of the week, in watt-hours">${s}</svg>`;
}
function renderReports() {
  const l = S.re.list, w = S.re.summary, body = $('#re-body'), aside = $('#re-aside');
  const time = S.re.rules?.dailySummaryTime;
  $('#re-lbl').textContent = 'Written every Monday at 09:00.' + (time ? ` Daily summary at ${time}.` : '');
  $('#re-open').disabled = !S.re.sel;
  const row = (k, v, cls = '') => `<div class="row"><span>${k}</span><span class="v ${cls}">${v}</span></div>`;
  if (!l.reports.length) {
    body.innerHTML = `<div class="box later"><svg class="i"><use href="#i-info"/></svg><div><b>No weekly report yet</b><p>The first one is written on Monday at 09:00, for the week before, once the service has recorded battery use in it. If the service starts later in the week, it writes the last complete week then, as long as it has data for it.</p></div></div>`;
    aside.innerHTML = '<h2 class="cap">Past reports</h2><div class="hint">None yet.</div>';
    return;
  }
  if (!w) {
    body.innerHTML = `<div class="box later"><svg class="i"><use href="#i-info"/></svg><div><b>No summary in this report</b><p>The report file has no summary figures. "Open full report" shows the file itself.</p></div></div>`;
  } else {
    const lines = w.lines.map(x => row(esc(x.name), Math.round(x.sharePct) + '%')).join('') || '<p class="hint">No energy was attributed this week.</p>';
    body.innerHTML = `<article class="report" style="margin-top:var(--s5)">
      <h1>Week of ${esc(w.label)}</h1><p class="muted">Statement summary · app shares are estimates</p>
      <div class="grid2" style="margin-top:var(--s5)">
        <div>
          ${row('Drawn from battery', w.drawnWh.toFixed(1) + ' Wh')}
          ${row('Average drain on battery', w.avgDrainPctPerHour != null ? w.avgDrainPctPerHour.toFixed(1) + '%/h' : '–')}
          ${row('Lost while asleep', w.sleepCount ? `${Math.round(w.sleepLostPct)}% over ${w.sleepCount} sleep${w.sleepCount === 1 ? '' : 's'}` : 'no sleeps recorded')}
          ${row('Unusual drain events', w.unusualCount, w.unusualCount > 0 ? 'db' : '')}
          ${row('Health', w.healthPct != null ? Math.round(w.healthPct) + '%' + (w.healthChangePct != null ? ` (${signed(w.healthChangePct)})` : '') : 'no reading')}
        </div>
        <div><h2 class="cap">Top lines</h2>${lines}</div>
      </div>
      <h2 class="cap" style="margin-top:var(--s6)">Energy drawn per day, Wh</h2>${weekChart(w.days)}
    </article>`;
  }
  aside.innerHTML = `<h2 class="cap">Past reports</h2>` + l.reports.map(r =>
    `<div class="row"><button class="link" data-re-sel="${esc(r.path)}"${r.path === S.re.sel ? ' aria-current="true" style="font-weight:600;color:var(--ink)"' : ''}>${esc(r.label)}</button><button class="link" data-re-open="${esc(r.path)}">Open</button></div>`).join('')
    + `<p class="hint" style="margin-top:var(--s2)">Files are in ${esc(l.dir)}.</p>`;
}
function reNote(text, bad) {
  $('#re-msg').innerHTML = text ? `<p class="est" style="${bad ? 'color:var(--debit-ink);font-weight:600' : ''}"><svg class="i"><use href="#i-info"/></svg>${esc(text)}</p>` : '';
}
async function reOpen(path) {
  try { const r = await call('open_report', { path }); reNote(r.message, !r.ok); }
  catch (e) { reNote(errText(e), true); }
}
$('#re-open').onclick = () => S.re.sel && reOpen(S.re.sel);
/* Statement header: export the period on screen (or the dragged span) as CSV. */
function stNote(text, bad) {
  $('#st-msg').innerHTML = text ? `<p class="est" style="${bad ? 'color:var(--debit-ink);font-weight:600' : ''}"><svg class="i"><use href="#i-info"/></svg>${esc(text)}</p>` : '';
}
function stSpan() { return S.sel ? [S.sel[0], S.sel[1]] : [S.dom[0], Math.min(S.end, Date.now())]; }
function stMenu(open) {
  $('#st-menu').hidden = !open; $('#st-exp').setAttribute('aria-expanded', open);
  if (open) { const [a, b] = stSpan(); $('#st-exp-cap').textContent = `Export ${dayLabel(a)} ${hm(a)} – ${dayLabel(b)} ${hm(b)} as CSV`; stNote(''); }
}
$('#st-exp').onclick = () => stMenu($('#st-menu').hidden);
$('#st-exp-x').onclick = () => stMenu(false);
$('#st-menu').addEventListener('click', async e => {
  const b = e.target.closest('[data-exp]');
  if (!b) return;
  b.disabled = true;
  try {
    const [from, to] = stSpan();
    const r = await call('export_csv', { kind: b.dataset.exp, fromUtc: iso(from), toUtc: iso(to) });
    stNote(r.message, !r.ok);
    if (r.ok) stMenu(false);
  } catch (err) { stNote(errText(err), true); }
  b.disabled = false;
});
$('#re-exp').onclick = () => { const m = $('#re-menu'); m.hidden = !m.hidden; $('#re-exp').setAttribute('aria-expanded', !m.hidden); };
$('#re-exp-x').onclick = () => { $('#re-menu').hidden = true; $('#re-exp').setAttribute('aria-expanded', 'false'); };
$('#re-menu').addEventListener('click', async e => {
  const b = e.target.closest('[data-exp]');
  if (!b) return;
  b.disabled = true;
  try {
    const r = await call('export_csv', { kind: b.dataset.exp, fromUtc: iso(Date.now() - 7 * 864e5), toUtc: iso(Date.now()) });
    reNote(r.message, !r.ok);
    if (r.ok) $('#re-menu').hidden = true;
  } catch (err) { reNote(errText(err), true); }
  b.disabled = false;
});
$('#re-aside').addEventListener('click', async e => {
  const o = e.target.closest('[data-re-open]');
  if (o) { reOpen(o.dataset.reOpen); return; }
  const s = e.target.closest('[data-re-sel]');
  if (!s) return;
  const path = s.dataset.reSel;
  S.re.sel = path;
  if (path === S.re.list.reports[0]?.path) S.re.summary = S.re.list.latest ?? null;
  else try { const r = await call('report_get', { path }); S.re.summary = r.ok ? r.summary : null; if (!r.ok) reNote(r.message, true); }
  catch (err) { S.re.summary = null; reNote(errText(err), true); }
  renderReports();
});

/* ---------- theme ---------- */
$('#theme').onclick = () => {
  const d = document.documentElement, dark = d.dataset.theme ? d.dataset.theme === 'dark' : matchMedia('(prefers-color-scheme: dark)').matches;
  d.dataset.theme = dark ? 'light' : 'dark';
  drawBal(); if (S.slData) renderSleep();
};
matchMedia('(prefers-color-scheme: dark)').addEventListener?.('change', () => { delete document.documentElement.dataset.theme; drawBal(); if (S.slData) renderSleep(); });

/* ---------- boot ---------- */
addEventListener('keydown', e => { if (e.key === 'Escape' && S.confirm) { S.confirm = null; rerender(); } });
window.bm = { show, call, select: (a, b) => { S.sel = [a, b]; applySel(); }, ready: v => !!loaded[v] && (v !== 'statement' || !!loaded.live) && (fontsReady || !document.fonts) };
(async function boot() {
  const h = location.hash.slice(1);
  if (h && $('#v-' + h)) show(h);
  loadProt();
  refreshLive().finally(() => { loaded.live = true; if (S.view === 'statement') drawBal(); });
  if (S.view === 'statement') loadStatement(true);
  const every = (fn, ms) => setInterval(() => { if (!document.hidden) fn(); }, ms);
  document.addEventListener('visibilitychange', () => { if (!document.hidden) refreshLive(); });
  every(refreshLive, 10000);
  nowTempTick(); setInterval(nowTempTick, 2000);
  const navTick = () => call('health').then(h => { S.he = h; navHealth(); }).catch(() => {});
  navTick(); every(navTick, 600000);
  every(() => { if (S.view === 'statement' && isLive() && !S.sel && drag === null && !S.confirm && !S.loadingStmt) loadStatement(false); }, 30000);
  every(() => { if (S.view === 'apps' && !S.confirm) loadProcs(false); }, 10000);
  setInterval(sysTick, 2000);
  setInterval(storageTick, 2000);
  every(() => { if (S.view === 'storage' && isLive() && !S.sgSel && sgDrag === null) loadStorageChart(false); }, 30000);
  if (S.view === 'apps') sysTick();
  every(() => { if (S.view === 'charging' && S.ch) loadCharging(false); if (S.view === 'rules' && S.ru && !ruDirty() && !document.activeElement?.closest?.('#v-rules')) loadRules(false); }, 10000);
})();
