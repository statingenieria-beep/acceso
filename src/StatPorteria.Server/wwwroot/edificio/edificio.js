'use strict';
// Panel del administrador del edificio. Todo el texto se inserta con textContent (nunca HTML).

const $ = (id) => document.getElementById(id);
const BASE = '/api/edificio';

async function api(metodo, ruta, cuerpo) {
  const opciones = { method: metodo, headers: { 'X-Stat': '1' }, credentials: 'same-origin' };
  if (cuerpo !== undefined) {
    opciones.headers['Content-Type'] = 'application/json';
    opciones.body = JSON.stringify(cuerpo);
  }
  const r = await fetch(BASE + ruta, opciones);
  if (r.status === 401 && ruta !== '/sesion') { mostrarLogin(); throw new Error('Inicia sesión.'); }
  if (r.status === 204) return null;
  const datos = await r.json().catch(() => ({}));
  if (!r.ok) throw new Error(datos.error || 'No se pudo completar la operación.');
  return datos;
}

function el(tag, texto, clase) {
  const e = document.createElement(tag);
  if (texto !== undefined && texto !== null) e.textContent = texto;
  if (clase) e.className = clase;
  return e;
}

/** Celda de dos líneas: principal en negrita y detalle en gris. */
function celda(principal, detalle) {
  const d = el('div');
  d.append(el('strong', principal || '—'));
  if (detalle) d.append(el('span', detalle));
  return d;
}

function cuando(iso) {
  if (!iso) return '';
  const f = new Date(iso);
  const hoy = new Date();
  const hora = f.toLocaleTimeString('es-CO', { hour: '2-digit', minute: '2-digit' });
  if (f.toDateString() === hoy.toDateString()) return hora;
  return f.toLocaleDateString('es-CO', { day: '2-digit', month: 'short' }) + ' ' + hora;
}

function error(msg) { $('error-general').textContent = msg || ''; }

async function intentar(fn) {
  error('');
  try { await fn(); } catch (e) { error(e.message); }
}

function vacio(lista, texto) {
  if (lista.children.length === 0) { const li = el('li'); li.append(el('span', texto, 'gris')); lista.append(li); }
}

// ---------- Sesión ----------

function mostrarLogin() {
  $('vista-panel').hidden = true;
  $('sesion').hidden = true;
  $('vista-login').hidden = false;
  $('l-usuario').focus();
}

async function mostrarPanel() {
  const yo = await api('GET', '/yo');
  $('vista-login').hidden = true;
  $('vista-panel').hidden = false;
  $('sesion').hidden = false;
  $('quien').textContent = yo.nombre;
  $('nombre-edificio').textContent = yo.edificio;
  $('sync').textContent = yo.ultimaSync
    ? `Datos de ${yo.puesto} · actualizados ${cuando(yo.ultimaSync)}`
    : `Todavía no llegan datos de ${yo.puesto}`;
  await cargarResumen();
  await cargarVisitas();
}

$('form-login').addEventListener('submit', async (ev) => {
  ev.preventDefault();
  $('l-error').textContent = '';
  try {
    await api('POST', '/sesion', { usuario: $('l-usuario').value, clave: $('l-clave').value });
    $('l-clave').value = '';
    await mostrarPanel();
  } catch (e) { $('l-error').textContent = e.message; }
});

$('salir').addEventListener('click', async () => {
  try { await api('DELETE', '/sesion'); } catch { /* ya cerrada */ }
  mostrarLogin();
});

// ---------- Datos ----------

async function cargarResumen() {
  const r = await api('GET', '/resumen');
  $('c-dentro').textContent = r.dentro;
  $('c-hoy').textContent = r.ingresosHoy;
  $('c-pend').textContent = r.pendientes;
}

async function cargarVisitas() {
  const q = new URLSearchParams({ texto: $('v-texto').value, dentro: $('v-dentro').checked });
  const lista = await api('GET', '/visitas?' + q);
  const ul = $('v-lista');
  ul.replaceChildren();
  for (const v of lista) {
    const li = el('li', null, v.prueba ? 'prueba' : '');
    const estado = el('div');
    estado.append(el('span', v.dentro ? 'Dentro' : 'Salió', 'etiqueta ' + (v.dentro ? 'verde' : '')));
    estado.append(el('span', v.dentro ? `entró ${cuando(v.ingreso)}` : `${cuando(v.ingreso)} – ${cuando(v.salida)}`));
    li.append(
      celda(v.visitante + (v.prueba ? ' (prueba)' : ''), [v.cedula, v.placa && 'placa ' + v.placa].filter(Boolean).join(' · ')),
      celda(v.destino, v.visitado ? 'Visita a ' + v.visitado : ''),
      estado,
      celda(v.autorizo, v.registro ? 'registró ' + v.registro : ''));
    ul.append(li);
  }
  vacio(ul, 'No hay visitas con ese filtro.');
  $('v-conteo').textContent = `${lista.length} visita(s)`;
}

async function cargarCorrespondencia() {
  const q = new URLSearchParams({ texto: $('e-texto').value, pendientes: $('e-pend').checked });
  const lista = await api('GET', '/correspondencia?' + q);
  const ul = $('e-lista');
  ul.replaceChildren();
  for (const e of lista) {
    const li = el('li', null, e.prueba ? 'prueba' : '');
    const estado = el('div');
    const clase = e.estado === 'Entregado' ? 'verde' : e.estado === 'Avisado' ? '' : 'ambar';
    estado.append(el('span', e.estado, 'etiqueta ' + clase));
    estado.append(el('span', e.entregado ? `a ${e.entregadoA}, ${cuando(e.entregado)}`
      : e.ultimoAviso ? `por ${e.canal}, ${cuando(e.ultimoAviso)}` : 'sin aviso'));
    li.append(
      celda(e.destino, e.destinatario),
      celda(e.descripcion + (e.prueba ? ' (prueba)' : ''), [e.remitente, e.guia && 'guía ' + e.guia].filter(Boolean).join(' · ')),
      celda('Recibido ' + cuando(e.recibido), e.recibidoPor ? 'por ' + e.recibidoPor : ''),
      estado);
    ul.append(li);
  }
  vacio(ul, 'No hay correspondencia con ese filtro.');
  $('e-conteo').textContent = `${lista.length} envío(s)`;
}

let directorio = [];

async function cargarDirectorio() {
  directorio = await api('GET', '/directorio');
  pintarDirectorio();
}

function pintarDirectorio() {
  const t = $('d-texto').value.trim().toLowerCase();
  const ul = $('d-lista');
  ul.replaceChildren();
  let n = 0;
  for (const p of directorio) {
    const coincide = !t || p.destino.toLowerCase().includes(t) || p.contactos.some((c) => c.nombre.toLowerCase().includes(t));
    if (!coincide) continue;
    n++;
    const li = el('li');
    li.append(celda(p.destino, `${p.contactos.length} contacto(s)`));
    for (const c of p.contactos) {
      const avisos = [c.whatsapp && 'WhatsApp', c.avisoCorreo && 'correo'].filter(Boolean).join(' y ');
      li.append(celda(c.nombre, `${c.tipo} · ${c.telefono}` + (avisos ? ` · avisos por ${avisos}` : '')));
    }
    ul.append(li);
  }
  vacio(ul, 'Sin resultados.');
  $('d-conteo').textContent = `${n} destino(s)`;
}

// ---------- Pestañas y filtros ----------

const cargadores = { visitas: cargarVisitas, correspondencia: cargarCorrespondencia, directorio: cargarDirectorio, reportes: async () => {} };

for (const b of document.querySelectorAll('.pestanas button')) {
  b.addEventListener('click', () => intentar(async () => {
    for (const o of document.querySelectorAll('.pestanas button')) o.classList.toggle('activa', o === b);
    for (const p of Object.keys(cargadores)) $('p-' + p).hidden = p !== b.dataset.p;
    await cargadores[b.dataset.p]();
  }));
}

function demorado(fn) {
  let t;
  return () => { clearTimeout(t); t = setTimeout(() => intentar(fn), 300); };
}
$('v-texto').addEventListener('input', demorado(cargarVisitas));
$('v-dentro').addEventListener('change', () => intentar(cargarVisitas));
$('e-texto').addEventListener('input', demorado(cargarCorrespondencia));
$('e-pend').addEventListener('change', () => intentar(cargarCorrespondencia));
$('d-texto').addEventListener('input', pintarDirectorio);

const hoy = new Date();
$('r-mes').value = `${hoy.getFullYear()}-${String(hoy.getMonth() + 1).padStart(2, '0')}`;
$('form-reporte').addEventListener('submit', (ev) => {
  ev.preventDefault();
  intentar(async () => {
    const [anio, mes] = $('r-mes').value.split('-');
    const q = new URLSearchParams({ anio, mes: String(Number(mes)), pruebas: $('r-pruebas').checked });
    const r = await fetch(`${BASE}/reporte?${q}`, { credentials: 'same-origin' });
    if (r.status === 401) { mostrarLogin(); return; }
    if (!r.ok) { const d = await r.json().catch(() => ({})); throw new Error(d.error || 'No se pudo generar el reporte.'); }
    const blob = await r.blob();
    const a = document.createElement('a');
    a.href = URL.createObjectURL(blob);
    a.download = `STAT-Porteria-${anio}-${mes}.xlsx`;
    document.body.append(a);
    a.click();
    a.remove();
    setTimeout(() => URL.revokeObjectURL(a.href), 1000);
  });
});

// Al abrir: si ya hay sesión, directo al panel.
api('GET', '/yo').then(() => mostrarPanel()).catch(() => mostrarLogin());
