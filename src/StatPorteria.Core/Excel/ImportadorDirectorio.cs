using System.Globalization;
using ClosedXML.Excel;
using Microsoft.Data.Sqlite;
using StatPorteria.Core.Common;
using StatPorteria.Core.Datos;
using StatPorteria.Core.Directorio;
using StatPorteria.Core.Usuarios;

namespace StatPorteria.Core.Excel;

public sealed record FilaDirectorio(
    int Fila,
    PlaceKind TipoLugar,
    string Lugar,
    ContactKind TipoPersona,
    string Nombre,
    string Telefono,
    string? Correo,
    bool AceptaWhatsApp,
    bool AceptaCorreo);

public sealed record ErrorFila(int Fila, string Mensaje)
{
    public override string ToString() => Fila > 0 ? $"Fila {Fila}: {Mensaje}" : Mensaje;
}

public sealed class ResumenImportacion
{
    public List<string> DestinosNuevos { get; } = [];
    public List<FilaDirectorio> ContactosNuevos { get; } = [];
    public List<FilaDirectorio> ContactosActualizados { get; } = [];
    public int SinCambios { get; set; }
    public List<ErrorFila> Errores { get; } = [];

    public bool TieneCambios => DestinosNuevos.Count + ContactosNuevos.Count + ContactosActualizados.Count > 0;
}

/// <summary>
/// Lee la plantilla del directorio, muestra qué cambiaría y lo aplica en una sola transacción.
/// Nunca elimina ni desactiva registros.
/// </summary>
public sealed class ImportadorDirectorio(BaseDeDatos db, Usuario usuario)
{
    public const long MaxBytes = 16 * 1024 * 1024;
    public const int MaxFilas = 5000;

    /// <summary>Lee el Excel. Si hay errores de formato, se devuelven con su número de fila.</summary>
    public static (List<FilaDirectorio> Filas, List<ErrorFila> Errores) Leer(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists) throw new ValidationException("No se encontró el archivo.");
        if (!string.Equals(info.Extension, ".xlsx", StringComparison.OrdinalIgnoreCase))
            throw new ValidationException("Usa un archivo .xlsx guardado desde la plantilla de STAT Portería.");
        if (info.Length > MaxBytes)
            throw new ValidationException("El Excel supera 16 MB. Usa la plantilla y conserva solo los datos del directorio.");

        FileStream stream;
        try
        {
            stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        }
        catch (IOException)
        {
            throw new ValidationException("No se pudo leer el Excel. Guarda y cierra el archivo en Excel antes de importarlo.");
        }
        using (stream) return Leer(stream);
    }

    /// <summary>Lee el Excel ya abierto (o recibido por el servidor web).</summary>
    public static (List<FilaDirectorio> Filas, List<ErrorFila> Errores) Leer(Stream stream)
    {
        XLWorkbook wb;
        try
        {
            wb = new XLWorkbook(stream);
        }
        catch (Exception)
        {
            throw new ValidationException("No se pudo interpretar el archivo. Usa la plantilla de STAT Portería y guárdalo como Libro de Excel (.xlsx).");
        }

        using (wb)
        {
            if (!wb.TryGetWorksheet(PlantillaDirectorio.Hoja, out var ws))
                throw new ValidationException($"No se encontró la hoja \"{PlantillaDirectorio.Hoja}\". Conserva el nombre de la hoja de la plantilla.");

            var headers = PlantillaDirectorio.Encabezados;
            for (var i = 0; i < headers.Length; i++)
            {
                var actual = TextKeys.Key(ws.Cell(1, i + 1).GetString());
                if (actual != TextKeys.Key(headers[i]))
                    throw new ValidationException($"La columna {i + 1} debe decir \"{headers[i]}\". Usa la plantilla original.");
            }

            var filas = new List<FilaDirectorio>();
            var errores = new List<ErrorFila>();
            var lastRow = ws.LastRowUsed()?.RowNumber() ?? 1;

            for (var r = 2; r <= lastRow; r++)
            {
                var cells = Enumerable.Range(1, headers.Length).Select(col => ws.Cell(r, col)).ToArray();
                if (cells.All(c => c.IsEmpty())) continue;

                if (filas.Count + errores.Count >= MaxFilas)
                    throw new ValidationException("La carga admite hasta 5.000 personas por archivo.");

                try
                {
                    filas.Add(LeerFila(r, cells));
                }
                catch (ValidationException ex)
                {
                    errores.Add(new ErrorFila(r, ex.Message));
                }
            }

            if (filas.Count == 0 && errores.Count == 0)
                throw new ValidationException("La hoja Directorio está vacía. Agrega al menos una persona desde la fila 2.");

            return (filas, errores);
        }
    }

    private static FilaDirectorio LeerFila(int r, IXLCell[] cells)
    {
        foreach (var cell in cells)
        {
            if (cell.HasFormula)
                throw new ValidationException($"no se admiten fórmulas (celda {cell.Address}). Pega el resultado como valor.");
        }

        var tipoLugar = TextKeys.Key(Texto(cells[0])) switch
        {
            "APARTAMENTO" or "APTO" => PlaceKind.Apartamento,
            "OFICINA" => PlaceKind.Oficina,
            _ => throw new ValidationException("en Tipo de lugar usa Apartamento u Oficina."),
        };
        var tipoPersona = TextKeys.Key(Texto(cells[2])) switch
        {
            "RESIDENTE" => ContactKind.Residente,
            "EMPLEADO" => ContactKind.Empleado,
            _ => throw new ValidationException("en Tipo de persona usa Residente o Empleado."),
        };

        var aceptaWa = SiNo(Texto(cells[6]), "Acepta WhatsApp");
        var aceptaCorreo = SiNo(Texto(cells[7]), "Acepta correo");

        var place = DirectorioService.ValidarDestino(new Place { Kind = tipoLugar, Label = Texto(cells[1]) });
        var contact = DirectorioService.ValidarContacto(new Contact
        {
            Kind = tipoPersona,
            FullName = Texto(cells[3]),
            Phone = Texto(cells[4]),
            Email = Texto(cells[5]),
            WhatsAppOptIn = aceptaWa,
            EmailOptIn = aceptaCorreo,
        });

        return new FilaDirectorio(r, place.Kind, place.Label, contact.Kind, contact.FullName, contact.Phone,
            contact.Email, contact.WhatsAppOptIn, contact.EmailOptIn);
    }

    private static string Texto(IXLCell cell)
    {
        var v = cell.Value;
        if (v.IsError)
            throw new ValidationException($"hay un error de Excel en la celda {cell.Address}.");
        if (v.IsNumber)
            return v.GetNumber().ToString("0.##########", CultureInfo.InvariantCulture);
        return v.IsBlank ? string.Empty : cell.GetString();
    }

    private static bool SiNo(string value, string columna) => TextKeys.Key(value) switch
    {
        "" or "NO" or "N" or "0" or "FALSE" or "FALSO" => false,
        "SI" or "S" or "X" or "1" or "TRUE" or "VERDADERO" => true,
        _ => throw new ValidationException($"en {columna} usa Sí o No."),
    };

    /// <summary>Calcula qué cambiaría sin modificar la base de datos.</summary>
    public ResumenImportacion VistaPrevia(IReadOnlyList<FilaDirectorio> filas)
    {
        usuario.ExigirAdministrador();
        using var c = db.Abrir();
        using var tx = c.BeginTransaction();
        var resumen = Planear(c, tx, filas, aplicar: false);
        tx.Rollback();
        return resumen;
    }

    /// <summary>Aplica la importación completa o nada.</summary>
    public ResumenImportacion Aplicar(IReadOnlyList<FilaDirectorio> filas)
    {
        usuario.ExigirAdministrador();
        using var c = db.Abrir();
        using var tx = c.BeginTransaction();
        var resumen = Planear(c, tx, filas, aplicar: true);
        if (resumen.Errores.Count > 0)
        {
            tx.Rollback();
            return resumen;
        }
        UsuariosService.Auditar(c, tx, usuario.Id, "Directorio importado desde Excel",
            $"{resumen.DestinosNuevos.Count} destinos nuevos, {resumen.ContactosNuevos.Count} contactos nuevos, {resumen.ContactosActualizados.Count} actualizados");
        tx.Commit();
        return resumen;
    }

    private static ResumenImportacion Planear(SqliteConnection c, SqliteTransaction tx,
        IReadOnlyList<FilaDirectorio> filas, bool aplicar)
    {
        var resumen = new ResumenImportacion();

        var destinos = DirectorioService.LeerDestinos(c, "active = 1", tx)
            .ToDictionary(p => (p.Kind, TextKeys.Key(p.Label)));
        var contactos = DirectorioService.LeerContactos(c, "active = 1", tx)
            .ToDictionary(x => (x.PlaceId, x.Kind, TextKeys.Key(x.FullName)));

        var vistos = new Dictionary<(PlaceKind, string, ContactKind, string), int>();
        long nextFakeId = -1;

        foreach (var f in filas)
        {
            var personKey = (f.TipoLugar, TextKeys.Key(f.Lugar), f.TipoPersona, TextKeys.Key(f.Nombre));
            if (vistos.TryGetValue(personKey, out var first))
            {
                resumen.Errores.Add(new ErrorFila(f.Fila, $"la misma persona ya aparece en la fila {first}."));
                continue;
            }
            vistos[personKey] = f.Fila;

            var placeKey = (f.TipoLugar, TextKeys.Key(f.Lugar));
            if (!destinos.TryGetValue(placeKey, out var place))
            {
                place = aplicar
                    ? DirectorioService.GuardarDestino(c, tx, new Place { Kind = f.TipoLugar, Label = f.Lugar })
                    : new Place { Id = nextFakeId--, Kind = f.TipoLugar, Label = f.Lugar };
                destinos[placeKey] = place;
                resumen.DestinosNuevos.Add(place.DisplayName);
            }

            var nuevo = new Contact
            {
                PlaceId = place.Id,
                Kind = f.TipoPersona,
                FullName = f.Nombre,
                Phone = f.Telefono,
                Email = f.Correo,
                WhatsAppOptIn = f.AceptaWhatsApp,
                EmailOptIn = f.AceptaCorreo,
            };

            if (contactos.TryGetValue((place.Id, f.TipoPersona, TextKeys.Key(f.Nombre)), out var actual))
            {
                var cambia = actual.Phone != f.Telefono || actual.Email != f.Correo ||
                             actual.WhatsAppOptIn != f.AceptaWhatsApp || actual.EmailOptIn != f.AceptaCorreo;
                if (!cambia)
                {
                    resumen.SinCambios++;
                    continue;
                }
                if (aplicar)
                    DirectorioService.GuardarContacto(c, tx, nuevo with { Id = actual.Id, FullName = actual.FullName });
                resumen.ContactosActualizados.Add(f);
            }
            else
            {
                if (aplicar) DirectorioService.GuardarContacto(c, tx, nuevo);
                resumen.ContactosNuevos.Add(f);
            }
        }

        return resumen;
    }
}
