using Microsoft.Data.Sqlite;
using StatPorteria.Core.Common;
using StatPorteria.Core.Datos;
using StatPorteria.Core.Usuarios;

namespace StatPorteria.Core.Visitas;

public enum TipoBloqueo { Cedula = 1, Placa = 2 }

/// <summary>Persona o vehículo que no puede entrar (a todo el edificio o solo a un apartamento).</summary>
public sealed record NoAutorizado
{
    public long Id { get; init; }
    public string Uid { get; init; } = "";
    public TipoBloqueo Tipo { get; init; }
    /// <summary>Cédula enmascarada o placa completa.</summary>
    public string Valor { get; init; } = "";
    public string? Nombre { get; init; }
    public string Motivo { get; init; } = "";
    /// <summary>null = todo el edificio.</summary>
    public long? PlaceId { get; init; }
    public string? Destino { get; init; }
    public string AgregadoPor { get; init; } = "";
    public DateTime Creado { get; init; }
    public int Intentos { get; init; }
    public DateTime? UltimoIntento { get; init; }

    public string Alcance => Destino is null ? "Todo el edificio" : $"Solo {Destino}";
}

public sealed record NuevoNoAutorizado
{
    public TipoBloqueo Tipo { get; init; }
    public string? Valor { get; init; }
    public string? Nombre { get; init; }
    public string? Motivo { get; init; }
    public long? PlaceId { get; init; }
    public string? AgregadoPor { get; init; }
}

/// <summary>Intento de ingreso de alguien de la lista.</summary>
public sealed record IntentoBloqueado(DateTime Fecha, string Valor, string? Nombre, string Motivo, string? Destino, string? Usuario, string? Porteria);

/// <summary>
/// Lista de no autorizados del edificio. Al consultar una cédula o una placa en portería, si está en la lista se muestra la
/// alerta y queda registrado el intento. Viaja con los datos compartidos a todas las porterías.
/// </summary>
public sealed class NoAutorizadosService(BaseDeDatos db)
{
    public NoAutorizado Agregar(NuevoNoAutorizado n)
    {
        var (clave, mascara, enc) = Clave(n.Tipo, n.Valor);
        var motivo = TextKeys.Clean(n.Motivo);
        if (motivo.Length is < 3 or > 200) throw new ValidationException("Escribe el motivo (3 a 200 caracteres).");
        var nombre = TextKeys.Clean(n.Nombre);
        if (nombre.Length > 120) throw new ValidationException("El nombre es demasiado largo.");
        var quien = TextKeys.Clean(n.AgregadoPor);
        if (quien.Length == 0) quien = "Administrador";
        using var c = db.Abrir();
        using var tx = c.BeginTransaction(deferred: false);
        if (n.PlaceId is { } p && Sql.Scalar(c, tx, "SELECT 1 FROM places WHERE id = $p", ("$p", p)) is null)
            throw new ValidationException("El apartamento u oficina ya no está en el directorio.");
        if (Sql.Scalar(c, tx, "SELECT 1 FROM blocked WHERE value_key = $k AND active = 1 AND coalesce(place_id, 0) = coalesce($p, 0)",
                ("$k", clave), ("$p", n.PlaceId)) is not null)
            throw new ValidationException(n.Tipo == TipoBloqueo.Placa ? "Esa placa ya está en la lista." : "Esa cédula ya está en la lista.");
        var ahora = BaseDeDatos.Ahora();
        var id = (long)Sql.Scalar(c, tx,
            """
            INSERT INTO blocked(kind, value_key, value_mask, doc_enc, full_name, reason, place_id, added_by, created_at, updated_at)
            VALUES ($k, $key, $m, $e, $n, $r, $p, $a, $now, $now) RETURNING id
            """,
            ("$k", (int)n.Tipo), ("$key", clave), ("$m", mascara), ("$e", enc), ("$n", nombre.Length == 0 ? null : nombre), ("$r", motivo),
            ("$p", n.PlaceId), ("$a", quien), ("$now", ahora))!;
        tx.Commit();
        return Leer(c, "b.id = $id", ("$id", id)).Single();
    }

    /// <summary>Lista activa. Con <paramref name="placeId"/>: solo las de ese apartamento (lo que ve el residente).</summary>
    public IReadOnlyList<NoAutorizado> Listar(long? placeId = null)
    {
        using var c = db.Abrir();
        return placeId is { } p
            ? Leer(c, "b.active = 1 AND b.place_id = $p ORDER BY b.created_at DESC", ("$p", p))
            : Leer(c, "b.active = 1 ORDER BY b.place_id IS NOT NULL, b.created_at DESC");
    }

    public void Quitar(string uid, long? soloDestino = null)
    {
        using var c = db.Abrir();
        var n = Sql.Exec(c, null,
            "UPDATE blocked SET active = 0, updated_at = $now WHERE uid = $u AND active = 1 AND ($p IS NULL OR place_id = $p)",
            ("$now", BaseDeDatos.Ahora()), ("$u", uid), ("$p", soloDestino));
        if (n == 0) throw new ValidationException("Ese registro ya no está en la lista.");
    }

    /// <summary>
    /// En portería, al consultar una cédula o placa: las coincidencias que aplican (todo el edificio, o el apartamento al que
    /// va si se indica). Si hay alguna, queda registrado el intento.
    /// </summary>
    public IReadOnlyList<NoAutorizado> Revisar(TipoBloqueo tipo, string? valor, long? placeId, Usuario? usuario, string? porteria, bool registrar = true)
    {
        string clave;
        try { clave = Clave(tipo, valor).Clave; }
        catch (ValidationException) { return []; }
        using var c = db.Abrir();
        var hallados = Leer(c, "b.active = 1 AND b.value_key = $k AND (b.place_id IS NULL OR b.place_id = $p)", ("$k", clave), ("$p", placeId));
        if (hallados.Count == 0 || !registrar) return hallados;
        using var tx = c.BeginTransaction();
        var ahora = BaseDeDatos.Ahora();
        foreach (var h in hallados)
            Sql.Exec(c, tx, "INSERT INTO blocked_hits(blocked_id, at, user_id, gate) VALUES ($b, $at, $u, $g)",
                ("$b", h.Id), ("$at", ahora), ("$u", usuario?.Id), ("$g", porteria));
        tx.Commit();
        return hallados;
    }

    /// <summary>Últimos intentos de ingreso de personas o vehículos de la lista.</summary>
    public IReadOnlyList<IntentoBloqueado> Intentos(int max = 100)
    {
        using var c = db.Abrir();
        using var cmd = Sql.Command(c, null,
            """
            SELECT h.at, b.value_mask, b.full_name, b.reason, p.label, u.full_name, h.gate
            FROM blocked_hits h JOIN blocked b ON b.id = h.blocked_id
            LEFT JOIN places p ON p.id = b.place_id LEFT JOIN users u ON u.id = h.user_id
            ORDER BY h.at DESC LIMIT $n
            """, ("$n", max));
        using var r = cmd.ExecuteReader();
        var lista = new List<IntentoBloqueado>();
        while (r.Read())
            lista.Add(new IntentoBloqueado(Sql.Utc(r.GetString(0)).ToLocalTime(), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2),
                r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5), r.IsDBNull(6) ? null : r.GetString(6)));
        return lista;
    }

    /// <summary>
    /// Antes de registrar un ingreso: la cédula y la placa contra la lista (del edificio y del apartamento al que va).
    /// Con <paramref name="registrar"/> queda anotado el intento.
    /// </summary>
    public IReadOnlyList<NoAutorizado> RevisarIngreso(string? documento, string? placa, long placeId, Usuario? usuario, string? porteria, bool registrar)
    {
        var hallados = new List<NoAutorizado>();
        if (!string.IsNullOrWhiteSpace(documento)) hallados.AddRange(Revisar(TipoBloqueo.Cedula, documento, placeId, usuario, porteria, registrar));
        if (!string.IsNullOrWhiteSpace(placa)) hallados.AddRange(Revisar(TipoBloqueo.Placa, placa, placeId, usuario, porteria, registrar));
        return hallados;
    }

    /// <summary>Texto de la alerta para portería.</summary>
    public static string TextoAlerta(IReadOnlyList<NoAutorizado> hallados) =>
        string.Join("\n\n", hallados.Select(h =>
            $"{(h.Tipo == TipoBloqueo.Placa ? "Placa" : "Cédula")} {h.Valor}{(h.Nombre is { } n ? $" · {n}" : "")}\n" +
            $"{h.Alcance}\nMotivo: {h.Motivo}\nAgregado por {h.AgregadoPor}"));

    private (string Clave, string Mascara, string? Enc) Clave(TipoBloqueo tipo, string? valor)
    {
        if (tipo == TipoBloqueo.Placa)
        {
            var placa = ReglasVisita.Placa(valor);
            return (placa, placa, null);
        }
        if (tipo != TipoBloqueo.Cedula) throw new ValidationException("Elige cédula o placa.");
        var doc = ReglasVisita.Documento(valor) ?? throw new ValidationException("Escribe la cédula.");
        return (db.Cifrador.Huella(doc), ReglasVisita.Enmascarar(doc), db.Cifrador.CifrarTexto(doc));
    }

    private static List<NoAutorizado> Leer(SqliteConnection c, string where, params (string, object?)[] args)
    {
        using var cmd = Sql.Command(c, null,
            $"""
            SELECT b.id, b.uid, b.kind, b.value_mask, b.full_name, b.reason, b.place_id, p.label, b.added_by, b.created_at,
                   (SELECT count(*) FROM blocked_hits h WHERE h.blocked_id = b.id), (SELECT max(at) FROM blocked_hits h WHERE h.blocked_id = b.id)
            FROM blocked b LEFT JOIN places p ON p.id = b.place_id
            WHERE {where}
            """, args);
        using var r = cmd.ExecuteReader();
        var lista = new List<NoAutorizado>();
        while (r.Read())
            lista.Add(new NoAutorizado
            {
                Id = r.GetInt64(0), Uid = r.GetString(1), Tipo = (TipoBloqueo)r.GetInt32(2), Valor = r.GetString(3),
                Nombre = r.IsDBNull(4) ? null : r.GetString(4), Motivo = r.GetString(5), PlaceId = r.IsDBNull(6) ? null : r.GetInt64(6),
                Destino = r.IsDBNull(7) ? null : r.GetString(7), AgregadoPor = r.GetString(8), Creado = Sql.Utc(r.GetString(9)).ToLocalTime(),
                Intentos = r.GetInt32(10), UltimoIntento = r.IsDBNull(11) ? null : Sql.Utc(r.GetString(11)).ToLocalTime(),
            });
        return lista;
    }
}
