using Microsoft.Data.Sqlite;
using StatPorteria.Core.Common;
using StatPorteria.Core.Datos;
using StatPorteria.Core.Usuarios;

namespace StatPorteria.Core.Directorio;

/// <summary>
/// Altas, cambios y desactivación de destinos y contactos. Nunca borra registros.
/// Consultar lo puede hacer cualquier usuario; modificar, solo un administrador.
/// </summary>
public sealed class DirectorioService(BaseDeDatos db, Usuario usuario)
{
    // ---------- Consultas ----------

    public IReadOnlyList<Place> ListarDestinos(bool incluirDesactivados = false)
    {
        using var c = db.Abrir();
        return LeerDestinos(c, incluirDesactivados ? null : "active = 1");
    }

    public IReadOnlyList<Contact> ListarContactos(bool incluirDesactivados = false)
    {
        using var c = db.Abrir();
        return LeerContactos(c, incluirDesactivados ? null : "active = 1");
    }

    public IReadOnlyList<Contact> ContactosDe(long placeId)
    {
        using var c = db.Abrir();
        return LeerContactos(c, "active = 1 AND place_id = $p", ("$p", placeId));
    }

    // ---------- Destinos ----------

    public static Place ValidarDestino(Place place)
    {
        if (!Enum.IsDefined(place.Kind))
            throw new ValidationException("Elige apartamento u oficina.");
        return place with { Label = Reglas.Label(place.Label) };
    }

    public Place GuardarDestino(Place place)
    {
        usuario.ExigirAdministrador();
        place = ValidarDestino(place);
        using var c = db.Abrir();
        using var tx = c.BeginTransaction();
        var saved = GuardarDestino(c, tx, place);
        UsuariosService.Auditar(c, tx, usuario.Id, place.Id == 0 ? "Destino creado" : "Destino editado", $"{saved.Kind} {saved.Label}");
        tx.Commit();
        return saved;
    }

    internal static Place GuardarDestino(SqliteConnection c, SqliteTransaction tx, Place place)
    {
        var key = TextKeys.Key(place.Label);
        var now = BaseDeDatos.Ahora();

        if (place.Active)
        {
            var dup = Scalar(c, tx,
                "SELECT id FROM places WHERE active = 1 AND kind = $k AND label_key = $key AND id <> $id",
                ("$k", (int)place.Kind), ("$key", key), ("$id", place.Id));
            if (dup is not null)
                throw new ValidationException("Ya existe un destino activo con ese tipo y nombre.");
        }

        if (place.Id == 0)
        {
            var id = (long)Scalar(c, tx,
                """
                INSERT INTO places(kind, label, label_key, active, created_at, updated_at)
                VALUES ($k, $l, $key, 1, $now, $now) RETURNING id
                """,
                ("$k", (int)place.Kind), ("$l", place.Label), ("$key", key), ("$now", now))!;
            return place with { Id = id, Active = true };
        }

        var current = LeerDestinos(c, "id = $id", tx, ("$id", place.Id)).SingleOrDefault()
            ?? throw new ValidationException("El destino ya no existe.");
        if (!current.Active)
            throw new ValidationException("No se puede editar un destino desactivado.");

        if (current.Kind != place.Kind || current.Label != place.Label)
        {
            Exec(c, tx,
                "UPDATE places SET kind = $k, label = $l, label_key = $key, updated_at = $now WHERE id = $id",
                ("$k", (int)place.Kind), ("$l", place.Label), ("$key", key), ("$now", now), ("$id", place.Id));
        }
        return place with { Active = true };
    }

    public void DesactivarDestino(long placeId)
    {
        usuario.ExigirAdministrador();
        using var c = db.Abrir();
        using var tx = c.BeginTransaction();
        var activos = Convert.ToInt64(Scalar(c, tx,
            "SELECT COUNT(*) FROM contacts WHERE active = 1 AND place_id = $id", ("$id", placeId)));
        if (activos > 0)
            throw new ValidationException("Primero traslada o desactiva los contactos activos de este destino.");
        var n = Exec(c, tx, "UPDATE places SET active = 0, updated_at = $now WHERE id = $id AND active = 1",
            ("$now", BaseDeDatos.Ahora()), ("$id", placeId));
        if (n == 0) throw new ValidationException("El destino ya estaba desactivado.");
        UsuariosService.Auditar(c, tx, usuario.Id, "Destino desactivado", $"id {placeId}");
        tx.Commit();
    }

    // ---------- Contactos ----------

    public static Contact ValidarContacto(Contact contact)
    {
        if (!Enum.IsDefined(contact.Kind))
            throw new ValidationException("Elige residente o empleado.");

        var name = Reglas.FullName(contact.FullName);
        var phone = Reglas.Phone(contact.Phone);
        var email = Reglas.Email(contact.Email, contact.EmailOptIn);
        if (contact.WhatsAppOptIn) Reglas.WhatsAppNumber(phone);

        return contact with { FullName = name, Phone = phone, Email = email };
    }

    public Contact GuardarContacto(Contact contact)
    {
        usuario.ExigirAdministrador();
        contact = ValidarContacto(contact);
        using var c = db.Abrir();
        using var tx = c.BeginTransaction();
        var saved = GuardarContacto(c, tx, contact);
        UsuariosService.Auditar(c, tx, usuario.Id, contact.Id == 0 ? "Contacto creado" : "Contacto editado", saved.FullName);
        tx.Commit();
        return saved;
    }

    internal static Contact GuardarContacto(SqliteConnection c, SqliteTransaction tx, Contact contact)
    {
        var place = LeerDestinos(c, "id = $id", tx, ("$id", contact.PlaceId)).SingleOrDefault();
        if (place is null || !place.Active)
            throw new ValidationException("Elige un apartamento u oficina activo.");

        var key = TextKeys.Key(contact.FullName);
        var now = BaseDeDatos.Ahora();

        var dup = Scalar(c, tx,
            "SELECT id FROM contacts WHERE active = 1 AND place_id = $p AND kind = $k AND name_key = $key AND id <> $id",
            ("$p", contact.PlaceId), ("$k", (int)contact.Kind), ("$key", key), ("$id", contact.Id));
        if (dup is not null)
            throw new ValidationException("Ya existe un contacto activo con ese nombre y tipo en este destino.");

        if (contact.Id == 0)
        {
            var id = (long)Scalar(c, tx,
                """
                INSERT INTO contacts(place_id, kind, full_name, name_key, phone, email,
                                     whatsapp_opt_in, email_opt_in, active, created_at, updated_at)
                VALUES ($p, $k, $n, $key, $ph, $e, $w, $m, 1, $now, $now) RETURNING id
                """,
                ("$p", contact.PlaceId), ("$k", (int)contact.Kind), ("$n", contact.FullName), ("$key", key),
                ("$ph", contact.Phone), ("$e", contact.Email), ("$w", contact.WhatsAppOptIn), ("$m", contact.EmailOptIn),
                ("$now", now))!;
            return contact with { Id = id, Active = true };
        }

        var current = LeerContactos(c, "id = $id", tx, ("$id", contact.Id)).SingleOrDefault()
            ?? throw new ValidationException("El contacto ya no existe.");
        if (!current.Active)
            throw new ValidationException("No se puede editar un contacto desactivado.");

        Exec(c, tx,
            """
            UPDATE contacts SET place_id = $p, kind = $k, full_name = $n, name_key = $key, phone = $ph, email = $e,
                   whatsapp_opt_in = $w, email_opt_in = $m, updated_at = $now
            WHERE id = $id
            """,
            ("$p", contact.PlaceId), ("$k", (int)contact.Kind), ("$n", contact.FullName), ("$key", key),
            ("$ph", contact.Phone), ("$e", contact.Email), ("$w", contact.WhatsAppOptIn), ("$m", contact.EmailOptIn),
            ("$now", now), ("$id", contact.Id));
        return contact with { Active = true };
    }

    public void DesactivarContacto(long contactId)
    {
        usuario.ExigirAdministrador();
        using var c = db.Abrir();
        using var tx = c.BeginTransaction();
        var n = Exec(c, tx, "UPDATE contacts SET active = 0, updated_at = $now WHERE id = $id AND active = 1",
            ("$now", BaseDeDatos.Ahora()), ("$id", contactId));
        if (n == 0) throw new ValidationException("El contacto ya estaba desactivado.");
        UsuariosService.Auditar(c, tx, usuario.Id, "Contacto desactivado", $"id {contactId}");
        tx.Commit();
    }

    // ---------- Eliminar ----------

    /// <summary>
    /// Elimina el destino con sus contactos. Si ya tiene visitas o correspondencia registradas no se puede borrar sin
    /// perder ese historial: se desactiva con sus contactos (deja de aparecer) y se conserva para los reportes.
    /// Devuelve true si se borró del todo.
    /// </summary>
    public bool EliminarDestino(long placeId)
    {
        usuario.ExigirAdministrador();
        using var c = db.Abrir();
        using var tx = c.BeginTransaction();
        var nombre = Scalar(c, tx, "SELECT label FROM places WHERE id = $id", ("$id", placeId)) as string
            ?? throw new ValidationException("El destino ya no existe.");
        var historial = Convert.ToInt64(Scalar(c, tx,
            """
            SELECT (SELECT count(*) FROM visits WHERE place_id = $id)
                 + (SELECT count(*) FROM parcels WHERE place_id = $id)
                 + (SELECT count(*) FROM visits v JOIN contacts x ON x.id = v.contact_id WHERE x.place_id = $id)
                 + (SELECT count(*) FROM parcels e JOIN contacts x ON x.id = e.contact_id WHERE x.place_id = $id)
                 + (SELECT count(*) FROM preauths WHERE place_id = $id)
                 + (SELECT count(*) FROM preauths a JOIN contacts x ON x.id = a.contact_id WHERE x.place_id = $id)
                 + (SELECT count(*) FROM blocked WHERE place_id = $id)
            """, ("$id", placeId)));
        var ahora = BaseDeDatos.Ahora();
        if (historial == 0)
        {
            Exec(c, tx, "DELETE FROM contacts WHERE place_id = $id", ("$id", placeId));
            Exec(c, tx, "DELETE FROM places WHERE id = $id", ("$id", placeId));
        }
        else
        {
            Exec(c, tx, "UPDATE contacts SET active = 0, updated_at = $now WHERE place_id = $id AND active = 1", ("$now", ahora), ("$id", placeId));
            Exec(c, tx, "UPDATE places SET active = 0, updated_at = $now WHERE id = $id AND active = 1", ("$now", ahora), ("$id", placeId));
        }
        UsuariosService.Auditar(c, tx, usuario.Id, historial == 0 ? "Destino eliminado" : "Destino eliminado (se conserva su historial)", nombre);
        tx.Commit();
        return historial == 0;
    }

    /// <summary>Elimina el contacto; si ya tiene visitas, correspondencia, avisos o pases, se desactiva y se conserva su historial.</summary>
    public bool EliminarContacto(long contactId)
    {
        usuario.ExigirAdministrador();
        using var c = db.Abrir();
        using var tx = c.BeginTransaction();
        var nombre = Scalar(c, tx, "SELECT full_name FROM contacts WHERE id = $id", ("$id", contactId)) as string
            ?? throw new ValidationException("El contacto ya no existe.");
        var historial = Convert.ToInt64(Scalar(c, tx,
            """
            SELECT (SELECT count(*) FROM visits WHERE contact_id = $id) + (SELECT count(*) FROM parcels WHERE contact_id = $id)
                 + (SELECT count(*) FROM parcel_notices WHERE contact_id = $id) + (SELECT count(*) FROM preauths WHERE contact_id = $id)
            """, ("$id", contactId)));
        if (historial == 0) Exec(c, tx, "DELETE FROM contacts WHERE id = $id", ("$id", contactId));
        else Exec(c, tx, "UPDATE contacts SET active = 0, updated_at = $now WHERE id = $id AND active = 1", ("$now", BaseDeDatos.Ahora()), ("$id", contactId));
        UsuariosService.Auditar(c, tx, usuario.Id, historial == 0 ? "Contacto eliminado" : "Contacto eliminado (se conserva su historial)", nombre);
        tx.Commit();
        return historial == 0;
    }

    // ---------- Acceso a datos ----------

    internal static List<Place> LeerDestinos(SqliteConnection c, string? where, params (string, object?)[] args) =>
        LeerDestinos(c, where, null, args);

    internal static List<Place> LeerDestinos(SqliteConnection c, string? where, SqliteTransaction? tx,
        params (string, object?)[] args)
    {
        using var cmd = Command(c, tx,
            "SELECT id, kind, label, active FROM places" + (where is null ? "" : " WHERE " + where) +
            " ORDER BY kind, label_key", args);
        using var r = cmd.ExecuteReader();
        var list = new List<Place>();
        while (r.Read())
        {
            list.Add(new Place
            {
                Id = r.GetInt64(0),
                Kind = (PlaceKind)r.GetInt32(1),
                Label = r.GetString(2),
                Active = r.GetBoolean(3),
            });
        }
        return list;
    }

    internal static List<Contact> LeerContactos(SqliteConnection c, string? where, params (string, object?)[] args) =>
        LeerContactos(c, where, null, args);

    internal static List<Contact> LeerContactos(SqliteConnection c, string? where, SqliteTransaction? tx,
        params (string, object?)[] args)
    {
        using var cmd = Command(c, tx,
            "SELECT id, place_id, kind, full_name, phone, email, whatsapp_opt_in, email_opt_in, active FROM contacts" +
            (where is null ? "" : " WHERE " + where) + " ORDER BY name_key", args);
        using var r = cmd.ExecuteReader();
        var list = new List<Contact>();
        while (r.Read())
        {
            list.Add(new Contact
            {
                Id = r.GetInt64(0),
                PlaceId = r.GetInt64(1),
                Kind = (ContactKind)r.GetInt32(2),
                FullName = r.GetString(3),
                Phone = r.GetString(4),
                Email = r.IsDBNull(5) ? null : r.GetString(5),
                WhatsAppOptIn = r.GetBoolean(6),
                EmailOptIn = r.GetBoolean(7),
                Active = r.GetBoolean(8),
            });
        }
        return list;
    }

    private static SqliteCommand Command(SqliteConnection c, SqliteTransaction? tx, string sql,
        params (string Name, object? Value)[] args)
    {
        var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in args)
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }

    private static object? Scalar(SqliteConnection c, SqliteTransaction? tx, string sql, params (string, object?)[] args)
    {
        using var cmd = Command(c, tx, sql, args);
        var result = cmd.ExecuteScalar();
        return result is DBNull ? null : result;
    }

    private static int Exec(SqliteConnection c, SqliteTransaction? tx, string sql, params (string, object?)[] args)
    {
        using var cmd = Command(c, tx, sql, args);
        return cmd.ExecuteNonQuery();
    }
}
