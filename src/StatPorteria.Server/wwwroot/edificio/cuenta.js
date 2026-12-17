'use strict';
// Cuentas de clientes: registro, edificios con prueba de 30 días, códigos de activación y descarga del programa.
// Usa $ y el() de edificio.js. Todo el texto se inserta con textContent (nunca HTML).

async function apiCuenta(metodo, ruta, cuerpo) {
  const opciones = { method: metodo, headers: { 'X-Stat': '1' }, credentials: 'same-origin' };
  if (cuerpo !== undefined) {
    opciones.headers['Content-Type'] = 'application/json';
    opciones.body = JSON.stringify(cuerpo);
  }
  const r = await fetch('/api/cuenta' + ruta, opciones);
  if (r.status === 401 && ruta !== '/sesion' && ruta !== '/registro') { mostrarLogin(); throw new Error('Inicia sesión.'); }
  if (r.status === 204) return null;
  if (r.status === 429) throw new Error('Demasiados intentos. Espera un minuto.');
  const datos = await r.json().catch(() => ({}));
  if (!r.ok) throw new Error(datos.error || 'No se pudo completar la operación.');
  return datos;
}

function mostrarRegistro() {
  for (const v of ['vista-login', 'vista-panel', 'vista-cuenta']) $(v).hidden = true;
  $('vista-registro').hidden = false;
  $('r-nombre').focus();
}

async function mostrarCuentaSiHay() {
  try {
    await mostrarCuenta();
  } catch {
    mostrarLogin();
  }
}

async function entrarCuenta(correo, clave) {
  try {
    await apiCuenta('POST', '/sesion', { correo, clave });
    $('l-clave').value = '';
    await mostrarCuenta();
  } catch (e) { $('l-error').textContent = e.message; }
}

async function cerrarCuenta() {
  try { await apiCuenta('DELETE', '/sesion'); } catch { /* no había sesión de cuenta */ }
}

async function mostrarCuenta() {
  const yo = await apiCuenta('GET', '/yo');
  const c = yo.cuenta;
  for (const v of ['vista-login', 'vista-panel', 'vista-registro']) $(v).hidden = true;
  $('vista-cuenta').hidden = false;
  $('sesion').hidden = false;
  $('selector').hidden = true;
  $('ir-cuenta').hidden = true;
  $('quien').textContent = c.nombre;
  $('nombre-edificio').textContent = 'Mi cuenta';
  $('sync').textContent = c.empresa ? `${c.empresa} · ${c.correo}` : c.correo;
  $('cta-cambiar').hidden = !c.debeCambiar;
  if (c.debeCambiar) {
    $('cta-pendiente').hidden = true;
    $('cta-aprobada').hidden = true;
    $('cc-actual').focus();
    return;
  }
  const aprobada = c.estado === 'aprobada';
  $('cta-pendiente').hidden = aprobada;
  $('cta-aprobada').hidden = !aprobada;
  if (!aprobada) return;
  $('cta-url').textContent = location.origin;
  $('cta-descargar').hidden = !yo.programaDisponible;
  $('cta-sin-programa').hidden = yo.programaDisponible;
  await cargarEdificiosCuenta();
}

function textoLicenciaCuenta(l) {
  const vence = new Date(l.vence + 'T12:00:00');
  const dias = Math.round((vence - new Date()) / 86400000);
  const fecha = vence.toLocaleDateString('es-CO', { day: 'numeric', month: 'short', year: 'numeric' });
  if (l.estado !== 'activa') return ['Licencia suspendida', 'rojo'];
  if (dias < 0) return [`Venció el ${fecha}`, 'rojo'];
  if (dias <= 15) return [`Vence el ${fecha}`, 'ambar'];
  return [`Activa hasta ${fecha}`, 'verde'];
}

async function cargarEdificiosCuenta() {
  const edificios = await apiCuenta('GET', '/edificios');
  const ul = $('cta-edificios');
  ul.replaceChildren();
  for (const e of edificios) {
    const li = el('li');
    li.append(celda(e.nombre, e.direccion || ''));
    if (e.licencias.length === 0) li.append(celda('Sin licencia', 'Comunícate con STAT'));
    const ver = el('button', 'Ver datos', 'peq sinmargen');
    ver.title = 'Visitas, correspondencia, directorio y reportes de este edificio';
    ver.addEventListener('click', () => accionCuenta(async () => {
      await apiCuenta('POST', `/edificios/${e.id}/panel`);
      $('cta-codigo').hidden = true;
      await mostrarPanel();
    }));
    for (const l of e.licencias) {
      const [texto, color] = textoLicenciaCuenta(l);
      const d = el('div');
      d.append(el('span', texto, 'etiqueta ' + color));
      d.append(el('span', `${l.puestosActivos} de ${l.puestos} portería(s) activada(s)` +
        (l.ultimoContacto ? ` · última conexión ${cuando(l.ultimoContacto)}` : '')));
      li.append(d);
      const acciones = el('div', null, 'acciones');
      const b = el('button', 'Nuevo código', 'sec peq sinmargen');
      b.addEventListener('click', () => accionCuenta(async () => {
        if (!confirm('El código anterior dejará de servir para activar otros PC. Los PC ya activados siguen funcionando. ¿Continuar?')) return;
        const r = await apiCuenta('POST', `/licencias/${l.id}/codigo`);
        mostrarCodigoCuenta(e.nombre, r.codigo);
      }));
      acciones.append(b);
      li.append(acciones);
    }
    const caja = el('div', null, 'acciones');
    caja.append(ver);
    li.append(caja);
    ul.append(li);
  }
  if (edificios.length === 0) {
    const li = el('li');
    li.append(el('span', 'Todavía no tienes edificios. Agrega el primero aquí abajo.', 'gris'));
    ul.append(li);
  }
}

function mostrarCodigoCuenta(edificio, codigo) {
  $('cta-codigo-edificio').textContent = edificio;
  $('cta-codigo-valor').textContent = codigo;
  $('cta-codigo').hidden = false;
  $('cta-codigo').scrollIntoView({ behavior: 'smooth', block: 'center' });
}

async function accionCuenta(fn) {
  $('cta-error').textContent = '';
  try { await fn(); } catch (e) { $('cta-error').textContent = e.message; }
}

$('ir-registro').addEventListener('click', mostrarRegistro);
$('ir-login').addEventListener('click', mostrarLogin);

$('form-registro').addEventListener('submit', async (ev) => {
  ev.preventDefault();
  $('r-error').textContent = '';
  if ($('r-clave').value !== $('r-repetir').value) { $('r-error').textContent = 'Las contraseñas no coinciden.'; return; }
  try {
    await apiCuenta('POST', '/registro', {
      nombre: $('r-nombre').value, correo: $('r-correo').value, telefono: $('r-telefono').value,
      empresa: $('r-empresa').value, clave: $('r-clave').value,
    });
    ev.target.reset();
    await mostrarCuenta();
  } catch (e) { $('r-error').textContent = e.message; }
});

$('form-cta-clave').addEventListener('submit', async (ev) => {
  ev.preventDefault();
  $('cc-error').textContent = '';
  const actual = $('cc-actual').value, nueva = $('cc-nueva').value;
  if (nueva !== $('cc-repetir').value) { $('cc-error').textContent = 'Las dos contraseñas nuevas no coinciden.'; return; }
  try {
    await apiCuenta('POST', '/clave', { actual, nueva });
    for (const id of ['cc-actual', 'cc-nueva', 'cc-repetir']) $(id).value = '';
    await mostrarCuenta();
  } catch (e) { $('cc-error').textContent = e.message; }
});

$('form-cta-edificio').addEventListener('submit', (ev) => {
  ev.preventDefault();
  accionCuenta(async () => {
    const r = await apiCuenta('POST', '/edificios', { nombre: $('ce-nombre').value, direccion: $('ce-direccion').value });
    ev.target.reset();
    await cargarEdificiosCuenta();
    mostrarCodigoCuenta(r.edificio.nombre, r.codigo);
  });
});
