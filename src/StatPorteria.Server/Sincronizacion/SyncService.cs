using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using StatPorteria.Core.Common;
using StatPorteria.Core.Licencias;
using StatPorteria.Core.Sincronizacion;
using StatPorteria.Server.Datos;
using StatPorteria.Server.Licencias;

namespace StatPorteria.Server.Sincronizacion;

public sealed record CambioEntrante(string? Tabla, long Id, JsonElement? Datos);

public sealed record SolicitudSubida(List<CambioEntrante>? Cambios);

public enum ResultadoSubida { Aceptada, PuestoDesconocido, LicenciaNoVigente }

/// <summary>Recibe los cambios que envía cada PC de portería y los guarda por edificio y puesto.</summary>
public sealed class SyncService(BaseServidor db, LicenciasService licencias)
{
    public const int MaximoCambios = 500;
    public const int MaximoBytesRegistro = 16 * 1024;

    private static readonly HashSet<string> Tablas = [.. SincronizacionService.Tablas];

    public async Task<(ResultadoSubida Resultado, int Recibidos, LicenciaFirmada? Licencia, string? Mensaje)> SubirAsync(
        string? token, IReadOnlyList<CambioEntrante>? cambios, CancellationToken ct = default)
    {
        var lista = Validar(cambios);

        // Renueva la licencia firmada (y anota el último contacto). Si el token no sirve, el puesto no existe o se desactivó.
        if (await licencias.LicenciaDePuestoAsync(token, ct) is not { } firmada)
            return (ResultadoSubida.PuestoDesconocido, 0, null, "Puesto no activado o desactivado.");
        var datos = JsonSerializer.Deserialize<DatosLicencia>(firmada.Datos, LicenciasService.Json)!;
        if (datos.Estado != "activa")
            return (ResultadoSubida.LicenciaNoVigente, 0, firmada, "La licencia está suspendida. Comunícate con STAT.");
        if (datos.Vence < licencias.Hoy())
            return (ResultadoSubida.LicenciaNoVigente, 0, firmada, "La licencia está vencida. Comunícate con STAT para renovarla.");

        await using var c = await db.AbrirAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        if (lista.Count > 0)
        {
            await using var cmd = new NpgsqlCommand(
                """
                INSERT INTO datos_edificio (edificio_id, puesto_id, tabla, local_id, datos, borrado, actualizado)
                SELECT $1, $2, t, i, d, d IS NULL, now() FROM unnest($3::text[], $4::bigint[], $5::jsonb[]) AS x(t, i, d)
                ON CONFLICT (edificio_id, puesto_id, tabla, local_id)
                DO UPDATE SET datos = excluded.datos, borrado = excluded.borrado, actualizado = now()
                """, c, tx);
            cmd.Parameters.AddWithValue(datos.EdificioId);
            cmd.Parameters.AddWithValue(datos.PuestoId);
            cmd.Parameters.AddWithValue(lista.Select(x => x.Tabla).ToArray());
            cmd.Parameters.AddWithValue(lista.Select(x => x.Id).ToArray());
            cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Jsonb, Value = lista.Select(x => (object?)x.Json ?? DBNull.Value).ToArray() });
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await using (var u = new NpgsqlCommand("UPDATE puestos SET ultima_sync = now() WHERE id = $1", c, tx))
        {
            u.Parameters.AddWithValue(datos.PuestoId);
            await u.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        return (ResultadoSubida.Aceptada, lista.Count, firmada, null);
    }

    /// <summary>Cuántos registros vigentes hay por tabla para un edificio (para el panel).</summary>
    public async Task<IReadOnlyDictionary<string, long>> ResumenAsync(Guid edificioId, CancellationToken ct = default)
    {
        await using var c = await db.AbrirAsync(ct);
        await using var q = new NpgsqlCommand(
            "SELECT tabla, count(*) FROM datos_edificio WHERE edificio_id = $1 AND NOT borrado GROUP BY tabla", c);
        q.Parameters.AddWithValue(edificioId);
        await using var r = await q.ExecuteReaderAsync(ct);
        var d = new Dictionary<string, long>();
        while (await r.ReadAsync(ct)) d[r.GetString(0)] = r.GetInt64(1);
        return d;
    }

    private sealed record Fila(string Tabla, long Id, string? Json);

    private static List<Fila> Validar(IReadOnlyList<CambioEntrante>? cambios)
    {
        if (cambios is null) return [];
        if (cambios.Count > MaximoCambios) throw new ValidationException($"Envía máximo {MaximoCambios} cambios por vez.");
        var filas = new Dictionary<(string, long), Fila>();
        foreach (var x in cambios)
        {
            if (x.Tabla is null || !Tablas.Contains(x.Tabla)) throw new ValidationException("Tabla no permitida.");
            if (x.Id <= 0) throw new ValidationException("Registro no válido.");
            string? json = null;
            if (x.Datos is { } d && d.ValueKind != JsonValueKind.Null)
            {
                if (d.ValueKind != JsonValueKind.Object) throw new ValidationException("Registro no válido.");
                json = d.GetRawText();
                if (json.Length > MaximoBytesRegistro) throw new ValidationException("Registro demasiado grande.");
                if (json.Contains("\\u0000", StringComparison.Ordinal)) throw new ValidationException("Registro no válido.");
            }
            filas[(x.Tabla, x.Id)] = new Fila(x.Tabla, x.Id, json); // el último gana
        }
        return [.. filas.Values];
    }
}
