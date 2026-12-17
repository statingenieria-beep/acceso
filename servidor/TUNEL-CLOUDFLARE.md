# Publicar el servidor en internet con Cloudflare (porteria.mystatapp.com)

Con el túnel, los administradores de los edificios entran a **https://porteria.mystatapp.com/edificio/** desde
cualquier lugar, y los PC de portería de otros edificios sincronizan por internet. No hay que abrir puertos en el
router: el NAS se conecta hacia Cloudflare.

Por seguridad, desde internet **solo** se abre el panel de los edificios y lo que usan los PC de portería.
El panel de STAT (edificios, licencias y usuarios de STAT) sigue funcionando únicamente en la red de la oficina:
`http://192.168.110.2:8090`.

## Antes de empezar

- El dominio **mystatapp.com** debe estar agregado a tu cuenta de Cloudflare (en el inicio de Cloudflare aparece
  en la lista de dominios con estado **Activo**). Si no aparece, primero agrégalo con **Agregar un dominio** y cambia
  los servidores de nombres donde lo compraste, como indica Cloudflare.
- El servidor de STAT debe estar en la versión 1.5.0 o posterior (`http://192.168.110.2:8090/salud`).

## Paso 1. Crear el túnel en Cloudflare

1. Entra a <https://dash.cloudflare.com> con tu cuenta.
2. En el menú de la izquierda abre **Networking** y luego **Tunnels**.
3. Clic en **Create a tunnel**.
4. Nombre: `stat-nas`. Clic en **Create Tunnel**.
5. En la pantalla de instalación elige **Docker**. Aparece un comando parecido a:
   `docker run cloudflare/cloudflared:latest tunnel --no-autoupdate run --token eyJhIjoi...`
6. Copia **solo el texto largo que va después de `--token `** (empieza por `eyJ`). Pégalo por ahora en un bloc de
   notas. **No cierres esta pestaña.**

## Paso 2. Iniciar el túnel en el NAS

1. Descarga el archivo `tunel-cloudflare.yml` (viene junto con este instructivo).
2. Ábrelo con el Bloc de notas y reemplaza `PEGA-AQUI-EL-TOKEN` por el texto que copiaste. Guarda.
3. En el NAS abre **Container Manager** → **Proyecto** → **Crear**.
   - Nombre del proyecto: `stat-tunel`
   - Ruta: crea una carpeta nueva, por ejemplo `docker/stat-tunel`.
   - Origen: **Crear docker-compose.yml** y pega todo el contenido del archivo editado.
4. Clic en **Siguiente** hasta **Listo**. El proyecto debe quedar en verde (**En ejecución**).
5. Vuelve a la pestaña de Cloudflare: en pocos segundos el túnel aparece **Connected/Healthy**. Clic en **Continue**.

## Paso 3. Publicar el subdominio

1. En **Networking** → **Tunnels**, abre `stat-nas`, pestaña **Routes**.
2. **Add route** → **Published application**.
   - Subdomain: `porteria`
   - Domain: `mystatapp.com`
   - Path: déjalo vacío
   - Service URL: `http://localhost:8090`
3. Clic en **Add route**.

## Paso 4. Probar

- Desde el celular **con datos (sin wifi)** abre <https://porteria.mystatapp.com/salud>: debe mostrar la versión.
- Abre <https://porteria.mystatapp.com/edificio/> y entra con un administrador de portería.
- <https://porteria.mystatapp.com/> lleva solo al panel del edificio; el panel de STAT no abre desde internet.

## PC de portería en otros edificios

En **Servidor y nube** escribe como dirección `porteria.mystatapp.com` (el programa agrega `https://`).
Los PC que están en la red de la oficina pueden seguir con `192.168.110.2:8090`.

## Si algo falla

- Túnel **Down** en Cloudflare: revisa que el proyecto `stat-tunel` esté en ejecución y que el token esté completo.
- Error 502 en el navegador: el túnel funciona pero no llega al servidor; revisa que `stat-porteria` esté en
  ejecución y que `http://192.168.110.2:8090/salud` responda en la oficina.
- Para quitar el acceso desde internet basta con **Detener** el proyecto `stat-tunel`.
- Abrir también el panel de STAT desde internet (no recomendado sin protección extra): agrega
  `STAT_PANEL_INTERNET: "1"` en `environment` del servicio `servidor` del proyecto `stat-porteria`. Lo indicado es
  protegerlo antes con Cloudflare Access (inicio de sesión de Cloudflare con tu correo).
