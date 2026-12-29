'use strict';
// Panel de STAT: edificios, licencias y puestos. Todo el texto se inserta con textContent (nunca HTML).

const $ = (id) => document.getElementById(id);
let edificioActual = null;

async function api(metodo, ruta, cuerpo) {
  const opciones = { method: metodo, headers: { 'X-Stat': '1' }, credentials: 'same-origin' };
  if (cuerpo !== undefined) {
    opciones.headers['Content-Type'] = 'application/json';
    opciones.body = JSON.stringify(cuerpo);
  }
  const r = await fetch(ruta, opciones);
  if (r.status === 401 && ruta !== '/api/sesion') { mostrarLogin(); throw new Error('Inicia sesión.'); }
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

function fecha(iso) {
  if (!iso) return '—';
  return new Date(iso).toLocaleString('es-CO', { dateStyle: 'short', timeStyle: 'short' });
}

function error(msg) { $('error-general').textContent = msg || ''; }

async function intentar(fn) {
  error('');
  try { await fn(); } catch (e) { error(e.message); }
}

function mostrarLogin() {
  $('vista-configurar').hidden = true;
  $('vista-login').hidden = false;
  $('vista-panel').hidden = true;
  $('sesion').hidden = true;
}

async function mostrarPanel(yo) {
  $('quien').textContent = yo.nombre;
  $('sesion').hidden = false;
  $('vista-login').hidden = true;
  $('vista-configurar').hidden = true;
  $('vista-panel').hidden = false;
  await cargarEdificios();
  await cargarVencimientos();
  await cargarCuentas();
}

async function cargarEdificios() {
  const lista = await api('GET', '/api/edificios');
  const ul = $('lista-edificios');
  ul.replaceChildren();
  if (lista.length === 0) ul.append(el('li', 'Aún no hay edificios.', 'vacio'));
  for (const e of lista) {
    const li = el('li');
    const b = el('button', e.nombre + (e.activo ? '' : ' (inactivo)'));
    if (edificioActual && edificioActual.id === e.id) b.classList.add('activa');
    b.addEventListener('click', () => intentar(() => elegirEdificio(e)));
    li.append(b);
    ul.append(li);
  }
}

async function elegirEdificio(e) {
  edificioActual = e;
  $('codigo-nuevo').hidden = true;
  $('sin-edificio').hidden = true;
  $('con-edificio').hidden = false;
  $('d-nombre').textContent = e.nombre;
  $('d-datos').textContent = [e.nit && 'NIT ' + e.nit, e.contacto].filter(Boolean).join(' · ') || 'Sin datos de contacto';
  await cargarEdificios();
  await cargarLicencias();
}

$('d-eliminar').addEventListener('click', () => intentar(async () => {
  const e = edificioActual;
  if (!e) return;
  const nombre = prompt(`Se eliminará «${e.nombre}» con todas sus licencias, sus porterías activadas y los datos que guarda el servidor ` +
    '(visitas, correspondencia, directorio y usuarios). Los PC de portería dejarán de sincronizar. Esto no se puede deshacer.\n\n' +
    'Para confirmar, escribe el nombre del edificio:');
  if (nombre === null) return;
  await api('POST', `/api/edificios/${e.id}/eliminar`, { nombre });
  edificioActual = null;
  $('con-edificio').hidden = true;
  $('sin-edificio').hidden = false;
  await cargarEdificios();
}));

function boton(texto, fn) {
  const b = el('button', texto, 'sec peq');
  b.addEventListener('click', () => intentar(fn));
  return b;
}

async function cargarLicencias() {
  const licencias = await api('GET', `/api/edificios/${edificioActual.id}/licencias`);
  const tbody = $('tabla-licencias');
  tbody.replaceChildren();
  const hoy = new Date().toISOString().slice(0, 10);
  const puestos = $('tabla-puestos');
  puestos.replaceChildren();
  if (licencias.length === 0) {
    const tr = el('tr'); const td = el('td', 'Sin licencias.', 'vacio'); td.colSpan = 5; tr.append(td); tbody.append(tr);
  }
  for (const l of licencias) {
    const tr = el('tr');
    const vencida = l.vence < hoy;
    const estado = l.estado === 'activa' && vencida ? 'vencida' : l.estado;
    tr.append(el('td', estado, 'estado-' + estado), el('td', l.vence), el('td', `${l.puestosActivos} de ${l.puestos}`), el('td', l.nota || ''));
    const acciones = el('td');
    acciones.append(
      boton('Renovar 1 año', async () => { if (await renovarUnAnio(l, hoy)) await cargarLicencias(); }),
      boton('Cambiar fecha o puestos', async () => {
        const vence = prompt('Nueva fecha de vencimiento (AAAA-MM-DD):', l.vence);
        if (!vence) return;
        const n = Number(prompt('Número de puestos:', String(l.puestos)));
        if (!n) return;
        await api('PUT', `/api/licencias/${l.id}`, { puestos: n, vence, nota: l.nota });
        await cargarLicencias();
      }),
      l.estado === 'activa'
        ? boton('Suspender', async () => {
            if (!confirm('¿Suspender esta licencia? El programa de portería tendrá 7 días de gracia y luego pasará a modo consulta.')) return;
            await api('POST', `/api/licencias/${l.id}/suspender`); await cargarLicencias();
          })
        : boton('Reactivar', async () => { await api('POST', `/api/licencias/${l.id}/reactivar`); await cargarLicencias(); }),
      boton(l.codigoGuardado ? '👁 Ver código' : '👁 Ver código (pide uno nuevo)', async () => {
        if (!l.codigoGuardado) { alert('Este código se creó antes de que el servidor pudiera guardarlo. Usa «Nuevo código» una vez y desde entonces podrás verlo.'); return; }
        licenciaCodigo = l;
        $('vc-clave').value = '';
        $('vc-error').textContent = '';
        $('dlg-ver-codigo').showModal();
        $('vc-clave').focus();
      }),
      boton('Nuevo código', async () => {
        if (!confirm('El código anterior dejará de servir para activar nuevos PC. ¿Continuar?')) return;
        const r = await api('POST', `/api/licencias/${l.id}/codigo`);
        mostrarCodigo(r.codigo);
      }),
      boton('Eliminar', async () => { if (await eliminarLicencia(l, edificioActual.nombre)) await cargarLicencias(); }));
    tr.append(acciones);
    tbody.append(tr);

    for (const p of await api('GET', `/api/licencias/${l.id}/puestos`)) {
      const fila = el('tr');
      fila.append(el('td', p.nombre), el('td', fecha(p.activado)), el('td', fecha(p.ultimoContacto)),
        el('td', p.activo ? 'activo' : 'desactivado', p.activo ? 'estado-activa' : 'estado-suspendida'));
      const acc = el('td');
      if (p.activo) acc.append(boton('Desactivar', async () => {
        if (!confirm(`¿Desactivar el puesto "${p.nombre}"? Ese PC deberá activarse de nuevo.`)) return;
        await api('POST', `/api/puestos/${p.id}/desactivar`); await cargarLicencias();
      }));
      fila.append(acc);
      puestos.append(fila);
    }
  }
  if (puestos.children.length === 0) {
    const tr = el('tr'); const td = el('td', 'Ningún PC activado todavía.', 'vacio'); td.colSpan = 5; tr.append(td); puestos.append(tr);
  }

  const d = await api('GET', `/api/edificios/${edificioActual.id}/datos`);
  const partes = [
    [d.places, 'destinos'], [d.contacts, 'contactos'], [d.visits, 'visitas'],
    [d.parcels, 'envíos de correspondencia'], [d.users, 'usuarios'],
  ].filter(([n]) => n).map(([n, t]) => `${n} ${t}`);
  $('d-recibidos').textContent = partes.length ? partes.join(' · ') : 'Todavía no ha llegado información de la portería.';
}

let licenciaCodigo = null;

$('vc-cancelar').addEventListener('click', () => $('dlg-ver-codigo').close());
$('form-ver-codigo').addEventListener('submit', async (ev) => {
  ev.preventDefault();
  $('vc-error').textContent = '';
  try {
    const r = await api('POST', `/api/licencias/${licenciaCodigo.id}/ver-codigo`, { clave: $('vc-clave').value });
    $('vc-clave').value = '';
    $('dlg-ver-codigo').close();
    mostrarCodigo(r.codigo);
    setTimeout(() => { $('codigo-nuevo').hidden = true; }, 60000);
  } catch (e) { $('vc-error').textContent = e.message; }
});

function mostrarCodigo(codigo) {
  $('codigo-valor').textContent = codigo;
  $('codigo-nuevo').hidden = false;
}

/** Días entre dos fechas AAAA-MM-DD. */
function diasEntre(desde, hasta) {
  return Math.round((Date.parse(hasta + 'T00:00:00Z') - Date.parse(desde + 'T00:00:00Z')) / 86400000);
}

/** Un año más desde el vencimiento (o desde hoy si ya venció). */
function masUnAnio(vence, hoy) {
  const base = new Date((vence < hoy ? hoy : vence) + 'T00:00:00Z');
  base.setUTCFullYear(base.getUTCFullYear() + 1);
  return base.toISOString().slice(0, 10);
}

/** Pide confirmación y borra la licencia. Devuelve true si se borró. */
async function eliminarLicencia(l, edificio) {
  const usados = l.puestosActivos ? ` Tiene ${l.puestosActivos} puesto(s) activo(s): dejarán de sincronizar y el programa pasará a modo consulta tras los días de gracia.` : '';
  if (!confirm(`¿Eliminar esta licencia de ${edificio} (vence ${l.vence})?${usados} ` +
    'También se borra del servidor la copia de datos que subieron sus puestos. Esto no se puede deshacer.')) return false;
  await api('DELETE', `/api/licencias/${l.id}`);
  return true;
}

async function renovarUnAnio(l, hoy) {
  const nueva = masUnAnio(l.vence, hoy);
  if (!confirm(`¿Renovar la licencia hasta el ${nueva}? El PC de portería recibe la renovación en su siguiente conexión.`)) return false;
  await api('PUT', `/api/licencias/${l.id}`, { puestos: l.puestos, vence: nueva, nota: l.nota });
  return true;
}

async function cargarVencimientos() {
  const { hoy, licencias } = await api('GET', '/api/licencias');
  const tbody = $('tabla-vencimientos');
  tbody.replaceChildren();
  let vencidas = 0, proximas = 0, aldia = 0;
  for (const l of licencias) {
    const dias = diasEntre(hoy, l.vence);
    let estado, clase;
    if (l.estado !== 'activa') { estado = 'Suspendida'; clase = 'estado-suspendida'; vencidas++; }
    else if (dias < 0) { estado = `Vencida hace ${-dias} día(s)`; clase = 'estado-vencida'; vencidas++; }
    else if (dias <= 30) { estado = dias === 0 ? 'Vence hoy' : `Vence en ${dias} día(s)`; clase = 'estado-proxima'; proximas++; }
    else { estado = 'Al día'; clase = 'estado-activa'; aldia++; }
    const tr = el('tr');
    const acciones = el('td');
    acciones.append(
      boton('Renovar 1 año', async () => { if (await renovarUnAnio(l, hoy)) await cargarVencimientos(); }),
      boton('Ver edificio', async () => {
        document.querySelector('[data-pestana=edificios]').click();
        const edificios = await api('GET', '/api/edificios');
        const e = edificios.find((x) => x.id === l.edificioId);
        if (e) await elegirEdificio(e);
      }),
      boton('Eliminar', async () => { if (await eliminarLicencia(l, l.edificio)) await cargarVencimientos(); }));
    tr.append(el('td', l.edificio), el('td', estado, clase), el('td', l.vence), el('td', `${l.puestosActivos} de ${l.puestos}`),
      el('td', l.ultimoContacto ? fecha(l.ultimoContacto) : 'Nunca'), acciones);
    tbody.append(tr);
  }
  if (licencias.length === 0) {
    const tr = el('tr'); const td = el('td', 'Todavía no hay licencias.', 'vacio'); td.colSpan = 6; tr.append(td); tbody.append(tr);
  }
  $('v-vencidas').textContent = vencidas;
  $('v-proximas').textContent = proximas;
  $('v-aldia').textContent = aldia;
}

const nombresEstado = { pendiente: 'Pendiente', aprobada: 'Aprobada', rechazada: 'Rechazada' };
const clasesEstado = { pendiente: 'estado-proxima', aprobada: 'estado-activa', rechazada: 'estado-suspendida' };

async function cargarCuentas() {
  const cuentas = await api('GET', '/api/cuentas');
  const pendientes = cuentas.filter((c) => c.estado === 'pendiente').length;
  $('n-pendientes').textContent = pendientes;
  $('n-pendientes').hidden = pendientes === 0;
  const tbody = $('tabla-cuentas');
  if (!tbody) return;
  tbody.replaceChildren();
  for (const c of cuentas) {
    const tr = el('tr');
    const acciones = el('td');
    if (c.estado !== 'aprobada') acciones.append(boton('Aprobar', async () => {
      if (!confirm(`¿Aprobar la cuenta de ${c.nombre} (${c.correo})? Podrá crear edificios; el primero tiene prueba de 90 días.`)) return;
      await api('POST', `/api/cuentas/${c.id}/aprobar`); await cargarCuentas();
    }));
    if (c.estado !== 'rechazada') acciones.append(boton('Rechazar', async () => {
      if (!confirm(`¿Rechazar la cuenta de ${c.nombre}? Ya no podrá entrar. Sus edificios y licencias no se tocan.`)) return;
      await api('POST', `/api/cuentas/${c.id}/rechazar`); await cargarCuentas();
    }));
    acciones.append(boton('Contraseña temporal', async () => {
      const clave = prompt(`Escribe una contraseña temporal para ${c.nombre} (mínimo 8 caracteres). Al entrar, el sistema le pedirá cambiarla.`);
      if (!clave) return;
      await api('POST', `/api/cuentas/${c.id}/clave`, { clave });
      alert(`Listo. Dile a ${c.nombre} que entre con su correo ${c.correo} y esa contraseña; el sistema le pedirá cambiarla.`);
      await cargarCuentas();
    }));
    acciones.append(boton('Eliminar', async () => {
      if (!confirm(`¿Eliminar la cuenta de ${c.nombre} (${c.correo})? Ya no podrá entrar y esto no se puede deshacer. ` +
        'Sus edificios y licencias NO se borran: quedan en "Edificios y licencias" sin dueño.')) return;
      await api('DELETE', `/api/cuentas/${c.id}`); await cargarCuentas();
    }));
    tr.append(el('td', fecha(c.creada)), el('td', c.nombre), el('td', c.correo), el('td', c.telefono || ''), el('td', c.empresa || ''),
      el('td', String(c.edificios)), el('td', nombresEstado[c.estado] || c.estado, clasesEstado[c.estado]), acciones);
    tbody.append(tr);
  }
  if (cuentas.length === 0) {
    const tr = el('tr'); const td = el('td', 'Nadie se ha registrado todavía.', 'vacio'); td.colSpan = 8; tr.append(td); tbody.append(tr);
  }
}

async function cargarActividad() {
  const tbody = $('tabla-actividad');
  tbody.replaceChildren();
  for (const a of await api('GET', '/api/auditoria')) {
    const tr = el('tr');
    tr.append(el('td', fecha(a.en)), el('td', a.operador || '—'), el('td', a.edificio || '—'), el('td', a.accion), el('td', a.detalle || ''));
    tbody.append(tr);
  }
}

async function cargarInternet() {
  const cfg = await api('GET', '/api/acceso-internet');
  $('ai-equipo').value = cfg.equipo || '';
  $('ai-aud').value = cfg.aud || '';
  $('ai-estado').textContent = cfg.equipo
    ? `Activo: el panel abre desde internet solo después del código de Cloudflare Access (equipo ${cfg.equipo}).`
    : 'Desactivado: el panel solo abre en la red local.';
  // Solo se cambia desde la red local, para que nadie lo apague o lo cambie desde afuera.
  for (const id of ['ai-equipo', 'ai-aud', 'ai-quitar']) $(id).disabled = cfg.desdeInternet;
  $('form-internet').querySelector('button[type=submit]').disabled = cfg.desdeInternet;
  if (cfg.desdeInternet) $('ai-error').textContent = 'Estás entrando desde internet: esta configuración solo se cambia desde la red local.';
}

async function guardarInternet(equipo, aud) {
  $('ai-error').textContent = '';
  try {
    await api('PUT', '/api/acceso-internet', { equipo, aud });
    await cargarInternet();
  } catch (e) { $('ai-error').textContent = e.message; }
}

document.addEventListener('DOMContentLoaded', () => {
  $('form-internet').addEventListener('submit', (ev) => { ev.preventDefault(); guardarInternet($('ai-equipo').value, $('ai-aud').value); });
  $('ai-quitar').addEventListener('click', () => {
    if (window.confirm('¿Desactivar el acceso desde internet? El panel quedará solo para la red local.')) guardarInternet('', '');
  });

  const vence = new Date(); vence.setFullYear(vence.getFullYear() + 1);
  $('li-vence').value = vence.toISOString().slice(0, 10);

  $('form-login').addEventListener('submit', async (ev) => {
    ev.preventDefault();
    $('l-error').textContent = '';
    try {
      const yo = await api('POST', '/api/sesion', { usuario: $('l-usuario').value, clave: $('l-clave').value });
      $('l-clave').value = '';
      await mostrarPanel(yo);
    } catch (e) { $('l-error').textContent = e.message; }
  });

  $('salir').addEventListener('click', () => intentar(async () => { await api('DELETE', '/api/sesion'); mostrarLogin(); }));

  $('form-edificio').addEventListener('submit', (ev) => {
    ev.preventDefault();
    intentar(async () => {
      const e = await api('POST', '/api/edificios', { nombre: $('e-nombre').value, nit: $('e-nit').value, contacto: $('e-contacto').value });
      ev.target.reset();
      await elegirEdificio(e);
    });
  });

  $('form-licencia').addEventListener('submit', (ev) => {
    ev.preventDefault();
    intentar(async () => {
      const r = await api('POST', `/api/edificios/${edificioActual.id}/licencias`,
        { puestos: Number($('li-puestos').value), vence: $('li-vence').value, nota: $('li-nota').value });
      await cargarLicencias();
      mostrarCodigo(r.codigo);
    });
  });

  for (const b of document.querySelectorAll('[data-pestana]')) {
    b.addEventListener('click', () => intentar(async () => {
      for (const o of document.querySelectorAll('[data-pestana]')) o.classList.toggle('activa', o === b);
      $('p-vencimientos').hidden = b.dataset.pestana !== 'vencimientos';
      $('p-edificios').hidden = b.dataset.pestana !== 'edificios';
      $('p-actividad').hidden = b.dataset.pestana !== 'actividad';
      $('p-cuentas').hidden = b.dataset.pestana !== 'cuentas';
      $('p-internet').hidden = b.dataset.pestana !== 'internet';
      if (b.dataset.pestana === 'internet') await cargarInternet();
      if (b.dataset.pestana === 'cuentas') await cargarCuentas();
      if (b.dataset.pestana === 'actividad') await cargarActividad();
      if (b.dataset.pestana === 'vencimientos') await cargarVencimientos();
    }));
  }

  $('form-configurar').addEventListener('submit', async (ev) => {
    ev.preventDefault();
    $('c-error').textContent = '';
    if ($('c-clave').value !== $('c-repetir').value) { $('c-error').textContent = 'Las contraseñas no coinciden.'; return; }
    try {
      const yo = await api('POST', '/api/configurar', { usuario: $('c-usuario').value, nombre: $('c-nombre').value, clave: $('c-clave').value });
      await mostrarPanel(yo);
    } catch (e) { $('c-error').textContent = e.message; }
  });

  api('GET', '/api/estado').then((estado) => {
    if (!estado.configurado) { $('vista-configurar').hidden = false; return; }
    api('GET', '/api/yo').then(mostrarPanel).catch(() => mostrarLogin());
  }).catch((e) => error(e.message));
});
