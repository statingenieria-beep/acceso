'use strict';
// El nombre del edificio se escribe en la página y se inserta como texto (nunca HTML).
const nombre = document.getElementById('nombre');
const destino = document.getElementById('edificio');
nombre.value = new URLSearchParams(location.search).get('edificio') || '';
const pintar = () => { destino.textContent = nombre.value.trim() || 'este edificio'; };
nombre.addEventListener('input', pintar);
document.getElementById('imprimir').addEventListener('click', () => window.print());
pintar();
