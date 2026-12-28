using System.Text.Json;
using Microsoft.Data.Sqlite;
using StatPorteria.Core.Common;
using StatPorteria.Core.Datos;
using StatPorteria.Core.Visitas;

namespace StatPorteria.Core.Sincronizacion;

/// <summary>Un registro compartido del edificio, identificado por su uid. Datos null significa que se borró.</summary>
public sealed record FilaReplica(string Tabla, string Uid, Dictionary<string, JsonElement>? Datos);

/// <summary>Un registro que quedó con otro uid porque ya existía con los mismos datos (p. ej. el mismo apartamento).</summary>
public sealed record CambioUid(string Tabla, string Anterior, string Nuevo);

/// <summary>
/// Datos compartidos del edificio. El servidor guarda la base central; cada PC guarda una copia completa, trabaja sin
/// internet y se pone al día subiendo y bajando registros por uid. La misma lógica aplica en los dos lados:
/// <list type="bullet">
/// <item>Directorio, usuarios y visitantes: gana el cambio más reciente (updated_at).</item>
/// <item>Visitas y correspondencia: la salida o la entrega, una vez registradas, no se deshacen; de dos, vale la primera.</item>
/// <item>Si llega algo que ya existe con otro uid (el mismo apartamento, usuario o cédula creado en dos porterías),
/// en el servidor se une al que ya estaba y se avisa el cambio de uid; en el PC el registro local toma el uid del servidor.</item>
/// </list>
/// Las cédulas y fotos viajan en claro dentro de la conexión segura y cada lado las guarda cifradas con su propia clave.
/// </summary>
public sealed class Replicacion(BaseDeDatos db)
{
    /// <summary>Orden en que se aplican (cada tabla puede referirse a las anteriores).</summary>
    public static readonly string[] Orden = ["users", "places", "contacts", "visitors", "visits", "parcels", "parcel_notices", "preauths", "blocked", "blocked_hits"];

    public const int MaxFilas = 200;
    public const int MaxBytes = 2 * 1024 * 1024;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Registros recibidos que no se pudieron aplicar por estar incompletos.</summary>
    public int Omitidos { get; private set; }

    private FotoStore Fotos => new(Path.GetDirectoryName(db.Path)!, db.Cifrador);

    // ---------- Leer cambios ----------

    /// <summary>Último número de cambio anotado.</summary>
    public long UltimoCambio()
    {
        using var c = db.Abrir();
        return Convert.ToInt64(Sql.Scalar(c, null, "SELECT coalesce(max(seq), 0) FROM rep_log"));
    }

    public int Pendientes(long desde)
    {
        using var c = db.Abrir();
        return Convert.ToInt32(Sql.Scalar(c, null, "SELECT count(DISTINCT tbl || uid) FROM rep_log WHERE seq > $d", ("$d", desde)));
    }

    /// <summary>Cambios después de <paramref name="desde"/>: cada registro una vez, con sus datos actuales.</summary>
    /// <param name="excluirOrigen">En el servidor: no devolver lo que acaba de enviar esa misma portería (ya lo tiene).</param>
    public (long Hasta, IReadOnlyList<FilaReplica> Filas, bool HayMas) Leer(long desde, int maxFilas = MaxFilas, int maxBytes = MaxBytes,
        string? excluirOrigen = null)
    {
        using var c = db.Abrir();
        var marcas = new List<(long Seq, string Tabla, string Uid, bool Propia)>();
        using (var cmd = Sql.Command(c, null, "SELECT seq, tbl, uid, coalesce(src = $o, 0) FROM rep_log WHERE seq > $d ORDER BY seq LIMIT $n",
                   ("$d", desde), ("$n", maxFilas * 3), ("$o", excluirOrigen)))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) marcas.Add((r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetInt64(3) == 1));
        if (marcas.Count == 0) return (desde, [], false);

        var filas = new List<FilaReplica>();
        var vistos = new HashSet<(string, string)>();
        long hasta = desde;
        var bytes = 0;
        var cortado = false;
        foreach (var (seq, tabla, uid, propia) in marcas)
        {
            if (!propia && vistos.Add((tabla, uid)))
            {
                if (filas.Count >= maxFilas) { cortado = true; break; }
                var fila = Exportar(c, tabla, uid);
                var tam = fila.Datos is null ? 64 : JsonSerializer.SerializeToUtf8Bytes(fila.Datos, Json).Length;
                if (filas.Count > 0 && bytes + tam > maxBytes) { cortado = true; break; }
                bytes += tam;
                filas.Add(fila);
            }
            hasta = seq;
        }
        var hayMas = cortado || marcas.Count == maxFilas * 3;
        return (hasta, filas, hayMas);
    }

    /// <summary>Deja una sola anotación por registro (la más reciente) para que la lista no crezca sin fin.</summary>
    public void Compactar()
    {
        using var c = db.Abrir();
        Sql.Exec(c, null, "DELETE FROM rep_log WHERE seq NOT IN (SELECT max(seq) FROM rep_log GROUP BY tbl, uid)");
    }

    /// <summary>Borra las anotaciones ya enviadas (en el PC no hacen falta después de subirlas).</summary>
    public void Olvidar(long hasta)
    {
        using var c = db.Abrir();
        Sql.Exec(c, null, "DELETE FROM rep_log WHERE seq <= $h", ("$h", hasta));
    }

    /// <summary>Anota todos los registros para enviarlos completos (al activar el PC en el servidor).</summary>
    public void AnotarTodo()
    {
        using var c = db.Abrir();
        using var tx = c.BeginTransaction();
        Sql.Exec(c, tx, "DELETE FROM rep_log");
        foreach (var t in Orden)
            Sql.Exec(c, tx, $"INSERT INTO rep_log(tbl, uid) SELECT '{t}', uid FROM {t} WHERE uid IS NOT NULL ORDER BY id");
        tx.Commit();
    }

    private FilaReplica Exportar(SqliteConnection c, string tabla, string uid)
    {
        Dictionary<string, object?>? d = tabla switch
        {
            "users" => Uno(c, "SELECT username, full_name, role, pass_hash, must_change, active, deleted, created_at, updated_at FROM users WHERE uid = $u", uid),
            "places" => Uno(c, "SELECT kind, label, active, created_at, updated_at FROM places WHERE uid = $u", uid),
            "contacts" => Uno(c,
                """
                SELECT p.uid AS place, x.kind, x.full_name, x.phone, x.email, x.whatsapp_opt_in, x.email_opt_in, x.active, x.created_at, x.updated_at
                FROM contacts x JOIN places p ON p.id = x.place_id WHERE x.uid = $u
                """, uid),
            "visitors" => Uno(c, "SELECT doc_enc, given_names, family_names, created_at, updated_at FROM visitors WHERE uid = $u", uid),
            "visits" => Uno(c,
                """
                SELECT vr.uid AS visitor, v.doc_enc, v.given_names, v.family_names, p.uid AS place, p.label AS place_label, p.kind AS place_kind, x.uid AS contact,
                       v.authorized_by, v.host_authorized, v.plate, v.photo, v.is_test, v.entered_at, v.exited_at,
                       cu.uid AS created_by, eu.uid AS exited_by, v.data_consent, v.entry_gate, v.exit_gate
                FROM visits v
                JOIN places p ON p.id = v.place_id
                LEFT JOIN visitors vr ON vr.id = v.visitor_id
                LEFT JOIN contacts x ON x.id = v.contact_id
                LEFT JOIN users cu ON cu.id = v.created_by
                LEFT JOIN users eu ON eu.id = v.exited_by
                WHERE v.uid = $u
                """, uid),
            "parcels" => Uno(c,
                """
                SELECT p.uid AS place, p.label AS place_label, p.kind AS place_kind, x.uid AS contact, e.addressee, e.sender, e.description, e.guide, e.is_test, e.received_at,
                       e.delivered_at, e.delivered_to, ru.uid AS received_by, du.uid AS delivered_by
                FROM parcels e
                JOIN places p ON p.id = e.place_id
                JOIN contacts x ON x.id = e.contact_id
                LEFT JOIN users ru ON ru.id = e.received_by
                LEFT JOIN users du ON du.id = e.delivered_by
                WHERE e.uid = $u
                """, uid),
            "parcel_notices" => Uno(c,
                """
                SELECT e.uid AS parcel, x.uid AS contact, n.channel, n.notified_at, u.uid AS user
                FROM parcel_notices n
                JOIN parcels e ON e.id = n.parcel_id
                JOIN contacts x ON x.id = n.contact_id
                LEFT JOIN users u ON u.id = n.user_id
                WHERE n.uid = $u
                """, uid),
            "preauths" => Uno(c,
                """
                SELECT x.code, p.uid AS place, ct.uid AS contact, x.doc_enc, x.given_names, x.family_names, x.plate, x.valid_from,
                       x.valid_to, x.multi, x.uses, x.last_used_at, x.cancelled, x.authorized_by, x.created_at, x.updated_at
                FROM preauths x JOIN places p ON p.id = x.place_id LEFT JOIN contacts ct ON ct.id = x.contact_id
                WHERE x.uid = $u
                """, uid),
            "blocked" => Uno(c,
                """
                SELECT b.kind, CASE WHEN b.kind = 2 THEN b.value_key END AS plate, b.value_mask, b.doc_enc, b.full_name, b.reason,
                       p.uid AS place, b.added_by, b.active, b.created_at, b.updated_at
                FROM blocked b LEFT JOIN places p ON p.id = b.place_id
                WHERE b.uid = $u
                """, uid),
            "blocked_hits" => Uno(c,
                """
                SELECT b.uid AS blocked, h.at, u.uid AS user, h.gate
                FROM blocked_hits h JOIN blocked b ON b.id = h.blocked_id LEFT JOIN users u ON u.id = h.user_id
                WHERE h.uid = $u
                """, uid),
            _ => null,
        };
        if (d is null) return new FilaReplica(tabla, uid, null);

        // La cédula y la foto viajan en claro (dentro de HTTPS); el otro lado las cifra con su propia clave.
        if (d.Remove("doc_enc", out var enc))
            d["documento"] = enc is string s ? db.Cifrador.DescifrarTexto(s) : null;
        if (d.Remove("photo", out var foto))
        {
            string? b64 = null;
            if (foto is string rel)
                try { b64 = Convert.ToBase64String(Fotos.Leer(rel)); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException) { }
            d["foto"] = b64;
        }
        return new FilaReplica(tabla, uid, d.ToDictionary(kv => kv.Key, kv => JsonSerializer.SerializeToElement(kv.Value, Json)));
    }

    private static Dictionary<string, object?>? Uno(SqliteConnection c, string sql, string uid)
    {
        using var cmd = Sql.Command(c, null, sql, ("$u", uid));
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        var d = new Dictionary<string, object?>(r.FieldCount);
        for (var i = 0; i < r.FieldCount; i++) d[r.GetName(i)] = r.IsDBNull(i) ? null : r.GetValue(i);
        return d;
    }

    // ---------- Aplicar cambios recibidos ----------

    /// <summary>
    /// Aplica registros recibidos. <paramref name="servidor"/>: en la base central (lo que ya existe conserva su uid y
    /// se informa el cambio); en un PC el registro local toma el uid que llega y lo aplicado no se vuelve a anotar
    /// para subir. Devuelve los cambios de uid que el que envió debe hacer.
    /// </summary>
    /// <param name="origen">En el servidor: la portería que envió, para no devolverle sus propios registros.</param>
    public IReadOnlyList<CambioUid> Aplicar(IReadOnlyList<FilaReplica> filas, bool servidor, string? origen = null)
    {
        var cambios = new List<CambioUid>();
        if (filas.Count == 0) return cambios;
        var alias = new Dictionary<(string, string), string>();
        var fotosNuevas = new List<string>();
        var ordenadas = filas
            .Where(f => Array.IndexOf(Orden, f.Tabla) >= 0 && EsUid(f.Uid))
            .Select((f, i) => (f, i))
            .OrderBy(x => x.f.Datos is null ? 1 : 0) // primero altas y cambios, al final los borrados
            .ThenBy(x => x.f.Datos is null ? -Array.IndexOf(Orden, x.f.Tabla) : Array.IndexOf(Orden, x.f.Tabla))
            .ThenBy(x => x.i)
            .Select(x => x.f)
            .ToList();

        using var c = db.Abrir();
        using var tx = c.BeginTransaction(deferred: false);
        var antes = Convert.ToInt64(Sql.Scalar(c, tx, "SELECT coalesce(max(seq), 0) FROM rep_log"));
        try
        {
            foreach (var f in ordenadas)
            {
                if (f.Datos is null) { Borrar(c, tx, f.Tabla, alias.GetValueOrDefault((f.Tabla, f.Uid), f.Uid)); continue; }
                var d = new Lector(f.Datos, (t, u) => Id(c, tx, t, u is null ? null : alias.GetValueOrDefault((t, u), u)));
                string final;
                try
                {
                    final = f.Tabla switch
                    {
                        "users" => Usuario(c, tx, f.Uid, d, servidor),
                        "places" => Destino(c, tx, f.Uid, d, servidor),
                        "contacts" => Contacto(c, tx, f.Uid, d, servidor),
                        "visitors" => Visitante(c, tx, f.Uid, d, servidor),
                        "visits" => Visita(c, tx, f.Uid, d, fotosNuevas),
                        "parcels" => Envio(c, tx, f.Uid, d),
                        "parcel_notices" => Aviso(c, tx, f.Uid, d),
                        "preauths" => PaseRecibido(c, tx, f.Uid, d),
                        "blocked" => Bloqueo(c, tx, f.Uid, d),
                        "blocked_hits" => IntentoRecibido(c, tx, f.Uid, d),
                        _ => f.Uid,
                    };
                }
                catch (InvalidOperationException)
                {
                    // Registro incompleto (p. ej. de un destino que ya no existe): se omite para no detener a los demás.
                    Omitidos++;
                    continue;
                }
                if (final != f.Uid)
                {
                    alias[(f.Tabla, f.Uid)] = final;
                    if (servidor) cambios.Add(new CambioUid(f.Tabla, f.Uid, final));
                }
            }
            // En el PC lo que llega del servidor no se vuelve a subir.
            if (!servidor) Sql.Exec(c, tx, "DELETE FROM rep_log WHERE seq > $a", ("$a", antes));
            // En el servidor, los registros recibidos quedan marcados con su origen (otros cambios que causaron, como
            // cerrar una visita repetida, sí deben llegarle).
            else if (origen is not null)
                foreach (var f in ordenadas)
                    Sql.Exec(c, tx, "UPDATE rep_log SET src = $o WHERE seq > $a AND tbl = $t AND uid = $u",
                        ("$o", origen), ("$a", antes), ("$t", f.Tabla), ("$u", alias.GetValueOrDefault((f.Tabla, f.Uid), f.Uid)));
            tx.Commit();
        }
        catch
        {
            foreach (var rel in fotosNuevas) Fotos.Borrar(rel);
            throw;
        }
        return cambios;
    }

    /// <summary>En el PC: los registros que el servidor unió a otros toman el uid del servidor.</summary>
    public void CambiarUids(IReadOnlyList<CambioUid> cambios)
    {
        if (cambios.Count == 0) return;
        using var c = db.Abrir();
        using var tx = c.BeginTransaction(deferred: false);
        foreach (var x in cambios)
        {
            if (Array.IndexOf(Orden, x.Tabla) < 0 || !EsUid(x.Anterior) || !EsUid(x.Nuevo)) continue;
            // Si ya llegó del servidor el registro con el uid nuevo, el local sobra: se pasan sus referencias y se borra.
            if (Id(c, tx, x.Tabla, x.Nuevo) is long existente && Id(c, tx, x.Tabla, x.Anterior) is long viejo)
            {
                Repuntar(c, tx, x.Tabla, viejo, existente);
                Sql.Exec(c, tx, $"DELETE FROM {x.Tabla} WHERE id = $id", ("$id", viejo));
            }
            else
                Sql.Exec(c, tx, $"UPDATE {x.Tabla} SET uid = $n WHERE uid = $a", ("$n", x.Nuevo), ("$a", x.Anterior));
        }
        tx.Commit();
    }

    private static bool EsUid(string? u) => u is { Length: >= 8 and <= 64 } && u.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '-');

    private static long? Id(SqliteConnection c, SqliteTransaction tx, string tabla, string? uid) =>
        uid is null ? null : Sql.Scalar(c, tx, $"SELECT id FROM {tabla} WHERE uid = $u", ("$u", uid)) as long?;

    private static void Borrar(SqliteConnection c, SqliteTransaction tx, string tabla, string uid)
    {
        if (Id(c, tx, tabla, uid) is not long id) return;
        // Solo se borran registros sin referencias (en la práctica, los de prueba).
        try
        {
            if (tabla == "parcels") Sql.Exec(c, tx, "DELETE FROM parcel_notices WHERE parcel_id = $id", ("$id", id));
            Sql.Exec(c, tx, $"DELETE FROM {tabla} WHERE id = $id", ("$id", id));
        }
        catch (SqliteException e) when (e.SqliteErrorCode == 19)
        {
            // Tiene referencias en esta portería: se conserva, pero desactivado (un usuario eliminado no debe poder entrar).
            // La fecha cambia para que las demás porterías reconozcan que es un cambio nuevo y también lo desactiven.
            var sql = tabla switch
            {
                "users" => "UPDATE users SET active = 0, deleted = 1, updated_at = $now WHERE id = $id",
                "places" or "contacts" or "blocked" => $"UPDATE {tabla} SET active = 0, updated_at = $now WHERE id = $id",
                "preauths" => "UPDATE preauths SET cancelled = 1, updated_at = $now WHERE id = $id",
                _ => null,
            };
            if (sql is not null) Sql.Exec(c, tx, sql, ("$id", id), ("$now", BaseDeDatos.Ahora()));
        }
    }

    /// <summary>Pasa las referencias de un registro duplicado al que se conserva.</summary>
    private static void Repuntar(SqliteConnection c, SqliteTransaction tx, string tabla, long viejo, long nuevo)
    {
        (string Tabla, string Columna)[] refs = tabla switch
        {
            "users" => [("visits", "created_by"), ("visits", "exited_by"), ("parcels", "received_by"), ("parcels", "delivered_by"),
                        ("parcel_notices", "user_id"), ("audit_log", "user_id"), ("blocked_hits", "user_id")],
            "places" => [("contacts", "place_id"), ("visits", "place_id"), ("parcels", "place_id"), ("preauths", "place_id"), ("blocked", "place_id")],
            "contacts" => [("visits", "contact_id"), ("parcels", "contact_id"), ("parcel_notices", "contact_id"), ("preauths", "contact_id")],
            "blocked" => [("blocked_hits", "blocked_id")],
            "visitors" => [("visits", "visitor_id")],
            "parcels" => [("parcel_notices", "parcel_id")],
            _ => [],
        };
        foreach (var (t, col) in refs)
            Sql.Exec(c, tx, $"UPDATE {t} SET {col} = $n WHERE {col} = $v", ("$n", nuevo), ("$v", viejo));
    }

    /// <summary>
    /// Registro con el mismo uid, o si no, el que ya existe con los mismos datos clave. Si se encontró por datos clave:
    /// en el servidor se conserva su uid; en el PC toma el uid que llega.
    /// </summary>
    private static (long? Id, string Uid) Buscar(SqliteConnection c, SqliteTransaction tx, string tabla, string uid, bool servidor,
        string? sqlClave, params (string, object?)[] args)
    {
        if (Id(c, tx, tabla, uid) is long id) return (id, uid);
        if (sqlClave is null) return (null, uid);
        using var cmd = Sql.Command(c, tx, sqlClave, args);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return (null, uid);
        var (otroId, otroUid) = (r.GetInt64(0), r.GetString(1));
        r.Close();
        if (servidor) return (otroId, otroUid);
        Sql.Exec(c, tx, $"UPDATE {tabla} SET uid = $u WHERE id = $id", ("$u", uid), ("$id", otroId));
        return (otroId, uid);
    }

    private static bool MasNuevo(SqliteConnection c, SqliteTransaction tx, string tabla, long id, string? llega)
    {
        var actual = Sql.Scalar(c, tx, $"SELECT updated_at FROM {tabla} WHERE id = $id", ("$id", id)) as string;
        return llega is not null && string.CompareOrdinal(llega, actual) > 0;
    }

    private static string Usuario(SqliteConnection c, SqliteTransaction tx, string uid, Lector d, bool servidor)
    {
        var username = d.Texto("username") ?? throw new InvalidOperationException("Usuario sin nombre.");
        var (id, final) = Buscar(c, tx, "users", uid, servidor, "SELECT id, uid FROM users WHERE username = $n COLLATE NOCASE", ("$n", username));
        (string, object?)[] v =
        [
            ("$n", username), ("$f", d.Texto("full_name") ?? username), ("$r", d.Num("role") ?? 2), ("$h", d.Texto("pass_hash") ?? ""),
            ("$m", d.Num("must_change") ?? 0), ("$a", d.Num("active") ?? 1), ("$c", d.Texto("created_at") ?? BaseDeDatos.Ahora()),
            ("$up", d.Texto("updated_at") ?? BaseDeDatos.Ahora()), ("$uid", final), ("$del", d.Num("deleted") ?? 0),
        ];
        if (id is null)
            Sql.Exec(c, tx, "INSERT INTO users(uid, username, full_name, role, pass_hash, must_change, active, deleted, created_at, updated_at) VALUES ($uid, $n, $f, $r, $h, $m, $a, $del, $c, $up)", v);
        else if (MasNuevo(c, tx, "users", id.Value, d.Texto("updated_at")))
            Sql.Exec(c, tx, "UPDATE users SET username = $n, full_name = $f, role = $r, pass_hash = $h, must_change = $m, active = $a, deleted = $del, updated_at = $up WHERE id = $id",
                [.. v, ("$id", id)]);
        return final;
    }

    private static string Destino(SqliteConnection c, SqliteTransaction tx, string uid, Lector d, bool servidor)
    {
        var label = d.Texto("label") ?? throw new InvalidOperationException("Destino sin nombre.");
        var kind = d.Num("kind") ?? 1;
        var activo = d.Num("active") ?? 1;
        var key = TextKeys.Key(label);
        var (id, final) = Buscar(c, tx, "places", uid, servidor,
            activo == 1 ? "SELECT id, uid FROM places WHERE active = 1 AND kind = $k AND label_key = $key" : null, ("$k", kind), ("$key", key));
        (string, object?)[] v =
        [
            ("$k", kind), ("$l", label), ("$key", key), ("$a", activo), ("$c", d.Texto("created_at") ?? BaseDeDatos.Ahora()),
            ("$up", d.Texto("updated_at") ?? BaseDeDatos.Ahora()), ("$uid", final),
        ];
        if (id is null)
            Sql.Exec(c, tx, "INSERT INTO places(uid, kind, label, label_key, active, created_at, updated_at) VALUES ($uid, $k, $l, $key, $a, $c, $up)", v);
        else if (MasNuevo(c, tx, "places", id.Value, d.Texto("updated_at")))
            Intentar(() => Sql.Exec(c, tx, "UPDATE places SET kind = $k, label = $l, label_key = $key, active = $a, updated_at = $up WHERE id = $id", [.. v, ("$id", id)]));
        return final;
    }

    private static string Contacto(SqliteConnection c, SqliteTransaction tx, string uid, Lector d, bool servidor)
    {
        var place = d.Ref("place", "places") ?? throw new InvalidOperationException("Contacto sin destino.");
        var nombre = d.Texto("full_name") ?? throw new InvalidOperationException("Contacto sin nombre.");
        var kind = d.Num("kind") ?? 1;
        var activo = d.Num("active") ?? 1;
        var key = TextKeys.Key(nombre);
        var (id, final) = Buscar(c, tx, "contacts", uid, servidor,
            activo == 1 ? "SELECT id, uid FROM contacts WHERE active = 1 AND place_id = $p AND kind = $k AND name_key = $key" : null,
            ("$p", place), ("$k", kind), ("$key", key));
        (string, object?)[] v =
        [
            ("$p", place), ("$k", kind), ("$n", nombre), ("$key", key), ("$ph", d.Texto("phone") ?? ""), ("$e", d.Texto("email")),
            ("$w", d.Num("whatsapp_opt_in") ?? 0), ("$eo", d.Num("email_opt_in") ?? 0), ("$a", activo),
            ("$c", d.Texto("created_at") ?? BaseDeDatos.Ahora()), ("$up", d.Texto("updated_at") ?? BaseDeDatos.Ahora()), ("$uid", final),
        ];
        if (id is null)
            Sql.Exec(c, tx,
                """
                INSERT INTO contacts(uid, place_id, kind, full_name, name_key, phone, email, whatsapp_opt_in, email_opt_in, active, created_at, updated_at)
                VALUES ($uid, $p, $k, $n, $key, $ph, $e, $w, $eo, $a, $c, $up)
                """, v);
        else if (MasNuevo(c, tx, "contacts", id.Value, d.Texto("updated_at")))
            Intentar(() => Sql.Exec(c, tx,
                """
                UPDATE contacts SET place_id = $p, kind = $k, full_name = $n, name_key = $key, phone = $ph, email = $e,
                       whatsapp_opt_in = $w, email_opt_in = $eo, active = $a, updated_at = $up WHERE id = $id
                """, [.. v, ("$id", id)]));
        return final;
    }

    private string Visitante(SqliteConnection c, SqliteTransaction tx, string uid, Lector d, bool servidor)
    {
        var doc = ReglasVisita.Documento(d.Texto("documento")) ?? throw new InvalidOperationException("Visitante sin cédula.");
        var huella = db.Cifrador.Huella(doc);
        var (id, final) = Buscar(c, tx, "visitors", uid, servidor, "SELECT id, uid FROM visitors WHERE document = $d", ("$d", huella));
        (string, object?)[] v =
        [
            ("$d", huella), ("$m", ReglasVisita.Enmascarar(doc)), ("$e", db.Cifrador.CifrarTexto(doc)),
            ("$g", d.Texto("given_names") ?? ""), ("$f", d.Texto("family_names") ?? ""),
            ("$c", d.Texto("created_at") ?? BaseDeDatos.Ahora()), ("$up", d.Texto("updated_at") ?? BaseDeDatos.Ahora()), ("$uid", final),
        ];
        if (id is null)
            Sql.Exec(c, tx, "INSERT INTO visitors(uid, document, doc_mask, doc_enc, given_names, family_names, created_at, updated_at) VALUES ($uid, $d, $m, $e, $g, $f, $c, $up)", v);
        else if (MasNuevo(c, tx, "visitors", id.Value, d.Texto("updated_at")))
            Sql.Exec(c, tx, "UPDATE visitors SET given_names = $g, family_names = $f, updated_at = $up WHERE id = $id", [.. v, ("$id", id)]);
        return final;
    }

    /// <summary>
    /// Destino de una visita o un envío. Si otra portería lo eliminó mientras esta estaba sin conexión, se vuelve a crear
    /// inactivo: el registro de lo que pasó en portería nunca se pierde y el lugar sigue sin aparecer en el directorio.
    /// </summary>
    private static long DestinoDelRegistro(SqliteConnection c, SqliteTransaction tx, Lector d)
    {
        if (d.Ref("place", "places") is long id) return id;
        var uid = d.Texto("place");
        if (!EsUid(uid)) throw new InvalidOperationException("Registro sin destino.");
        var label = d.Texto("place_label") ?? "Lugar eliminado";
        return (long)Sql.Scalar(c, tx,
            """
            INSERT INTO places(uid, kind, label, label_key, active, created_at, updated_at)
            VALUES ($uid, $k, $l, $key, 0, $now, $now) RETURNING id
            """,
            ("$uid", uid), ("$k", d.Num("place_kind") == 2 ? 2 : 1), ("$l", label), ("$key", TextKeys.Key(label)), ("$now", BaseDeDatos.Ahora()))!;
    }

    /// <summary>Igual para el destinatario de un envío que ya no está en el directorio.</summary>
    private static long DestinatarioEliminado(SqliteConnection c, SqliteTransaction tx, Lector d, long place)
    {
        var uid = d.Texto("contact");
        if (!EsUid(uid)) throw new InvalidOperationException("Envío sin destinatario.");
        var nombre = d.Texto("addressee") is { Length: > 0 } a ? a : "Contacto eliminado";
        return (long)Sql.Scalar(c, tx,
            """
            INSERT INTO contacts(uid, place_id, kind, full_name, name_key, phone, active, created_at, updated_at)
            VALUES ($uid, $p, 1, $n, $key, '', 0, $now, $now) RETURNING id
            """,
            ("$uid", uid), ("$p", place), ("$n", nombre), ("$key", TextKeys.Key(nombre)), ("$now", BaseDeDatos.Ahora()))!;
    }

    private string Visita(SqliteConnection c, SqliteTransaction tx, string uid, Lector d, List<string> fotosNuevas)
    {
        var salida = d.Texto("exited_at");
        if (Id(c, tx, "visits", uid) is long id)
        {
            // La salida, una vez registrada en cualquier portería, no se deshace. Si dos la registraron sin conexión, vale la
            // primera: así todas las porterías quedan con la misma hora.
            if (salida is not null)
                Sql.Exec(c, tx, "UPDATE visits SET exited_at = $s, exited_by = $u, exit_gate = $g WHERE id = $id AND (exited_at IS NULL OR exited_at > $s)",
                    ("$s", salida), ("$u", d.Ref("exited_by", "users")), ("$g", d.Texto("exit_gate")), ("$id", id));
            if (d.Num("data_consent") == 1) Sql.Exec(c, tx, "UPDATE visits SET data_consent = 1 WHERE id = $id AND data_consent = 0", ("$id", id));
            if (Sql.Scalar(c, tx, "SELECT photo FROM visits WHERE id = $id", ("$id", id)) is null && GuardarFoto(d, fotosNuevas) is { } nueva)
                Sql.Exec(c, tx, "UPDATE visits SET photo = $p WHERE id = $id", ("$p", nueva), ("$id", id));
            return uid;
        }

        var place = DestinoDelRegistro(c, tx, d);
        var doc = ReglasVisita.Documento(d.Texto("documento"));
        var huella = doc is null ? null : db.Cifrador.Huella(doc);
        var entrada = d.Texto("entered_at") ?? BaseDeDatos.Ahora();
        var nombres = d.Texto("given_names") ?? "";
        var apellidos = d.Texto("family_names") ?? "";

        // La misma cédula no puede estar dentro dos veces: si entró por dos porterías sin conexión, el ingreso más
        // antiguo se cierra cuando empieza el más reciente (en todos los equipos queda igual).
        if (huella is not null && salida is null)
        {
            using var q = Sql.Command(c, tx, "SELECT id, entered_at FROM visits WHERE document = $d AND exited_at IS NULL", ("$d", huella));
            using var r = q.ExecuteReader();
            if (r.Read())
            {
                var (otro, otraEntrada) = (r.GetInt64(0), r.GetString(1));
                r.Close();
                if (string.CompareOrdinal(otraEntrada, entrada) <= 0)
                    Sql.Exec(c, tx, "UPDATE visits SET exited_at = $s, exit_gate = $g WHERE id = $id",
                        ("$s", entrada), ("$g", "Salida automática (nuevo ingreso)"), ("$id", otro));
                else
                    salida = otraEntrada;
            }
        }

        Sql.Exec(c, tx,
            """
            INSERT INTO visits(uid, visitor_id, document, doc_mask, doc_enc, given_names, family_names, name_key, place_id,
                               contact_id, authorized_by, host_authorized, plate, photo, is_test, entered_at, exited_at,
                               created_by, exited_by, data_consent, entry_gate, exit_gate)
            VALUES ($uid, $v, $d, $m, $e, $g, $f, $k, $p, $c, $a, $ha, $pl, $ph, $t, $at, $ex, $cb, $eb, $dc, $eg, $xg)
            """,
            ("$uid", uid), ("$v", d.Ref("visitor", "visitors")), ("$d", huella), ("$m", doc is null ? null : ReglasVisita.Enmascarar(doc)),
            ("$e", doc is null ? null : db.Cifrador.CifrarTexto(doc)), ("$g", nombres), ("$f", apellidos),
            ("$k", TextKeys.Key(nombres + " " + apellidos)), ("$p", place), ("$c", d.Ref("contact", "contacts")),
            ("$a", d.Texto("authorized_by") ?? ""), ("$ha", d.Num("host_authorized") ?? 0), ("$pl", d.Texto("plate")),
            ("$ph", GuardarFoto(d, fotosNuevas)), ("$t", d.Num("is_test") ?? 0), ("$at", entrada), ("$ex", salida),
            ("$cb", d.Ref("created_by", "users")), ("$eb", d.Ref("exited_by", "users")), ("$dc", d.Num("data_consent") ?? 0),
            ("$eg", d.Texto("entry_gate")), ("$xg", d.Texto("exit_gate") ?? (salida is not null && d.Texto("exited_at") is null ? "Salida automática (nuevo ingreso)" : null)));
        return uid;
    }

    private string? GuardarFoto(Lector d, List<string> fotosNuevas)
    {
        if (d.Texto("foto") is not { Length: > 0 } b64) return null;
        byte[] jpg;
        try { jpg = Convert.FromBase64String(b64); }
        catch (FormatException) { return null; }
        if (jpg.Length < 4 || jpg[0] != 0xFF || jpg[1] != 0xD8 || jpg.Length > FotoStore.MaxBytes) return null;
        var fecha = d.Texto("entered_at") is { } e ? Sql.Utc(e).ToUniversalTime() : DateTime.UtcNow;
        var rel = Fotos.Guardar(jpg, fecha);
        fotosNuevas.Add(rel);
        return rel;
    }

    private static string Envio(SqliteConnection c, SqliteTransaction tx, string uid, Lector d)
    {
        var entrega = d.Texto("delivered_at");
        if (Id(c, tx, "parcels", uid) is long id)
        {
            // La entrega, una vez registrada, no se deshace.
            if (entrega is not null)
                Sql.Exec(c, tx, "UPDATE parcels SET delivered_at = $e, delivered_to = $t, delivered_by = $u WHERE id = $id AND (delivered_at IS NULL OR delivered_at > $e)",
                    ("$e", entrega), ("$t", d.Texto("delivered_to")), ("$u", d.Ref("delivered_by", "users")), ("$id", id));
            return uid;
        }
        var place = DestinoDelRegistro(c, tx, d);
        var contact = d.Ref("contact", "contacts") ?? DestinatarioEliminado(c, tx, d, place);
        var label = Sql.Scalar(c, tx, "SELECT label FROM places WHERE id = $id", ("$id", place)) as string;
        var addressee = d.Texto("addressee") ?? "";
        Sql.Exec(c, tx,
            """
            INSERT INTO parcels(uid, place_id, contact_id, addressee, sender, description, guide, search_key, is_test, received_at,
                                delivered_at, delivered_to, received_by, delivered_by)
            VALUES ($uid, $p, $c, $a, $s, $d, $g, $k, $t, $r, $e, $to, $rb, $db)
            """,
            ("$uid", uid), ("$p", place), ("$c", contact), ("$a", addressee), ("$s", d.Texto("sender")), ("$d", d.Texto("description") ?? ""),
            ("$g", d.Texto("guide")), ("$k", TextKeys.Key($"{label} {addressee} {d.Texto("sender")} {d.Texto("guide")}")),
            ("$t", d.Num("is_test") ?? 0), ("$r", d.Texto("received_at") ?? BaseDeDatos.Ahora()), ("$e", entrega),
            ("$to", d.Texto("delivered_to")), ("$rb", d.Ref("received_by", "users")), ("$db", d.Ref("delivered_by", "users")));
        return uid;
    }

    private static string Aviso(SqliteConnection c, SqliteTransaction tx, string uid, Lector d)
    {
        if (Id(c, tx, "parcel_notices", uid) is not null) return uid;
        var parcel = d.Ref("parcel", "parcels") ?? throw new InvalidOperationException("Aviso sin envío.");
        var contact = d.Ref("contact", "contacts") ?? throw new InvalidOperationException("Aviso sin contacto.");
        var canal = d.Texto("channel") is "Correo" ? "Correo" : "WhatsApp";
        Sql.Exec(c, tx, "INSERT INTO parcel_notices(uid, parcel_id, contact_id, channel, notified_at, user_id) VALUES ($uid, $p, $c, $ch, $n, $u)",
            ("$uid", uid), ("$p", parcel), ("$c", contact), ("$ch", canal), ("$n", d.Texto("notified_at") ?? BaseDeDatos.Ahora()),
            ("$u", d.Ref("user", "users")));
        return uid;
    }

    private string PaseRecibido(SqliteConnection c, SqliteTransaction tx, string uid, Lector d)
    {
        if (Id(c, tx, "preauths", uid) is long id)
        {
            // Usos y cancelación solo avanzan (un uso en una portería y una cancelación del residente nunca se pierden).
            Sql.Exec(c, tx,
                """
                UPDATE preauths SET uses = max(uses, $u), cancelled = max(cancelled, $c),
                       last_used_at = CASE WHEN $l IS NOT NULL AND ($l > coalesce(last_used_at, '')) THEN $l ELSE last_used_at END,
                       updated_at = CASE WHEN $up > updated_at THEN $up ELSE updated_at END
                WHERE id = $id AND (uses < $u OR cancelled < $c OR coalesce(last_used_at, '') < coalesce($l, ''))
                """,
                ("$u", d.Num("uses") ?? 0), ("$c", d.Num("cancelled") ?? 0), ("$l", d.Texto("last_used_at")),
                ("$up", d.Texto("updated_at") ?? BaseDeDatos.Ahora()), ("$id", id));
            return uid;
        }
        var place = d.Ref("place", "places") ?? throw new InvalidOperationException("Pase sin destino.");
        var doc = ReglasVisita.Documento(d.Texto("documento"));
        Sql.Exec(c, tx,
            """
            INSERT INTO preauths(uid, code, place_id, contact_id, document, doc_mask, doc_enc, given_names, family_names, plate, valid_from,
                                 valid_to, multi, uses, last_used_at, cancelled, authorized_by, created_at, updated_at)
            VALUES ($uid, $code, $p, $c, $d, $m, $e, $g, $f, $pl, $vf, $vt, $multi, $uses, $lu, $can, $a, $cr, $up)
            """,
            ("$uid", uid), ("$code", d.Texto("code") ?? throw new InvalidOperationException("Pase sin código.")), ("$p", place),
            ("$c", d.Ref("contact", "contacts")), ("$d", doc is null ? null : db.Cifrador.Huella(doc)),
            ("$m", doc is null ? null : ReglasVisita.Enmascarar(doc)), ("$e", doc is null ? null : db.Cifrador.CifrarTexto(doc)),
            ("$g", d.Texto("given_names") ?? ""), ("$f", d.Texto("family_names") ?? ""), ("$pl", d.Texto("plate")),
            ("$vf", d.Texto("valid_from") ?? throw new InvalidOperationException("Pase sin fecha.")),
            ("$vt", d.Texto("valid_to") ?? throw new InvalidOperationException("Pase sin fecha.")), ("$multi", d.Num("multi") ?? 0),
            ("$uses", d.Num("uses") ?? 0), ("$lu", d.Texto("last_used_at")), ("$can", d.Num("cancelled") ?? 0),
            ("$a", d.Texto("authorized_by") ?? ""), ("$cr", d.Texto("created_at") ?? BaseDeDatos.Ahora()),
            ("$up", d.Texto("updated_at") ?? BaseDeDatos.Ahora()));
        return uid;
    }

    private string Bloqueo(SqliteConnection c, SqliteTransaction tx, string uid, Lector d)
    {
        var kind = d.Num("kind") ?? 1;
        string clave;
        string? enc = null;
        if (kind == 2) clave = d.Texto("plate") ?? throw new InvalidOperationException("Bloqueo sin placa.");
        else
        {
            var doc = ReglasVisita.Documento(d.Texto("documento")) ?? throw new InvalidOperationException("Bloqueo sin cédula.");
            clave = db.Cifrador.Huella(doc);
            enc = db.Cifrador.CifrarTexto(doc);
        }
        (string, object?)[] v =
        [
            ("$uid", uid), ("$k", kind), ("$key", clave), ("$m", d.Texto("value_mask") ?? ""), ("$e", enc), ("$n", d.Texto("full_name")),
            ("$r", d.Texto("reason") ?? ""), ("$p", d.Ref("place", "places")), ("$a", d.Texto("added_by") ?? ""), ("$act", d.Num("active") ?? 1),
            ("$cr", d.Texto("created_at") ?? BaseDeDatos.Ahora()), ("$up", d.Texto("updated_at") ?? BaseDeDatos.Ahora()),
        ];
        if (Id(c, tx, "blocked", uid) is long id)
        {
            if (MasNuevo(c, tx, "blocked", id, d.Texto("updated_at")))
                Sql.Exec(c, tx, "UPDATE blocked SET full_name = $n, reason = $r, active = $act, updated_at = $up WHERE id = $id", [.. v, ("$id", id)]);
            return uid;
        }
        Sql.Exec(c, tx,
            """
            INSERT INTO blocked(uid, kind, value_key, value_mask, doc_enc, full_name, reason, place_id, added_by, active, created_at, updated_at)
            VALUES ($uid, $k, $key, $m, $e, $n, $r, $p, $a, $act, $cr, $up)
            """, v);
        return uid;
    }

    private static string IntentoRecibido(SqliteConnection c, SqliteTransaction tx, string uid, Lector d)
    {
        if (Id(c, tx, "blocked_hits", uid) is not null) return uid;
        var bloqueo = d.Ref("blocked", "blocked") ?? throw new InvalidOperationException("Intento sin registro de la lista.");
        Sql.Exec(c, tx, "INSERT INTO blocked_hits(uid, blocked_id, at, user_id, gate) VALUES ($uid, $b, $at, $u, $g)",
            ("$uid", uid), ("$b", bloqueo), ("$at", d.Texto("at") ?? BaseDeDatos.Ahora()), ("$u", d.Ref("user", "users")), ("$g", d.Texto("gate")));
        return uid;
    }

    /// <summary>Un cambio que chocaría con otro registro activo igual se deja como estaba.</summary>
    private static void Intentar(Action a)
    {
        try { a(); }
        catch (SqliteException e) when (e.SqliteErrorCode == 19) { }
    }

    /// <summary>Lee los campos de un registro recibido, sin confiar en sus tipos.</summary>
    private sealed class Lector(Dictionary<string, JsonElement> datos, Func<string, string?, long?> buscar)
    {
        public string? Texto(string k) => datos.TryGetValue(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        public long? Num(string k) => datos.TryGetValue(k, out var v) ? v.ValueKind switch
        {
            JsonValueKind.Number when v.TryGetInt64(out var n) => n,
            JsonValueKind.True => 1,
            JsonValueKind.False => 0,
            _ => null,
        } : null;

        public long? Ref(string k, string tabla) => Texto(k) is { } u ? buscar(tabla, u) : null;

    }
}
