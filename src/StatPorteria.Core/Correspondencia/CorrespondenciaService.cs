using StatPorteria.Core.Licencias;
using Microsoft.Data.Sqlite;
using StatPorteria.Core.Common;
using StatPorteria.Core.Datos;
using StatPorteria.Core.Directorio;
using StatPorteria.Core.Usuarios;

namespace StatPorteria.Core.Correspondencia;

/// <summary>Recepción, avisos manuales y entrega de correspondencia.</summary>
public sealed class CorrespondenciaService(BaseDeDatos db, Usuario usuario)
{
    public const string AsuntoAviso = "Correspondencia disponible en portería";

    // El aviso no incluye remitente, guía ni descripción: solo que hay algo por recoger.
    public const string MensajeAviso =
        "Hola. Hay correspondencia para ti en portería. Puedes recogerla en el horario habitual. Gracias.";

    public const int MaxRemitente = 100;
    public const int MaxDescripcion = 160;
    public const int MaxGuia = 60;
    public const int MaxRecibe = 100;

    public Envio Recibir(NuevaCorrespondencia n)
    {
        new ControlLicencia(db).ExigirRegistro();
        var remitente = Texto(n.Remitente, "el remitente o transportadora", MaxRemitente, required: false);
        var descripcion = Texto(n.Descripcion, "la descripción de la correspondencia", MaxDescripcion, required: true);
        var guia = Texto(n.Guia, "el número de guía", MaxGuia, required: false);

        using var c = db.Abrir();
        using var tx = c.BeginTransaction();
        var place = DirectorioService.LeerDestinos(c, "id = $id", tx, ("$id", n.PlaceId)).SingleOrDefault();
        if (place is null || !place.Active)
            throw new ValidationException("Selecciona un apartamento u oficina activo.");
        var contact = DirectorioService.LeerContactos(c, "id = $id", tx, ("$id", n.ContactId)).SingleOrDefault();
        if (contact is null || !contact.Active || contact.PlaceId != place.Id)
            throw new ValidationException("Selecciona un destinatario activo de ese apartamento u oficina.");

        var id = (long)Sql.Scalar(c, tx,
            """
            INSERT INTO parcels(place_id, contact_id, addressee, sender, description, guide, search_key, is_test, received_at, received_by)
            VALUES ($p, $c, $a, $s, $d, $g, $k, $t, $now, $u) RETURNING id
            """,
            ("$p", place.Id), ("$c", contact.Id), ("$a", contact.FullName), ("$s", Nulo(remitente)), ("$d", descripcion),
            ("$g", Nulo(guia)), ("$k", TextKeys.Key($"{place.Label} {contact.FullName} {remitente} {guia}")),
            ("$t", n.EsPrueba), ("$now", DateTime.UtcNow.ToString("O")), ("$u", usuario.Id))!;
        tx.Commit();
        return Leer(c, null, "e.id = $id", 1, ("$id", id)).Single();
    }

    /// <summary>
    /// Prepara el borrador del aviso. Vuelve a comprobar en el directorio que el destinatario sigue activo,
    /// en el mismo destino, y que autorizó ese canal.
    /// </summary>
    public BorradorAviso PrepararAviso(long envioId, CanalAviso canal)
    {
        using var c = db.Abrir();
        return PrepararAviso(c, null, envioId, canal).Borrador;
    }

    /// <summary>Registra que portería envió el aviso manualmente. No cambia el estado de entrega.</summary>
    public Envio ConfirmarAviso(long envioId, CanalAviso canal)
    {
        new ControlLicencia(db).ExigirOperacion();
        using var c = db.Abrir();
        using var tx = c.BeginTransaction();
        var (_, contacto) = PrepararAviso(c, tx, envioId, canal);
        Sql.Exec(c, tx,
            "INSERT INTO parcel_notices(parcel_id, contact_id, channel, notified_at, user_id) VALUES ($p, $c, $ch, $now, $u)",
            ("$p", envioId), ("$c", contacto.Id), ("$ch", canal.ToString()), ("$now", DateTime.UtcNow.ToString("O")), ("$u", usuario.Id));
        tx.Commit();
        return Leer(c, null, "e.id = $id", 1, ("$id", envioId)).Single();
    }

    /// <summary>Canales que el destinatario autorizó, para ofrecer solo esos.</summary>
    public IReadOnlyList<CanalAviso> CanalesAutorizados(long envioId)
    {
        var canales = new List<CanalAviso>();
        foreach (var canal in Enum.GetValues<CanalAviso>())
        {
            try
            {
                PrepararAviso(envioId, canal);
                canales.Add(canal);
            }
            catch (ValidationException) { }
        }
        return canales;
    }

    public Envio Entregar(long envioId, string? recibe)
    {
        new ControlLicencia(db).ExigirOperacion();
        var nombre = Texto(recibe, "el nombre de quien recibe", MaxRecibe, required: true);
        if (!nombre.Any(char.IsLetter))
            throw new ValidationException("Escribe el nombre de quien recibe.");
        using var c = db.Abrir();
        var n = Sql.Exec(c, null,
            "UPDATE parcels SET delivered_at = $now, delivered_to = $r, delivered_by = $u WHERE id = $id AND delivered_at IS NULL",
            ("$now", DateTime.UtcNow.ToString("O")), ("$r", nombre), ("$u", usuario.Id), ("$id", envioId));
        if (n == 0) throw new ValidationException("La correspondencia seleccionada ya no está pendiente.");
        return Leer(c, null, "e.id = $id", 1, ("$id", envioId)).Single();
    }

    public int ContarPendientes()
    {
        using var c = db.Abrir();
        return Convert.ToInt32(Sql.Scalar(c, null, "SELECT COUNT(*) FROM parcels WHERE delivered_at IS NULL"));
    }

    public IReadOnlyList<Envio> Listar(FiltroEnvios filtro)
    {
        var where = new List<string>();
        var args = new List<(string, object?)>();
        if (filtro.SoloPendientes) where.Add("e.delivered_at IS NULL");
        var words = TextKeys.Key(filtro.Texto).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < words.Length && i < 5; i++)
        {
            where.Add($"e.search_key LIKE $w{i} ESCAPE '\\'");
            args.Add(($"$w{i}", "%" + words[i].Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%"));
        }
        using var c = db.Abrir();
        return Leer(c, null, where.Count == 0 ? null : string.Join(" AND ", where), filtro.Limite, args.ToArray());
    }

    public void EliminarPrueba(long envioId)
    {
        usuario.ExigirAdministrador();
        using var c = db.Abrir();
        using var tx = c.BeginTransaction();
        var e = Leer(c, tx, "e.id = $id", 1, ("$id", envioId)).SingleOrDefault()
            ?? throw new ValidationException("El envío ya no está en el historial.");
        if (!e.EsPrueba)
            throw new ValidationException("Solo se pueden eliminar registros identificados como prueba.");
        Sql.Exec(c, tx, "DELETE FROM parcel_notices WHERE parcel_id = $id", ("$id", envioId));
        Sql.Exec(c, tx, "DELETE FROM parcels WHERE id = $id", ("$id", envioId));
        UsuariosService.Auditar(c, tx, usuario.Id, "Correspondencia de prueba eliminada", e.Destinatario);
        tx.Commit();
    }

    // ---------- Internos ----------

    private static (BorradorAviso Borrador, Contact Contacto) PrepararAviso(SqliteConnection c, SqliteTransaction? tx,
        long envioId, CanalAviso canal)
    {
        var e = Leer(c, tx, "e.id = $id", 1, ("$id", envioId)).SingleOrDefault()
            ?? throw new ValidationException("Elige una correspondencia existente.");
        if (!e.Pendiente) throw new ValidationException("Esta correspondencia ya fue entregada.");

        var contacto = DirectorioService.LeerContactos(c, "id = $id", tx, ("$id", e.ContactId)).SingleOrDefault();
        if (contacto is null || !contacto.Active || contacto.PlaceId != e.PlaceId ||
            TextKeys.Key(contacto.FullName) != TextKeys.Key(e.Destinatario))
            throw new ValidationException("El destinatario de este registro cambió o ya no está activo en ese lugar. Verifícalo manualmente antes de avisar.");

        switch (canal)
        {
            case CanalAviso.WhatsApp:
            {
                if (!contacto.WhatsAppOptIn)
                    throw new ValidationException("El destinatario no tiene permiso registrado para recibir avisos por WhatsApp.");
                var numero = Reglas.WhatsAppNumber(contacto.Phone);
                var url = $"https://wa.me/{numero}?text={Uri.EscapeDataString(MensajeAviso)}";
                return (new BorradorAviso(canal, "+" + numero, "", MensajeAviso, url), contacto);
            }
            case CanalAviso.Correo:
            {
                if (!contacto.EmailOptIn)
                    throw new ValidationException("El destinatario no tiene permiso registrado para recibir avisos por correo.");
                var correo = Reglas.Email(contacto.Email, required: true)!;
                var url = $"mailto:{Uri.EscapeDataString(correo).Replace("%40", "@")}" +
                          $"?subject={Uri.EscapeDataString(AsuntoAviso)}&body={Uri.EscapeDataString(MensajeAviso)}";
                return (new BorradorAviso(canal, correo, AsuntoAviso, MensajeAviso, url), contacto);
            }
            default:
                throw new ValidationException("Elige WhatsApp o Correo.");
        }
    }

    private static string Texto(string? value, string field, int max, bool required)
    {
        var text = TextKeys.Clean(value);
        if (text.Length == 0)
        {
            if (required) throw new ValidationException($"Escribe {field}.");
            return text;
        }
        if (text.Length > max) throw new ValidationException($"Escribe {field}: máximo {max} caracteres.");
        if (text.Any(char.IsControl)) throw new ValidationException($"Revisa {field}: contiene caracteres no válidos.");
        return text;
    }

    private static object? Nulo(string s) => s.Length == 0 ? null : s;

    private static List<Envio> Leer(SqliteConnection c, SqliteTransaction? tx, string? where, int limit,
        params (string, object?)[] args)
    {
        var sql = """
            SELECT e.id, e.place_id, p.kind, p.label, e.contact_id, e.addressee, e.sender, e.description, e.guide,
                   e.is_test, e.received_at, e.delivered_at, e.delivered_to,
                   (SELECT COUNT(*) FROM parcel_notices n WHERE n.parcel_id = e.id),
                   (SELECT n.notified_at FROM parcel_notices n WHERE n.parcel_id = e.id ORDER BY n.id DESC LIMIT 1),
                   (SELECT n.channel FROM parcel_notices n WHERE n.parcel_id = e.id ORDER BY n.id DESC LIMIT 1),
                   ur.username, ud.username
            FROM parcels e
            JOIN places p ON p.id = e.place_id
            LEFT JOIN users ur ON ur.id = e.received_by
            LEFT JOIN users ud ON ud.id = e.delivered_by
            """ + (where is null ? "" : " WHERE " + where) + " ORDER BY e.received_at DESC, e.id DESC LIMIT $limit";
        using var cmd = Sql.Command(c, tx, sql, [.. args, ("$limit", Math.Clamp(limit, 1, 5000))]);
        using var r = cmd.ExecuteReader();
        var list = new List<Envio>();
        while (r.Read())
        {
            list.Add(new Envio
            {
                Id = r.GetInt64(0),
                PlaceId = r.GetInt64(1),
                Destino = $"{(PlaceKind)r.GetInt32(2)} {r.GetString(3)}",
                ContactId = r.GetInt64(4),
                Destinatario = r.GetString(5),
                Remitente = r.NullableString(6),
                Descripcion = r.GetString(7),
                Guia = r.NullableString(8),
                EsPrueba = r.GetBoolean(9),
                Recibido = Sql.Utc(r.GetString(10)),
                Entregado = r.IsDBNull(11) ? null : Sql.Utc(r.GetString(11)),
                EntregadoA = r.NullableString(12),
                Avisos = r.GetInt32(13),
                UltimoAviso = r.IsDBNull(14) ? null : Sql.Utc(r.GetString(14)),
                CanalUltimoAviso = r.IsDBNull(15) ? null : Enum.Parse<CanalAviso>(r.GetString(15)),
                RecibidoPor = r.NullableString(16),
                EntregadoPor = r.NullableString(17),
            });
        }
        return list;
    }
}
