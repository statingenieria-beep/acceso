using System.IO.Compression;
using StatPorteria.Core.Common;
using StatPorteria.Core.Excel;
using StatPorteria.Server.Datos;
using StatPorteria.Server.Nube;

namespace StatPorteria.Server.Edificio;

/// <summary>
/// Cargue masivo del directorio desde el panel web, con la misma plantilla de Excel y las mismas reglas del programa.
/// La página envía el archivo dos veces: primero para ver qué cambiaría y luego, si la persona confirma, para aplicarlo.
/// Se aplica completo o nada en la base central del edificio; los PC y celulares lo reciben al sincronizar.
/// </summary>
public static class ImportacionWeb
{
    public const int MaxBytes = 4 * 1024 * 1024;

    /// <summary>Un .xlsx es un zip: se limita lo que ocupa descomprimido para que un archivo dañino no agote la memoria.</summary>
    public const long MaxDescomprimido = 64L * 1024 * 1024;

    private const string ProgramaAnterior =
        "Este edificio todavía usa el programa anterior en el PC de portería. Actualízalo a la versión 1.6.0 o superior para cargar el directorio desde la web.";

    // Leer un Excel grande gasta memoria: de a uno a la vez en todo el servidor.
    private static readonly SemaphoreSlim Leyendo = new(1, 1);

    public static void Mapear(RouteGroupBuilder g)
    {
        g.MapGet("/directorio/plantilla", () => Results.File(PlantillaDirectorio.Bytes(),
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", "Plantilla Directorio STAT.xlsx"));

        g.MapPost("/directorio/importar", async (bool? aplicar, HttpContext ctx, PorteriasNube nube, BaseServidor bs, CancellationToken ct) =>
        {
            var admin = ApiEdificio.Actual(ctx);
            if (await nube.PorteriaDePuestoAsync(admin.PuestoId, ct) is not { } central)
                return Results.Json(new { error = ProgramaAnterior }, statusCode: StatusCodes.Status409Conflict);

            using var archivo = await RecibirAsync(ctx.Request, ct);
            List<FilaDirectorio> filas;
            List<ErrorFila> errores;
            await Leyendo.WaitAsync(ct);
            try
            {
                ValidarZip(archivo);
                (filas, errores) = ImportadorDirectorio.Leer(archivo);
            }
            finally { Leyendo.Release(); }

            // Con filas mal escritas no se aplica nada: se devuelve la vista previa con los errores.
            var guardar = aplicar == true && errores.Count == 0;
            var resumen = await nube.ConBaseAsync(central, b =>
            {
                var importador = new ImportadorDirectorio(b, admin.ComoUsuario);
                return guardar ? importador.Aplicar(filas) : importador.VistaPrevia(filas);
            }, ct);
            errores.AddRange(resumen.Errores);
            var aplicado = guardar && resumen.Errores.Count == 0;

            if (aplicado && resumen.TieneCambios)
            {
                // Ya quedó guardado: aunque la persona cierre la página, se anota y se sincroniza.
                await using (var c = await bs.AbrirAsync(CancellationToken.None))
                    await bs.AuditarAsync(c, null, null, admin.EdificioId, "Directorio importado desde Excel (web)",
                        $"{resumen.DestinosNuevos.Count} destinos nuevos, {resumen.ContactosNuevos.Count} contactos nuevos, " +
                        $"{resumen.ContactosActualizados.Count} actualizados por {admin.Usuario}", CancellationToken.None);
                await nube.SincronizarPuestoAsync(admin.PuestoId, CancellationToken.None);
            }

            return Results.Ok(new
            {
                aplicado,
                resumen.TieneCambios,
                resumen.SinCambios,
                resumen.DestinosNuevos,
                contactosNuevos = resumen.ContactosNuevos.Select(Linea),
                contactosActualizados = resumen.ContactosActualizados.Select(Linea),
                errores = errores.OrderBy(e => e.Fila).Select(e => new { e.Fila, e.Mensaje }),
            });
        });
    }

    private static string Linea(FilaDirectorio f) => $"{f.Nombre} ({f.TipoPersona}, {f.TipoLugar} {f.Lugar})";

    private static async Task<MemoryStream> RecibirAsync(HttpRequest r, CancellationToken ct)
    {
        const string muyGrande = "El Excel supera 4 MB. Usa la plantilla y deja solo los datos del directorio.";
        if (r.ContentLength > MaxBytes) throw new ValidationException(muyGrande);
        var ms = new MemoryStream();
        var bloque = new byte[81920];
        int n;
        while ((n = await r.Body.ReadAsync(bloque, ct)) > 0)
        {
            if (ms.Length + n > MaxBytes) throw new ValidationException(muyGrande);
            ms.Write(bloque, 0, n);
        }
        if (ms.Length == 0) throw new ValidationException("Elige el archivo de Excel.");
        ms.Position = 0;
        return ms;
    }

    /// <summary>Descomprime contando, sin guardar: el tamaño que declara el propio zip no es de fiar.</summary>
    private static void ValidarZip(MemoryStream archivo)
    {
        try
        {
            using var zip = new ZipArchive(archivo, ZipArchiveMode.Read, leaveOpen: true);
            var bloque = new byte[81920];
            long total = 0;
            foreach (var parte in zip.Entries)
            {
                using var s = parte.Open();
                int n;
                while ((n = s.Read(bloque)) > 0)
                    if ((total += n) > MaxDescomprimido)
                        throw new ValidationException("El Excel es demasiado grande. Usa la plantilla y deja solo los datos del directorio.");
            }
        }
        catch (InvalidDataException)
        {
            throw new ValidationException("No se pudo interpretar el archivo. Usa la plantilla de STAT Portería y guárdalo como Libro de Excel (.xlsx).");
        }
        archivo.Position = 0;
    }
}
