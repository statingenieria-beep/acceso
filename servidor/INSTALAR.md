# Instalar el servidor de STAT Portería en el Synology DS923+

Esta primera versión del servidor maneja **edificios, licencias y PC de portería activados**.
Por ahora queda solo dentro de tu red (no se publica en internet); eso llega en la etapa de Cloudflare Tunnel.
No hay que escribir claves en ningún archivo: el servidor las genera solo.

## Lo que necesitas

- DSM 7.2 o posterior con **Container Manager** instalado (Centro de paquetes → Container Manager).
- El archivo `STAT-Servidor-NAS.zip` que genera GitHub. Trae `stat-porteria-servidor.tar` (la imagen),
  `docker-compose.yml` y este instructivo.

## Paso 1. Carpeta del proyecto

1. En **File Station**, dentro de la carpeta compartida `docker`, crea la carpeta `stat-porteria`
   (si ya la habías creado, borra lo que tenía, incluido `.env`).
2. Sube ahí `docker-compose.yml`.
3. Crea dentro una carpeta vacía llamada `copias`.

## Paso 2. Importar la imagen

1. En tu PC, clic derecho sobre `STAT-Servidor-NAS.zip` → **Extraer todo**.
2. En DSM abre **Container Manager → Imagen → Agregar (o Importar) → Agregar desde archivo**.
3. Elige **Desde este equipo**, busca `stat-porteria-servidor.tar` y acepta. Espera a que termine.
4. Debe aparecer `stat-porteria-servidor` con la etiqueta `latest`.

## Paso 3. Crear el proyecto

1. **Container Manager → Proyecto → Crear**.
2. Nombre: `stat-porteria`. Ruta: `docker/stat-porteria`.
3. Origen: **Usar docker-compose.yml existente**. Sigue con **Siguiente** hasta **Listo**
   (si pregunta por Web Station o un portal web, déjalo sin marcar).
4. Se levantan tres contenedores: `db` (base de datos), `servidor` y `copias`. La primera vez descarga PostgreSQL,
   así que puede tardar un par de minutos.

## Paso 4. Crear tu usuario

1. Desde un PC de la misma red abre `http://IP-DEL-NAS:8090` (la IP la ves en Panel de control → Red).
2. La primera vez el panel pide **crear el administrador**: escribe tu nombre, usuario y contraseña.
3. Crea un edificio de prueba y una licencia: el panel muestra un **código de activación** una sola vez.

`http://IP-DEL-NAS:8090/salud` debe mostrar `{"estado":"ok", ...}`.

## Si algo falla

Container Manager → **Proyecto → stat-porteria → Contenedor** → clic en el contenedor (`servidor` o `db`) →
**Registro**. Envía una captura de las últimas líneas.

## Actualizar a una versión nueva

1. Importa el nuevo `stat-porteria-servidor.tar` (Paso 2). Si pregunta si reemplaza la imagen existente, acepta.
2. **Proyecto → stat-porteria → Detener**.
3. Con el proyecto seleccionado: **Acción → Limpiar** y luego **Iniciar**. Limpiar quita solo los contenedores; al
   iniciar se crean de nuevo con la imagen nueva. Los datos se conservan (están en los volúmenes).
4. Revisa `http://IP-DEL-NAS:8090/salud`: debe mostrar la versión nueva (por ejemplo `"version":"1.1.0"`).

## Copias de seguridad

- El contenedor `copias` guarda cada día `copias/stat-AAAAMMDD.sql.gz`, `copias/nube-AAAAMMDD.tar.gz` (datos de cada edificio) y `copias/clave-maestra.txt`; conserva 30 días.
- En `copias/fotos` quedan las fotos de los visitantes (cifradas); cada día se agregan solo las nuevas.
- Configura **Hyper Backup** para copiar la carpeta `docker/stat-porteria/copias` a un disco externo o a la nube.
  Sin una copia fuera del NAS, si el NAS falla se pierde todo.
- `clave-maestra.txt` protege la firma de las licencias: trátala como una contraseña.

### Restaurar en un servidor nuevo (probado el 28-dic-2026)

Lo hace STAT con soporte técnico; el orden importa:

1. Con el servidor detenido y una base de datos vacía: `gunzip -c stat-AAAAMMDD.sql.gz | psql -U stat -d stat`.
2. En el volumen de datos (`/datos`): copia `clave-maestra.txt`. Sin ese archivo no se puede leer nada de lo cifrado.
3. Descomprime `nube-AAAAMMDD.tar.gz` del **mismo día** y deja cada `ID.db` como `/datos/nube/ID/porteria.db`.
4. Copia lo que hay en `copias/fotos/` dentro de `/datos/nube/`.
5. El dueño de `/datos` debe ser el usuario del servidor (`chown -R 1654 /datos`). Inicia el servidor y revisa `/salud`.

## Seguridad

- La base de datos no tiene puertos abiertos; solo el panel (puerto 8090) dentro de tu red.
- No abras el puerto 8090 en el router. Para acceder desde internet usaremos Cloudflare Tunnel.
- La red interna del proyecto usa siempre la subred `172.30.0.0/24`. Si activas el cortafuegos de DSM, permite esa subred
  para que no bloquee el servidor. Si cambias la subred en un proyecto que ya existe: Detener → Acción → Limpiar → Iniciar.
- Crea tu usuario apenas instales: mientras no exista, cualquiera en tu red podría crearlo.
- Contraseñas con PBKDF2-SHA256; 5 intentos fallidos bloquean 5 minutos.
- Licencias firmadas digitalmente (ECDSA P-256): el programa de portería detecta cualquier cambio.
