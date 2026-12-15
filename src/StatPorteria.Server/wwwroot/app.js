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
      boton('Renovar o ampliar', async () => {
        const vence = prompt('Nueva fecha de vencimiento (AAAA-MM-DD):', l.vence);
        if (!vence) return;
        const n = Number(prompt('Número de puestos:', String(l.puestos)));
        if (!n) return;
        await api('PUT', `/api/licencias/${l.id}`, { puestos: n, vence, nota: l.nota });
        await cargarLicencias();
      }),
      l.estado === 'activa'
        ? boton('Suspender', async () => {
            if (!confirm('¿Suspender esta licencia? El programa de portería dejará de funcionar al renovarla.')) return;
            await api('POST', `/api/licencias/${l.id}/suspender`); await cargarLicencias();
          })
        : boton('Reactivar', async () => { await api('POST', `/api/licencias/${l.id}/reactivar`); await cargarLicencias(); }),
      boton('Nuevo código', async () => {
        if (!confirm('El código anterior dejará de servir para activar nuevos PC. ¿Continuar?')) return;
        const r = await api('POST', `/api/licencias/${l.id}/codigo`);
        mostrarCodigo(r.codigo);
      }));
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

function mostrarCodigo(codigo) {
  $('codigo-valor').textContent = codigo;
  $('codigo-nuevo').hidden = false;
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

document.addEventListener('DOMContentLoaded', () => {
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
      $('p-edificios').hidden = b.dataset.pestana !== 'edificios';
      $('p-actividad').hidden = b.dataset.pestana !== 'actividad';
      if (b.dataset.pestana === 'actividad') await cargarActividad();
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
