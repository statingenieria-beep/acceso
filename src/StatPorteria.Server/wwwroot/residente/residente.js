'use strict';
// Página del residente: con su enlace personal (#token) crea pases para sus visitantes y maneja su lista de bloqueados.

const $ = (id) => document.getElementById(id);
const token = decodeURIComponent(location.hash.slice(1));
// El token va después de # (el navegador nunca lo envía en la dirección) y viaja al servidor en una cabecera.
// Queda en la dirección para que el residente pueda guardar la página o agregarla a la pantalla de inicio.
const clave = token;
let ultimo = null;

function el(tag, texto, clase) {
  const e = document.createElement(tag);
  if (texto != null) e.textContent = texto;
  if (clase) e.className = clase;
  return e;
}

async function api(metodo, ruta, cuerpo) {
  const r = await fetch('/api/residente' + ruta, {
    method: metodo,
    headers: { 'X-Residente': clave, ...(cuerpo ? { 'Content-Type': 'application/json' } : {}) },
    body: cuerpo ? JSON.stringify(cuerpo) : undefined,
  });
  if (r.status === 401) { mostrar('v-invalido'); throw new Error(''); }
  if (r.status === 204) return null;
  if (r.status === 429) throw new Error('Hay muchas personas usando la página. Espera un minuto e intenta de nuevo.');
  const datos = await r.json().catch(() => ({}));
  if (!r.ok) throw new Error(datos.error || 'No se pudo completar. Intenta de nuevo.');
  return datos;
}

function mostrar(id) {
  for (const v of document.querySelectorAll('.vista')) v.hidden = v.id !== id;
}

function error(e) {
  if (!e.message) return;
  $('error').textContent = e.message;
  $('error').hidden = false;
  window.scrollTo({ top: 0, behavior: 'smooth' });
}

function limpiarError() { $('error').hidden = true; }

const fecha = (d) => new Date(d + 'T12:00:00').toLocaleDateString('es-CO', { day: 'numeric', month: 'short' });
const hoyIso = () => new Date(Date.now() - 5 * 3600000).toISOString().slice(0, 10);

function mensajePase(p) {
  const url = location.origin + p.enlace;
  const fechas = p.desde === p.hasta ? `el ${fecha(p.desde)}` : `del ${fecha(p.desde)} al ${fecha(p.hasta)}`;
  return `Hola ${p.visitante.split(' ')[0]}. Te autoricé la entrada a ${$('r-edificio').textContent} (${p.destino}) ${fechas}. ` +
    `En portería muestra este código: ${p.codigo}. También puedes abrir el pase con el QR: ${url}`;
}

function claseEstado(e) { return e === 'Vigente' || e === 'Programado' ? '' : e === 'Cancelado' ? 'rojo' : 'gris'; }

async function cargarPases() {
  const pases = await api('GET', '/pases');
  const ul = $('l-pases');
  ul.replaceChildren();
  for (const p of pases) {
    const li = el('li');
    const titulo = el('strong', p.visitante);
    titulo.append(el('span', p.estado, 'estado ' + claseEstado(p.estado)));
    li.append(titulo);
    const fechas = p.desde === p.hasta ? fecha(p.desde) : `${fecha(p.desde)} a ${fecha(p.hasta)}`;
    li.append(el('span', `Código ${p.codigo} · ${fechas}${p.variasVeces ? ' · varias veces' : ''}${p.usos ? ` · entró ${p.usos} ${p.usos === 1 ? 'vez' : 'veces'}` : ''}`, 'det'));
    if (p.estado === 'Vigente' || p.estado === 'Programado') {
      const acc = el('div', null, 'acciones');
      const enviar = el('button', 'Enviar', 'peq');
      enviar.type = 'button';
      enviar.addEventListener('click', () => compartir(p));
      const cancelar = el('button', 'Cancelar', 'peq sec');
      cancelar.type = 'button';
      cancelar.addEventListener('click', async () => {
        if (!confirm(`¿Cancelar el pase de ${p.visitante}? El código deja de servir en portería.`)) return;
        try { limpiarError(); await api('POST', `/pases/${p.uid}/cancelar`); await cargarPases(); } catch (e) { error(e); }
      });
      acc.append(enviar, cancelar);
      li.append(acc);
    }
    ul.append(li);
  }
  if (pases.length === 0) ul.append(el('li', 'Aún no has creado pases.', 'gris'));
}

async function cargarBloqueos() {
  const lista = await api('GET', '/bloqueos');
  const ul = $('l-bloqueos');
  ul.replaceChildren();
  for (const b of lista) {
    const li = el('li');
    li.append(el('strong', `${b.tipo === 'placa' ? 'Placa' : 'Cédula'} ${b.valor}${b.nombre ? ' · ' + b.nombre : ''}`));
    li.append(el('span', b.motivo + (b.intentos ? ` · intentó entrar ${b.intentos} ${b.intentos === 1 ? 'vez' : 'veces'}` : ''), 'det'));
    const quitar = el('button', 'Quitar', 'peq sec');
    quitar.type = 'button';
    quitar.addEventListener('click', async () => {
      if (!confirm('¿Quitar de la lista?')) return;
      try { limpiarError(); await api('POST', `/bloqueos/${b.uid}/quitar`); await cargarBloqueos(); } catch (e) { error(e); }
    });
    const acc = el('div', null, 'acciones');
    acc.append(quitar);
    li.append(acc);
    ul.append(li);
  }
}

function compartir(p) {
  const texto = mensajePase(p);
  if (navigator.share) navigator.share({ text: texto }).catch(() => {});
  else window.open('https://wa.me/?text=' + encodeURIComponent(texto), '_blank', 'noopener');
}

$('f-pase').addEventListener('submit', async (ev) => {
  ev.preventDefault();
  limpiarError();
  try {
    const p = await api('POST', '/pases', {
      nombres: $('p-nombres').value, apellidos: $('p-apellidos').value, documento: $('p-cedula').value, placa: $('p-placa').value,
      desde: $('p-desde').value, hasta: $('p-hasta').value, variasVeces: $('p-varias').checked,
    });
    ultimo = p;
    $('c-codigo').textContent = p.codigo;
    $('c-detalle').textContent = `${p.visitante} · ${p.desde === p.hasta ? fecha(p.desde) : `${fecha(p.desde)} a ${fecha(p.hasta)}`}`;
    $('p-creado').hidden = false;
    $('f-pase').reset();
    $('p-desde').value = $('p-hasta').value = hoyIso();
    await cargarPases();
    $('p-creado').scrollIntoView({ behavior: 'smooth' });
  } catch (e) { error(e); }
});

$('c-whatsapp').addEventListener('click', () => {
  if (ultimo) window.open('https://wa.me/?text=' + encodeURIComponent(mensajePase(ultimo)), '_blank', 'noopener');
});
$('c-copiar').addEventListener('click', async () => {
  if (!ultimo) return;
  try { await navigator.clipboard.writeText(mensajePase(ultimo)); $('c-copiar').textContent = 'Copiado'; } catch { compartir(ultimo); }
});

$('p-desde').addEventListener('change', () => { if ($('p-hasta').value < $('p-desde').value) $('p-hasta').value = $('p-desde').value; });

$('f-bloqueo').addEventListener('submit', async (ev) => {
  ev.preventDefault();
  limpiarError();
  try {
    await api('POST', '/bloqueos', { tipo: $('b-tipo').value, valor: $('b-valor').value, nombre: $('b-nombre').value, motivo: $('b-motivo').value });
    $('f-bloqueo').reset();
    await cargarBloqueos();
  } catch (e) { error(e); }
});

(async () => {
  if (!clave) { mostrar('v-invalido'); return; }
  try {
    const yo = await api('GET', '/yo');
    $('r-edificio').textContent = yo.edificio;
    $('r-hola').textContent = `Hola, ${yo.nombre.split(' ')[0]}`;
    $('r-destino').textContent = `${yo.destino} · ${yo.edificio}`;
    $('p-desde').value = $('p-hasta').value = $('p-desde').min = $('p-hasta').min = hoyIso();
    mostrar('v-inicio');
    await Promise.all([cargarPases(), cargarBloqueos()]);
  } catch (e) { error(e); }
})();
