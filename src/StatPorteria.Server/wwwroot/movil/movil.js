'use strict';
// App del celular (porterías sin PC o con PC: en ese caso es una portería aparte). Todo el texto se inserta con textContent (nunca HTML).

const $ = (id) => document.getElementById(id);
let directorio = [];
let rol = '';
let pantalla = '';

async function api(metodo, ruta, cuerpo) {
  const opciones = { method: metodo, headers: { 'X-Stat': '1' }, credentials: 'same-origin' };
  if (cuerpo !== undefined) {
    opciones.headers['Content-Type'] = 'application/json';
    opciones.body = JSON.stringify(cuerpo);
  }
  let r;
  try { r = await fetch('/api/movil' + ruta, opciones); } catch { throw new Error('Sin conexión a internet. Revisa los datos o el wifi e intenta de nuevo.'); }
  if (r.status === 204) return null;
  const datos = await r.json().catch(() => ({}));
  if (r.status === 401 && ruta.startsWith('/p/')) { await arrancar(); throw new Error(datos.error || 'Inicia sesión.'); }
  if (r.status === 429) throw new Error('Demasiados intentos. Espera un minuto.');
  if (!r.ok) { const e = new Error(datos.error || 'No se pudo completar la operación.'); e.datos = datos; throw e; }
  return datos;
}

function el(tag, texto, clase) {
  const e = document.createElement(tag);
  if (texto !== undefined && texto !== null) e.textContent = texto;
  if (clase) e.className = clase;
  return e;
}

function hora(iso) {
  if (!iso) return '';
  const f = new Date(iso);
  const h = f.toLocaleTimeString('es-CO', { hour: 'numeric', minute: '2-digit' });
  return f.toDateString() === new Date().toDateString() ? h : f.toLocaleDateString('es-CO', { day: 'numeric', month: 'short' }) + ' ' + h;
}

function error(msg) { $('error').textContent = msg || ''; $('error').hidden = !msg; if (msg) window.scrollTo(0, 0); }

function listo(msg) {
  const d = el('div', msg, 'ok');
  document.body.append(d);
  setTimeout(() => d.remove(), 2500);
}

async function intentar(fn, boton) {
  error('');
  if (boton) boton.disabled = true;
  try { await fn(); } catch (e) { error(e.message); } finally { if (boton) boton.disabled = false; }
}

// ---------- Navegación ----------

const cargadores = {
  inicio: cargarInicio, visitantes: cargarVisitantes, paquetes: cargarPaquetes, ingreso: prepararIngreso,
  recibir: prepararRecibir, usuarios: cargarUsuarios, enlace: prepararEnlace, mas: async () => {},
};

async function ir(nombre) {
  pantalla = nombre;
  for (const v of document.querySelectorAll('.vista')) v.hidden = v.id !== 'v-' + nombre;
  const menu = { ingreso: 'visitantes', recibir: 'paquetes', usuarios: 'mas', enlace: 'mas' }[nombre] || nombre;
  for (const b of document.querySelectorAll('#menu button')) b.classList.toggle('activa', b.dataset.ir === menu);
  window.scrollTo(0, 0);
  error('');
  if (cargadores[nombre]) await intentar(cargadores[nombre]);
}

document.addEventListener('click', (ev) => {
  const b = ev.target.closest('[data-ir]');
  if (b) { ev.preventDefault(); ir(b.dataset.ir); }
  const cerrar = ev.target.closest('[data-cerrar]');
  if (cerrar) cerrar.closest('dialog').close();
});

function sesionVisible(conSesion) {
  $('menu').hidden = !conSesion;
  $('b-mas').hidden = true;
}

// ---------- Arranque: activar, entrar o inicio ----------

async function arrancar() {
  const estado = await api('GET', '/estado');
  if (!estado.celular) {
    sesionVisible(false);
    $('b-edificio').textContent = 'Celular sin activar';
    for (const v of document.querySelectorAll('.vista')) v.hidden = v.id !== 'v-activar';
    return;
  }
  $('b-edificio').textContent = `${estado.celular.edificio} · ${estado.celular.nombre}`;
  if (!estado.usuario) {
    sesionVisible(false);
    $('e-celular').textContent = `${estado.celular.edificio} · ${estado.celular.nombre}`;
    for (const v of document.querySelectorAll('.vista')) v.hidden = v.id !== 'v-entrar';
    return;
  }
  rol = estado.usuario.rol;
  $('m-nombre').textContent = estado.usuario.nombre;
  $('m-rol').textContent = `${rol === 'Administrador' ? 'Administrador' : 'Vigilante / portería'} · usuario ${estado.usuario.usuario}`;
  $('m-usuarios').hidden = rol !== 'Administrador';
  if (estado.usuario.debeCambiar) { mostrarClave(true); return; }
  sesionVisible(true);
  await ir(pantalla && !['activar', 'entrar', 'clave'].includes(pantalla) ? pantalla : 'inicio');
}

function mostrarClave(obligatorio) {
  sesionVisible(!obligatorio);
  $('c-motivo').textContent = obligatorio
    ? 'Es tu primera vez o te asignaron una contraseña temporal. Crea una propia para continuar.'
    : 'Escribe tu contraseña actual y la nueva.';
  for (const v of document.querySelectorAll('.vista')) v.hidden = v.id !== 'v-clave';
}

$('f-activar').addEventListener('submit', (ev) => {
  ev.preventDefault();
  intentar(async () => {
    const cuerpo = { codigo: $('a-codigo').value, nombre: $('a-nombre').value };
    if (!$('a-admin').hidden) {
      if ($('a-clave').value !== $('a-repetir').value) throw new Error('Las contraseñas no coinciden.');
      cuerpo.admin = { usuario: $('a-usuario').value, nombre: $('a-nombre-admin').value, clave: $('a-clave').value };
    }
    try {
      await api('POST', '/activar', cuerpo);
    } catch (e) {
      if (e.datos && e.datos.necesitaAdministrador) {
        $('a-admin').hidden = false;
        for (const id of ['a-usuario', 'a-nombre-admin', 'a-clave', 'a-repetir']) $(id).required = true;
        $('a-usuario').focus();
        return;
      }
      throw e;
    }
    if (!$('a-admin').hidden) {
      // Quien creó el administrador entra de una vez.
      await api('POST', '/sesion', { usuario: $('a-usuario').value, clave: $('a-clave').value });
    }
    ev.target.reset();
    listo('Celular activado');
    await arrancar();
  }, ev.submitter);
});

$('f-entrar').addEventListener('submit', (ev) => {
  ev.preventDefault();
  intentar(async () => {
    await api('POST', '/sesion', { usuario: $('e-usuario').value, clave: $('e-clave').value });
    $('e-clave').value = '';
    pantalla = 'inicio';
    await arrancar();
  }, ev.submitter);
});

$('f-clave').addEventListener('submit', (ev) => {
  ev.preventDefault();
  intentar(async () => {
    if ($('c-nueva').value !== $('c-repetir').value) throw new Error('Las contraseñas nuevas no coinciden.');
    await api('POST', '/p/clave', { actual: $('c-actual').value, nueva: $('c-nueva').value });
    ev.target.reset();
    listo('Contraseña cambiada');
    pantalla = 'inicio';
    await arrancar();
  }, ev.submitter);
});

$('m-clave').addEventListener('click', () => mostrarClave(false));
$('m-salir').addEventListener('click', () => intentar(async () => {
  await api('DELETE', '/sesion');
  pantalla = '';
  await arrancar();
}));

// ---------- Inicio ----------

async function cargarInicio() {
  const r = await api('GET', '/p/inicio');
  const h = new Date().getHours();
  $('i-saludo').textContent = `${h < 12 ? 'Buenos días' : h < 19 ? 'Buenas tardes' : 'Buenas noches'}, ${r.usuario.nombre.split(' ')[0]}`;
  $('i-dentro').textContent = r.dentro;
  $('i-pend').textContent = r.pendientes;
  $('i-hoy').textContent = r.ingresosHoy;
  const aviso = $('aviso-licencia');
  aviso.hidden = !r.licencia.mensaje;
  aviso.textContent = r.licencia.mensaje || '';
  aviso.classList.toggle('grave', r.licencia.nivel === 'Grave');
}

// ---------- Directorio (para los formularios) ----------

async function cargarDirectorio() {
  directorio = await api('GET', '/p/directorio');
  return directorio;
}

function llenarDestinos(select, filtro, elegido) {
  const f = (filtro || '').trim().toLowerCase();
  select.replaceChildren();
  const lista = directorio.filter((d) => !f || d.destino.toLowerCase().includes(f) || d.contactos.some((c) => c.nombre.toLowerCase().includes(f)));
  if (lista.length === 0) {
    const o = el('option', directorio.length === 0 ? 'El directorio está vacío: el administrador lo llena en el panel web' : 'No hay coincidencias');
    o.value = '';
    select.append(o);
  }
  for (const d of lista) {
    const o = el('option', d.destino);
    o.value = d.id;
    o.selected = String(d.id) === String(elegido);
    select.append(o);
  }
}

function llenarContactos(select, placeId, opcional) {
  select.replaceChildren();
  const d = directorio.find((x) => String(x.id) === String(placeId));
  for (const c of d ? d.contactos : []) { const o = el('option', c.nombre); o.value = c.id; select.append(o); }
  if (opcional) { const o = el('option', 'Sin persona específica'); o.value = ''; select.append(o); }
  if (!opcional && select.options.length === 0) { const o = el('option', 'Este destino no tiene personas registradas'); o.value = ''; select.append(o); }
}

// ---------- Visitantes ----------

async function cargarVisitantes() {
  const q = new URLSearchParams({ dentro: $('vi-dentro').checked, texto: $('vi-buscar').value });
  const lista = await api('GET', '/p/visitas?' + q);
  const ul = $('vi-lista');
  ul.replaceChildren();
  for (const v of lista) {
    const li = el('li');
    li.append(el('strong', v.visitante), el('span', `${v.destino}${v.visitado ? ' · ' + v.visitado : ''}`, 'det'),
      el('span', `Entró ${hora(v.ingreso)}${v.porteriaEntrada ? ' por ' + v.porteriaEntrada : ''}${v.placa ? ' · placa ' + v.placa : ''}${v.cedula ? ' · CC ' + v.cedula : ''}`, 'det'));
    if (v.dentro) {
      const acciones = el('div', null, 'acciones');
      const b = el('button', 'Registrar salida', 'sec');
      b.addEventListener('click', () => intentar(async () => {
        await api('POST', `/p/visitas/${v.id}/salida`);
        listo(`Salida de ${v.visitante}`);
        await cargarVisitantes();
      }, b));
      acciones.append(b);
      li.append(acciones);
    } else {
      li.append(el('span', `Salió ${hora(v.salida)}${v.porteriaSalida ? ' por ' + v.porteriaSalida : ''}`, 'etiqueta'));
    }
    ul.append(li);
  }
  if (lista.length === 0) ul.append(el('li', $('vi-dentro').checked ? 'No hay visitantes dentro.' : 'Sin resultados.', 'vacio'));
}

let demora;
$('vi-buscar').addEventListener('input', () => { clearTimeout(demora); demora = setTimeout(() => intentar(cargarVisitantes), 300); });
$('vi-dentro').addEventListener('change', () => intentar(cargarVisitantes));

let fotoIngreso = null;
let codigoPase = null;

async function prepararIngreso() {
  $('f-ingreso').reset();
  fotoIngreso = null;
  codigoPase = null;
  $('n-pase-info').hidden = true;
  $('n-foto-vista').hidden = true;
  $('n-cedula-info').hidden = true;
  $('n-autorizador-l').hidden = true;
  $('n-placa-l').hidden = true;
  await cargarDirectorio();
  llenarDestinos($('n-destino'), '');
  $('n-autorizo').checked = true;
  contactosIngreso();
}

// Sin persona visitada, alguien más debe autorizar (la regla es la misma del programa del PC).
function actualizarAutorizo() {
  const sinPersona = !$('n-contacto').value;
  if (sinPersona) $('n-autorizo').checked = false;
  $('n-autorizo').disabled = sinPersona;
  $('n-autorizador-l').hidden = $('n-autorizo').checked;
  $('n-autorizador').required = !$('n-autorizo').checked;
}

function contactosIngreso() { llenarContactos($('n-contacto'), $('n-destino').value, true); actualizarAutorizo(); }

$('n-filtro').addEventListener('input', () => { llenarDestinos($('n-destino'), $('n-filtro').value); contactosIngreso(); });
$('n-destino').addEventListener('change', contactosIngreso);
$('n-contacto').addEventListener('change', actualizarAutorizo);
$('n-autorizo').addEventListener('change', actualizarAutorizo);
$('n-ver-aviso').addEventListener('click', async () => {
  try {
    const r = await api('GET', '/p/privacidad');
    $('d-privacidad-texto').textContent = r.texto;
    $('d-privacidad').showModal();
  } catch (e) { error(e.message); }
});
$('d-privacidad-ok').addEventListener('click', () => { $('n-datos').checked = true; });

$('n-vehiculo').addEventListener('change', () => { $('n-placa-l').hidden = !$('n-vehiculo').checked; });

$('n-cedula').addEventListener('change', () => intentar(async () => {
  const doc = $('n-cedula').value.trim();
  const info = $('n-cedula-info');
  info.hidden = true;
  if (doc.replace(/\D/g, '').length < 5) return;
  const r = await api('GET', '/p/cedula?doc=' + encodeURIComponent(doc));
  if (r.nombres) {
    $('n-nombres').value = r.nombres;
    $('n-apellidos').value = r.apellidos || '';
    info.textContent = 'Visitante conocido: se llenaron sus nombres.';
    info.hidden = false;
  }
  if (r.alerta) {
    info.textContent = '⚠ NO AUTORIZADO\n' + r.alerta;
    info.className = 'alerta';
    info.hidden = false;
    alert('NO AUTORIZADO\n\n' + r.alerta + '\n\nNo permitas el ingreso sin consultar a la administración.');
    return;
  }
  info.className = 'gris peq';
  if (r.dentro) {
    info.textContent = `Ojo: ya tiene un ingreso activo (${r.dentro.destino}, desde ${hora(r.dentro.ingreso)}). Registra su salida primero.`;
    info.hidden = false;
  }
}));

// Foto: se reduce en el celular a JPG de máximo 1024 px antes de enviarla.
$('n-foto').addEventListener('change', () => intentar(async () => {
  const archivo = $('n-foto').files[0];
  if (!archivo) return;
  const url = URL.createObjectURL(archivo);
  try {
    const img = await new Promise((ok, mal) => { const i = new Image(); i.onload = () => ok(i); i.onerror = () => mal(new Error('No se pudo leer la foto.')); i.src = url; });
    const escala = Math.min(1, 1024 / Math.max(img.width, img.height));
    const lienzo = document.createElement('canvas');
    lienzo.width = Math.round(img.width * escala);
    lienzo.height = Math.round(img.height * escala);
    lienzo.getContext('2d').drawImage(img, 0, 0, lienzo.width, lienzo.height);
    fotoIngreso = lienzo.toDataURL('image/jpeg', 0.75);
    $('n-foto-vista').src = fotoIngreso;
    $('n-foto-vista').hidden = false;
  } finally { URL.revokeObjectURL(url); }
}));

// Pase de un visitante preautorizado: se busca el código y se llena el ingreso.
async function usarPase(codigo) {
  const p = await api('GET', '/p/pase?codigo=' + encodeURIComponent(codigo));
  codigoPase = p.codigo;
  $('n-pase').value = p.codigo;
  $('n-cedula').value = p.documento || '';
  $('n-nombres').value = p.nombres;
  $('n-apellidos').value = p.apellidos || '';
  $('n-filtro').value = '';
  llenarDestinos($('n-destino'), '');
  $('n-destino').value = String(p.placeId);
  contactosIngreso();
  if (p.contactId) $('n-contacto').value = String(p.contactId);
  actualizarAutorizo();
  $('n-autorizo').checked = false;
  actualizarAutorizo();
  $('n-autorizador').value = p.autorizacion;
  $('n-vehiculo').checked = !!p.placa;
  $('n-placa-l').hidden = !p.placa;
  $('n-placa').value = p.placa || '';
  const info = $('n-pase-info');
  info.textContent = `Pase válido de ${p.autorizadoPor} (${p.destino})${p.variasVeces ? ', varias entradas' : ', una sola entrada'}. Confirma la cédula, toma la foto y marca la autorización de datos.`;
  info.hidden = false;
  if (p.documento) $('n-cedula').dispatchEvent(new Event('change'));
}

$('n-pase-usar').addEventListener('click', (ev) => intentar(() => usarPase($('n-pase').value), ev.currentTarget));
$('n-pase').addEventListener('keydown', (ev) => { if (ev.key === 'Enter') { ev.preventDefault(); intentar(() => usarPase($('n-pase').value)); } });

// Escanear el QR del pase con la cámara (Chrome en Android). Si el celular no puede, se digita el código.
let flujoQr = null;
function cerrarQr() {
  if (flujoQr) { for (const t of flujoQr.getTracks()) t.stop(); flujoQr = null; }
  if ($('d-qr').open) $('d-qr').close();
}
$('qr-cerrar').addEventListener('click', cerrarQr);
$('n-pase-qr').addEventListener('click', () => intentar(async () => {
  if (!('BarcodeDetector' in window)) throw new Error('Este celular no lee QR desde aquí. Digita los 6 números del pase.');
  const detector = new BarcodeDetector({ formats: ['qr_code'] });
  flujoQr = await navigator.mediaDevices.getUserMedia({ video: { facingMode: 'environment' } });
  const video = $('qr-video');
  video.srcObject = flujoQr;
  await video.play();
  $('d-qr').showModal();
  const buscar = async () => {
    if (!flujoQr) return;
    try {
      const codigos = await detector.detect(video);
      const leido = codigos.map((c) => c.rawValue.replace(/\D/g, '')).find((v) => v.length === 6);
      if (leido) { cerrarQr(); await intentar(() => usarPase(leido)); return; }
    } catch { /* cuadro sin QR */ }
    requestAnimationFrame(buscar);
  };
  buscar();
}));

$('f-ingreso').addEventListener('submit', (ev) => {
  ev.preventDefault();
  intentar(async () => {
    if (!$('n-destino').value) throw new Error('Elige el apartamento u oficina.');
    const enviar = (confirmado) => api('POST', '/p/visitas', {
      documento: $('n-cedula').value || null, nombres: $('n-nombres').value, apellidos: $('n-apellidos').value,
      placeId: Number($('n-destino').value), contactId: $('n-contacto').value ? Number($('n-contacto').value) : null,
      autorizoVisitado: $('n-autorizo').checked, autorizador: $('n-autorizo').checked ? null : $('n-autorizador').value,
      conVehiculo: $('n-vehiculo').checked, placa: $('n-vehiculo').checked ? $('n-placa').value : null, foto: fotoIngreso,
      aceptoDatos: $('n-datos').checked, codigoPase, confirmado,
    });
    let r;
    try { r = await enviar(false); } catch (e) {
      // Lista de no autorizados: alerta roja y el vigilante decide (el intento ya quedó registrado).
      if (!e.datos || !e.datos.alerta) throw e;
      if (!confirm('NO AUTORIZADO\n\n' + e.datos.alerta + '\n\nEl intento quedó registrado. ¿Registrar el ingreso de todas formas (con autorización de la administración)?')) return;
      r = await enviar(true);
    }
    listo(`Ingreso de ${r.visitante} a ${r.destino}`);
    $('vi-dentro').checked = true;
    await ir('visitantes');
  }, ev.submitter);
});

// ---------- Enlace de visitas del residente ----------

async function prepararEnlace() {
  await cargarDirectorio();
  $('e-filtro').value = '';
  $('e-listo').hidden = true;
  llenarDestinos($('e-destino'), '');
  llenarContactos($('e-contacto'), $('e-destino').value, false);
}
$('e-filtro').addEventListener('input', () => {
  llenarDestinos($('e-destino'), $('e-filtro').value);
  llenarContactos($('e-contacto'), $('e-destino').value, false);
  $('e-listo').hidden = true;
});
$('e-destino').addEventListener('change', () => { llenarContactos($('e-contacto'), $('e-destino').value, false); $('e-listo').hidden = true; });
$('e-contacto').addEventListener('change', () => { $('e-listo').hidden = true; });
$('e-enviar').addEventListener('click', (ev) => intentar(async () => {
  const id = $('e-contacto').value;
  if (!id) throw new Error('Elige el residente.');
  const r = await api('POST', `/p/contactos/${id}/enlace`);
  $('e-mensaje').value = r.mensaje;
  $('e-whatsapp').href = r.whatsapp || ('https://wa.me/?text=' + encodeURIComponent(r.mensaje));
  $('e-whatsapp').textContent = r.whatsapp ? 'Enviar por WhatsApp' : 'Elegir chat de WhatsApp (sin número en el directorio)';
  $('e-copiar').textContent = 'Copiar mensaje';
  $('e-listo').hidden = false;
}, ev.currentTarget));
$('e-copiar').addEventListener('click', async () => {
  try { await navigator.clipboard.writeText($('e-mensaje').value); $('e-copiar').textContent = 'Copiado'; }
  catch { $('e-mensaje').select(); }
});

// ---------- Paquetes ----------

async function cargarPaquetes() {
  const q = new URLSearchParams({ pendientes: $('pa-pend').checked, texto: $('pa-buscar').value });
  const lista = await api('GET', '/p/correspondencia?' + q);
  const ul = $('pa-lista');
  ul.replaceChildren();
  for (const e of lista) {
    const li = el('li');
    li.append(el('strong', `${e.destino} · ${e.destinatario}`),
      el('span', [e.descripcion, e.remitente, e.guia && 'guía ' + e.guia].filter(Boolean).join(' · '), 'det'),
      el('span', `Recibido ${hora(e.recibido)}`, 'det'));
    const color = e.estado === 'Entregado' ? 'verde' : e.estado === 'Avisado' ? 'ambar' : '';
    li.append(el('span', e.estado === 'Entregado' ? `Entregado a ${e.entregadoA}` : e.estado + (e.avisos > 1 ? ` (${e.avisos})` : ''), 'etiqueta ' + color));
    if (e.pendiente) {
      const acciones = el('div', null, 'acciones');
      const avisar = el('button', 'Avisar', 'sec');
      avisar.addEventListener('click', () => intentar(() => abrirAviso(e), avisar));
      const entregar = el('button', 'Entregar');
      entregar.addEventListener('click', () => abrirEntrega(e));
      acciones.append(avisar, entregar);
      li.append(acciones);
    }
    ul.append(li);
  }
  if (lista.length === 0) ul.append(el('li', $('pa-pend').checked ? 'No hay paquetes por entregar.' : 'Sin resultados.', 'vacio'));
}

$('pa-buscar').addEventListener('input', () => { clearTimeout(demora); demora = setTimeout(() => intentar(cargarPaquetes), 300); });
$('pa-pend').addEventListener('change', () => intentar(cargarPaquetes));

let envioActual = null;
let canalAbierto = null;

async function abrirAviso(e) {
  const canales = await api('GET', `/p/correspondencia/${e.id}/avisos`);
  if (canales.length === 0) throw new Error(`${e.destinatario} no autorizó avisos por WhatsApp ni por correo.`);
  envioActual = e;
  canalAbierto = null;
  $('d-aviso-info').textContent = `${e.destinatario} · ${e.destino}`;
  $('d-aviso-ok').disabled = true;
  const caja = $('d-aviso-canales');
  caja.replaceChildren();
  for (const c of canales) {
    const a = el('a', c.canal === 'WhatsApp' ? `Abrir WhatsApp (${c.direccion})` : `Abrir correo (${c.direccion})`, c.canal === 'WhatsApp' ? '' : 'correo');
    a.href = c.enlace;
    a.target = '_blank';
    a.rel = 'noopener';
    a.addEventListener('click', () => { canalAbierto = c.canal; $('d-aviso-ok').disabled = false; });
    caja.append(a);
  }
  $('d-aviso').showModal();
}

$('f-aviso').addEventListener('submit', (ev) => {
  ev.preventDefault();
  intentar(async () => {
    await api('POST', `/p/correspondencia/${envioActual.id}/aviso`, { canal: canalAbierto });
    $('d-aviso').close();
    listo('Aviso registrado');
    await cargarPaquetes();
  }, ev.submitter);
});

function abrirEntrega(e) {
  envioActual = e;
  $('d-entregar-info').textContent = `${e.descripcion} para ${e.destinatario} · ${e.destino}`;
  $('d-recibe').value = e.destinatario;
  $('d-entregar').showModal();
}

$('f-entregar').addEventListener('submit', (ev) => {
  ev.preventDefault();
  intentar(async () => {
    await api('POST', `/p/correspondencia/${envioActual.id}/entregar`, { recibe: $('d-recibe').value });
    $('d-entregar').close();
    listo('Paquete entregado');
    await cargarPaquetes();
  }, ev.submitter);
});

async function prepararRecibir() {
  $('f-recibir').reset();
  await cargarDirectorio();
  llenarDestinos($('r-destino'), '');
  llenarContactos($('r-contacto'), $('r-destino').value, false);
}

$('r-filtro').addEventListener('input', () => { llenarDestinos($('r-destino'), $('r-filtro').value); llenarContactos($('r-contacto'), $('r-destino').value, false); });
$('r-destino').addEventListener('change', () => llenarContactos($('r-contacto'), $('r-destino').value, false));

$('f-recibir').addEventListener('submit', (ev) => {
  ev.preventDefault();
  intentar(async () => {
    if (!$('r-destino').value) throw new Error('Elige el apartamento u oficina.');
    if (!$('r-contacto').value) throw new Error('Elige el destinatario. Si no aparece, el administrador debe agregarlo en el panel web.');
    const r = await api('POST', '/p/correspondencia', {
      placeId: Number($('r-destino').value), contactId: Number($('r-contacto').value),
      remitente: $('r-remitente').value, descripcion: $('r-descripcion').value, guia: $('r-guia').value,
    });
    listo(`Paquete para ${r.destinatario} guardado`);
    $('pa-pend').checked = true;
    await ir('paquetes');
  }, ev.submitter);
});

// ---------- Usuarios (administrador) ----------

async function cargarUsuarios() {
  const lista = await api('GET', '/p/usuarios');
  const ul = $('u-lista');
  ul.replaceChildren();
  for (const u of lista) {
    const li = el('li');
    li.append(el('strong', u.nombre), el('span', `${u.usuario} · ${u.rol === 'Administrador' ? 'Administrador' : 'Vigilante'}`, 'det'));
    if (!u.activo) li.append(el('span', 'Desactivado', 'etiqueta'));
    else if (u.debeCambiar) li.append(el('span', 'Debe cambiar la contraseña', 'etiqueta ambar'));
    const acciones = el('div', null, 'acciones');
    const estado = el('button', u.activo ? 'Desactivar' : 'Reactivar', 'sec');
    estado.addEventListener('click', () => intentar(async () => {
      if (u.activo && !confirm(`¿Desactivar a ${u.nombre}? Ya no podrá entrar.`)) return;
      await api('POST', `/p/usuarios/${u.id}/${u.activo ? 'desactivar' : 'reactivar'}`);
      await cargarUsuarios();
    }, estado));
    const clave = el('button', 'Nueva contraseña', 'sec');
    clave.addEventListener('click', () => intentar(async () => {
      const temporal = prompt(`Contraseña temporal para ${u.nombre} (la cambiará al entrar):`);
      if (!temporal) return;
      await api('POST', `/p/usuarios/${u.id}/restablecer`, { clave: temporal });
      listo('Contraseña restablecida');
      await cargarUsuarios();
    }, clave));
    acciones.append(estado, clave);
    li.append(acciones);
    ul.append(li);
  }
}

$('f-usuario').addEventListener('submit', (ev) => {
  ev.preventDefault();
  intentar(async () => {
    await api('POST', '/p/usuarios', { usuario: $('u-usuario').value, nombre: $('u-nombre').value, rol: Number($('u-rol').value), clave: $('u-clave').value });
    ev.target.reset();
    listo('Usuario creado');
    await cargarUsuarios();
  }, ev.submitter);
});

// ---------- Arranque ----------

if ('serviceWorker' in navigator) navigator.serviceWorker.register('/movil/sw.js', { scope: '/movil/' }).catch(() => {});
intentar(arrancar);
