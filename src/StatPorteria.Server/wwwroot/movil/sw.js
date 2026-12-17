'use strict';
// Guarda la app (pantallas, estilos e íconos) para que abra rápido. Los datos siempre se piden al servidor.
const VERSION = 'porteria-movil-2';
const ARCHIVOS = ['/movil/', '/movil/movil.css', '/movil/movil.js', '/movil/icono-192.png', '/marca/icono-oscuro.svg', '/marca/michroma.woff2'];

self.addEventListener('install', (e) => {
  e.waitUntil(caches.open(VERSION).then((c) => c.addAll(ARCHIVOS)).then(() => self.skipWaiting()));
});

self.addEventListener('activate', (e) => {
  e.waitUntil(caches.keys()
    .then((claves) => Promise.all(claves.filter((k) => k !== VERSION).map((k) => caches.delete(k))))
    .then(() => self.clients.claim()));
});

self.addEventListener('fetch', (e) => {
  const url = new URL(e.request.url);
  if (e.request.method !== 'GET' || url.origin !== location.origin || url.pathname.startsWith('/api/')) return;
  // Primero la red (para recibir siempre la versión nueva); sin red, lo guardado.
  e.respondWith(fetch(e.request)
    .then((r) => {
      if (r.ok && ARCHIVOS.includes(url.pathname)) { const copia = r.clone(); caches.open(VERSION).then((c) => c.put(e.request, copia)); }
      return r;
    })
    .catch(() => caches.match(e.request, { ignoreSearch: true }).then((r) => r || caches.match('/movil/'))));
});
