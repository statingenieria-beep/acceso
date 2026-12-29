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
  if (r.status === 429) throw new Error('Demasiados intentos. Espera un minuto.');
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
  for (const v of ['vista-panel', 'vista-registro', 'vista-cuenta']) $(v).hidden = true;
  $('selector').hidden = true;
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
  $('vista-cuenta').hidden = true;
  $('quien').textContent = yo.nombre;
  $('nombre-edificio').textContent = yo.edificio;
  $('enlace-aviso').href = '/privacidad/aviso.html?edificio=' + encodeURIComponent(yo.edificio);
  // "Mi cuenta" siempre visible: el dueño vuelve a sus edificios (y crea otros) aunque solo le quede uno o haya
  // entrado con el usuario del programa. Sin sesión de cuenta, lleva al ingreso con el correo.
  $('ir-cuenta').hidden = false;
  pintarYo(yo);
  await cargarAccesos();
  await cargarResumen();
  const activa = document.querySelector('.pestanas button.activa');
  await cargadores[activa ? activa.dataset.p : 'visitas']();
  iniciarActualizacion();
}

// Un administrador de varios edificios (o varias porterías) elige cuál ver.
async function cargarAccesos() {
  const accesos = await api('GET', '/accesos');
  const sel = $('edificio-sel');
  sel.replaceChildren();
  const porEdificio = {};
  for (const a of accesos) porEdificio[a.edificioId] = (porEdificio[a.edificioId] || 0) + 1;
  for (const a of accesos) {
    const o = el('option', porEdificio[a.edificioId] > 1 ? `${a.edificio} · ${a.puesto}` : a.edificio);
    o.value = a.puestoId;
    o.selected = a.actual;
    sel.append(o);
  }
  $('selector').hidden = accesos.length < 2;
}

$('edificio-sel').addEventListener('change', () => intentar(async () => {
  try {
    await api('POST', '/elegir', { puestoId: $('edificio-sel').value });
  } finally {
    directorio = [];
    cambios = [];
    await mostrarPanel();
  }
}));

function textoLicencia(l) {
  if (!l) return '';
  const vence = new Date(l.vence + 'T12:00:00');
  const dias = Math.round((vence - new Date()) / 86400000);
  const fecha = vence.toLocaleDateString('es-CO', { day: 'numeric', month: 'short', year: 'numeric' });
  if (l.estado !== 'activa') return ' · Licencia suspendida';
  return dias <= 30 ? ` · Licencia vence el ${fecha}` : ` · Licencia hasta ${fecha}`;
}

function pintarYo(yo) {
  $('sync').textContent = (yo.ultimaSync
    ? `Datos de ${yo.puesto} · actualizados ${cuando(yo.ultimaSync)}`
    : `Todavía no llegan datos de ${yo.puesto}`) + textoLicencia(yo.licencia);
  const aviso = $('d-aviso-version');
  aviso.hidden = yo.recibeCambios || !yo.ultimaSync;
  aviso.textContent = `El programa de ${yo.puesto} es una versión anterior` + (yo.programa ? ` (${yo.programa})` : '')
    + ' que no recibe cambios del panel. Actualiza el programa en ese PC para que se apliquen.';
}

// Cada minuto: contadores, hora de la última sincronización y estado de los cambios (si se ve el directorio).
let reloj = null;
function iniciarActualizacion() {
  if (reloj) return;
  reloj = setInterval(async () => {
    if (document.hidden || $('vista-panel').hidden) return;
    try {
      pintarYo(await api('GET', '/yo'));
      await cargarResumen();
      if (!$('p-directorio').hidden) {
        const nuevos = await api('GET', '/cambios');
        const cambio = JSON.stringify(nuevos.map((c) => [c.id, c.aplicado])) !== JSON.stringify(cambios.map((c) => [c.id, c.aplicado]));
        if (cambio) {
          // Algo se aplicó: el directorio también cambió. No se repinta si hay una ventana abierta.
          cambios = nuevos;
          pintarCambios();
          if (!document.querySelector('dialog[open]')) { directorio = await api('GET', '/directorio'); pintarDirectorio(); }
        }
      }
    } catch { /* se reintenta en el siguiente minuto */ }
  }, 60000);
}

$('form-login').addEventListener('submit', async (ev) => {
  ev.preventDefault();
  $('l-error').textContent = '';
  // Con @ es una cuenta de cliente (correo); sin @, el usuario administrador del programa.
  if ($('l-usuario').value.includes('@')) return entrarCuenta($('l-usuario').value, $('l-clave').value);
  try {
    await api('POST', '/sesion', { usuario: $('l-usuario').value, clave: $('l-clave').value });
    $('l-clave').value = '';
    await mostrarPanel();
  } catch (e) { $('l-error').textContent = e.message; }
});

$('ir-cuenta').addEventListener('click', async () => {
  try { await api('DELETE', '/sesion'); } catch { /* ya cerrada */ }
  $('ir-cuenta').hidden = true;
  try {
    await mostrarCuenta();
  } catch {
    mostrarLogin();
    $('l-usuario').value = '';
    $('l-error').textContent = 'Para ver tus edificios o crear uno nuevo, entra con el correo y la contraseña de tu cuenta.';
  }
});

$('salir').addEventListener('click', async () => {
  try { await api('DELETE', '/sesion'); } catch { /* ya cerrada */ }
  await cerrarCuenta();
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
  const q = new URLSearchParams({ texto: $('v-texto').value, dentro: $('v-dentro').checked, cedula: $('v-cedula').value, placa: $('v-placa').value });
  const lista = await api('GET', '/visitas?' + q);
  const ul = $('v-lista');
  ul.replaceChildren();
  for (const v of lista) {
    const li = el('li', null, v.prueba ? 'prueba' : '');
    const estado = el('div');
    estado.append(el('span', v.dentro ? 'Dentro' : 'Salió', 'etiqueta ' + (v.dentro ? 'verde' : '')));
    estado.append(el('span', v.dentro ? `entró ${cuando(v.ingreso)}` : `${cuando(v.ingreso)} – ${cuando(v.salida)}`));
    // Portería por la que entró y salió (PC o celular).
    const porterias = v.porteriaEntrada && v.porteriaSalida && v.porteriaEntrada !== v.porteriaSalida
      ? `entró por ${v.porteriaEntrada}, salió por ${v.porteriaSalida}`
      : v.porteriaEntrada ? `por ${v.porteriaEntrada}` : v.porteriaSalida ? `salió por ${v.porteriaSalida}` : '';
    if (porterias) estado.append(el('span', porterias, 'det'));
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
let cambios = [];

async function cargarDirectorio() {
  [directorio, cambios] = await Promise.all([api('GET', '/directorio'), api('GET', '/cambios')]);
  pintarDirectorio();
  pintarCambios();
}

function boton(texto, fn, clase = 'sec peq') {
  const b = el('button', texto, clase);
  b.type = 'button';
  b.addEventListener('click', () => intentar(fn));
  return b;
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
    const cab = el('div', null, 'cab');
    cab.append(el('strong', p.destino),
      boton('+ Contacto', () => abrirContacto(p)),
      boton('Editar', () => abrirDestino(p)),
      boton('Eliminar', () => eliminar('destinos', p.id,
        `¿Eliminar ${p.destino} con sus contactos? Si ya tiene visitas o correspondencia, se oculta y su historial se conserva para los reportes.`)));
    li.append(cab);
    const sub = el('ul', null, 'contactos');
    for (const c of p.contactos) {
      const fila = el('li');
      const avisos = [c.whatsapp && 'WhatsApp', c.avisoCorreo && 'correo'].filter(Boolean).join(' y ');
      fila.append(celda(c.nombre, `${c.tipo} · ${c.telefono}` + (c.correo ? ` · ${c.correo}` : '') + (avisos ? ` · avisos por ${avisos}` : '')),
        boton('Enlace de visitas', () => enlaceResidente(p, c)),
        boton('Editar', () => abrirContacto(p, c)),
        boton('Eliminar', () => eliminar('contactos', c.id,
          `¿Eliminar a ${c.nombre}? Si ya tiene visitas o correspondencia, se oculta y su historial se conserva para los reportes.`)));
      sub.append(fila);
    }
    if (p.contactos.length === 0) { const v = el('li'); v.append(el('span', 'Sin contactos.', 'gris')); sub.append(v); }
    li.append(sub);
    ul.append(li);
  }
  vacio(ul, directorio.length ? 'Sin resultados.' : 'Todavía no hay apartamentos ni oficinas.');
  $('d-conteo').textContent = `${n} destino(s)`;
}

// Enlace personal del residente para preautorizar visitas (se manda por WhatsApp).
let enlaceActual = null;
async function enlaceResidente(p, c, nuevo) {
  const r = await api('POST', `/contactos/${c.id}/enlace` + (nuevo ? '?nuevo=true' : ''));
  enlaceActual = { p, c };
  $('en-detalle').textContent = `${c.nombre} · ${p.destino}` + (nuevo ? ' · enlace nuevo (el anterior ya no sirve)' : '');
  $('en-mensaje').value = r.mensaje;
  $('en-copiar').textContent = 'Copiar';
  const wa = $('en-whatsapp');
  wa.href = r.whatsapp || ('https://wa.me/?text=' + encodeURIComponent(r.mensaje));
  if (!$('dlg-enlace').open) $('dlg-enlace').showModal();
}

$('en-nuevo').addEventListener('click', () => {
  if (!enlaceActual) return;
  if (!confirm('¿Cambiar el enlace de ' + enlaceActual.c.nombre + '? El enlace anterior dejará de servir y tendrás que enviarle el nuevo.')) return;
  intentar(() => enlaceResidente(enlaceActual.p, enlaceActual.c, true));
});

$('en-copiar').addEventListener('click', async () => {
  try { await navigator.clipboard.writeText($('en-mensaje').value); $('en-copiar').textContent = 'Copiado'; }
  catch { $('en-mensaje').select(); }
});

// ---------- Pases y no autorizados ----------

async function cargarSeguridad() {
  const [na, pases] = await Promise.all([api('GET', '/no-autorizados'), api('GET', '/pases')]);
  const ul = $('na-lista');
  ul.replaceChildren();
  for (const b of na.lista) {
    const li = el('li');
    li.append(el('span', b.tipo === 'placa' ? 'Placa' : 'Cédula', 'etiqueta rojo'),
      celda(`${b.valor}${b.nombre ? ' · ' + b.nombre : ''}`, `${b.motivo} · ${b.alcance} · ${b.agregadoPor}` +
        (b.intentos ? ` · ${b.intentos} intento(s), el último ${cuando(b.ultimoIntento)}` : '')),
      boton('Quitar', async () => {
        if (!window.confirm('¿Quitar de la lista de no autorizados?')) return;
        await api('POST', `/no-autorizados/${b.uid}/quitar`);
        await cargarSeguridad();
      }));
    ul.append(li);
  }
  vacio(ul, 'La lista está vacía.');
  const ui = $('na-intentos');
  ui.replaceChildren();
  for (const i of na.intentos) {
    const li = el('li');
    li.append(celda(`${i.valor}${i.nombre ? ' · ' + i.nombre : ''}`, `${cuando(i.fecha)} · ${i.porteria || 'portería'}${i.usuario ? ' · ' + i.usuario : ''} · ${i.motivo}`));
    ui.append(li);
  }
  vacio(ui, 'Nadie de la lista ha intentado entrar.');
  const up = $('pa-lista');
  up.replaceChildren();
  for (const p of pases) {
    const li = el('li');
    const color = p.estado === 'Vigente' || p.estado === 'Programado' ? 'verde' : p.estado === 'Cancelado' ? 'rojo' : 'gris';
    const f = (d) => new Date(d + 'T12:00:00').toLocaleDateString('es-CO', { day: 'numeric', month: 'short' });
    li.append(el('span', p.estado, 'etiqueta ' + color),
      celda(`${p.visitante} → ${p.destino}`, `Código ${p.codigo} · ${p.desde === p.hasta ? f(p.desde) : `${f(p.desde)} a ${f(p.hasta)}`}` +
        `${p.variasVeces ? ' · varias veces' : ''} · autorizó ${p.autorizadoPor}${p.usos ? ` · usado ${p.usos} vez/veces` : ''}`));
    up.append(li);
  }
  vacio(up, 'Todavía no hay pases.');
}

$('form-bloqueo').addEventListener('submit', (ev) => {
  ev.preventDefault();
  intentar(async () => {
    await api('POST', '/no-autorizados', { tipo: $('na-tipo').value, valor: $('na-valor').value, nombre: $('na-nombre').value, motivo: $('na-motivo').value });
    $('form-bloqueo').reset();
    await cargarSeguridad();
  });
});

let relojCambios = null;
const MOSTRAR_APLICADOS_MS = 60 * 1000;

function pintarCambios() {
  const ul = $('d-cambios-lista');
  ul.replaceChildren();
  clearTimeout(relojCambios);
  // Se muestran los pendientes y los que fallaron; los aplicados solo un minuto, como confirmación, y luego se quitan.
  let proximo = Infinity;
  for (const c of cambios) {
    if (c.aplicado && !c.error) {
      const queda = new Date(c.aplicado).getTime() + MOSTRAR_APLICADOS_MS - Date.now();
      if (queda <= 0) continue;
      proximo = Math.min(proximo, queda);
    }
    const li = el('li');
    const [txt, clase] = !c.aplicado ? ['Esperando a portería', 'ambar'] : c.error ? ['No se aplicó', 'rojo'] : ['Aplicado', 'verde'];
    li.append(el('span', txt, 'etiqueta ' + clase), el('span', c.descripcion),
      el('span', c.error ? c.error : `${c.usuario} · ${cuando(c.creado)}`, 'gris'));
    ul.append(li);
  }
  $('d-cambios').hidden = ul.children.length === 0;
  if (proximo !== Infinity) relojCambios = setTimeout(pintarCambios, proximo + 200);
}

async function enviarCambio(ruta, cuerpo) {
  await api('POST', ruta, cuerpo);
  await cargarDirectorio();
}

async function eliminar(tipo, id, pregunta) {
  if (!window.confirm(pregunta)) return;
  await enviarCambio(`/${tipo}/${id}/eliminar`);
}

// ---------- Formularios del directorio ----------

let editandoDestino = null;
let editandoContacto = null;

function abrirDestino(p) {
  editandoDestino = p || null;
  $('fd-titulo').textContent = p ? `Editar ${p.destino}` : 'Agregar apartamento u oficina';
  $('fd-tipo').value = String(p ? p.tipo : 1);
  $('fd-nombre').value = p ? p.nombre : '';
  $('fd-error').textContent = '';
  $('dlg-destino').showModal();
  $('fd-nombre').focus();
}

function abrirContacto(p, c) {
  editandoContacto = { destino: p, contacto: c || null };
  $('fc-titulo').textContent = c ? `Editar a ${c.nombre}` : 'Agregar contacto';
  $('fc-destino').textContent = p.destino;
  $('fc-tipo').value = String(c ? c.tipoId : 1);
  $('fc-nombre').value = c ? c.nombre : '';
  $('fc-telefono').value = c ? c.telefono : '';
  $('fc-correo').value = c && c.correo ? c.correo : '';
  $('fc-whatsapp').checked = c ? c.whatsapp : false;
  $('fc-aviso-correo').checked = c ? c.avisoCorreo : false;
  $('fc-error').textContent = '';
  $('dlg-contacto').showModal();
  $('fc-nombre').focus();
}

for (const b of document.querySelectorAll('[data-cerrar]')) b.addEventListener('click', () => b.closest('dialog').close());

async function guardarDialogo(ev, dialogo, error, fn) {
  ev.preventDefault();
  $(error).textContent = '';
  const enviar = $(dialogo).querySelector('button[type=submit]');
  enviar.disabled = true;
  try {
    await fn();
    $(dialogo).close();
  } catch (e) { $(error).textContent = e.message; } finally { enviar.disabled = false; }
}

$('form-destino').addEventListener('submit', (ev) => guardarDialogo(ev, 'dlg-destino', 'fd-error', () =>
  enviarCambio('/destinos', {
    id: editandoDestino ? editandoDestino.id : null,
    tipo: Number($('fd-tipo').value),
    nombre: $('fd-nombre').value,
  })));

$('form-contacto').addEventListener('submit', (ev) => guardarDialogo(ev, 'dlg-contacto', 'fc-error', () => {
  if ($('fc-aviso-correo').checked && !$('fc-correo').value.trim()) throw new Error('Para avisar por correo escribe el correo.');
  const { destino, contacto } = editandoContacto;
  return enviarCambio('/contactos', {
    id: contacto ? contacto.id : null,
    destinoId: destino.id,
    tipo: Number($('fc-tipo').value),
    nombre: $('fc-nombre').value,
    telefono: $('fc-telefono').value,
    correo: $('fc-correo').value,
    whatsapp: $('fc-whatsapp').checked,
    avisoCorreo: $('fc-aviso-correo').checked,
  });
}));

$('d-nuevo').addEventListener('click', () => abrirDestino());

// ---------- Cargar el directorio desde Excel ----------

let archivoImportar = null; // contenido ya revisado: se aplica exactamente lo que se vio en el resumen
let turnoImportar = 0; // descarta la respuesta de un archivo que ya se cambió por otro

$('d-importar').addEventListener('click', () => {
  $('im-archivo').value = '';
  limpiarImportacion();
  $('dlg-importar').showModal();
});

function limpiarImportacion() {
  turnoImportar++;
  archivoImportar = null;
  $('im-resumen').hidden = true;
  $('im-resumen').replaceChildren();
  $('im-error').textContent = '';
  $('im-aplicar').hidden = false;
  $('im-aplicar').disabled = true;
  $('im-aplicar').textContent = 'Aplicar cambios';
  $('im-cerrar').textContent = 'Cancelar';
}

async function enviarExcel(contenido, aplicar) {
  const r = await fetch(`${BASE}/directorio/importar?aplicar=${aplicar}`, {
    method: 'POST', credentials: 'same-origin', body: contenido,
    headers: { 'X-Stat': '1', 'Content-Type': 'application/octet-stream' },
  });
  if (r.status === 401) { $('dlg-importar').close(); mostrarLogin(); throw new Error('Inicia sesión.'); }
  const datos = await r.json().catch(() => ({}));
  if (!r.ok) throw new Error(datos.error || 'No se pudo leer el archivo.');
  return datos;
}

function detalleImportacion(titulo, lineas, abierto) {
  const MAX = 100;
  const d = el('details');
  d.open = abierto;
  d.append(el('summary', `${titulo} (${lineas.length})`));
  const ul = el('ul');
  for (const l of lineas.slice(0, MAX)) ul.append(el('li', l));
  if (lineas.length > MAX) ul.append(el('li', `… y ${lineas.length - MAX} más`, 'gris'));
  d.append(ul);
  return d;
}

function pintarImportacion(r) {
  const caja = $('im-resumen');
  caja.replaceChildren();
  if (r.aplicado) {
    caja.append(el('p', `Listo. Se agregaron ${r.destinosNuevos.length} apartamento(s) u oficina(s) y ${r.contactosNuevos.length} persona(s), y se actualizaron ${r.contactosActualizados.length}.`, 'aviso-ok'));
  } else if (r.errores.length) {
    caja.append(el('p', 'Todavía no se cargó nada. Corrige estas filas en el Excel, guárdalo y elígelo de nuevo.', 'aviso'),
      detalleImportacion('Filas por corregir', r.errores.map((e) => (e.fila ? `Fila ${e.fila}: ` : '') + e.mensaje), true));
  } else if (!r.tieneCambios) {
    caja.append(el('p', 'El archivo no tiene cambios: todo lo que trae ya está en el directorio.', 'aviso-ok'));
  } else {
    if (r.destinosNuevos.length) caja.append(detalleImportacion('Apartamentos y oficinas nuevos', r.destinosNuevos, false));
    if (r.contactosNuevos.length) caja.append(detalleImportacion('Personas nuevas', r.contactosNuevos, true));
    if (r.contactosActualizados.length) caja.append(detalleImportacion('Personas que se actualizan', r.contactosActualizados, true));
    if (r.sinCambios) caja.append(el('p', `${r.sinCambios} persona(s) quedan igual.`, 'gris'));
  }
  caja.hidden = false;
}

$('im-archivo').addEventListener('change', async () => {
  const f = $('im-archivo').files[0];
  limpiarImportacion();
  if (!f) return;
  const turno = turnoImportar;
  try {
    if (!f.name.toLowerCase().endsWith('.xlsx')) throw new Error('Elige un archivo .xlsx, guardado desde la plantilla.');
    if (f.size > 4 * 1024 * 1024) throw new Error('El Excel supera 4 MB. Usa la plantilla y deja solo los datos del directorio.');
    $('im-resumen').replaceChildren(el('p', 'Revisando el archivo…', 'gris'));
    $('im-resumen').hidden = false;
    const contenido = await f.arrayBuffer();
    const r = await enviarExcel(contenido, false);
    if (turno !== turnoImportar) return;
    pintarImportacion(r);
    if (!r.errores.length && r.tieneCambios) { archivoImportar = contenido; $('im-aplicar').disabled = false; }
  } catch (e) {
    if (turno !== turnoImportar) return;
    $('im-resumen').hidden = true;
    $('im-error').textContent = e.message;
  } finally {
    // Permite elegir otra vez el mismo archivo después de corregirlo.
    if (turno === turnoImportar && !archivoImportar) $('im-archivo').value = '';
  }
});

$('form-importar').addEventListener('submit', async (ev) => {
  ev.preventDefault();
  if (!archivoImportar) return;
  const turno = turnoImportar;
  $('im-error').textContent = '';
  $('im-aplicar').disabled = true;
  $('im-archivo').disabled = true;
  $('im-aplicar').textContent = 'Cargando…';
  try {
    const r = await enviarExcel(archivoImportar, true);
    if (turno === turnoImportar) {
      pintarImportacion(r);
      archivoImportar = null;
      $('im-archivo').value = '';
      $('im-aplicar').hidden = r.aplicado;
      $('im-aplicar').textContent = 'Aplicar cambios';
      if (r.aplicado) $('im-cerrar').textContent = 'Cerrar';
    }
    await intentar(cargarDirectorio);
  } catch (e) {
    if (turno !== turnoImportar) return;
    $('im-error').textContent = e.message;
    $('im-aplicar').textContent = 'Aplicar cambios';
    $('im-aplicar').disabled = false;
  } finally { $('im-archivo').disabled = false; }
});

// ---------- Usuarios ----------

let usuarios = [];
let editandoUsuario = null;
let usuarioClave = null;

async function cargarUsuarios() {
  usuarios = await api('GET', '/usuarios');
  const ul = $('u-lista');
  ul.replaceChildren();
  for (const u of usuarios) {
    const li = el('li', null, u.activo ? '' : 'inactivo');
    const estado = el('div');
    estado.append(el('span', u.activo ? 'Activo' : 'Desactivado', 'etiqueta ' + (u.activo ? 'verde' : '')));
    const acciones = el('div', null, 'acciones');
    acciones.append(boton('Editar', () => abrirUsuario(u)), boton('Contraseña', () => abrirClave(u)));
    if (!u.yo) {
      acciones.append(u.activo
        ? boton('Desactivar', async () => {
          if (!window.confirm(`¿Desactivar a ${u.nombre}? Ya no podrá entrar al programa ni a la app.`)) return;
          await api('POST', `/usuarios/${u.id}/desactivar`);
          await cargarUsuarios();
        })
        : boton('Reactivar', async () => { await api('POST', `/usuarios/${u.id}/reactivar`); await cargarUsuarios(); }));
      acciones.append(boton('Eliminar', async () => {
        if (!window.confirm(`¿Eliminar a ${u.nombre} (${u.usuario})? Ya no podrá entrar al programa ni a la app.`)) return;
        const r = await api('POST', `/usuarios/${u.id}/eliminar`);
        if (!r.borrado) window.alert('Listo. Como ya hizo registros, se conserva su nombre en el historial de visitas y correspondencia, pero ya no aparece en la lista ni puede entrar.');
        await cargarUsuarios();
      }));
    }
    li.append(celda(u.nombre + (u.yo ? ' (tú)' : ''), u.usuario), celda(u.rol === 'Administrador' ? 'Administrador' : 'Vigilante', ''), estado, acciones);
    ul.append(li);
  }
  vacio(ul, 'Todavía no hay usuarios.');
}

function abrirUsuario(u) {
  editandoUsuario = u || null;
  $('fu-titulo').textContent = u ? `Editar a ${u.nombre}` : 'Crear usuario';
  $('fu-usuario').value = u ? u.usuario : '';
  $('fu-usuario').disabled = !!u;
  $('fu-nombre').value = u ? u.nombre : '';
  $('fu-rol').value = u ? u.rol : 'Vigilante';
  $('fu-bloque-clave').hidden = !!u;
  $('fu-clave').required = !u;
  $('fu-clave').value = '';
  $('fu-error').textContent = '';
  $('dlg-usuario').showModal();
  (u ? $('fu-nombre') : $('fu-usuario')).focus();
}

function abrirClave(u) {
  usuarioClave = u;
  $('fk-quien').textContent = `${u.nombre} (${u.usuario})`;
  $('fk-clave').value = '';
  $('fk-error').textContent = '';
  $('dlg-clave').showModal();
  $('fk-clave').focus();
}

$('form-usuario').addEventListener('submit', (ev) => guardarDialogo(ev, 'dlg-usuario', 'fu-error', async () => {
  const datos = { usuario: $('fu-usuario').value, nombre: $('fu-nombre').value, rol: $('fu-rol').value };
  if (editandoUsuario) await api('PUT', `/usuarios/${editandoUsuario.id}`, datos);
  else await api('POST', '/usuarios', { ...datos, clave: $('fu-clave').value });
  await cargarUsuarios();
}));

$('form-clave').addEventListener('submit', (ev) => guardarDialogo(ev, 'dlg-clave', 'fk-error', async () => {
  await api('POST', `/usuarios/${usuarioClave.id}/clave`, { clave: $('fk-clave').value });
}));

$('u-nuevo').addEventListener('click', () => abrirUsuario());

// ---------- Pestañas y filtros ----------

// ---------- Métricas ----------

const MESES = ['ene', 'feb', 'mar', 'abr', 'may', 'jun', 'jul', 'ago', 'sep', 'oct', 'nov', 'dic'];

async function cargarMetricas() {
  const datos = (await api('GET', '/metricas?meses=12')).reverse(); // del más antiguo al actual
  const series = [
    ['ingresos', 'Ingresos de personas', 's1'], ['ingresosConVehiculo', 'Con vehículo', 's2'],
    ['paquetesRecibidos', 'Paquetes recibidos', 's3'], ['paquetesEntregados', 'Paquetes entregados', 's4'],
  ];
  const graficas = $('m-graficas');
  graficas.replaceChildren();
  for (const [clave, titulo, color] of series) {
    const max = Math.max(1, ...datos.map(d => d[clave]));
    const caja = el('div', null, 'grafica');
    const actual = datos[datos.length - 1][clave];
    caja.append(el('div', titulo, 'gris'), el('strong', String(actual)), el('div', 'este mes', 'gris peq'));
    const barras = el('div', null, 'barras');
    for (const d of datos) {
      const b = el('div', null, 'col-mes ' + (d[clave] ? color : 'cero'));
      b.style.height = (d[clave] ? Math.max(4, Math.round(d[clave] / max * 100)) : 3) + '%';
      b.title = `${MESES[d.mes - 1]} ${d.anio}: ${d[clave]}`;
      barras.append(b);
    }
    caja.append(barras);
    graficas.append(caja);
  }
  const tbody = $('m-tabla');
  tbody.replaceChildren();
  for (const d of [...datos].reverse()) {
    const tr = el('tr');
    tr.append(el('td', `${MESES[d.mes - 1]} ${d.anio}`), el('td', String(d.ingresos)), el('td', String(d.ingresosConVehiculo)),
      el('td', String(d.paquetesRecibidos)), el('td', String(d.paquetesEntregados)));
    tbody.append(tr);
  }
}

const cargadores = { visitas: cargarVisitas, correspondencia: cargarCorrespondencia, directorio: cargarDirectorio, usuarios: cargarUsuarios, seguridad: cargarSeguridad, metricas: cargarMetricas, reportes: async () => {} };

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
$('v-cedula').addEventListener('input', demorado(cargarVisitas));
$('v-placa').addEventListener('input', demorado(cargarVisitas));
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

// Al abrir: si ya hay sesión del programa, directo al panel; si hay sesión de cuenta, a la cuenta.
api('GET', '/yo').then(() => mostrarPanel()).catch(() => mostrarCuentaSiHay());
