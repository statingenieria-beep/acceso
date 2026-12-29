# STAT Portería

Programa de escritorio para Windows que controla visitantes y correspondencia en la portería de edificios
residenciales y de oficinas. Funciona sin internet en el PC de portería.

Es la reconstrucción desde cero de la versión 0.11 entregada como piloto.

## Estado

| Etapa | Contenido | Estado |
| --- | --- | --- |
| 1 | Proyecto base, base de datos, directorio de destinos y contactos, importación desde Excel | Hecha |
| 2 | Visitantes: ingreso, salida, búsqueda, fotos, autorización por WhatsApp | Hecha |
| 3 | Correspondencia: recepción, avisos manuales, entrega | Hecha |
| 4 | Reporte mensual en Excel, copias cifradas (automática diaria y con contraseña) y restaurar | Hecha |
| 5 | Usuarios con inicio de sesión y roles (administrador y vigilante), registro de actividad | Hecha |
| 6 | Aviso de datos personales e instalador (licencias: ver abajo) | Pendiente |

## Servidor (nube en el NAS)

`src/StatPorteria.Server`: servicio ASP.NET Core (.NET 10) + PostgreSQL en Docker, pensado para el Synology de STAT.
Etapa 1: edificios, licencias con código de activación, PC de portería activados, licencias firmadas (ECDSA P-256,
válidas 15 días sin conexión) y un panel web para STAT. Instalación paso a paso: [servidor/INSTALAR.md](servidor/INSTALAR.md).
Pruebas: `dotnet test tests/StatPorteria.Server.Tests` con un PostgreSQL disponible (`STAT_TEST_PG`).

### Sincronización portería → servidor

- El administrador activa el PC en **Servidor y nube** con la dirección del servidor, el código de la licencia y un
  nombre de puesto. El token del puesto se guarda cifrado y la clave pública del servidor queda fijada para verificar
  las licencias que lleguen después.
- Disparadores de SQLite anotan cada cambio (destinos, contactos, visitas, correspondencia, avisos y usuarios) en
  `sync_changes`. Cada minuto el programa envía lotes de hasta 300 registros a `POST /api/sync/subir`; si no hay
  conexión, quedan en cola y se envían después. Al activar se encola todo lo existente.
- No salen del PC: cédula completa (solo la enmascarada), fotos (solo si hay o no), huellas ni datos cifrados.
  Las contraseñas viajan como huella PBKDF2 para el futuro inicio de sesión web del administrador.
- El servidor guarda cada registro como JSON en `datos_edificio` por edificio y puesto, y responde con la licencia
  renovada. Con licencia suspendida o vencida rechaza el envío (403) y entrega la licencia actual.

### Panel web del administrador del edificio (`/edificio/`)

- Entra con el mismo usuario y contraseña de administrador del programa (la huella PBKDF2 llega por la
  sincronización). Los vigilantes no entran; un usuario que debe cambiar su contraseña primero lo hace en el programa.
  Bloqueo de 5 minutos tras 5 intentos fallidos. La sesión se corta si el usuario deja de ser administrador, se
  desactiva el puesto o se suspende/vence la licencia.
- Muestra contadores, visitantes, correspondencia y directorio, y descarga el reporte mensual en Excel.
- Un administrador de varios edificios (o varias porterías) entra una sola vez: la sesión guarda todos los puestos
  donde ese usuario es administrador y la contraseña coincide (`sesiones_edificio_accesos`), y un selector arriba
  cambia cuál se ve (`GET /api/edificio/accesos`, `POST /api/edificio/elegir`). Se muestra la licencia de cada uno.
- `PorteriaVirtual` arma en el servidor una copia SQLite de solo lectura con los datos sincronizados del puesto y
  usa la misma lógica del núcleo (listas, búsquedas y `ReporteMensual`); se rehace cuando llegan cambios.

### Editar el directorio desde la web (servidor 1.3.1 + programa 1.2.1)

- El administrador agrega, edita o desactiva apartamentos, oficinas y contactos en `/edificio/`. El servidor valida
  con las mismas reglas del núcleo y deja el cambio en cola (`comandos_puesto`, máximo 200 pendientes por puesto).
- La respuesta de `POST /api/sync/subir` trae los cambios pendientes. El PC los aplica con `DirectorioService`
  a nombre del administrador que los pidió (si sigue activo y con rol administrador), los anota en `sync_applied`
  para aplicarlos una sola vez e informa el resultado (`aplicados`) en el siguiente envío.
- El panel muestra cada cambio como "Esperando a portería", "Aplicado" o "No se aplicó" con el motivo.
- Un programa de portería anterior a 1.2.0 ignora los cambios: quedan esperando hasta que se actualice. El programa
  envía su versión (`X-Stat-Programa`), el servidor la guarda por puesto y el panel avisa si hay que actualizar.
- Al aplicar cambios, el programa refresca la pantalla abierta (destinos en Visitantes y Correspondencia, Directorio).
  La barra inferior muestra la versión del programa.

### Licencias en el programa (programa 1.3.0 + servidor 1.4.0)

- `ControlLicencia` (núcleo) decide si se puede registrar. Sin activar: prueba de 90 días. Activado: la licencia
  firmada por el servidor (ECDSA) da el vencimiento, el estado y hasta cuándo vale sin conexión (15 días).
- Aviso 15 días antes de vencer. Vencida, suspendida o sin conexión: 7 días de gracia con aviso rojo y luego
  **modo consulta** (decisión de STAT): no se registran ingresos ni paquetes nuevos; sí se puede ver, dar salidas,
  avisar y entregar paquetes, y sacar copias y reportes. `PoliticaVencida` también admite bloqueo o solo avisos.
- Atrasar el reloj del PC no da días extra: se usa la hora más alta ya vista (`license_state`, que no se borra al
  desvincular). El aviso se muestra arriba de todas las pantallas del programa.
- Panel de STAT: pestaña **Vencimientos** con todas las licencias ordenadas por fecha, contadores y "Renovar 1 año".

### Acceso desde internet (servidor 1.5.0)

- Túnel de Cloudflare en el NAS (proyecto aparte `stat-tunel`, `network_mode: host`), sin abrir puertos.
  Guía: [servidor/TUNEL-CLOUDFLARE.md](servidor/TUNEL-CLOUDFLARE.md). Dirección: `https://porteria.mystatapp.com`.
- Lo que llega por Cloudflare (cabecera `CF-Connecting-IP`) solo puede usar el panel del edificio, la activación,
  licencia y sincronización de los PC y `/salud`; el panel de STAT responde 404 salvo `STAT_PANEL_INTERNET=1`.
  Se agrega HSTS y las cookies salen con `Secure`.
- En el programa, una dirección sin `http(s)://` usa https si es un dominio de internet y http si es de la red local.

## Tecnología

- C# con .NET 10 (soporte de Microsoft hasta noviembre de 2028).
- Windows Forms para la interfaz. Requiere Windows 10 versión 2004 o posterior (la cámara usa Windows.Media.Capture).
- SQLite para los datos (`%LOCALAPPDATA%\STAT Porteria\porteria.db`). Las fotos de visitantes se guardan
  reducidas en la carpeta `Fotos` junto a la base de datos.
- ClosedXML para leer y escribir Excel.

## Estructura

```
src/StatPorteria.Core        Lógica y datos (sin interfaz; se prueba en cualquier sistema)
src/StatPorteria.App         Interfaz Windows Forms
src/StatPorteria.Server      Servidor (NAS): licencias, puestos, sincronización y panel web
tests/StatPorteria.Core.Tests Pruebas automáticas del núcleo
tests/StatPorteria.Server.Tests Pruebas del servidor (PostgreSQL)
```

## Compilar y probar

Requiere el SDK de .NET 10.

```
dotnet test
dotnet run --project src/StatPorteria.App        # solo en Windows
```

Para generar el ejecutable de un solo archivo:

```
dotnet publish src/StatPorteria.App -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish
```

Cada cambio en GitHub compila, ejecuta las pruebas y deja el ejecutable descargable en la pestaña
**Actions**, como artefacto `STAT-Porteria-win-x64`.

## Directorio y plantilla de Excel

La plantilla se genera desde la aplicación (Directorio > Guardar plantilla) y tiene estas columnas:

Tipo de lugar · Apartamento u oficina · Tipo de persona · Nombre completo · Teléfono · Correo · Acepta WhatsApp · Acepta correo

La importación muestra una vista previa, aplica todo o nada y nunca borra registros.

Desde el servidor 2.7.0 el administrador también la hace en `/edificio/` (Directorio > Cargar desde Excel), con la misma
plantilla y las mismas reglas (`ImportadorDirectorio`): `GET /api/edificio/directorio/plantilla` y
`POST /api/edificio/directorio/importar?aplicar=false|true` (el .xlsx en el cuerpo, máximo 4 MB). Se aplica en la base
central del edificio y los PC y celulares la reciben en su siguiente sincronización. No pasa por `comandos_puesto`.

## Tutorial

`/tutorial` en el servidor lleva al video de YouTube (dirección en `Program.cs`). Lo enlazan el registro y el panel de
`/edificio/`, la app de celular y el programa del PC (inicio de sesión y menú), así que para cambiar el video basta con
cambiar esa dirección. Desde el servidor 2.8.0 y el programa 1.13.0.

## Interfaz

- Menú lateral con Inicio, Visitantes y Correspondencia (y, para el administrador, Directorio, Reportes y copias,
  y Usuarios). Atajos: F1 Inicio, F2 Visitantes, F3 Correspondencia.
- **Inicio**: un campo para escanear la cédula (Enter abre el ingreso con los datos del visitante si ya es conocido),
  botones de Registrar ingreso y Recibir paquete, contadores del día y las listas de visitantes dentro (con su
  botón de Salida) y paquetes por entregar (Avisar y Entregar).
- Formularios por pasos: ingreso (quién es, a dónde va, quién autoriza; foto y placa opcionales) y recepción
  (para quién es, qué llegó).

## Usuarios y roles

- El primer uso pide crear la cuenta del **administrador**. Después, cada persona entra con su usuario y contraseña.
- **Administrador**: todo. Directorio, reportes, copias de seguridad, restaurar y la pestaña Usuarios.
- **Vigilante / portería**: registra visitantes y salidas, recibe correspondencia, prepara avisos y registra entregas.
  No ve ni puede usar el directorio, los reportes, las copias ni los usuarios. Los permisos se comprueban también en
  `StatPorteria.Core`, no solo ocultando pestañas.
- El administrador crea los usuarios con una contraseña temporal; al primer ingreso el programa obliga a cambiarla.
- Contraseñas guardadas con PBKDF2-SHA256 (600.000 iteraciones y sal). Tras 5 intentos fallidos el usuario queda
  bloqueado 5 minutos; el administrador puede restablecer la contraseña y desbloquearlo.
- Siempre queda al menos un administrador activo. Los usuarios no se borran: se desactivan y sus registros se conservan.
- Cada visita guarda quién registró el ingreso y la salida; cada envío, quién lo recibió, avisó y entregó.
  El reporte mensual incluye esas columnas.
- Registro de actividad (pestaña Usuarios): ingresos, intentos fallidos, cambios al directorio, importaciones,
  reportes, copias, restauraciones y cambios de usuarios.

## Protección de datos

- **Cédulas:** la base de datos guarda una huella (HMAC-SHA256) para buscar, los últimos 4 dígitos para mostrar
  y el número cifrado con AES-256-GCM. El número completo nunca queda en claro.
- **Fotos:** se guardan cifradas (`.stf`, AES-256-GCM) y solo se descifran en memoria para verlas.
- La clave de datos se guarda en `clave.datos`, protegida por Windows (DPAPI) para el usuario actual, y viaja
  dentro de las copias de seguridad (que van cifradas) para poder restaurar en otro PC.
- Los datos guardados en claro por versiones anteriores se convierten solos al abrir la app.

## Copias de seguridad

- **Automáticas:** al abrir la app se crea una copia del día en `%LOCALAPPDATA%\STAT Porteria\Copias`
  (se conservan 14). Van cifradas con una clave de este PC protegida por Windows (DPAPI), así que solo sirven
  en este mismo PC y usuario.
- **Con contraseña:** Reportes > Crear copia con contraseña. Sirve para restaurar en otro PC. Sin la contraseña
  no se puede abrir.
- Formato `.statbk`: zip con la base de datos y las fotos, cifrado por bloques con AES-256-GCM. La clave sale de
  la contraseña con PBKDF2-SHA256 (600.000 iteraciones). Se detectan archivos alterados o recortados.
- Antes de restaurar se revisa la copia (integridad y versión) y se guarda el estado actual como
  `antes-de-restaurar-*.statbk`.
