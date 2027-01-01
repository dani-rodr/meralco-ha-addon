// Loaded as a plain script, so the page works even if the screen viewer cannot load.
const version = new URL(document.currentScript.src).search;
const report = text => fetch('api/page-error', { method: 'POST', body: String(text).slice(0, 300) }).catch(() => {});
addEventListener('error', e => report(`${e.message} (${e.filename?.split('/').pop()}:${e.lineno})`));
addEventListener('unhandledrejection', e => report(e.reason?.message ?? e.reason));

const $ = id => document.getElementById(id);
const peso = n => n == null ? '–' : new Intl.NumberFormat('en-PH', { style: 'currency', currency: 'PHP' }).format(n);
const date = s => s ? new Intl.DateTimeFormat('en-PH', { dateStyle: 'medium', timeZone: 'UTC' }).format(new Date(s)) : '–';
const period = (from, to) => {
  const day = new Intl.DateTimeFormat('en-PH', { month: 'short', day: 'numeric', timeZone: 'UTC' }).format(new Date(from));
  return `${from.slice(0, 4) === to.slice(0, 4) ? day : date(from)} to ${date(to)}`;
};
const moment = s => s ? new Date(s).toLocaleString('en-PH', { dateStyle: 'medium', timeStyle: 'short' }) : '–';
const kwh = n => n == null ? '–' : `${n.toLocaleString('en-PH')} kWh`;
const active = ['Starting', 'WaitingForUser', 'Finishing'];
const loginText = { Starting: 'Opening the browser…', WaitingForUser: 'Sign in below', Finishing: 'Signed in. Finishing up, please wait…' };

let rfb = null, timer = null, connecting = false, viewer = null, failures = 0, open = null, listed = '', status = null, month = null;
const openYears = new Set();

const post = path => fetch(path, { method: 'POST' });

function rows(list, entries) {
  list.replaceChildren(...entries.flatMap(([name, value]) => {
    const dt = document.createElement('dt'), dd = document.createElement('dd');
    dt.textContent = name;
    dd.textContent = value;
    return [dt, dd];
  }));
}

function show(s) {
  status = s;
  const busy = active.includes(s.login);
  if (busy && open) closeBill();
  $('home').hidden = busy || open !== null;
  $('viewer').hidden = busy || open === null;
  $('login').hidden = !busy;
  if (!(s.login === 'WaitingForUser' && failures > 2)) $('login-status').textContent = loginText[s.login] ?? '';
  if (s.login === 'WaitingForUser' && !rfb && !connecting) connect();
  if (!busy) disconnect();

  const notice = s.login === 'Failed' ? s.loginMessage : s.signedIn ? (s.problem ?? (s.login === 'Done' ? s.loginMessage : null)) : ((s.login === 'Done' ? null : s.loginMessage) ?? s.problem);
  $('notice').textContent = notice ?? '';
  $('notice').hidden = !notice;
  $('signin-title').textContent = s.signedIn ? 'Signed in to My Meralco' : 'Sign in to My Meralco';
  $('start').textContent = s.signedIn ? 'Sign in again' : 'Sign in';
  $('start').className = s.signedIn ? 'quiet' : '';
  $('signout').hidden = !s.signedIn && !s.remembered;
  $('refresh').hidden = !s.signedIn;
  $('signin-help').hidden = s.signedIn;

  rows($('checks'), s.state.last_update == null ? [] : [['Last checked', moment(s.state.last_update)], ['Next check', moment(s.nextCheck)]]);

  listBills(s.bills, s.deletedBills);
  showAdvance(s);
  showMonth(s);
}

function showAdvance(s) {
  const left = s.payments.reduce((sum, p) => sum + p.left, 0), waiting = s.payments.some(p => p.left > 0 && !p.received);
  $('advance-text').textContent = left > 0
    ? `${peso(left)} ${waiting ? 'not confirmed by Meralco yet. You get a notification when it shows up.' : 'left for your next bill.'}`
    : "Meralco's app does not list payments, so add yours here to follow them.";
  const now = JSON.stringify(s.payments);
  if ($('advance-list').dataset.shown === now) return; // keep the focus where it is
  $('advance-list').dataset.shown = now;
  $('advance-list').replaceChildren(...s.payments.map(p => {
    const item = document.createElement('li'), what = document.createElement('div'), sub = document.createElement('span'), remove = document.createElement('button');
    what.append(`${peso(p.amount)} on ${date(p.paid_on)}`, sub);
    sub.textContent = p.left === 0 ? `Used on the ${p.used_on} bill` : p.used_on ? `${peso(p.left)} left after the ${p.used_on} bill` : p.received ? 'Received by Meralco' : 'Waiting for Meralco';
    remove.className = 'quiet';
    remove.textContent = 'Remove';
    remove.setAttribute('aria-label', `Remove ${peso(p.amount)} paid on ${date(p.paid_on)}`);
    remove.onclick = async () => { await post(`api/payments/${p.id}/delete`); poll(); };
    item.append(what, remove);
    return item;
  }));
}

function askAdvance(on) {
  $('advance-form').hidden = !on;
  $('advance-add').hidden = on;
  $('advance-error').textContent = '';
  if (!on) return;
  $('advance-amount').value = '';
  $('advance-date').value = new Date().toLocaleDateString('en-CA'); // year-month-day
  $('advance-amount').focus();
}

function showMonth(s) {
  const at = Math.max(0, s.bills.findIndex(b => b.key === month)), b = s.bills[at], now = s.state;
  $('older').hidden = $('newer').hidden = s.bills.length < 2;
  $('older').disabled = at >= s.bills.length - 1;
  $('newer').disabled = at === 0;
  const title = b ? monthName(b) : 'Meralco Bill';
  if ($('month').textContent !== title) $('month').textContent = title;
  $('bill').hidden = !b && now.last_update == null;
  if ($('bill').hidden) return;

  const latest = at === 0;
  // Before its PDF is read, a bill only has the figures from Meralco's usage history.
  const v = b?.details?.values ?? (latest ? now : { consumption: b.kwh, electricity_cost: b.amount });
  const charges = Object.entries(b?.details?.charges ?? (latest ? s.charges : {}));
  $('amount-label').textContent = latest ? (now.amount_due < 0 ? 'Credit balance' : 'Amount due now') : 'Bill amount';
  $('amount').textContent = peso(latest ? (now.amount_due == null ? null : Math.abs(now.amount_due)) : v.bill_amount);
  $('due').textContent = !latest ? (v.due_date ? `Was due ${date(v.due_date)}` : '')
    : now.amount_due < 0 ? 'Paid in advance' : now.amount_due === 0 ? 'Nothing to pay right now' : `Due ${date(now.due_date)}`;
  rows($('facts'), [
    ['Bill amount', latest && v.bill_amount != null && peso(v.bill_amount)],
    ['Before credits', v.applied_credits !== 0 && v.electricity_cost != null && peso(v.electricity_cost)],
    ['Credits', v.applied_credits && peso(v.applied_credits)],
    ['Usage', v.consumption != null && kwh(v.consumption)],
    ['Rate', v.rate != null && `${peso(v.rate)} per kWh`],
    ['Meter', v.meter_reading != null && v.previous_reading != null && `${v.previous_reading.toLocaleString('en-PH')} to ${v.meter_reading.toLocaleString('en-PH')}`],
    ['Period', v.period_start && v.period_end && period(v.period_start, v.period_end)],
    ['Bill date', v.bill_date && date(v.bill_date)],
    ['Next reading', latest && v.next_reading_date && date(v.next_reading_date)],
  ].filter(([, value]) => value));
  $('incomplete').hidden = !b?.details || b.details.complete === true;
  $('charges-box').hidden = charges.length === 0;
  rows($('charges'), charges.map(([k, n]) => [k.replaceAll('_', ' ').replace(/^./, c => c.toUpperCase()), peso(n)]));
  $('view-pdf').hidden = !b;
}

function step(by) {
  const at = Math.max(0, status.bills.findIndex(b => b.key === month));
  month = status.bills[at + by]?.key ?? month;
  showMonth(status);
}

const monthName = b => new Intl.DateTimeFormat('en-PH', { month: 'long', year: 'numeric', timeZone: 'UTC' }).format(Date.UTC(b.year, b.month - 1)) + (b.replacement ? ' (replacement)' : '');

function listBills(bills, deleted) {
  $('bills').hidden = bills.length + deleted.length === 0;
  const now = JSON.stringify([bills, deleted]);
  if (now === listed) return; // keep the focus where it is
  listed = now;
  const saved = bills.filter(b => b.saved).length;
  $('bill-count').textContent = saved === bills.length ? `${saved} saved on this server` : `${saved} of ${bills.length} saved so far. The rest download by themselves.`;
  $('deleted').hidden = deleted.length === 0;
  $('deleted-list').replaceChildren(...deleted.map(b => {
    const item = document.createElement('li'), button = document.createElement('button'), what = document.createElement('span');
    button.className = 'row';
    button.append(monthName(b), what);
    what.textContent = 'Download again';
    button.onclick = async () => { await post(`api/bills/${b.key}/restore`); openBill(b); };
    item.append(button);
    return item;
  }));
  const years = new Map();
  for (const b of bills) years.set(b.year, [...(years.get(b.year) ?? []), b]);
  $('years').replaceChildren(...[...years].map(([year, own]) => {
    const box = document.createElement('details'), title = document.createElement('summary'), count = document.createElement('span'), list = document.createElement('ul');
    count.textContent = ` ${own.length} ${own.length === 1 ? 'bill' : 'bills'}`;
    title.append(String(year), count);
    list.append(...own.map(b => {
      const item = document.createElement('li'), button = document.createElement('button'), use = document.createElement('span');
      button.className = 'row';
      button.append(monthName(b), use);
      use.textContent = b.kwh ? kwh(b.kwh) : '';
      button.onclick = () => { month = b.key; showMonth(status); scrollTo(0, 0); };
      item.append(button);
      return item;
    }));
    box.open = openYears.has(year);
    box.ontoggle = () => box.open ? openYears.add(year) : openYears.delete(year);
    box.append(title, list);
    return box;
  }));
}

async function openBill(b) {
  open = b.key;
  history.pushState({ bill: b.key }, ''); // the phone's back button closes the bill
  $('home').hidden = true;
  $('viewer').hidden = false;
  $('viewer-title').textContent = monthName(b);
  $('viewer-status').textContent = 'Opening the bill…';
  $('save').hidden = true;
  $('delete-bill').hidden = true;
  askDelete(false);
  $('pages').replaceChildren();
  $('pages').classList.remove('zoomed');
  scrollTo(0, 0);
  try {
    const r = await fetch(`api/bills/${b.key}`, { cache: 'no-store' });
    if (!r.ok) throw new Error(await r.text());
    const { pages } = await r.json();
    if (open !== b.key) return;
    $('save').href = `api/bills/${b.key}/pdf`;
    $('save').hidden = false;
    $('delete-text').textContent = `Delete ${monthName(b)} from this server? Meralco may not keep old bills, so you might not get it back.`;
    $('delete-bill').hidden = false;
    $('viewer-status').textContent = 'Tap a page to zoom.';
    $('pages').replaceChildren(...Array.from({ length: pages }, (_, i) => {
      const img = document.createElement('img');
      img.loading = i === 0 ? 'eager' : 'lazy';
      img.alt = `Page ${i + 1} of ${pages}`;
      img.src = `api/bills/${b.key}/${i + 1}.png`;
      img.onclick = e => zoom(e);
      return img;
    }));
  } catch (e) {
    if (open === b.key) $('viewer-status').textContent = e.message || 'The bill could not be opened.';
  }
}

function zoom(e) {
  const pages = $('pages'), box = e.target.getBoundingClientRect();
  const x = (e.clientX - box.left) / box.width, y = (e.clientY - box.top) / box.height;
  pages.classList.toggle('zoomed');
  const now = e.target.getBoundingClientRect();
  pages.scrollLeft = x * now.width - pages.clientWidth / 2;
  scrollBy(0, now.top + y * now.height - e.clientY);
}

function askDelete(on) {
  $('delete').hidden = on;
  $('delete-ask').hidden = !on;
  if (on) $('delete-no').focus();
}

function closeBill() {
  open = null;
  $('pages').replaceChildren();
  $('viewer').hidden = true;
  $('home').hidden = false;
}

function loadViewer() {
  return viewer ??= new Promise((resolve, reject) => {
    const script = document.createElement('script');
    script.src = 'novnc.js' + version;
    script.onload = () => resolve(noVNC.default);
    script.onerror = () => { viewer = null; reject(new Error('novnc.js did not load')); };
    document.head.append(script);
  });
}

async function connect() {
  connecting = true;
  let RFB;
  try {
    RFB = await loadViewer();
  } catch (e) {
    failed(e.message);
    return;
  } finally {
    connecting = false;
  }
  const url = new URL('vnc', document.baseURI);
  url.protocol = url.protocol === 'https:' ? 'wss:' : 'ws:';
  rfb = new RFB($('screen'), url.href, { wsProtocols: ['binary'] });
  rfb.scaleViewport = true;
  let connected = false;
  rfb.addEventListener('connect', () => { connected = true; failures = 0; });
  rfb.addEventListener('disconnect', () => {
    rfb = null;
    if (!connected && !$('login').hidden) failed('the screen connection (WebSocket) was refused');
  });
}

function failed(why) {
  failures++;
  if (failures === 3) report(why);
  if (failures > 2) $('login-status').textContent = `The browser is open, but its picture cannot reach this device: ${why}. Try another network or the Home Assistant app.`;
}

function disconnect() {
  rfb?.disconnect();
  rfb = null;
  $('text').value = '';
}

async function poll() {
  clearTimeout(timer);
  let wait = 5000;
  try {
    const s = await (await fetch('api/status', { cache: 'no-store' })).json();
    show(s);
    if (active.includes(s.login)) wait = 1000;
  } catch (e) {
    report(`status: ${e.message}`);
    $('notice').textContent = 'The add-on is not answering. It may be restarting.';
    $('notice').hidden = false;
  }
  timer = setTimeout(poll, wait);
}

async function press(button, path) {
  button.disabled = true;
  try {
    const r = await post(path);
    if (!r.ok) report(`${path}: HTTP ${r.status}`);
  } finally { button.disabled = false; }
  poll();
}

$('advance-add').onclick = () => askAdvance(true);
$('advance-cancel').onclick = () => askAdvance(false);
$('advance-form').onsubmit = async e => {
  e.preventDefault();
  const r = await fetch('api/payments', { method: 'POST', body: JSON.stringify({ amount: Number($('advance-amount').value), paid_on: $('advance-date').value }) }).catch(() => null);
  if (r?.ok) { askAdvance(false); poll(); } else $('advance-error').textContent = 'The payment could not be saved. Check the amount and date.';
};
$('older').onclick = () => step(1);
$('newer').onclick = () => step(-1);
$('view-pdf').onclick = () => openBill(status.bills.find(b => b.key === month) ?? status.bills[0]);
$('delete').onclick = () => askDelete(true);
$('delete-no').onclick = () => askDelete(false);
$('delete-yes').onclick = async () => {
  const r = await post(`api/bills/${open}/delete`).catch(() => null);
  if (r?.ok) { history.back(); poll(); } else $('delete-text').textContent = 'The bill could not be deleted. Try again.';
};
$('close-bill').onclick = () => history.back();
addEventListener('popstate', () => { if (open) closeBill(); });
$('start').onclick = e => {
  $('notice').textContent = 'Opening the browser…';
  $('notice').hidden = false;
  failures = 0;
  press(e.target, 'api/login/start');
};
$('stop').onclick = e => press(e.target, 'api/login/stop');
$('refresh').onclick = e => press(e.target, 'api/refresh');
$('signout').onclick = e => press(e.target, 'api/signout');
$('typing').onsubmit = e => {
  e.preventDefault();
  // X11 keysyms: Latin-1 characters are their own code, the rest are 0x01000000 + code point.
  for (const c of $('text').value) {
    const code = c.codePointAt(0);
    rfb?.sendKey(code < 0x100 ? code : 0x01000000 + code, null);
  }
  $('text').value = '';
};
$('show').onclick = () => {
  const hidden = $('text').type === 'password';
  $('text').type = hidden ? 'text' : 'password';
  $('show').textContent = hidden ? 'Hide' : 'Show';
  $('show').setAttribute('aria-pressed', String(hidden));
};
document.querySelectorAll('[data-key]').forEach(b => { b.onclick = () => rfb?.sendKey(Number(b.dataset.key), null); });
poll();
