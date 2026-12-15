using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Npgsql;
using StatPorteria.Core.Common;
using StatPorteria.Core.Datos;
using StatPorteria.Server.Datos;

namespace StatPorteria.Server.Edificio;

/// <summary>
/// Copia de solo lectura de la base de la portería, armada en el servidor con los datos sincronizados.
/// Así el panel web usa exactamente la misma lógica (listas, búsquedas y reporte mensual) que el programa.
/// Se guarda en caché por puesto y se vuelve a armar cuando llegan cambios.
/// </summary>
public sealed class PorteriaVirtual(BaseServidor db, IConfiguration config) : IDisposable
{
    // Orden de inserción (para que las referencias existan) y columnas calculadas que no viajan.
    private static readonly string[] Orden = ["users", "places", "contacts", "visits", "parcels", "parcel_notices"];

    private readonly string _carpeta = Path.Combine(config["STAT_CACHE"] ?? Path.GetTempPath(), "stat-porteria-web");
    private readonly ConcurrentDictionary<Guid, Copia> _copias = new();
    private readonly SemaphoreSlim _armando = new(1, 1);

    private sealed record Copia(DateTime Version, BaseDeDatos Db, string Carpeta);

    /// <summary>Base armada con los datos más recientes del puesto.</summary>
    public async Task<BaseDeDatos> ObtenerAsync(Guid puestoId, CancellationToken ct = default)
    {
        var version = await VersionAsync(puestoId, ct);
        if (_copias.TryGetValue(puestoId, out var c) && c.Version == version) return c.Db;

        await _armando.WaitAsync(ct);
        try
        {
            if (_copias.TryGetValue(puestoId, out c) && c.Version == version) return c.Db;
            var nueva = await ArmarAsync(puestoId, version, ct);
            _copias[puestoId] = nueva;
            if (c is not null) Borrar(c.Carpeta);
            return nueva.Db;
        }
        finally
        {
            _armando.Release();
        }
    }

    private async Task<DateTime> VersionAsync(Guid puestoId, CancellationToken ct)
    {
        await using var cn = await db.AbrirAsync(ct);
        await using var q = new NpgsqlCommand(
            "SELECT coalesce(max(actualizado), 'epoch'::timestamptz), count(*) FROM datos_edificio WHERE puesto_id = $1", cn);
        q.Parameters.AddWithValue(puestoId);
        await using var r = await q.ExecuteReaderAsync(ct);
        await r.ReadAsync(ct);
        // El número de filas cubre el caso raro de dos cambios con la misma marca de tiempo.
        return r.GetDateTime(0).AddTicks(r.GetInt64(1) % 10_000);
    }

    private async Task<Copia> ArmarAsync(Guid puestoId, DateTime version, CancellationToken ct)
    {
        var carpeta = Path.Combine(_carpeta, $"{puestoId:N}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(carpeta);
        // Nada de lo sincronizado viene cifrado: la clave es solo para abrir la base.
        var base_ = new BaseDeDatos(Path.Combine(carpeta, BaseDeDatos.NombreArchivo), RandomNumberGenerator.GetBytes(32));

        var filas = new Dictionary<string, List<JsonElement>>();
        await using (var cn = await db.AbrirAsync(ct))
        await using (var q = new NpgsqlCommand(
            "SELECT tabla, datos FROM datos_edificio WHERE puesto_id = $1 AND NOT borrado ORDER BY tabla, local_id", cn))
        {
            q.Parameters.AddWithValue(puestoId);
            await using var r = await q.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var tabla = r.GetString(0);
                if (!filas.TryGetValue(tabla, out var lista)) filas[tabla] = lista = [];
                lista.Add(JsonDocument.Parse(r.GetString(1)).RootElement.Clone());
            }
        }

        using var c = base_.Abrir();
        using (var off = c.CreateCommand())
        {
            off.CommandText = "PRAGMA foreign_keys = OFF;";
            off.ExecuteNonQuery();
        }
        using var tx = c.BeginTransaction();
        foreach (var tabla in Orden)
        {
            if (!filas.TryGetValue(tabla, out var lista)) continue;
            var columnas = Columnas(c, tx, tabla);
            foreach (var fila in lista) Insertar(c, tx, tabla, columnas, fila);
        }
        using (var limpiar = c.CreateCommand())
        {
            limpiar.Transaction = tx;
            limpiar.CommandText = "DELETE FROM sync_changes;";
            limpiar.ExecuteNonQuery();
        }
        tx.Commit();
        return new Copia(version, base_, carpeta);
    }

    private static HashSet<string> Columnas(SqliteConnection c, SqliteTransaction tx, string tabla)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"SELECT name FROM pragma_table_info('{tabla}')";
        using var r = cmd.ExecuteReader();
        var set = new HashSet<string>(StringComparer.Ordinal);
        while (r.Read()) set.Add(r.GetString(0));
        return set;
    }

    private static void Insertar(SqliteConnection c, SqliteTransaction tx, string tabla, HashSet<string> columnas, JsonElement fila)
    {
        var valores = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var p in fila.EnumerateObject())
        {
            if (!columnas.Contains(p.Name)) continue;
            valores[p.Name] = p.Value.ValueKind switch
            {
                JsonValueKind.Number => p.Value.TryGetInt64(out var n) ? n : p.Value.GetDouble(),
                JsonValueKind.String => p.Value.GetString(),
                JsonValueKind.True => 1L,
                JsonValueKind.False => 0L,
                _ => null,
            };
        }
        string T(string k) => valores.GetValueOrDefault(k) as string ?? "";
        switch (tabla)
        {
            case "places": valores["label_key"] = TextKeys.Key(T("label")); break;
            case "contacts": valores["name_key"] = TextKeys.Key(T("full_name")); break;
            case "visits": valores["name_key"] = TextKeys.Key(T("given_names") + " " + T("family_names")); break;
            case "parcels": valores["search_key"] = TextKeys.Key($"{T("addressee")} {T("sender")} {T("guide")}"); break;
        }

        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        var nombres = valores.Keys.ToList();
        cmd.CommandText = $"INSERT OR REPLACE INTO {tabla} ({string.Join(", ", nombres)}) VALUES ({string.Join(", ", nombres.Select((_, i) => "$p" + i))})";
        for (var i = 0; i < nombres.Count; i++) cmd.Parameters.AddWithValue("$p" + i, valores[nombres[i]] ?? DBNull.Value);
        try { cmd.ExecuteNonQuery(); }
        catch (SqliteException) { /* Un registro incompleto no debe impedir ver el resto. */ }
    }

    private static void Borrar(string carpeta)
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(carpeta, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        foreach (var c in _copias.Values) Borrar(c.Carpeta);
        _armando.Dispose();
    }
}
