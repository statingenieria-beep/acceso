using System.Text.Json;
using Npgsql;
using StatPorteria.Core.Common;
using StatPorteria.Core.Directorio;
using StatPorteria.Server.Datos;

namespace StatPorteria.Server.Edificio;

public sealed record SolicitudDestino(long? Id, int Tipo, string? Nombre);

public sealed record SolicitudContacto(long? Id, long DestinoId, int Tipo, string? Nombre, string? Telefono, string? Correo,
    bool Whatsapp, bool AvisoCorreo);

public sealed record CambioWeb(long Id, string Tipo, string Descripcion, string Usuario, DateTime Creado, DateTime? Aplicado, string? Error);

/// <summary>
/// Cambios al directorio hechos desde el panel web. No se aplican aquí: quedan en cola y el PC de portería los
/// aplica en su próxima sincronización (es la fuente de verdad) y devuelve el resultado.
/// Se validan con las mismas reglas del programa para avisar de errores de formato enseguida.
/// </summary>
public sealed class CambiosWeb(BaseServidor db)
{
    public async Task<long> GuardarDestinoAsync(AdminEdificio a, SolicitudDestino s, CancellationToken ct = default)
    {
        var p = DirectorioService.ValidarDestino(new Place { Kind = (PlaceKind)s.Tipo, Label = s.Nombre ?? "" });
        if (s.Id is { } id) await ExigirAsync(a, "places", id, ct);
        return await EncolarAsync(a, "destino.guardar", new { id = s.Id, tipo = (int)p.Kind, nombre = p.Label },
            $"{(s.Id is null ? "Agregar" : "Editar")} {p.DisplayName}", ct);
    }

    public async Task<long> DesactivarDestinoAsync(AdminEdificio a, long id, CancellationToken ct = default)
    {
        var nombre = await ExigirAsync(a, "places", id, ct);
        return await EncolarAsync(a, "destino.desactivar", new { id }, $"Desactivar {nombre}", ct);
    }

    public async Task<long> GuardarContactoAsync(AdminEdificio a, SolicitudContacto s, CancellationToken ct = default)
    {
        var c = DirectorioService.ValidarContacto(new Contact
        {
            Kind = (ContactKind)s.Tipo, FullName = s.Nombre ?? "", Phone = s.Telefono ?? "",
            Email = string.IsNullOrWhiteSpace(s.Correo) ? null : s.Correo, WhatsAppOptIn = s.Whatsapp, EmailOptIn = s.AvisoCorreo,
        });
        var destino = await ExigirAsync(a, "places", s.DestinoId, ct);
        if (s.Id is { } id) await ExigirAsync(a, "contacts", id, ct);
        return await EncolarAsync(a, "contacto.guardar", new
        {
            id = s.Id, destinoId = s.DestinoId, tipo = (int)c.Kind, nombre = c.FullName, telefono = c.Phone, correo = c.Email,
            whatsapp = c.WhatsAppOptIn, avisoCorreo = c.EmailOptIn,
        }, $"{(s.Id is null ? "Agregar" : "Editar")} {c.FullName} ({destino})", ct);
    }

    public async Task<long> DesactivarContactoAsync(AdminEdificio a, long id, CancellationToken ct = default)
    {
        var nombre = await ExigirAsync(a, "contacts", id, ct);
        return await EncolarAsync(a, "contacto.desactivar", new { id }, $"Desactivar {nombre}", ct);
    }

    public async Task<long> EliminarDestinoAsync(AdminEdificio a, long id, CancellationToken ct = default)
    {
        var nombre = await ExigirAsync(a, "places", id, ct);
        return await EncolarAsync(a, "destino.eliminar", new { id }, $"Eliminar {nombre}", ct);
    }

    public async Task<long> EliminarContactoAsync(AdminEdificio a, long id, CancellationToken ct = default)
    {
        var nombre = await ExigirAsync(a, "contacts", id, ct);
        return await EncolarAsync(a, "contacto.eliminar", new { id }, $"Eliminar {nombre}", ct);
    }

    /// <summary>Últimos cambios pedidos desde la web para este puesto, con su estado.</summary>
    public async Task<IReadOnlyList<CambioWeb>> RecientesAsync(AdminEdificio a, CancellationToken ct = default)
    {
        await using var c = await db.AbrirAsync(ct);
        await using var q = new NpgsqlCommand(
            """
            SELECT id, tipo, datos->>'_descripcion', usuario, creado, aplicado, error
            FROM comandos_puesto WHERE puesto_id = $1 ORDER BY id DESC LIMIT 30
            """, c);
        q.Parameters.AddWithValue(a.PuestoId);
        await using var r = await q.ExecuteReaderAsync(ct);
        var lista = new List<CambioWeb>();
        while (await r.ReadAsync(ct))
            lista.Add(new CambioWeb(r.GetInt64(0), r.GetString(1), r.IsDBNull(2) ? r.GetString(1) : r.GetString(2), r.GetString(3),
                r.GetDateTime(4), r.IsDBNull(5) ? null : r.GetDateTime(5), r.IsDBNull(6) ? null : r.GetString(6)));
        return lista;
    }

    /// <summary>El registro debe existir (y estar activo) en los datos que llegaron de este puesto. Devuelve su nombre.</summary>
    private async Task<string> ExigirAsync(AdminEdificio a, string tabla, long id, CancellationToken ct)
    {
        await using var c = await db.AbrirAsync(ct);
        await using var q = new NpgsqlCommand(
            """
            SELECT CASE WHEN $2 = 'places' THEN datos->>'label' ELSE datos->>'full_name' END
            FROM datos_edificio
            WHERE puesto_id = $1 AND tabla = $2 AND local_id = $3 AND NOT borrado AND (datos->>'active')::int = 1
            """, c);
        q.Parameters.AddWithValue(a.PuestoId);
        q.Parameters.AddWithValue(tabla);
        q.Parameters.AddWithValue(id);
        return await q.ExecuteScalarAsync(ct) as string
            ?? throw new ValidationException(tabla == "places" ? "Ese apartamento u oficina ya no existe o está desactivado." : "Ese contacto ya no existe o está desactivado.");
    }

    private async Task<long> EncolarAsync(AdminEdificio a, string tipo, object datos, string descripcion, CancellationToken ct)
    {
        // La descripción viaja con el comando solo para mostrarla en el panel; el PC la ignora.
        var json = JsonSerializer.SerializeToNode(datos)!.AsObject();
        json["_descripcion"] = descripcion;
        await using var c = await db.AbrirAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        await using (var lim = new NpgsqlCommand("SELECT count(*) FROM comandos_puesto WHERE puesto_id = $1 AND aplicado IS NULL", c, tx))
        {
            lim.Parameters.AddWithValue(a.PuestoId);
            if ((long)(await lim.ExecuteScalarAsync(ct))! >= 200)
                throw new ValidationException("Hay muchos cambios esperando a la portería. Revisa que el PC de portería esté encendido y conectado.");
        }
        long id;
        await using (var ins = new NpgsqlCommand(
            "INSERT INTO comandos_puesto(puesto_id, tipo, datos, usuario_local, usuario) VALUES ($1, $2, $3::jsonb, $4, $5) RETURNING id", c, tx))
        {
            ins.Parameters.AddWithValue(a.PuestoId);
            ins.Parameters.AddWithValue(tipo);
            ins.Parameters.AddWithValue(json.ToJsonString());
            ins.Parameters.AddWithValue(a.UsuarioLocal);
            ins.Parameters.AddWithValue(a.Usuario);
            id = (long)(await ins.ExecuteScalarAsync(ct))!;
        }
        await db.AuditarAsync(c, tx, null, a.EdificioId, "Cambio de directorio (web)", $"{descripcion} por {a.Usuario}", ct);
        await tx.CommitAsync(ct);
        return id;
    }
}
