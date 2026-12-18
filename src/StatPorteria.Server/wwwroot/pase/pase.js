'use strict';
// Pase del visitante: /pase/#<portería>/<pase>. Muestra el código y su QR.
const $ = (id) => document.getElementById(id);
const fecha = (d) => new Date(d + 'T12:00:00').toLocaleDateString('es-CO', { weekday: 'short', day: 'numeric', month: 'short' });

(async () => {
  const [porteria, uid] = location.hash.slice(1).split('/');
  const mostrar = (id) => { for (const v of document.querySelectorAll('.vista')) v.hidden = v.id !== id; };
  if (!porteria || !uid) { mostrar('v-error'); return; }
  try {
    const r = await fetch(`/api/pase/${encodeURIComponent(porteria)}/${encodeURIComponent(uid)}`);
    if (!r.ok) throw new Error();
    const p = await r.json();
    $('x-edificio').textContent = `${p.edificio} · ${p.destino}`;
    $('x-visitante').textContent = p.visitante;
    const fechas = p.desde === p.hasta ? fecha(p.desde) : `del ${fecha(p.desde)} al ${fecha(p.hasta)}`;
    $('x-detalle').textContent = `${fechas}${p.variasVeces ? ' · puede entrar varias veces' : ' · una sola entrada'} · autorizado por ${p.autorizadoPor}`;
    $('x-estado').textContent = p.estado;
    if (p.estado !== 'Vigente' && p.estado !== 'Programado') $('x-estado').classList.add('rojo');
    $('x-codigo').textContent = p.codigo;
    $('x-qr').src = `/api/pase/${encodeURIComponent(porteria)}/${encodeURIComponent(uid)}/qr.svg`;
    mostrar('v-pase');
  } catch { mostrar('v-error'); }
})();
