# STAT Portería

Programa de escritorio para Windows que controla visitantes y correspondencia en la portería de edificios
residenciales y de oficinas. Funciona sin internet en el PC de portería.

Es la reconstrucción desde cero de la versión 0.11 entregada como piloto.

## Estado

| Etapa | Contenido | Estado |
| --- | --- | --- |
| 1 | Proyecto base, base de datos, directorio de destinos y contactos, importación desde Excel | Hecha |
| 2 | Visitantes: ingreso, salida, búsqueda, fotos, autorización por WhatsApp | Hecha |
| 3 | Correspondencia: recepción, avisos manuales, entrega | Pendiente |
| 4 | Reporte mensual en Excel, copia automática y restaurar | Pendiente |
| 5 | Usuarios de portería, aviso de datos personales, licencia e instalador | Pendiente |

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
tests/StatPorteria.Core.Tests Pruebas automáticas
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
