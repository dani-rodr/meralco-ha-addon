// Loaded as a plain script, so the page works even if the screen viewer cannot load.
const version = new URL(document.currentScript.src).search;
const report = text => fetch('api/page-error', { method: 'POST', body: String(text).slice(0, 300) }).catch(() => {});
addEventListener('error', e => report(`${e.message} (${e.filename?.split('/').pop()}:${e.lineno})`));
addEventListener('unhandledrejection', e => report(e.reason?.message ?? e.reason));

const $ = id => document.getElementById(id);
const peso = n => n == null ? '–' : new Intl.NumberFormat('en-PH', { style: 'currency', currency: 'PHP' }).format(n);
const date = s => s ? new Intl.DateTimeFormat('en-PH', { dateStyle: 'medium', timeZone: 'UTC' }).format(new Date(s)) : '–';
const kwh = n => n == null ? '–' : `${n.toLocaleString('en-PH')} kWh`;
const active = ['Starting', 'WaitingForUser', 'Finishing'];
const loginText = { Starting: 'Opening the browser…', WaitingForUser: 'Sign in below', Finishing: 'Signed in. Finishing up, please wait…' };

let rfb = null, timer = null, connecting = false, viewer = null, failures = 0;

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
  const busy = active.includes(s.login), b = s.state;
  $('home').hidden = busy;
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

  $('bill').hidden = b.last_update == null;
  if (b.last_update == null) return;
  $('amount').textContent = peso(b.amount_due);
  $('due').textContent = b.amount_due === 0 ? 'Nothing to pay right now' : `Due ${date(b.due_date)}`;
  rows($('facts'), [
    ['Latest bill', peso(b.bill_amount)],
    ['Electricity cost before credits', peso(b.electricity_cost)],
    ['Credits applied', peso(b.applied_credits)],
    ['Consumption', kwh(b.consumption)],
    ['Rate', b.rate == null ? '–' : `${peso(b.rate)} per kWh`],
    ['Billing period', `${date(b.period_start)} to ${date(b.period_end)}`],
    ['Next meter reading', date(b.next_reading_date)],
    ['Next check', s.nextCheck ? new Date(s.nextCheck).toLocaleString('en-PH', { dateStyle: 'medium', timeStyle: 'short' }) : '–'],
    ['Last checked', new Date(b.last_update).toLocaleString('en-PH', { dateStyle: 'medium', timeStyle: 'short' })],
  ]);
  rows($('charges'), Object.entries(s.charges).map(([k, v]) => [k.replaceAll('_', ' ').replace(/^./, c => c.toUpperCase()), peso(v)]));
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
