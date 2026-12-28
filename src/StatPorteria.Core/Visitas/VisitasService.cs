using StatPorteria.Core.Licencias;
using Microsoft.Data.Sqlite;
using StatPorteria.Core.Common;
using StatPorteria.Core.Datos;
using StatPorteria.Core.Directorio;
using StatPorteria.Core.Usuarios;

namespace StatPorteria.Core.Visitas;

/// <summary>Ingresos y salidas de visitantes.</summary>
public sealed class VisitasService
{
    private readonly BaseDeDatos _db;
    private readonly Usuario _usuario;

    public VisitasService(BaseDeDatos db, Usuario usuario)
    {
        _db = db;
        _usuario = usuario;
        Fotos = new FotoStore(Path.GetDirectoryName(db.Path)!, db.Cifrador);
    }

    public FotoStore Fotos { get; }

    /// <summary>Nombre de esta portería (PC o celular); queda en el ingreso y en la salida de cada visita.</summary>
    public string? Porteria { get; init; }

    /// <summary>Busca la cédula: nombres registrados y si ya tiene un ingreso activo. No registra nada.</summary>
    public ConsultaCedula ConsultarCedula(string? documento)
    {
        var doc = ReglasVisita.Documento(documento)
            ?? throw new ValidationException("Escribe o escanea el número de cédula.");
        var huella = _db.Cifrador.Huella(doc);
        using var c = _db.Abrir();
        using var cmd = Sql.Command(c, null, "SELECT given_names, family_names FROM visitors WHERE document = $d", ("$d", huella));
        using var r = cmd.ExecuteReader();
        string? nombres = null, apellidos = null;
        if (r.Read()) { nombres = r.GetString(0); apellidos = r.GetString(1); }
        var activo = Leer(c, null, "v.document = $d AND v.exited_at IS NULL", 1, ("$d", huella)).FirstOrDefault();
        return new ConsultaCedula(doc, nombres, apellidos, activo);
    }

    public Visita RegistrarIngreso(NuevoIngreso n)
    {
        new ControlLicencia(_db).ExigirRegistro();
        if (!n.AceptoDatos) throw new ValidationException(AvisoPrivacidad.FaltaAutorizacion);
        var doc = ReglasVisita.Documento(n.Documento);
        var nombres = ReglasVisita.Nombres(n.Nombres, "los nombres del visitante", required: true);
        var apellidos = ReglasVisita.Nombres(n.Apellidos, "los apellidos del visitante", required: false);
        if (doc is not null && apellidos.Length == 0)
            throw new ValidationException("Con cédula, escribe también los apellidos del visitante.");
        var placa = n.ConVehiculo ? ReglasVisita.Placa(n.Placa) : null;

        var ahora = DateTime.UtcNow;
        using var c = _db.Abrir();
        using var tx = c.BeginTransaction();

        var place = DirectorioService.LeerDestinos(c, "id = $id", tx, ("$id", n.PlaceId)).SingleOrDefault();
        if (place is null || !place.Active)
            throw new ValidationException("Selecciona un apartamento u oficina activo.");

        Contact? contact = null;
        if (n.ContactId is long cid)
        {
            contact = DirectorioService.LeerContactos(c, "id = $id", tx, ("$id", cid)).SingleOrDefault();
            if (contact is null || !contact.Active || contact.PlaceId != place.Id)
                throw new ValidationException("Elige un contacto activo de ese destino.");
        }

        string autorizo;
        if (n.AutorizoVisitado)
        {
            autorizo = contact?.FullName
                ?? throw new ValidationException("Selecciona la persona visitada que autorizó el ingreso.");
        }
        else
        {
            autorizo = ReglasVisita.Autorizador(n.Autorizador);
        }

        if (n.PaseId is long paseId) PasesService.Usar(c, tx, paseId, place.Id, ahora);

        long? visitorId = null;
        string? huella = null, mascara = null, cifrado = null;
        if (doc is not null)
        {
            huella = _db.Cifrador.Huella(doc);
            mascara = ReglasVisita.Enmascarar(doc);
            cifrado = _db.Cifrador.CifrarTexto(doc);
            if (Sql.Scalar(c, tx, "SELECT id FROM visits WHERE document = $d AND exited_at IS NULL", ("$d", huella)) is not null)
                throw new ValidationException("Esta cédula ya tiene un ingreso activo. Registra su salida antes de abrir otro ingreso.");

            using (var cmd = Sql.Command(c, tx, "SELECT id, given_names, family_names FROM visitors WHERE document = $d", ("$d", huella)))
            using (var r = cmd.ExecuteReader())
            {
                if (r.Read())
                {
                    visitorId = r.GetInt64(0);
                    if (TextKeys.Key(r.GetString(1) + " " + r.GetString(2)) != TextKeys.Key(nombres + " " + apellidos))
                        throw new ValidationException("La cédula ya está asociada a otra persona. Verifica el número o usa el nombre registrado.");
                }
            }

            visitorId ??= (long)Sql.Scalar(c, tx,
                """
                INSERT INTO visitors(document, doc_mask, doc_enc, given_names, family_names, created_at, updated_at)
                VALUES ($d, $m, $e, $g, $f, $now, $now) RETURNING id
                """, ("$d", huella), ("$m", mascara), ("$e", cifrado), ("$g", nombres), ("$f", apellidos), ("$now", ahora.ToString("O")))!;
        }

        string? foto = null;
        try
        {
            if (n.FotoJpg is { Length: > 0 }) foto = Fotos.Guardar(n.FotoJpg, ahora);

            var id = (long)Sql.Scalar(c, tx,
                """
                INSERT INTO visits(visitor_id, document, doc_mask, doc_enc, given_names, family_names, name_key, place_id,
                                   contact_id, authorized_by, host_authorized, plate, photo, is_test, entered_at, created_by, data_consent, entry_gate)
                VALUES ($v, $d, $m, $e, $g, $f, $k, $p, $c, $a, $ha, $pl, $ph, $t, $at, $u, 1, $gate) RETURNING id
                """,
                ("$v", visitorId), ("$d", huella), ("$m", mascara), ("$e", cifrado), ("$g", nombres), ("$f", apellidos),
                ("$k", TextKeys.Key(nombres + " " + apellidos)), ("$p", place.Id), ("$c", contact?.Id),
                ("$a", autorizo), ("$ha", n.AutorizoVisitado), ("$pl", placa), ("$ph", foto), ("$t", n.EsPrueba),
                ("$at", ahora.ToString("O")), ("$u", _usuario.Id), ("$gate", Porteria))!;

            tx.Commit();
            return Leer(c, null, "v.id = $id", 1, ("$id", id)).Single();
        }
        catch
        {
            Fotos.Borrar(foto);
            throw;
        }
    }

    public Visita RegistrarSalida(long visitId)
    {
        new ControlLicencia(_db).ExigirOperacion();
        using var c = _db.Abrir();
        var n = Sql.Exec(c, null, "UPDATE visits SET exited_at = $now, exited_by = $u, exit_gate = $gate WHERE id = $id AND exited_at IS NULL",
            ("$now", DateTime.UtcNow.ToString("O")), ("$u", _usuario.Id), ("$gate", Porteria), ("$id", visitId));
        if (n == 0) throw new ValidationException("La visita seleccionada ya no está activa.");
        return Leer(c, null, "v.id = $id", 1, ("$id", visitId)).Single();
    }

    public int ContarDentro()
    {
        using var c = _db.Abrir();
        return Convert.ToInt32(Sql.Scalar(c, null, "SELECT COUNT(*) FROM visits WHERE exited_at IS NULL"));
    }

    /// <summary>Ingresos registrados desde la fecha indicada (por ejemplo, hoy a medianoche). Sin pruebas.</summary>
    public int ContarIngresosDesde(DateTime desde)
    {
        using var c = _db.Abrir();
        return Convert.ToInt32(Sql.Scalar(c, null,
            "SELECT COUNT(*) FROM visits WHERE entered_at >= $d AND is_test = 0",
            ("$d", desde.ToUniversalTime().ToString("O"))));
    }

    public IReadOnlyList<Visita> Listar(FiltroVisitas filtro)
    {
        var where = new List<string>();
        var args = new List<(string, object?)>();
        if (filtro.SoloDentro) where.Add("v.exited_at IS NULL");

        var doc = ReglasVisita.Documento(filtro.Documento);
        if (doc is not null)
        {
            where.Add("v.document = $doc");
            args.Add(("$doc", _db.Cifrador.Huella(doc)));
        }

        var placa = new string(TextKeys.Clean(filtro.Placa).Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();
        if (placa.Length > 0)
        {
            where.Add("v.plate LIKE $placa ESCAPE '\\'");
            args.Add(("$placa", "%" + EscapeLike(placa[..Math.Min(placa.Length, 10)]) + "%"));
        }

        var words = TextKeys.Key(filtro.Texto).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < words.Length && i < 5; i++)
        {
            where.Add($"(v.name_key LIKE $w{i} ESCAPE '\\' OR p.label_key LIKE $w{i} ESCAPE '\\' OR v.plate LIKE $w{i} ESCAPE '\\')");
            args.Add(($"$w{i}", "%" + EscapeLike(words[i]) + "%"));
        }

        using var c = _db.Abrir();
        return Leer(c, null, where.Count == 0 ? null : string.Join(" AND ", where), filtro.Limite, args.ToArray());
    }

    /// <summary>Elimina un registro marcado como prueba (y su foto). Los registros reales no se eliminan.</summary>
    public void EliminarPrueba(long visitId)
    {
        _usuario.ExigirAdministrador();
        using var c = _db.Abrir();
        using var tx = c.BeginTransaction();
        var v = Leer(c, tx, "v.id = $id", 1, ("$id", visitId)).SingleOrDefault()
            ?? throw new ValidationException("La visita ya no está en el historial.");
        if (!v.EsPrueba)
            throw new ValidationException("Solo se pueden eliminar registros identificados como prueba.");
        Sql.Exec(c, tx, "DELETE FROM visits WHERE id = $id", ("$id", visitId));
        UsuariosService.Auditar(c, tx, _usuario.Id, "Visita de prueba eliminada", v.NombreCompleto);
        tx.Commit();
        Fotos.Borrar(v.Foto);
    }

    private static string EscapeLike(string s) => s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    private static List<Visita> Leer(SqliteConnection c, SqliteTransaction? tx, string? where, int limit,
        params (string, object?)[] args)
    {
        var sql = """
            SELECT v.id, v.doc_mask, v.given_names, v.family_names, v.place_id, p.kind, p.label, v.contact_id,
                   ct.full_name, v.authorized_by, v.host_authorized, v.plate, v.photo, v.is_test, v.entered_at, v.exited_at,
                   ue.username, us.username, v.entry_gate, v.exit_gate
            FROM visits v
            JOIN places p ON p.id = v.place_id
            LEFT JOIN contacts ct ON ct.id = v.contact_id
            LEFT JOIN users ue ON ue.id = v.created_by
            LEFT JOIN users us ON us.id = v.exited_by
            """ + (where is null ? "" : " WHERE " + where) + " ORDER BY v.entered_at DESC, v.id DESC LIMIT $limit";
        using var cmd = Sql.Command(c, tx, sql, [.. args, ("$limit", Math.Clamp(limit, 1, 5000))]);
        using var r = cmd.ExecuteReader();
        var list = new List<Visita>();
        while (r.Read())
        {
            list.Add(new Visita
            {
                Id = r.GetInt64(0),
                DocumentoEnmascarado = r.NullableString(1) ?? "",
                Nombres = r.GetString(2),
                Apellidos = r.GetString(3),
                PlaceId = r.GetInt64(4),
                Destino = $"{(PlaceKind)r.GetInt32(5)} {r.GetString(6)}",
                ContactId = r.IsDBNull(7) ? null : r.GetInt64(7),
                Visitado = r.NullableString(8),
                Autorizo = r.GetString(9),
                AutorizoVisitado = r.GetBoolean(10),
                Placa = r.NullableString(11),
                Foto = r.NullableString(12),
                EsPrueba = r.GetBoolean(13),
                Ingreso = Sql.Utc(r.GetString(14)),
                Salida = r.IsDBNull(15) ? null : Sql.Utc(r.GetString(15)),
                RegistroIngreso = r.NullableString(16),
                RegistroSalida = r.NullableString(17),
                PorteriaIngreso = r.NullableString(18),
                PorteriaSalida = r.NullableString(19),
            });
        }
        return list;
    }
}
