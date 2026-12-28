using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using StatPorteria.Core.Common;
using StatPorteria.Core.Datos;

namespace StatPorteria.Core.Visitas;

/// <summary>Pase de un visitante preautorizado por un residente.</summary>
public sealed record Pase
{
    public long Id { get; init; }
    public string Uid { get; init; } = "";
    public string Codigo { get; init; } = "";
    public long PlaceId { get; init; }
    public string Destino { get; init; } = "";
    public long? ContactId { get; init; }
    public string? Visitado { get; init; }
    /// <summary>Cédula completa: solo se llena al buscar el código en portería (para prellenar el ingreso).</summary>
    public string? Documento { get; init; }
    public string DocumentoEnmascarado { get; init; } = "";
    public string Nombres { get; init; } = "";
    public string Apellidos { get; init; } = "";
    public string? Placa { get; init; }
    public DateOnly Desde { get; init; }
    public DateOnly Hasta { get; init; }
    public bool VariasVeces { get; init; }
    public int Usos { get; init; }
    public DateTime? UltimoUso { get; init; }
    public bool Cancelado { get; init; }
    public string AutorizadoPor { get; init; } = "";
    public DateTime Creado { get; init; }

    public string NombreCompleto => $"{Nombres} {Apellidos}".Trim();

    /// <summary>Vigente: no cancelado, dentro de las fechas y sin usar (o de varias veces).</summary>
    public bool VigenteEl(DateOnly hoy) => !Cancelado && hoy >= Desde && hoy <= Hasta && (VariasVeces || Usos == 0);

    public string Estado(DateOnly hoy) =>
        Cancelado ? "Cancelado" :
        hoy > Hasta ? "Vencido" :
        !VariasVeces && Usos > 0 ? "Usado" :
        hoy < Desde ? "Programado" : "Vigente";
}

/// <summary>Lo que el residente escribe al preautorizar una visita.</summary>
public sealed record NuevoPase
{
    public long PlaceId { get; init; }
    public long? ContactId { get; init; }
    public string? Documento { get; init; }
    public string? Nombres { get; init; }
    public string? Apellidos { get; init; }
    public string? Placa { get; init; }
    public DateOnly Desde { get; init; }
    public DateOnly Hasta { get; init; }
    public bool VariasVeces { get; init; }
    /// <summary>Nombre de quien autoriza (el residente).</summary>
    public string? AutorizadoPor { get; init; }
}

/// <summary>
/// Visitantes preautorizados: el residente crea un pase con un código de 6 dígitos (y QR) y la portería lo busca para
/// llenar el ingreso. Se guardan en los datos compartidos del edificio, así el código funciona en el PC aunque no haya
/// internet.
/// </summary>
public sealed class PasesService(BaseDeDatos db)
{
    public const int MaxDiasUnaVez = 31;
    public const int MaxDiasVariasVeces = 366;

    /// <summary>Fecha de hoy en Colombia (los pases se dan por días).</summary>
    public static DateOnly HoyColombia() => DateOnly.FromDateTime(DateTime.UtcNow.AddHours(-5));

    public Pase Crear(NuevoPase n, DateOnly? hoy = null)
    {
        var dia = hoy ?? HoyColombia();
        var nombres = ReglasVisita.Nombres(n.Nombres, "los nombres", required: true);
        var apellidos = ReglasVisita.Nombres(n.Apellidos, "los apellidos", required: false);
        var doc = ReglasVisita.Documento(n.Documento);
        var placa = string.IsNullOrWhiteSpace(n.Placa) ? null : ReglasVisita.Placa(n.Placa);
        var autoriza = TextKeys.Clean(n.AutorizadoPor);
        if (autoriza.Length is < 2 or > 100) throw new ValidationException("Falta el nombre de quien autoriza.");
        if (n.Desde < dia) throw new ValidationException("La fecha de inicio no puede ser anterior a hoy.");
        if (n.Hasta < n.Desde) throw new ValidationException("La fecha final debe ser igual o posterior a la inicial.");
        var max = n.VariasVeces ? MaxDiasVariasVeces : MaxDiasUnaVez;
        if (n.Hasta.DayNumber - n.Desde.DayNumber >= max)
            throw new ValidationException(n.VariasVeces ? "Un pase de varias veces dura máximo un año." : "Un pase de una vez dura máximo 31 días.");

        using var c = db.Abrir();
        using var tx = c.BeginTransaction(deferred: false);
        if (Sql.Scalar(c, tx, "SELECT 1 FROM places WHERE id = $p AND active = 1", ("$p", n.PlaceId)) is null)
            throw new ValidationException("El apartamento u oficina ya no está en el directorio.");
        if (n.ContactId is { } ct && Sql.Scalar(c, tx, "SELECT 1 FROM contacts WHERE id = $c AND place_id = $p", ("$c", ct), ("$p", n.PlaceId)) is null)
            throw new ValidationException("Esa persona no está en ese apartamento u oficina.");
        var abiertos = Convert.ToInt64(Sql.Scalar(c, tx,
            "SELECT count(*) FROM preauths WHERE place_id = $p AND cancelled = 0 AND valid_to >= $hoy", ("$p", n.PlaceId), ("$hoy", Dia(dia))));
        if (abiertos >= 200) throw new ValidationException("Este apartamento tiene demasiados pases abiertos. Cancela los que ya no uses.");

        // Código de 6 dígitos que no esté en uso en el edificio (entre los pases abiertos).
        string codigo;
        var intentos = 0;
        do
        {
            codigo = RandomNumberGenerator.GetInt32(100_000, 1_000_000).ToString();
            if (++intentos > 50) throw new InvalidOperationException("No se pudo generar un código libre.");
        }
        while (Sql.Scalar(c, tx, "SELECT 1 FROM preauths WHERE code = $c AND cancelled = 0 AND valid_to >= $hoy", ("$c", codigo), ("$hoy", Dia(dia))) is not null);

        var ahora = BaseDeDatos.Ahora();
        var id = (long)Sql.Scalar(c, tx,
            """
            INSERT INTO preauths(code, place_id, contact_id, document, doc_mask, doc_enc, given_names, family_names, plate, valid_from,
                                 valid_to, multi, authorized_by, created_at, updated_at)
            VALUES ($code, $p, $c, $d, $m, $e, $g, $f, $pl, $vf, $vt, $multi, $a, $now, $now) RETURNING id
            """,
            ("$code", codigo), ("$p", n.PlaceId), ("$c", n.ContactId), ("$d", doc is null ? null : db.Cifrador.Huella(doc)),
            ("$m", doc is null ? null : ReglasVisita.Enmascarar(doc)), ("$e", doc is null ? null : db.Cifrador.CifrarTexto(doc)),
            ("$g", nombres), ("$f", apellidos), ("$pl", placa), ("$vf", Dia(n.Desde)), ("$vt", Dia(n.Hasta)),
            ("$multi", n.VariasVeces), ("$a", autoriza), ("$now", ahora))!;
        tx.Commit();
        return Leer(c, "x.id = $id", false, ("$id", id)).Single();
    }

    /// <summary>Pases de un apartamento u oficina: abiertos y los de los últimos 30 días.</summary>
    public IReadOnlyList<Pase> DeDestino(long placeId, DateOnly? hoy = null)
    {
        var desde = (hoy ?? HoyColombia()).AddDays(-30);
        using var c = db.Abrir();
        return Leer(c, "x.place_id = $p AND x.valid_to >= $d ORDER BY x.cancelled, x.valid_from DESC, x.id DESC LIMIT 100", false,
            ("$p", placeId), ("$d", Dia(desde)));
    }

    /// <summary>Todos los pases del edificio de los últimos días (para el administrador).</summary>
    public IReadOnlyList<Pase> Recientes(int dias = 30, DateOnly? hoy = null)
    {
        var desde = (hoy ?? HoyColombia()).AddDays(-dias);
        using var c = db.Abrir();
        return Leer(c, "x.valid_to >= $d ORDER BY x.created_at DESC LIMIT 300", false, ("$d", Dia(desde)));
    }

    public Pase? PorUid(string uid)
    {
        using var c = db.Abrir();
        return Leer(c, "x.uid = $u", false, ("$u", uid)).FirstOrDefault();
    }

    public void Cancelar(long placeId, string uid)
    {
        using var c = db.Abrir();
        var n = Sql.Exec(c, null, "UPDATE preauths SET cancelled = 1, updated_at = $now WHERE uid = $u AND place_id = $p AND cancelled = 0",
            ("$now", BaseDeDatos.Ahora()), ("$u", uid), ("$p", placeId));
        if (n == 0) throw new ValidationException("Ese pase ya no está activo.");
    }

    /// <summary>En portería: el pase vigente de ese código, con la cédula completa para llenar el ingreso.</summary>
    public Pase Buscar(string? codigo, DateOnly? hoy = null)
    {
        var limpio = new string(TextKeys.Clean(codigo).Where(char.IsAsciiDigit).ToArray());
        if (limpio.Length != 6) throw new ValidationException("El código del pase tiene 6 números.");
        var dia = hoy ?? HoyColombia();
        using var c = db.Abrir();
        var pases = Leer(c, "x.code = $c AND x.valid_to >= $d ORDER BY x.cancelled, x.id DESC", true, ("$c", limpio), ("$d", Dia(dia.AddDays(-1))));
        var pase = pases.FirstOrDefault(p => p.VigenteEl(dia)) ?? pases.FirstOrDefault();
        if (pase is null) throw new ValidationException("No hay ningún pase con ese código. Revisa los números con el visitante.");
        if (!pase.VigenteEl(dia))
            throw new ValidationException(pase.Estado(dia) switch
            {
                "Cancelado" => "El residente canceló ese pase.",
                "Vencido" => $"Ese pase venció el {pase.Hasta:dd/MM/yyyy}.",
                "Usado" => $"Ese pase era de una sola vez y ya se usó{(pase.UltimoUso is { } u ? $" el {u:dd/MM/yyyy h:mm tt}" : "")}.",
                _ => $"Ese pase es válido desde el {pase.Desde:dd/MM/yyyy}.",
            });
        if (Sql.Scalar(c, null, "SELECT active FROM places WHERE id = $p", ("$p", pase.PlaceId)) is not 1L)
            throw new ValidationException("El apartamento de ese pase ya no está en el directorio.");
        return pase;
    }

    /// <summary>
    /// El visitante entra con el pase: suma un uso dentro de la misma transacción del ingreso. Así, si dos porterías leen
    /// el mismo pase de una sola vez a la vez, solo entra uno; y si el ingreso no se registra, el pase no se gasta.
    /// </summary>
    internal static void Usar(SqliteConnection c, SqliteTransaction tx, long id, long placeId, DateTime ahoraUtc)
    {
        if (Sql.Scalar(c, tx, "SELECT place_id FROM preauths WHERE id = $id", ("$id", id)) is long destino && destino != placeId)
            throw new ValidationException("Ese pase es para otro apartamento u oficina.");
        var n = Sql.Exec(c, tx,
            """
            UPDATE preauths SET uses = uses + 1, last_used_at = $now, updated_at = $now
            WHERE id = $id AND cancelled = 0 AND (multi = 1 OR uses = 0)
            """, ("$now", ahoraUtc.ToString("O")), ("$id", id));
        if (n == 0) throw new ValidationException("Ese pase ya se usó o fue cancelado.");
    }

    /// <summary>Texto con el que el ingreso queda autorizado por el pase.</summary>
    public static string TextoAutorizacion(Pase p) => $"Pase {p.Codigo} de {p.AutorizadoPor}";

    internal static string Dia(DateOnly d) => d.ToString("yyyy-MM-dd");

    private List<Pase> Leer(SqliteConnection c, string where, bool conDocumento, params (string, object?)[] args)
    {
        using var cmd = Sql.Command(c, null,
            $"""
            SELECT x.id, x.uid, x.code, x.place_id, p.label, x.contact_id, ct.full_name, x.doc_enc, x.doc_mask, x.given_names,
                   x.family_names, x.plate, x.valid_from, x.valid_to, x.multi, x.uses, x.last_used_at, x.cancelled, x.authorized_by, x.created_at
            FROM preauths x
            JOIN places p ON p.id = x.place_id
            LEFT JOIN contacts ct ON ct.id = x.contact_id
            WHERE {where}
            """, args);
        using var r = cmd.ExecuteReader();
        var lista = new List<Pase>();
        while (r.Read())
            lista.Add(new Pase
            {
                Id = r.GetInt64(0), Uid = r.GetString(1), Codigo = r.GetString(2), PlaceId = r.GetInt64(3), Destino = r.GetString(4),
                ContactId = r.IsDBNull(5) ? null : r.GetInt64(5), Visitado = r.IsDBNull(6) ? null : r.GetString(6),
                Documento = conDocumento && !r.IsDBNull(7) ? db.Cifrador.DescifrarTexto(r.GetString(7)) : null,
                DocumentoEnmascarado = r.IsDBNull(8) ? "" : r.GetString(8),
                Nombres = r.GetString(9), Apellidos = r.GetString(10), Placa = r.IsDBNull(11) ? null : r.GetString(11),
                Desde = DateOnly.Parse(r.GetString(12)), Hasta = DateOnly.Parse(r.GetString(13)), VariasVeces = r.GetBoolean(14),
                Usos = r.GetInt32(15), UltimoUso = r.IsDBNull(16) ? null : Sql.Utc(r.GetString(16)).ToLocalTime(),
                Cancelado = r.GetBoolean(17), AutorizadoPor = r.GetString(18), Creado = Sql.Utc(r.GetString(19)).ToLocalTime(),
            });
        return lista;
    }
}
