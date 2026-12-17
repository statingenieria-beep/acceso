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

public sealed record ResultadoEntrante(long Id, string? Error);

public sealed record SolicitudSubida(List<CambioEntrante>? Cambios, List<ResultadoEntrante>? Aplicados);

public sealed record ComandoSaliente(long Id, string Tipo, long UsuarioLocal, JsonElement Datos);

public enum ResultadoSubida { Aceptada, PuestoDesconocido, LicenciaNoVigente }

/// <summary>Recibe los cambios que envía cada PC de portería y los guarda por edificio y puesto.</summary>
public sealed class SyncService(BaseServidor db, LicenciasService licencias)
{
    public const int MaximoCambios = 500;
    public const int MaximoBytesRegistro = 16 * 1024;

    private static readonly HashSet<string> Tablas = [.. SincronizacionService.Tablas];

    public async Task<(ResultadoSubida Resultado, int Recibidos, LicenciaFirmada? Licencia, string? Mensaje, IReadOnlyList<ComandoSaliente> Comandos)> SubirAsync(
        string? token, IReadOnlyList<CambioEntrante>? cambios, IReadOnlyList<ResultadoEntrante>? aplicados = null,
        string? versionPrograma = null, CancellationToken ct = default)
    {
        if (aplicados is { Count: > 500 }) throw new ValidationException("Demasiados resultados.");
        var lista = Validar(cambios);

        // Renueva la licencia firmada (y anota el último contacto). Si el token no sirve, el puesto no existe o se desactivó.
        if (await licencias.LicenciaDePuestoAsync(token, ct) is not { } firmada)
            return (ResultadoSubida.PuestoDesconocido, 0, null, "Puesto no activado o desactivado.", []);
        var datos = JsonSerializer.Deserialize<DatosLicencia>(firmada.Datos, LicenciasService.Json)!;
        if (datos.Estado != "activa")
            return (ResultadoSubida.LicenciaNoVigente, 0, firmada, "La licencia está suspendida. Comunícate con STAT.", []);
        if (datos.Vence < licencias.Hoy())
            return (ResultadoSubida.LicenciaNoVigente, 0, firmada, "La licencia está vencida. Comunícate con STAT para renovarla.", []);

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
        await using (var u = new NpgsqlCommand("UPDATE puestos SET ultima_sync = now(), programa_version = $2 WHERE id = $1", c, tx))
        {
            u.Parameters.AddWithValue(datos.PuestoId);
            u.Parameters.AddWithValue(VersionValida(versionPrograma) ?? (object)DBNull.Value);
            await u.ExecuteNonQueryAsync(ct);
        }
        // Resultados de comandos que el PC ya aplicó (solo los de este puesto).
        foreach (var a in aplicados ?? [])
        {
            await using var m = new NpgsqlCommand(
                "UPDATE comandos_puesto SET aplicado = now(), error = $3 WHERE id = $1 AND puesto_id = $2 AND aplicado IS NULL", c, tx);
            m.Parameters.AddWithValue(a.Id);
            m.Parameters.AddWithValue(datos.PuestoId);
            m.Parameters.AddWithValue(a.Error is { } e ? (e.Length > 300 ? e[..300] : e) : DBNull.Value);
            await m.ExecuteNonQueryAsync(ct);
        }
        var comandos = new List<ComandoSaliente>();
        await using (var q = new NpgsqlCommand(
            "SELECT id, tipo, usuario_local, datos FROM comandos_puesto WHERE puesto_id = $1 AND aplicado IS NULL ORDER BY id LIMIT 50", c, tx))
        {
            q.Parameters.AddWithValue(datos.PuestoId);
            await using var r = await q.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                comandos.Add(new ComandoSaliente(r.GetInt64(0), r.GetString(1), r.GetInt64(2), JsonDocument.Parse(r.GetString(3)).RootElement.Clone()));
        }
        await tx.CommitAsync(ct);
        return (ResultadoSubida.Aceptada, lista.Count, firmada, null, comandos);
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

    /// <summary>Solo números y puntos (la cabecera la escribe el cliente).</summary>
    internal static string? VersionValida(string? v) =>
        v is { Length: > 0 and <= 20 } && v.All(ch => char.IsAsciiDigit(ch) || ch == '.') ? v : null;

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
