# Instalar el servidor de STAT Portería en el Synology DS923+

Esta primera versión del servidor maneja **edificios, licencias y PC de portería activados**.
Por ahora queda solo dentro de tu red (no se publica en internet); eso llega en la etapa de Cloudflare Tunnel.

## Lo que necesitas

- DSM 7.2 o posterior con **Container Manager** instalado (Centro de paquetes → Container Manager).
- El archivo `STAT-Servidor-NAS.zip` que genera GitHub. Trae:
  - `stat-porteria-servidor.tar` (la imagen del servidor),
  - `docker-compose.yml`, `ejemplo.env` y este instructivo.

## Paso 1. Carpeta del proyecto

1. En **File Station**, dentro de la carpeta compartida `docker` (Container Manager la crea), crea la carpeta
   `stat-porteria`.
2. Sube ahí `docker-compose.yml` y `ejemplo.env`.
3. Crea dentro dos carpetas vacías: `postgres` y `copias`.

## Paso 2. Claves (archivo .env)

1. Descarga `ejemplo.env` a tu PC, ábrelo con el Bloc de notas y cambia todos los valores:
   - `CLAVE_BASE_DATOS`: larga, solo letras y números.
   - `CLAVE_MAESTRA`: mínimo 32 caracteres. **Guárdala en un lugar seguro** (por ejemplo tu gestor de contraseñas).
   - `ADMIN_USUARIO`, `ADMIN_NOMBRE` y `ADMIN_CLAVE`: tu usuario para entrar al panel (contraseña de 8 caracteres o más).
2. Guárdalo con el nombre `.env` (con el punto al inicio) y súbelo a `docker/stat-porteria`.

## Paso 3. Importar la imagen

1. Descomprime `STAT-Servidor-NAS.zip` en tu PC.
2. **Container Manager → Imagen → Agregar → Agregar desde archivo** y elige `stat-porteria-servidor.tar`.
3. Debe aparecer `stat-porteria-servidor` con la etiqueta `latest`.

## Paso 4. Crear el proyecto

1. **Container Manager → Proyecto → Crear**.
2. Nombre: `stat-porteria`. Ruta: `docker/stat-porteria`.
3. Origen: **Usar docker-compose.yml existente**. Sigue y pulsa **Listo**.
4. Se levantan tres contenedores: `db` (base de datos), `servidor` y `copias` (copia diaria de la base).

## Paso 5. Probar

1. Desde un PC de la misma red abre `http://IP-DEL-NAS:8090` (la IP la ves en Panel de control → Red).
2. Entra con `ADMIN_USUARIO` y `ADMIN_CLAVE`.
3. Crea un edificio de prueba y una licencia: el panel te muestra un **código de activación** una sola vez.
4. En `http://IP-DEL-NAS:8090/salud` debe verse `{"estado":"ok", ...}`.

Después del primer arranque puedes borrar `ADMIN_CLAVE` del `.env`: el usuario ya quedó creado.

## Actualizar a una versión nueva

1. Importa el nuevo `stat-porteria-servidor.tar` (Paso 3; reemplaza la imagen `latest`).
2. **Proyecto → stat-porteria → Acción → Compilar** (o Detener y Iniciar). Los datos se conservan en `postgres`.

## Copias de seguridad

- El contenedor `copias` guarda cada día `copias/stat-AAAAMMDD-HHMM.sql.gz` y conserva las últimas 30.
- Configura **Hyper Backup** del NAS para copiar la carpeta `docker/stat-porteria` (incluido `.env`) a un disco
  externo o a la nube. Sin una copia fuera del NAS, si el NAS falla se pierde todo.
- Para restaurar se necesita la copia **y** la misma `CLAVE_MAESTRA`.

## Seguridad

- La base de datos no queda expuesta fuera de Docker; solo el puerto del panel (8090).
- No abras el puerto 8090 en el router. Para acceder desde internet usaremos Cloudflare Tunnel (etapa 5).
- Las contraseñas se guardan con PBKDF2-SHA256; 5 intentos fallidos bloquean el usuario 5 minutos.
- Las licencias van firmadas digitalmente (ECDSA P-256): el programa de portería detecta cualquier cambio.
