'use strict';
/* PowerPC — control remoto de la PC desde el iPhone (vanilla JS, sin dependencias). */

const $ = (s) => document.querySelector(s);
const $$ = (s) => [...document.querySelectorAll(s)];
const store = {
  get: (k, d) => { const v = localStorage.getItem('ppc.' + k); return v === null ? d : v; },
  set: (k, v) => localStorage.setItem('ppc.' + k, v),
  del: (k) => localStorage.removeItem('ppc.' + k),
};

// ---------------------------------------------------------------- estado

const S = {
  token: store.get('token', ''),
  sens: +store.get('sens', 1.6),
  scroll: +store.get('scroll', 1.5),
  natural: store.get('natural', '1') === '1',
  shortcut: store.get('shortcut', 'Encender PC'),
  preset: +store.get('preset', 1),
  haptics: store.get('haptics', '1') === '1',
  tab: 'pad',
};

// Token pasado por URL (#t=...) → se guarda y se limpia de la barra.
{
  const m = location.hash.match(/[#&]t=([\w-]+)/);
  if (m) { S.token = m[1]; store.set('token', S.token); history.replaceState(null, '', location.pathname); }
}

const WS_BASE = (location.protocol === 'https:' ? 'wss://' : 'ws://') + location.host;

// ---------------------------------------------------------------- utilidades

const hxl = $('#hxl');
function haptic() { if (S.haptics) try { hxl.click(); } catch { /* sin soporte */ } }

const icon = (id) => `<svg><use href="#i-${id}"/></svg>`;

let toastT;
function toast(msg, ms = 2200) {
  const t = $('#toast');
  t.textContent = msg; t.hidden = false;
  clearTimeout(toastT); toastT = setTimeout(() => (t.hidden = true), ms);
}

async function ping(timeout = 1800) {
  const ac = new AbortController();
  const t = setTimeout(() => ac.abort(), timeout);
  try {
    const r = await fetch('/api/ping', { cache: 'no-store', signal: ac.signal });
    return r.ok ? await r.json() : null;
  } catch { return null; } finally { clearTimeout(t); }
}

async function api(path, method = 'GET', body) {
  const token = S.token;
  const r = await fetch(path, {
    method, cache: 'no-store',
    headers: { Authorization: 'Bearer ' + token, 'Content-Type': 'application/json' },
    body: body ? JSON.stringify(body) : undefined,
  });
  // Solo desvincula si el token rechazado es el actual: una respuesta tardía a un pedido hecho con
  // el token anterior no tiene que borrar el que se acaba de obtener al vincular de nuevo.
  if (r.status === 401) { if (token === S.token) unpair(); throw new Error('No autorizado'); }
  if (!r.ok) {
    const j = await r.json().catch(() => null);
    throw Object.assign(new Error(j?.error || 'HTTP ' + r.status), { data: j });
  }
  return r.json();
}

// ---------------------------------------------------------------- vistas

function show(view) {
  if (view !== 'main' && windowPicker.open) windowPicker.close();
  for (const v of ['pair', 'off', 'main']) $('#v-' + v).hidden = v !== view;
  document.body.classList.toggle('scr', view === 'main' && S.tab === 'scr');
}

function setDot(state) { $('#dot').className = 'dot ' + state; }

// ---------------------------------------------------------------- conexión de control

let ws = null, wsReady = false, retry = 0, reconnectT = 0, wakingSince = 0;

function send(obj) { if (wsReady) ws.send(JSON.stringify(obj)); }

function connect() {
  if (ws || !S.token) return;
  setDot('wait');
  const sock = new WebSocket(WS_BASE + '/ws?t=' + encodeURIComponent(S.token));
  ws = sock;
  sock.onopen = () => {
    wsReady = true; retry = 0; wakingSince = 0;
    $('#wake').classList.remove('waking');
    setDot('on'); show('main'); loadInfo();
    pollActiveControls();
    if (S.tab === 'scr') startStream();
  };
  sock.onclose = () => {
    if (ws === sock) { ws = null; wsReady = false; }
    pollActiveControls();
    setDot('');
    scheduleCheck(400);
  };
}

function scheduleCheck(ms) { clearTimeout(reconnectT); reconnectT = setTimeout(check, ms); }

/** Decide qué mostrar: vinculación, PC apagada o reconexión. */
async function check() {
  if (ws || document.hidden) return;
  const alive = await ping();
  if (!alive) {
    showOffline();
    return scheduleCheck(2000);
  }
  $('#pcname').textContent = alive.name;
  if (!S.token) { show('pair'); setTimeout(() => $('#pin').focus(), 300); return; }
  const token = S.token;
  try {
    const r = await fetch('/api/info', { headers: { Authorization: 'Bearer ' + token }, cache: 'no-store' });
    if (r.status === 401) { if (token === S.token) unpair(); return; } // ver api(): no borrar un token más nuevo
  } catch { /* se reintenta */ }
  if (token !== S.token) return; // mientras tanto se desvinculó o se vinculó de nuevo: lo sigue el otro ciclo
  retry++;
  scheduleCheck(Math.min(3000, 200 * retry));
  connect();
}

function showOffline() {
  show('off');
  const waking = wakingSince && Date.now() - wakingSince < 150_000;
  $('#wake').classList.toggle('waking', !!waking);
  if (waking) {
    $('#off-title').textContent = 'Encendiendo…';
    $('#off-sub').textContent = 'Esperando a que la PC responda';
  } else {
    if (wakingSince) toast('La PC no respondió. Revisá el atajo de encendido y el Wake-on-LAN.', 4000);
    wakingSince = 0;
    $('#off-title').textContent = 'PC apagada';
    $('#off-sub').textContent = 'Tocá para encenderla';
  }
  $('#off-hint').textContent = S.token ? '' : 'Cuando la PC esté encendida vas a poder vincular este iPhone.';
}

$('#wake').addEventListener('click', () => {
  haptic();
  wakingSince = Date.now();
  showOffline();
  // El encendido lo hace un Atajo de iOS (ver README): Safari no puede mandar paquetes Wake-on-LAN.
  location.href = 'shortcuts://run-shortcut?name=' + encodeURIComponent(S.shortcut);
});

$('#wake-help').addEventListener('click', () => { $('#help-name').textContent = S.shortcut; $('#help').showModal(); });

// ---------------------------------------------------------------- vinculación

const sleep = (ms) => new Promise((res) => setTimeout(res, ms));
const pinEl = $('#pin');
let pairing = false;

// Solo dígitos, aunque se pegue "123 456" como lo muestra la PC
pinEl.addEventListener('input', () => {
  const digits = pinEl.value.replace(/\D/g, '').slice(0, 6);
  if (digits !== pinEl.value) pinEl.value = digits;
});

/** Un intento de vinculación. Lanza si no hubo respuesta (sin red, conexión cortada, sin contestar a tiempo). */
async function pairOnce(pin) {
  const ac = new AbortController();
  const t = setTimeout(() => ac.abort(), 4000);
  try {
    const r = await fetch('/api/pair', {
      method: 'POST', cache: 'no-store', signal: ac.signal,
      headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ pin }),
    });
    return { ok: r.ok, status: r.status, data: await r.json().catch(() => null) };
  } finally { clearTimeout(t); }
}

$('#pair-form').addEventListener('submit', async (e) => {
  e.preventDefault();
  if (pairing) return; // un toque doble no manda el PIN dos veces
  const pin = pinEl.value.replace(/\D/g, '');
  const err = $('#pair-err'), btn = $('#pair-form button');
  if (pin.length !== 6) { err.textContent = 'El PIN tiene 6 dígitos.'; return; }
  pairing = true; btn.disabled = true; btn.textContent = 'Vinculando…';
  err.textContent = '';
  try {
    // Al volver de segundo plano, iOS suele fallar el primer pedido porque reusa una conexión que ya
    // se cortó: si no hubo respuesta se reintenta solo. Una respuesta del agente (PIN incorrecto,
    // ventana cerrada…) no se reintenta, para no gastar intentos.
    let res = null;
    for (let i = 0; i < 4 && !res; i++) {
      if (i) await sleep(300 * i);
      try { res = await pairOnce(pin); } catch { /* sin respuesta: se reintenta */ }
    }
    if (!res) { err.textContent = 'No se pudo conectar con la PC. Revisá el Wi-Fi y volvé a intentar.'; return; }
    if (!res.ok || !res.data?.token) { err.textContent = res.data?.error || `La PC respondió con un error (${res.status}).`; return; }
    S.token = res.data.token; store.set('token', S.token);
    pinEl.value = ''; pinEl.blur();
    haptic(); connect();
  } finally {
    pairing = false; btn.disabled = false; btn.textContent = 'Vincular';
  }
});

function unpair() {
  S.token = ''; store.del('token');
  stopStream();
  if (ws) { const s = ws; ws = null; wsReady = false; s.onclose = null; s.close(); }
  pollActiveControls();
  scheduleCheck(0);
}

async function loadInfo() {
  try {
    const i = await api('/api/info');
    $('#pcname').textContent = i.name;
    const nic = i.nics[0];
    $('#info').innerHTML = nic
      ? `${i.name} · v${i.version}<br>IP ${nic.ip} · MAC ${nic.mac}<br>Broadcast ${nic.broadcast} (para Wake-on-LAN)`
      : `${i.name} · v${i.version}`;
    monitors = i.monitors;
    paintScreenBtn(i.screenOff);
    if (i.volume) paintVol(i.volume);
    if (i.outputs) paintOutputs(i.outputs);
    if (i.apps) paintApps(i.apps);
    if (i.screens) paintScreens(i.screens);
  } catch { /* sin info */ }
}

/** El botón de pantalla alterna entre apagar y encender según el estado real del monitor. */
let screenOff = false, litScreens = 2; // pantallas con señal (no apagadas solas): singular o plural
function paintScreenBtn(off) {
  screenOff = !!off;
  const b = $('#screen-btn');
  const what = litScreens === 1 ? 'pantalla' : 'pantallas';
  b.dataset.power = off ? 'monitor_on' : 'monitor_off';
  b.innerHTML = off ? icon('sun') + `<span>Encender ${what}</span>` : icon('moon') + `<span>Apagar ${what}</span>`;
  b.classList.toggle('on', screenOff);
}

// ---------------------------------------------------------------- pestañas

const tabButtons = $$('[data-tab]');
let previousTab = 'pad';
let controlsPoll = 0;

tabButtons.forEach((b) => b.addEventListener('click', () => setTab(b.dataset.tab)));

function markCurrent(buttons, selected) {
  for (const button of buttons) {
    if (button === selected) button.setAttribute('aria-current', 'true');
    else button.removeAttribute('aria-current');
  }
}

/**
 * Mouse y teclado comparten pestaña: el teclado va debajo del trackpad y se puede ocultar para dejar
 * todo el lugar al trackpad. En Pantalla, el mismo bloque se muestra junto a la pantalla remota.
 */
let padKbd = store.get('padkbd', true);
function placeKbd(inScr) {
  const scr = $('#scr-kbd-panel'), pad = $('#pad-kbd-panel');
  const body = $('#kbd-body'), target = inScr ? scr : pad;
  if (body.parentElement !== target) target.append(body);
  scr.hidden = !inScr;
  pad.hidden = !padKbd;
  $('#scr-kbd').classList.toggle('on', inScr);
  $('#pad-kbd').classList.toggle('on', padKbd);
  if (document.activeElement?.matches('input, textarea') && document.activeElement.closest('[hidden]')) document.activeElement.blur();
  requestAnimationFrame(fit);
}
function setScrKbd(open) { placeKbd(open); }
$('#pad-kbd').onclick = () => { haptic(); padKbd = !padKbd; store.set('padkbd', padKbd); placeKbd(false); };

function setTab(t) {
  if (t !== S.tab) placeKbd(false);
  if (t === 'scr' && S.tab !== 'scr') previousTab = S.tab;
  S.tab = t;
  markCurrent(tabButtons, tabButtons.find((b) => b.dataset.tab === t));
  $$('.tab').forEach((el) => (el.hidden = el.id !== 't-' + t));
  document.body.classList.toggle('scr', t === 'scr');
  if (t === 'scr') { startStream(); requestAnimationFrame(fit); } else stopStream();
  tickTimers();
  if ((t === 'apps' || t === 'power') && wsReady) loadInfo();
  pollActiveControls();
  keepAwake(t === 'scr');
  if (document.activeElement?.matches('input, textarea')) document.activeElement.blur();
}

function pollActiveControls() {
  clearInterval(controlsPoll);
  if (!wsReady) return;
  let refresh;
  if (S.tab === 'media') refresh = refreshMedia;
  if (S.tab === 'power') refresh = () => { refreshScreens(); refreshSystem(); };
  if (refresh) {
    refresh();
    controlsPoll = setInterval(refresh, 3000);
  }
}

// ---------------------------------------------------------------- envío de movimiento (agrupado por frame)

const pend = { dx: 0, dy: 0, sx: 0, sy: 0, ax: null, ay: null };
let flushQueued = false;
function queueFlush() { if (!flushQueued) { flushQueued = true; requestAnimationFrame(flush); } }
function flush() {
  flushQueued = false;
  const dx = Math.trunc(pend.dx), dy = Math.trunc(pend.dy);
  if (dx || dy) { send({ t: 'm', dx, dy }); pend.dx -= dx; pend.dy -= dy; }
  const sx = Math.trunc(pend.sx), sy = Math.trunc(pend.sy);
  if (sx || sy) { send({ t: 's', dx: sx, dy: sy }); pend.sx -= sx; pend.sy -= sy; }
  if (pend.ax !== null) { send({ t: 'a', x: pend.ax, y: pend.ay, mon: monIdx }); pend.ax = pend.ay = null; }
}

function addMove(dx, dy) {
  const v = Math.hypot(dx, dy);
  const f = S.sens * (1 + Math.min(v, 40) * 0.07); // aceleración suave
  pend.dx += dx * f; pend.dy += dy * f; queueFlush();
}
function addScroll(dx, dy) {
  const k = S.scroll * 4, n = S.natural ? 1 : -1;
  pend.sy += dy * k * n; pend.sx += -dx * k * n; queueFlush();
}
function absMove(nx, ny) { pend.ax = nx; pend.ay = ny; queueFlush(); }
function click(b = 'left', a = 'click') { send({ t: 'b', b, a }); }

// ---------------------------------------------------------------- gestos tipo trackpad

/**
 * Trackpad genérico: 1 dedo mueve, toque = clic, 2 dedos scroll, toque con 2 = clic derecho,
 * toque con 3 = clic medio, mantener quieto = arrastrar.
 */
function trackpad(el, hooks = {}) {
  let g = null;
  const centroid = (ts) => {
    let x = 0, y = 0;
    for (const t of ts) { x += t.clientX; y += t.clientY; }
    return { x: x / ts.length, y: y / ts.length };
  };

  el.addEventListener('touchstart', (e) => {
    e.preventDefault();
    const now = performance.now();
    const r = el.getBoundingClientRect();
    for (const t of e.changedTouches) {
      const d = document.createElement('i');
      d.className = 'touch-dot';
      d.style.left = t.clientX - r.left + 'px'; d.style.top = t.clientY - r.top + 'px';
      el.appendChild(d); setTimeout(() => d.remove(), 500);
    }
    el.classList.add('used');
    if (!g) {
      g = { t0: now, max: 0, moved: 0, drag: false, lp: 0, last: centroid(e.touches), n: e.touches.length };
      g.lp = setTimeout(() => {
        if (g && g.max === 1 && g.moved < 10) {
          g.drag = true; haptic(); el.classList.add('drag'); click('left', 'down');
        }
      }, 450);
    }
    g.max = Math.max(g.max, e.touches.length);
    g.n = e.touches.length;
    g.last = centroid(e.touches);
  }, { passive: false });

  el.addEventListener('touchmove', (e) => {
    e.preventDefault();
    if (!g) return;
    const c = centroid(e.touches);
    if (e.touches.length !== g.n) { g.n = e.touches.length; g.last = c; return; }
    const dx = c.x - g.last.x, dy = c.y - g.last.y;
    g.last = c;
    g.moved += Math.hypot(dx, dy);
    if (g.moved > 10) clearTimeout(g.lp);
    if (e.touches.length === 1) {
      if (hooks.wheel && hooks.wheel()) addScroll(dx, dy); else addMove(dx, dy);
    } else if (e.touches.length === 2 && !g.drag) addScroll(dx, dy);
  }, { passive: false });

  const end = (e) => {
    e.preventDefault();
    if (!g) return;
    if (e.touches.length > 0) { g.n = e.touches.length; g.last = centroid(e.touches); return; }
    clearTimeout(g.lp);
    const dur = performance.now() - g.t0;
    if (g.drag) { click('left', 'up'); el.classList.remove('drag'); }
    else if (g.moved < 10 && dur < 320) {
      haptic();
      click(g.max === 1 ? 'left' : g.max === 2 ? 'right' : 'middle');
    }
    g = null;
  };
  el.addEventListener('touchend', end, { passive: false });
  el.addEventListener('touchcancel', end, { passive: false });

  // Soporte de mouse (para probar desde una PC)
  let md = null;
  el.addEventListener('mousedown', (e) => { md = { x: e.clientX, y: e.clientY, moved: 0 }; });
  window.addEventListener('mousemove', (e) => {
    if (!md) return;
    const dx = e.clientX - md.x, dy = e.clientY - md.y;
    md.x = e.clientX; md.y = e.clientY; md.moved += Math.hypot(dx, dy);
    addMove(dx, dy);
  });
  window.addEventListener('mouseup', () => { if (md && md.moved < 4) click(); md = null; });
}

$$('.pad').forEach((el) => trackpad(el));

// Botones físicos del mouse (mantener = mantener apretado)
$$('[data-mouse]').forEach((b) => {
  const btn = b.dataset.mouse;
  b.addEventListener('pointerdown', (e) => { e.preventDefault(); haptic(); b.classList.add('held'); click(btn, 'down'); });
  const up = () => { if (b.classList.contains('held')) { b.classList.remove('held'); click(btn, 'up'); } };
  b.addEventListener('pointerup', up);
  b.addEventListener('pointercancel', up);
  b.addEventListener('pointerleave', up);
});

// ---------------------------------------------------------------- teclado

const mods = { ctrl: 0, alt: 0, shift: 0, win: 0 }; // 0 = no, 1 = una vez, 2 = fijado
const modTap = {};
$$('[data-mod]').forEach((b) => b.addEventListener('click', () => {
  const m = b.dataset.mod, now = Date.now();
  mods[m] = mods[m] === 0 ? 1 : mods[m] === 1 && now - (modTap[m] || 0) < 400 ? 2 : 0;
  modTap[m] = now;
  haptic(); paintMods();
}));
function paintMods() {
  $$('[data-mod]').forEach((b) => {
    const v = mods[b.dataset.mod];
    b.classList.toggle('on', v === 1); b.classList.toggle('lock', v === 2);
  });
}
const activeMods = () => Object.keys(mods).filter((k) => mods[k]);
function consumeMods() { for (const k in mods) if (mods[k] === 1) mods[k] = 0; paintMods(); }

function pressKey(k, extra = []) {
  const m = [...new Set([...extra, ...activeMods()])];
  send({ t: 'k', k, m });
  consumeMods();
  echoKey(k, m);
}

function typed(text) {
  if (!text) return;
  if (activeMods().length && text.length === 1) pressKey(text.toLowerCase());
  else { send({ t: 'x', s: text }); echoText(text); }
}

// Eco: el cuadro de escritura se vacía en cada tecla (todo va directo a la PC), así que se muestra
// aparte la línea que se va escribiendo, para verla en el iPhone sin mirar el monitor.
let echo = '';
function paintEcho() {
  const box = $('#type-echo'), span = box.firstElementChild;
  span.textContent = echo;
  $('.typebox').classList.toggle('has-text', echo.length > 0);
  box.classList.toggle('long', span.offsetWidth + 4 > box.clientWidth);
}
function echoText(text) {
  const lines = text.split(/\r?\n/);
  echo = (lines.length > 1 ? lines.at(-1) : echo + text).slice(-400);
  paintEcho();
}
function echoKey(k, m) {
  if (k === 'backspace') echo = m.includes('ctrl') ? echo.replace(/\S*\s*$/, '') : [...echo].slice(0, -1).join('');
  else if (k === 'delete' || (m.length && !(m.length === 1 && m[0] === 'shift'))) return; // Supr y atajos (Ctrl+C…)
  else if (k === 'space') echo += ' ';
  else if (k.length === 1) echo += k;
  else echo = ''; // Enter, flechas, Tab, Esc…: empieza una línea nueva
  paintEcho();
}

// F1–F12
$('#fkeys').innerHTML = Array.from({ length: 12 }, (_, i) => `<button data-key="f${i + 1}">F${i + 1}</button>`).join('');

/**
 * Captura de lo que se escribe con el teclado del iPhone. El campo siempre conserva un carácter
 * invisible para que iOS emita "borrar" aun cuando no hay texto.
 */
const SENTINEL = '​';
function attachTyping(el) {
  const reset = () => { el.value = SENTINEL; try { el.setSelectionRange(1, 1); } catch { /* */ } };
  reset();
  el.addEventListener('focus', () => setTimeout(reset, 0));
  el.addEventListener('beforeinput', (e) => {
    const t = e.inputType;
    let handled = true;
    if (t === 'insertText' || t === 'insertReplacementText' || t === 'insertFromPaste' || t === 'insertFromDictation') {
      typed(e.data ?? e.dataTransfer?.getData('text/plain') ?? '');
    } else if (t === 'insertLineBreak' || t === 'insertParagraph') pressKey('enter');
    else if (t === 'deleteContentBackward') pressKey('backspace');
    else if (t === 'deleteContentForward') pressKey('delete');
    else if (t === 'deleteWordBackward') pressKey('backspace', ['ctrl']);
    else handled = false;
    if (handled) e.preventDefault();
  });
  // Respaldo por si algún evento no fue cancelable
  el.addEventListener('input', () => {
    const v = el.value;
    if (v === SENTINEL) return;
    if (v.startsWith(SENTINEL) && v.length > 1) typed(v.slice(1));
    else if (v.length < 1) pressKey('backspace');
    reset();
  });
}
attachTyping($('#type'));

// El teclado del iPhone no achica la página: la tapa. Se mide con visualViewport y se sube la
// interfaz ese alto, para que el cuadro de escritura (y su eco) quede siempre a la vista.
if (window.visualViewport) {
  const vv = window.visualViewport;
  let last = -1;
  const lift = () => {
    const kb = Math.max(0, Math.round(window.innerHeight - vv.height - vv.offsetTop));
    const open = kb > 80;
    if ((open ? kb : 0) === last) return;
    last = open ? kb : 0;
    document.documentElement.style.setProperty('--kb', last + 'px');
    document.body.classList.toggle('kb', open);
    if (open) {
      window.scrollTo(0, 0);
      const el = document.activeElement;
      if (el?.matches('#type')) requestAnimationFrame(() => el.closest('.typebox').scrollIntoView({ block: 'nearest' }));
    }
    if (S.tab === 'scr') requestAnimationFrame(fit);
  };
  vv.addEventListener('resize', lift);
  vv.addEventListener('scroll', lift);
}

// Botones de teclas (con data-key / data-mods). data-repeat = mantener para repetir.
document.addEventListener('click', (e) => {
  const b = e.target.closest('button[data-key]');
  if (!b || b.hasAttribute('data-repeat')) return;
  haptic();
  pressKey(b.dataset.key, b.dataset.mods ? b.dataset.mods.split(',') : []);
});
$$('[data-repeat]').forEach((b) => {
  let t1, t2;
  const stop = () => { clearTimeout(t1); clearInterval(t2); };
  b.addEventListener('pointerdown', (e) => {
    e.preventDefault(); haptic(); pressKey(b.dataset.key);
    t1 = setTimeout(() => (t2 = setInterval(() => pressKey(b.dataset.key), 110)), 420);
  });
  b.addEventListener('pointerup', stop); b.addEventListener('pointercancel', stop); b.addEventListener('pointerleave', stop);
});

// Cada toque pasa a la ventana siguiente; lo resuelve el agente, porque un Alt+Tab suelto solo va y vuelve
document.addEventListener('click', (e) => {
  const act = e.target.closest('button[data-act]')?.dataset.act;
  if (!act) return;
  haptic();
  if (act === 'next-window') send({ t: 'win' });
  else if (act === 'move-window') send({ t: 'k', k: 'right', m: ['win', 'shift'] });
});

// ---------------------------------------------------------------- energía

async function confirmDlg(text) {
  const d = $('#confirm');
  $('#confirm-t').textContent = text;
  d.showModal();
  return new Promise((res) => d.addEventListener('close', () => res(d.returnValue === 'yes'), { once: true }));
}

$$('[data-power]').forEach((b) => b.addEventListener('click', async () => {
  haptic();
  if (b.dataset.confirm && !(await confirmDlg(b.dataset.confirm))) return;
  try {
    const r = await api('/api/power/' + b.dataset.power, 'POST');
    if (r.screens) paintScreens(r.screens);
    if (typeof r.screenOff === 'boolean') paintScreenBtn(r.screenOff);
    const msg = { shutdown: 'Apagando en 5 s…', restart: 'Reiniciando en 5 s…', sleep: 'Suspendiendo…', hibernate: 'Hibernando…', lock: 'Bloqueada', monitor_off: 'Pantallas apagadas', monitor_on: 'Pantallas encendidas' };
    toast(msg[b.dataset.power] || 'Listo');
  } catch (err) { toast('Error: ' + err.message); }
}));

// ---------------------------------------------------------------- pantallas por separado

/** Con 2 o más monitores, un botón por pantalla para apagarla o encenderla sola. */
function paintScreens(list) {
  litScreens = list.filter((s) => !s.detached).length;
  $('[data-act="move-window"]').hidden = litScreens < 2;
  paintScreenBtn(screenOff); // singular/plural según cuántas quedan con señal
  $('#screens-sec').hidden = list.length < 2;
  $('#screens').innerHTML = list.map((s) =>
    `<button class="tile${s.off ? ' on' : ''}" data-screen="${esc(s.id)}" data-off="${s.off ? 1 : 0}">${icon(s.off ? 'sun' : 'moon')}` +
    `<span>${esc(s.name)}<small>${s.off ? 'Apagada' : 'Encendida'}</small></span></button>`,
  ).join('');
  paintBrightness(list);
}

// ---------------------------------------------------------------- brillo y contraste

// drag: se está arrastrando un control · picking: hay una lista de modos abierta
// busy: controles con un cambio viajando · next: último valor pendiente
const bri = { drag: false, picking: false, busy: new Set(), next: new Map(), html: '' };
const PICTURE = [['brightness', 'sun', 'Brillo'], ['contrast', 'contrast', 'Contraste']];

/** Lista de modos de color del monitor. Si el modo activo no está entre los declarados, se agrega para poder mostrarlo. */
function modeSelect(s) {
  if (!s.colorModes?.length) return '';
  const modes = s.colorMode == null || s.colorModes.some((m) => m.code === s.colorMode)
    ? s.colorModes
    : [{ code: s.colorMode, name: 'Modo actual' }, ...s.colorModes];
  return `<label class="vol mode">${icon('drop')}<select data-mode="${esc(s.id)}" aria-label="Modo de color de ${esc(s.name)}">` +
    (s.colorMode == null ? '<option value="" selected disabled>Modo de color</option>' : '') +
    modes.map((m) => `<option value="${m.code}"${m.code === s.colorMode ? ' selected' : ''}>${esc(m.name)}</option>`).join('') +
    '</select></label>';
}

/**
 * Imagen de cada pantalla encendida: brillo, contraste y modo de color si el monitor los informa (DDC/CI),
 * y el interruptor de HDR si lo soporta.
 */
function paintBrightness(list) {
  if (bri.drag || bri.picking || bri.busy.size) return; // no pisar el control mientras se usa
  const hasSliders = (s) => PICTURE.some(([f]) => s[f] != null);
  const rows = list.filter((s) => !s.off && (hasSliders(s) || s.hdr != null || s.colorModes?.length));
  $('#bri-sec').hidden = !rows.length;
  const html = rows.map((s) =>
    `<div class="bri-row"><div class="bri-head"><span class="bri-name">${esc(s.name)}` +
    (s.pictureLock && hasSliders(s) ? `<small>${esc(s.pictureLock)}: el monitor suele bloquear brillo y contraste</small>` : '') + '</span>' +
    (s.hdr != null
      ? `<button class="switch" role="switch" aria-checked="${s.hdr}" data-hdr="${esc(s.id)}" aria-label="HDR de ${esc(s.name)}"><span>HDR</span><i></i></button>`
      : '') + '</div>' +
    PICTURE.filter(([f]) => s[f] != null).map(([f, ic, label]) =>
      `<label class="vol">${icon(ic)}<input type="range" min="0" max="100" step="1" value="${s[f]}" ` +
      `data-bri="${esc(s.id)}" data-feature="${f}" aria-label="${label} de ${esc(s.name)}"><output>${s[f]}</output></label>`,
    ).join('') + modeSelect(s) + '</div>',
  ).join('');
  if (html === bri.html) return; // sin cambios: no se rearma (cada 3 s llega el estado)
  bri.html = html;
  $('#brightness').innerHTML = html;
}

/** Hablarle al monitor tarda ~150 ms: va un cambio por vez y, de los que quedan esperando, solo el último. */
async function sendPicture(id, feature, value) {
  const key = feature + ' ' + id;
  bri.next.set(key, value);
  if (bri.busy.has(key)) return;
  bri.busy.add(key);
  try {
    while (bri.next.has(key)) {
      const v = bri.next.get(key);
      bri.next.delete(key);
      await api(`/api/screens/${encodeURIComponent(id)}/${feature}/${v}`, 'POST');
    }
  } catch (err) {
    bri.next.delete(key);
    toast(err.message);
  } finally {
    bri.busy.delete(key);
    bri.html = ''; // el próximo estado redibuja con el valor real del monitor
    if (!bri.drag && !bri.busy.size) refreshScreens();
  }
}

/** HDR: el monitor queda en negro uno o dos segundos mientras cambia de modo. */
$('#brightness').addEventListener('click', async (e) => {
  const b = e.target.closest('[data-hdr]');
  if (!b || b.disabled) return;
  haptic();
  const on = b.getAttribute('aria-checked') !== 'true';
  const key = 'hdr ' + b.dataset.hdr;
  b.disabled = true;
  b.setAttribute('aria-checked', on);
  bri.busy.add(key); // que el refresco de cada 3 s no redibuje a mitad del cambio
  let screens;
  try {
    screens = (await api(`/api/screens/${encodeURIComponent(b.dataset.hdr)}/hdr_${on ? 'on' : 'off'}`, 'POST')).screens;
    toast(on ? 'HDR activado' : 'HDR desactivado');
  } catch (err) {
    screens = err.data?.screens;
    toast(err.message);
  }
  bri.busy.delete(key);
  bri.html = '';
  if (screens) paintScreens(screens); else refreshScreens();
});

/** Modo de color: el monitor tarda uno o dos segundos en cambiar, y con el modo cambian brillo y contraste. */
$('#brightness').addEventListener('focusin', (e) => { if (e.target.matches('[data-mode]')) bri.picking = true; });
$('#brightness').addEventListener('focusout', (e) => { if (e.target.matches('[data-mode]')) bri.picking = false; });
$('#brightness').addEventListener('change', async (e) => {
  const el = e.target.closest('[data-mode]');
  if (!el || el.value === '') return;
  haptic();
  const key = 'mode ' + el.dataset.mode;
  const name = el.selectedOptions[0]?.textContent;
  bri.picking = false;
  bri.busy.add(key);
  el.disabled = true;
  let screens;
  try {
    screens = (await api(`/api/screens/${encodeURIComponent(el.dataset.mode)}/colormode/${el.value}`, 'POST')).screens;
    toast('Modo: ' + name);
  } catch (err) {
    screens = err.data?.screens;
    toast(err.message);
  }
  bri.busy.delete(key);
  bri.html = '';
  if (screens) paintScreens(screens); else refreshScreens();
});

$('#brightness').addEventListener('input', (e) => {
  const el = e.target.closest('[data-bri]');
  if (!el) return;
  bri.drag = true;
  el.nextElementSibling.textContent = el.value;
  sendPicture(el.dataset.bri, el.dataset.feature, +el.value);
});
$('#brightness').addEventListener('change', (e) => {
  const el = e.target.closest('[data-bri]');
  if (!el) return;
  bri.drag = false;
  haptic();
  sendPicture(el.dataset.bri, el.dataset.feature, +el.value);
});

$('#screens').addEventListener('click', async (e) => {
  const b = e.target.closest('[data-screen]');
  if (!b || b.disabled) return;
  haptic();
  const on = b.dataset.off === '1';
  b.disabled = true;
  try {
    const r = await api(`/api/screens/${encodeURIComponent(b.dataset.screen)}/${on ? 'on' : 'off'}`, 'POST');
    paintScreenBtn(r.screenOff);
    paintScreens(r.screens);
    toast(on ? 'Pantalla encendida' : 'Pantalla apagada');
  } catch (err) {
    if (err.data?.screens) { paintScreenBtn(err.data.screenOff); paintScreens(err.data.screens); } else b.disabled = false;
    toast(err.message);
  }
});

/** Detecta cambios de pantallas hechos desde Windows (por ejemplo, con Win+P). */
async function refreshScreens() {
  try {
    const r = await api('/api/screens');
    paintScreenBtn(r.screenOff);
    paintScreens(r.screens);
  } catch { /* sin conexión */ }
}

// ---------------------------------------------------------------- apps

const esc = (t) => String(t).replace(/[&<>"']/g, (c) => `&#${c.charCodeAt(0)};`);

const appsBox = $('#apps');
const favoritesBox = $('#app-favorites');
const favoriteApps = new Set();
let availableApps = [];
let renderedApps = '', renderedFavorites = '';
try {
  const saved = JSON.parse(store.get('favorites', '[]'));
  if (Array.isArray(saved)) saved.filter((id) => typeof id === 'string').forEach((id) => favoriteApps.add(id));
} catch { /* preferencias anteriores dañadas */ }

function paintApps(apps) {
  availableApps = apps;
  const html = apps.map((a) => `
    <div class="app-card">
      <button class="tile app" data-app="${esc(a.id)}">${icon(a.icon)}<span>${esc(a.name)}${a.detail ? `<small>${esc(a.detail)}</small>` : ''}</span></button>
      <button class="icon app-pin" data-pin="${esc(a.id)}" aria-label="Favorito: ${esc(a.name)}" aria-pressed="${favoriteApps.has(a.id)}">${icon('star')}</button>
    </div>`).join('');
  if (renderedApps !== html) {
    appsBox.innerHTML = html;
    renderedApps = html;
  }
  paintFavorites();
}

function paintFavorites() {
  const apps = [...favoriteApps].map((id) => availableApps.find((app) => app.id === id)).filter(Boolean);
  favoritesBox.hidden = apps.length === 0;
  const html = apps.map((a) => `<button data-app="${esc(a.id)}">${icon(a.icon)}<span>${esc(a.name)}</span></button>`).join('');
  if (renderedFavorites !== html) {
    favoritesBox.innerHTML = html;
    renderedFavorites = html;
  }
}

async function openApp(e) {
  const b = e.target.closest('[data-app]');
  if (!b) return;
  haptic();
  try {
    await api('/api/apps/' + encodeURIComponent(b.dataset.app), 'POST');
    toast('Abriendo ' + b.querySelector('span').firstChild.textContent + '…');
  } catch (err) { toast('No se pudo abrir: ' + err.message); }
}
appsBox.addEventListener('click', openApp);
favoritesBox.addEventListener('click', openApp);
appsBox.addEventListener('click', (e) => {
  const b = e.target.closest('[data-pin]');
  if (!b) return;
  haptic();
  const id = b.dataset.pin;
  if (!favoriteApps.delete(id)) favoriteApps.add(id);
  store.set('favorites', JSON.stringify([...favoriteApps]));
  b.setAttribute('aria-pressed', favoriteApps.has(id));
  renderedApps = '';
  paintFavorites();
});

/** Abre en el navegador de la PC el enlace copiado en el iPhone (un link de Safari, de WhatsApp…). */
$('#open-link').addEventListener('click', async () => {
  haptic();
  let text;
  try { text = await navigator.clipboard.readText(); } catch { return toast('No se pudo leer el portapapeles del iPhone'); }
  let url = text?.match(/https?:\/\/[^\s<>"']+/i)?.[0];
  if (!url && /^\s*(www\.)?[\w-]+(\.[\w-]+)+(\/\S*)?\s*$/i.test(text || '')) url = 'https://' + text.trim();
  if (!url) return toast('No hay un enlace copiado en el iPhone');
  try {
    await api('/api/open', 'POST', { url });
    toast('Abriendo ' + new URL(url).hostname.replace(/^www\./, '') + ' en la PC');
  } catch (err) { toast('No se pudo abrir: ' + err.message); }
});

// ---------------------------------------------------------------- selector de ventanas

const windowPicker = $('#windows');
const windowSearch = $('#windows-search');
const windowRefresh = $('#windows-refresh');
const windowStatus = $('#windows-status');
const windowList = $('#windows-list');
const picker = { windows: [], monitors: [], request: 0, busy: false, message: '' };
const searchable = (text) => text.normalize('NFD').replace(/\p{M}/gu, '').toLowerCase();

function paintWindowPicker() {
  const query = searchable(windowSearch.value.trim());
  const matches = picker.windows.filter((w) => searchable(w.title).includes(query));
  windowRefresh.disabled = picker.busy;
  windowStatus.textContent = picker.message || (matches.length ? '' : query ? 'No hay coincidencias.' : 'No hay ventanas abiertas.');
  windowStatus.hidden = !windowStatus.textContent;
  const disabled = picker.busy ? 'disabled' : '';
  windowList.innerHTML = matches.map((w) => {
    const mon = picker.monitors.find((m) => m.name === w.monitor);
    const detail = [mon && `Pantalla ${mon.index + 1}${mon.primary ? ' (principal)' : ''}`,
      w.active ? 'Activa' : w.minimized ? 'Minimizada' : ''].filter(Boolean).join(' · ');
    const move = picker.monitors.length > 1 ? `<button class="icon window-move" data-window-action="move" ${disabled}
      aria-label="Mover ${esc(w.title)} a otra pantalla" title="Mover a otra pantalla">${icon('window-move')}</button>` : '';
    return `<div class="window-row${w.active ? ' current' : ''}" data-window-id="${esc(w.id)}">
      <button class="window-focus" data-window-action="focus" ${disabled}>${icon('app')}<span><b>${esc(w.title)}</b><small>${detail}</small></span></button>
      ${move}
    </div>`;
  }).join('');
}

async function loadWindows() {
  const request = ++picker.request;
  picker.busy = true;
  picker.message = 'Buscando ventanas…';
  paintWindowPicker();
  try {
    const data = await api('/api/windows');
    if (!windowPicker.open || request !== picker.request) return;
    picker.windows = data.windows;
    picker.monitors = data.monitors;
    picker.message = '';
  } catch {
    if (!windowPicker.open || request !== picker.request) return;
    picker.windows = [];
    picker.message = 'No se pudieron leer las ventanas. Tocá Actualizar para reintentar.';
  }
  picker.busy = false;
  paintWindowPicker();
}

$$('[data-window-picker]').forEach((b) => b.addEventListener('click', () => {
  haptic();
  windowSearch.value = '';
  picker.windows = [];
  windowPicker.showModal();
  loadWindows();
}));
windowSearch.addEventListener('input', paintWindowPicker);
windowRefresh.addEventListener('click', loadWindows);
windowList.addEventListener('click', async (e) => {
  const button = e.target.closest('[data-window-action]');
  if (!button || picker.busy) return;
  const id = button.closest('[data-window-id]').dataset.windowId;
  const action = button.dataset.windowAction;
  const request = picker.request;
  haptic();
  picker.busy = true;
  picker.message = action === 'move' ? 'Moviendo ventana…' : 'Activando ventana…';
  paintWindowPicker();
  try {
    const result = await api(`/api/windows/${encodeURIComponent(id)}/${action}`, 'POST');
    if (!windowPicker.open || request !== picker.request) return;
    const target = result.monitors.find((m) => m.name === result.monitor);
    if (S.tab === 'scr' && target) selectStreamMonitor(target.index, result.monitors);
    windowPicker.close();
    if (action === 'move') toast(target ? `Ventana movida a Pantalla ${target.index + 1}` : 'Ventana movida');
  } catch (err) {
    if (!windowPicker.open || request !== picker.request) return;
    picker.busy = false;
    picker.message = err.message;
    paintWindowPicker();
  }
});

// ---------------------------------------------------------------- pantalla remota

const PRESETS = [
  { n: 'Rápido', w: 960, q: 50 },
  { n: 'HD', w: 1280, q: 60 },
  { n: 'Nítido', w: 1920, q: 72 },
];
let sws = null, monIdx = +store.get('mon', 0), monitors = [];
const canvas = $('#screen'), ctx2d = canvas.getContext('2d', { alpha: false });
const stage = $('#stage');
const view = { s: 1, x: 0, y: 0, fitS: 1 };

function streamSettings() {
  const p = PRESETS[S.preset] || PRESETS[1];
  return { mon: monIdx, w: p.w, q: p.q };
}

function startStream() {
  if (sws || !S.token || !wsReady || document.hidden) return;
  const s = new WebSocket(WS_BASE + '/stream?t=' + encodeURIComponent(S.token));
  s.binaryType = 'blob';
  sws = s;
  $('#scr-msg').hidden = false;
  s.onopen = () => { s.send(JSON.stringify(streamSettings())); s.send('n'); };
  s.onmessage = async (ev) => {
    if (sws !== s) return;
    if (typeof ev.data === 'string') {
      const m = JSON.parse(ev.data);
      if (m.t === 'meta') { monitors = m.monitors; monIdx = m.mon; paintScrBar(); }
      return;
    }
    try {
      const bmp = await createImageBitmap(ev.data);
      if (sws !== s) { bmp.close(); return; }
      if (canvas.width !== bmp.width || canvas.height !== bmp.height) {
        canvas.width = bmp.width; canvas.height = bmp.height;
        canvas.style.width = bmp.width + 'px'; canvas.style.height = bmp.height + 'px';
        fit();
      }
      ctx2d.drawImage(bmp, 0, 0);
      bmp.close();
      $('#scr-msg').hidden = true;
    } catch { /* frame corrupto */ }
    if (sws === s && s.readyState === 1) s.send('n');
  };
  s.onclose = () => {
    if (sws !== s) return;
    sws = null;
    if (S.tab === 'scr') setTimeout(startStream, 1000);
  };
}

function stopStream() {
  if (!sws) return;
  const s = sws; sws = null; s.onclose = null; s.close();
}

function applyView() {
  canvas.style.transform = `translate(${view.x}px, ${view.y}px) scale(${view.s})`;
}

function clampView() {
  const W = stage.clientWidth, H = stage.clientHeight;
  const cw = canvas.width * view.s, ch = canvas.height * view.s;
  view.x = cw <= W ? (W - cw) / 2 : Math.min(0, Math.max(W - cw, view.x));
  view.y = ch <= H ? (H - ch) / 2 : Math.min(0, Math.max(H - ch, view.y));
}

function fit() {
  if (!canvas.width) return;
  const W = stage.clientWidth, H = stage.clientHeight;
  view.fitS = view.s = Math.min(W / canvas.width, H / canvas.height);
  clampView(); applyView();
}
window.addEventListener('resize', () => setTimeout(fit, 120));

function paintScrBar() {
  $('#scr-mode').innerHTML = scrMode === 'direct' ? icon('touch') + '<span>Toque</span>' : icon('cursor') + '<span>Trackpad</span>';
  $('#scr-wheel').classList.toggle('on', wheelMode);
  $('#scr-mon').innerHTML = icon('monitor') + `<span>${monIdx + 1}${monitors.length > 1 ? '/' + monitors.length : ''}</span>`;
  $('#scr-q').innerHTML = icon('hd') + `<span>${(PRESETS[S.preset] || PRESETS[1]).n}</span>`;
}

let scrMode = store.get('scrmode', 'direct'), wheelMode = false;
$('#scr-mode').onclick = () => {
  scrMode = scrMode === 'direct' ? 'pad' : 'direct'; store.set('scrmode', scrMode); haptic(); paintScrBar();
  toast(scrMode === 'direct' ? 'Toque: tocá donde quieras hacer clic' : 'Trackpad: deslizá para mover el cursor');
};
$('#scr-wheel').onclick = () => {
  wheelMode = !wheelMode; haptic(); paintScrBar();
  if (wheelMode) toast('Rueda: deslizá un dedo para hacer scroll');
};
function selectStreamMonitor(index, screens = monitors) {
  monitors = screens;
  if (monIdx !== index) {
    monIdx = index;
    store.set('mon', monIdx);
    // Descartar los frames pendientes de la pantalla anterior antes de aceptar nuevos toques.
    stopStream();
    ctx2d.clearRect(0, 0, canvas.width, canvas.height);
    startStream();
  }
  paintScrBar();
}
$('#scr-mon').onclick = () => {
  if (monitors.length < 2) return toast('Hay un solo monitor');
  haptic(); selectStreamMonitor((monIdx + 1) % monitors.length);
};
$('#scr-q').onclick = () => {
  S.preset = (S.preset + 1) % PRESETS.length; store.set('preset', S.preset);
  sws?.send(JSON.stringify(streamSettings())); haptic(); paintScrBar();
};
$('#scr-fit').onclick = () => { haptic(); fit(); };
$('#scr-back').onclick = () => {
  setTab(previousTab);
  tabButtons.find((b) => b.dataset.tab === previousTab).focus();
};
$('#scr-kbd').onclick = () => { haptic(); setScrKbd($('#scr-kbd-panel').hidden); };

/** Captura a resolución completa del monitor que se está viendo, para guardarla o compartirla. */
let shot = null;
$('#scr-shot').onclick = async () => {
  haptic();
  const b = $('#scr-shot');
  if (b.disabled) return;
  b.disabled = true;
  try {
    const r = await fetch('/api/screenshot?mon=' + monIdx, { headers: { Authorization: 'Bearer ' + S.token }, cache: 'no-store' });
    if (!r.ok) throw new Error((await r.json().catch(() => null))?.error || 'HTTP ' + r.status);
    const blob = await r.blob();
    const d = new Date(), p = (n) => String(n).padStart(2, '0');
    const name = `PC ${d.getFullYear()}-${p(d.getMonth() + 1)}-${p(d.getDate())} ${p(d.getHours())}.${p(d.getMinutes())}.${p(d.getSeconds())}.jpg`;
    if (shot) URL.revokeObjectURL(shot.url);
    shot = { url: URL.createObjectURL(blob), file: new File([blob], name, { type: 'image/jpeg' }) };
    const img = new Image();
    img.id = 'shot-img'; img.alt = 'Captura de la pantalla de la PC'; img.src = shot.url;
    $('#shot-box').replaceChildren(img);
    $('#shot-share').hidden = !(navigator.canShare && navigator.canShare({ files: [shot.file] }));
    $('#shot').showModal();
  } catch (err) { toast('No se pudo capturar: ' + err.message); }
  b.disabled = false;
};
$('#shot-share').onclick = async () => {
  haptic();
  try { await navigator.share({ files: [shot.file] }); } catch { /* cancelado */ }
};
$('#shot').addEventListener('close', () => { $('#shot-box').replaceChildren(); if (shot) { URL.revokeObjectURL(shot.url); shot = null; } });
paintScrBar();

/** Posición normalizada (0–1) dentro de la pantalla remota para un punto del iPhone. */
function toRemote(x, y) {
  const r = canvas.getBoundingClientRect();
  return { x: Math.min(1, Math.max(0, (x - r.left) / r.width)), y: Math.min(1, Math.max(0, (y - r.top) / r.height)) };
}

// Gestos sobre la pantalla: 2 dedos = zoom/desplazar la vista. 1 dedo depende del modo.
{
  let g = null;
  const dist = (a, b) => Math.hypot(a.clientX - b.clientX, a.clientY - b.clientY);
  const mid = (a, b) => ({ x: (a.clientX + b.clientX) / 2, y: (a.clientY + b.clientY) / 2 });

  stage.addEventListener('touchstart', (e) => {
    e.preventDefault();
    if (!$('#scr-msg').hidden) return;
    const t = e.touches;
    if (t.length >= 2) {
      if (g && g.drag) click('left', 'up');
      if (g) clearTimeout(g.lp);
      const m = mid(t[0], t[1]);
      g = { mode: 'pinch', d0: dist(t[0], t[1]), s0: view.s, m0: m, x0: view.x, y0: view.y, moved: 99 };
      return;
    }
    if (g) return;
    const p = { x: t[0].clientX, y: t[0].clientY };
    g = { mode: 'one', start: p, last: p, t0: performance.now(), moved: 0, drag: false, lp: 0 };
    if (scrMode === 'direct') {
      const r = toRemote(p.x, p.y);
      if (wheelMode) absMove(r.x, r.y);
      // Mantener = clic derecho
      g.lp = setTimeout(() => {
        if (g && g.mode === 'one' && g.moved < 10 && !wheelMode) {
          g.done = true; haptic(); absMove(r.x, r.y); flush(); click('right');
        }
      }, 500);
    } else {
      g.lp = setTimeout(() => {
        if (g && g.mode === 'one' && g.moved < 10) { g.drag = true; haptic(); click('left', 'down'); }
      }, 450);
    }
  }, { passive: false });

  stage.addEventListener('touchmove', (e) => {
    e.preventDefault();
    if (!g) return;
    const t = e.touches;
    if (g.mode === 'pinch') {
      if (t.length < 2) return;
      const m = mid(t[0], t[1]);
      const s = Math.min(Math.max(g.s0 * dist(t[0], t[1]) / g.d0, view.fitS), view.fitS * 6);
      // Mantener fijo el punto bajo los dedos
      const r = stage.getBoundingClientRect();
      const ix = (g.m0.x - r.left - g.x0) / g.s0, iy = (g.m0.y - r.top - g.y0) / g.s0;
      view.s = s;
      view.x = m.x - r.left - ix * s;
      view.y = m.y - r.top - iy * s;
      clampView(); applyView();
      return;
    }
    const p = { x: t[0].clientX, y: t[0].clientY };
    const dx = p.x - g.last.x, dy = p.y - g.last.y;
    g.last = p;
    g.moved += Math.hypot(dx, dy);
    if (g.moved > 10) clearTimeout(g.lp);
    if (g.done) return;
    if (wheelMode) { addScroll(dx, dy); return; }
    if (scrMode === 'direct') {
      if (g.moved < 10) return;
      if (!g.drag) {
        const r0 = toRemote(g.start.x, g.start.y);
        absMove(r0.x, r0.y); flush(); click('left', 'down'); g.drag = true;
      }
      const r = toRemote(p.x, p.y); absMove(r.x, r.y);
    } else {
      // Trackpad sobre la imagen: el movimiento se escala al tamaño real de la pantalla remota
      const mon = monitors[monIdx];
      const k = mon ? mon.w / (canvas.width * view.s) : 1;
      pend.dx += dx * k * Math.max(1, S.sens * 0.7); pend.dy += dy * k * Math.max(1, S.sens * 0.7); queueFlush();
    }
  }, { passive: false });

  const end = (e) => {
    e.preventDefault();
    if (!g) return;
    if (e.touches.length > 0) return;
    clearTimeout(g.lp);
    if (g.mode === 'one' && !g.done) {
      const dur = performance.now() - g.t0;
      if (g.drag) { flush(); click('left', 'up'); }
      else if (g.moved < 10 && dur < 350 && !wheelMode) {
        haptic();
        if (scrMode === 'direct') { const r = toRemote(g.start.x, g.start.y); absMove(r.x, r.y); flush(); }
        click('left');
      }
    }
    g = null;
  };
  stage.addEventListener('touchend', end, { passive: false });
  stage.addEventListener('touchcancel', end, { passive: false });

  // Mouse (pruebas desde una PC): clic = clic en ese punto
  stage.addEventListener('click', (e) => {
    if (!$('#scr-msg').hidden) return;
    const r = toRemote(e.clientX, e.clientY); absMove(r.x, r.y); flush(); click('left');
  });
}

// ---------------------------------------------------------------- sonando ahora

const clock = (sec) => {
  sec = Math.max(0, Math.floor(sec || 0));
  const h = Math.floor(sec / 3600), m = Math.floor((sec % 3600) / 60), s = String(sec % 60).padStart(2, '0');
  return h ? `${h}:${String(m).padStart(2, '0')}:${s}` : `${m}:${s}`;
};

// base: posición informada por la PC y cuándo llegó, para que la barra avance sola entre refrescos
const np = { info: null, base: 0, at: 0, seeking: false, art: '' };
const npPos = $('#np-pos');

function npPosition() {
  const i = np.info;
  if (!i || i.position == null) return 0;
  return Math.min(i.duration || 0, np.base + (i.playing ? (performance.now() - np.at) / 1000 : 0));
}

function paintNowTime() {
  const i = np.info;
  if (!i || i.duration == null || np.seeking) return;
  const p = npPosition();
  npPos.value = Math.round(p);
  $('#np-cur').textContent = clock(p);
  npPos.style.setProperty('--p', (100 * p / (i.duration || 1)).toFixed(2) + '%');
}

/** Título, artista, carátula y posición de lo que suena en la PC (Spotify, YouTube…). */
function paintNow(i) {
  np.info = i;
  $('#np').hidden = !i;
  const play = $('#np-play');
  play.innerHTML = icon(!i ? 'playpause' : i.playing ? 'pause' : 'play1');
  play.setAttribute('aria-label', !i ? 'Reproducir o pausar' : i.playing ? 'Pausar' : 'Reproducir');
  $('#np-seek').hidden = !i || i.duration == null;
  if (!i) return;
  $('#np-title').textContent = i.title;
  $('#np-sub').textContent = [i.artist, i.app].filter(Boolean).join(' · ');
  if (i.art !== np.art) {
    np.art = i.art || '';
    $('#np-art').innerHTML = i.art
      ? `<img alt="" src="/api/media/art/${encodeURIComponent(i.art)}?t=${encodeURIComponent(S.token)}">`
      : icon('music');
  }
  if (!np.seeking && i.position != null) { np.base = i.position; np.at = performance.now(); }
  npPos.max = Math.max(1, Math.round(i.duration || 1));
  npPos.disabled = !i.canSeek;
  $('#np-dur').textContent = clock(i.duration);
  paintNowTime();
}

npPos.addEventListener('input', () => {
  np.seeking = true;
  $('#np-cur').textContent = clock(+npPos.value);
  npPos.style.setProperty('--p', (100 * npPos.value / (npPos.max || 1)).toFixed(2) + '%');
});
npPos.addEventListener('change', async () => {
  haptic();
  const to = +npPos.value;
  try {
    await api('/api/media/seek', 'POST', { s: to });
    np.base = to; np.at = performance.now();
  } catch (err) { toast(err.message); }
  np.seeking = false;
  setTimeout(refreshMedia, 700);
});

// Después de reproducir, pausar o pasar de tema, el estado se actualiza enseguida
$('.transport').addEventListener('click', (e) => {
  if (!e.target.closest('button')) return;
  setTimeout(refreshMedia, 450);
  setTimeout(refreshMedia, 1500);
});

// ---------------------------------------------------------------- temporizador y estado de la PC

const TIMER_WHAT = { sleep: 'Se suspende en', shutdown: 'Se apaga en', hibernate: 'Hiberna en', monitor_off: 'Pantallas se apagan en' };
const timer = { action: null, endsAt: 0 };
let timerAction = store.get('taction', 'sleep');

function paintTimerAction() {
  $$('[data-taction]').forEach((b) => b.setAttribute('aria-checked', b.dataset.taction === timerAction));
}
paintTimerAction();

function paintTimer(t) {
  timer.action = t?.action || null;
  timer.endsAt = timer.action ? Date.now() + t.remaining * 1000 : 0;
  $('#timer-set').hidden = !!timer.action;
  $('#timer-run').hidden = !timer.action;
  if (timer.action) $('#timer-what').textContent = TIMER_WHAT[timer.action] || 'Termina en';
  paintTimerLeft();
}

function paintTimerLeft() {
  if (!timer.action) return;
  const left = Math.max(0, Math.round((timer.endsAt - Date.now()) / 1000));
  $('#timer-left').textContent = clock(left);
}

// Un solo reloj de 1 s para la cuenta regresiva y la barra del tema, solo con su pestaña a la vista
let tickT = 0;
function tickTimers() {
  clearInterval(tickT);
  if (S.tab === 'power' || S.tab === 'media') tickT = setInterval(() => { paintTimerLeft(); paintNowTime(); }, 500);
}

$('#timer-action').addEventListener('click', (e) => {
  const b = e.target.closest('[data-taction]');
  if (!b) return;
  haptic();
  timerAction = b.dataset.taction; store.set('taction', timerAction);
  paintTimerAction();
});

async function startTimer(minutes, action = timerAction) {
  try {
    const r = await api('/api/timer', 'POST', { action, minutes });
    paintTimer(r.timer);
    const h = Math.floor(minutes / 60), m = minutes % 60;
    toast((TIMER_WHAT[action] || 'Termina en') + ' ' + [h && h + ' h', m && m + ' min'].filter(Boolean).join(' '));
  } catch (err) { toast('Error: ' + err.message); }
}

$('#timer-mins').addEventListener('click', (e) => {
  const b = e.target.closest('[data-min]');
  if (!b) return;
  haptic();
  startTimer(+b.dataset.min);
});
$('#timer-more').onclick = () => {
  haptic();
  const left = Math.max(0, (timer.endsAt - Date.now()) / 60000);
  startTimer(Math.ceil(left) + 15, timer.action);
};
$('#timer-stop').onclick = async () => {
  haptic();
  try { paintTimer((await api('/api/timer', 'DELETE')).timer); toast('Temporizador cancelado'); }
  catch (err) { toast('Error: ' + err.message); }
};

function since(sec) {
  const d = Math.floor(sec / 86400), h = Math.floor((sec % 86400) / 3600), m = Math.floor((sec % 3600) / 60);
  return d ? `${d} d ${h} h` : h ? `${h} h ${m} min` : `${m} min`;
}

const meter = (label, pct, detail) => {
  const level = pct >= 90 ? ' hot' : pct >= 70 ? ' warm' : '';
  return `<div class="meter${level}"><div class="meter-top"><span>${label}</span><span>${detail}</span></div>` +
    `<div class="bar" role="meter" aria-label="${label}" aria-valuemin="0" aria-valuemax="100" aria-valuenow="${pct}"><i style="width:${pct}%"></i></div></div>`;
};

function paintStats(s) {
  $('#stats-sec').hidden = !s;
  if (!s) return;
  $('#stats').innerHTML =
    meter('Procesador', s.cpu, s.cpu + ' %') +
    meter('Memoria', s.ram, `${s.ramUsedGb.toLocaleString('es')} de ${s.ramTotalGb.toLocaleString('es')} GB`) +
    meter('Disco del sistema', s.disk, `${s.diskFreeGb.toLocaleString('es')} GB libres`) +
    `<p class="hint">Encendida hace ${since(s.uptime)}</p>`;
}

async function refreshSystem() {
  try {
    const r = await api('/api/system');
    paintStats(r.stats);
    paintTimer(r.timer);
  } catch { /* sin conexión */ }
}

// ---------------------------------------------------------------- volumen

let volDragging = false, volSendT = 0, volMuted = false;
const volEl = $('#vol');

function paintVol(v) {
  volMuted = v.muted;
  if (!volDragging) volEl.value = v.level;
  $('#vol-v').textContent = v.muted ? '—' : v.level;
  const m = $('#mute');
  m.innerHTML = icon(v.muted ? 'mute' : 'vol');
  m.classList.toggle('muted', v.muted);
  m.setAttribute('aria-label', v.muted ? 'Quitar silencio' : 'Silenciar');
  volEl.style.background = '';
}

async function refreshVol() {
  if (!wsReady || volDragging) return;
  try { paintVol(await api('/api/volume')); } catch { /* sin audio */ }
}

// ---------------------------------------------------------------- salida de sonido y Bluetooth

const OUT_ICON = { headphones: 'headphones', speaker: 'vol', digital: 'digital', display: 'monitor' };
let mediaBusy = 0, outputsHtml = '';

/** Lista de salidas como la de Windows: la activa queda marcada; tocar otra la elige. */
function paintOutputs(list) {
  if (mediaBusy) return; // hay un cambio viajando: no pisar lo que se tocó
  $('#out-sec').hidden = list.length < 2;
  const html = list.map((o) =>
    `<button class="tile${o.current ? ' on' : ''}" data-out="${esc(o.id)}" aria-pressed="${o.current}">${icon(OUT_ICON[o.kind] || 'vol')}` +
    `<span>${esc(o.name)}${o.detail ? `<small>${esc(o.detail)}</small>` : ''}</span>${o.current ? icon('check') : ''}</button>`,
  ).join('');
  if (html === outputsHtml) return;
  outputsHtml = html;
  $('#outputs').innerHTML = html;
}

function paintBt(on) {
  if (mediaBusy) return;
  $('#bt-sec').hidden = on == null; // la PC no tiene Bluetooth
  $('#bt').setAttribute('aria-checked', !!on);
  $('#bt-state').textContent = on ? 'Encendido' : 'Apagado';
}

let btDevicesHtml = '';

/** Dispositivos de audio Bluetooth emparejados (AirPods, parlantes): tocar uno lo conecta o lo desconecta. */
function paintBtDevices(list, btOn) {
  if (mediaBusy) return;
  const html = !btOn ? '' : list.map((d) =>
    `<button class="tile${d.connected ? ' on' : ''}" data-btdev="${esc(d.name)}" aria-pressed="${d.connected}">${icon('headphones')}` +
    `<span>${esc(d.name)}<small>${d.connected ? 'Conectado · tocá para desconectar' : 'Tocá para conectar'}</small></span>` +
    `${d.connected ? icon('check') : ''}</button>`,
  ).join('');
  if (html === btDevicesHtml) return;
  btDevicesHtml = html;
  $('#bt-devices').innerHTML = html;
}

function paintMedia(m) {
  if ('now' in m) paintNow(m.now);
  if (m.volume && !volDragging) paintVol(m.volume);
  if (m.outputs) paintOutputs(m.outputs);
  if ('bluetooth' in m) paintBt(m.bluetooth);
  if (m.btDevices) paintBtDevices(m.btDevices, m.bluetooth);
}

/** Estado de la pestaña Multimedia: volumen, salidas y Bluetooth en un solo pedido. */
async function refreshMedia() {
  if (!wsReady) return;
  try { paintMedia(await api('/api/media')); } catch { /* sin conexión */ }
}

$('#bt-devices').addEventListener('click', async (e) => {
  const b = e.target.closest('[data-btdev]');
  if (!b || mediaBusy) return;
  haptic();
  const name = b.dataset.btdev, connect = b.getAttribute('aria-pressed') !== 'true';
  b.disabled = true;
  b.querySelector('small').textContent = connect ? 'Conectando…' : 'Desconectando…';
  mediaBusy++;
  let r;
  try {
    r = await api('/api/bluetooth/device', 'POST', { name, connect });
    toast(connect ? name + ' conectado' : name + ' desconectado');
  } catch (err) { r = err.data; toast(err.message, 3500); }
  mediaBusy--;
  btDevicesHtml = '';
  if (r) paintMedia(r); else refreshMedia();
  setTimeout(refreshMedia, 2000); // Windows tarda un momento en pasar el sonido a la salida nueva
});

$('#outputs').addEventListener('click', async (e) => {
  const b = e.target.closest('[data-out]');
  if (!b || mediaBusy || b.getAttribute('aria-pressed') === 'true') return;
  haptic();
  const name = b.querySelector('span').firstChild.textContent;
  mediaBusy++;
  let r;
  try { r = await api('/api/audio/output', 'POST', { id: b.dataset.out }); toast('Sonido en ' + name); }
  catch (err) { r = err.data; toast(err.message); }
  mediaBusy--;
  if (r?.outputs) { paintOutputs(r.outputs); if (r.volume) paintVol(r.volume); } else refreshMedia();
});

$('#bt').addEventListener('click', async () => {
  const b = $('#bt');
  if (mediaBusy) return;
  haptic();
  const on = b.getAttribute('aria-checked') !== 'true';
  b.setAttribute('aria-checked', on);
  b.disabled = true;
  mediaBusy++;
  let r;
  try { r = await api('/api/bluetooth/' + (on ? 'on' : 'off'), 'POST'); toast(on ? 'Bluetooth encendido' : 'Bluetooth apagado'); }
  catch (err) { r = err.data; toast(err.message); }
  mediaBusy--;
  b.disabled = false;
  if (r && 'bluetooth' in r) paintBt(r.bluetooth); else refreshMedia();
  setTimeout(refreshMedia, 2500); // los auriculares Bluetooth aparecen o se van de la lista de salidas
});

volEl.addEventListener('input', () => {
  volDragging = true;
  $('#vol-v').textContent = volEl.value;
  // Se manda como mucho cada 60 ms mientras se arrastra
  if (!volSendT) volSendT = setTimeout(() => { volSendT = 0; send({ t: 'vol', v: +volEl.value }); }, 60);
});
volEl.addEventListener('change', () => {
  send({ t: 'vol', v: +volEl.value });
  volDragging = false; haptic();
  setTimeout(refreshVol, 250);
});
$('#mute').addEventListener('click', () => {
  haptic(); send({ t: 'mute', m: !volMuted });
  setTimeout(refreshVol, 200);
});

// ---------------------------------------------------------------- portapapeles

$('#clip-send').addEventListener('click', async () => {
  haptic();
  try {
    const text = await navigator.clipboard.readText();
    if (!text) return toast('El portapapeles del iPhone está vacío');
    await api('/api/clipboard', 'POST', { text });
    pressKey('v', ['ctrl']);
    toast('Pegado en la PC');
  } catch { toast('No se pudo leer el portapapeles del iPhone'); }
});

$('#clip-get').addEventListener('click', () => {
  haptic();
  // Safari exige escribir en el portapapeles dentro del toque: se le pasa una promesa.
  const textP = api('/api/clipboard').then((j) => j.text || '');
  const done = (t) => toast(t ? 'Copiado al iPhone' : 'El portapapeles de la PC está vacío');
  if (window.ClipboardItem && navigator.clipboard.write) {
    const blob = textP.then((t) => new Blob([t], { type: 'text/plain' }));
    navigator.clipboard.write([new ClipboardItem({ 'text/plain': blob })])
      .then(() => textP.then(done))
      .catch(() => toast('No se pudo copiar al iPhone'));
  } else {
    textP.then((t) => navigator.clipboard.writeText(t).then(() => done(t)))
      .catch(() => toast('No se pudo copiar al iPhone'));
  }
});

// ---------------------------------------------------------------- pantalla del iPhone activa en "Pantalla"

let wakeLock = null;
async function keepAwake(on) {
  try {
    if (on && !wakeLock && navigator.wakeLock && !document.hidden) {
      wakeLock = await navigator.wakeLock.request('screen');
      wakeLock.addEventListener('release', () => (wakeLock = null));
    } else if (!on && wakeLock) { await wakeLock.release(); wakeLock = null; }
  } catch { /* sin soporte */ }
}

// ---------------------------------------------------------------- ajustes

const dlg = $('#settings');
$('#open-settings').onclick = () => {
  $('#sens').value = S.sens; $('#sens-v').textContent = S.sens.toFixed(1);
  $('#scrollsp').value = S.scroll; $('#scroll-v').textContent = S.scroll.toFixed(1);
  $('#natural').checked = S.natural;
  $('#haptics').checked = S.haptics;
  $('#shortcut').value = S.shortcut;
  dlg.showModal();
};
$('#sens').oninput = (e) => { S.sens = +e.target.value; store.set('sens', S.sens); $('#sens-v').textContent = S.sens.toFixed(1); };
$('#scrollsp').oninput = (e) => { S.scroll = +e.target.value; store.set('scroll', S.scroll); $('#scroll-v').textContent = S.scroll.toFixed(1); };
$('#natural').onchange = (e) => { S.natural = e.target.checked; store.set('natural', S.natural ? '1' : '0'); };
$('#haptics').onchange = (e) => { S.haptics = e.target.checked; store.set('haptics', S.haptics ? '1' : '0'); };
$('#shortcut').onchange = (e) => { S.shortcut = e.target.value.trim() || 'Encender PC'; store.set('shortcut', S.shortcut); };
$('#unpair').onclick = () => { dlg.close(); unpair(); };

// ---------------------------------------------------------------- ciclo de vida

document.addEventListener('visibilitychange', () => {
  if (document.hidden) { stopStream(); return; }
  if (!ws) scheduleCheck(0);
  else if (S.tab === 'scr') { startStream(); keepAwake(true); }
});
window.addEventListener('pageshow', () => { if (!ws) scheduleCheck(0); });

if ('serviceWorker' in navigator && location.protocol === 'https:') {
  navigator.serviceWorker.register('sw.js').catch(() => { /* sin modo offline */ });
}

placeKbd(false);
setTab('pad');
show(S.token ? 'main' : 'off');
check();
