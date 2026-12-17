using System.Text.Json;
using Npgsql;
using StatPorteria.Core.Common;
using StatPorteria.Core.Licencias;
using StatPorteria.Core.Sincronizacion;
using StatPorteria.Server.Datos;
using StatPorteria.Server.Licencias;
using StatPorteria.Server.Nube;

namespace StatPorteria.Server.Sincronizacion;

public sealed record SolicitudCompartir(List<FilaReplica>? Cambios, long Desde);

/// <summary>
/// Datos compartidos del edificio: cada PC sube sus registros a la base central (la misma que usan los celulares y el
/// panel web) y baja lo que registraron las demás porterías.
/// </summary>
public sealed class CompartirService(BaseServidor db, LicenciasService licencias, PorteriasNube nube)
{
    public const int MaximoFilas = 500;

    public async Task<(ResultadoSubida Resultado, RespuestaCompartir? Respuesta, LicenciaFirmada? Licencia, string? Mensaje)> CompartirAsync(
        string? token, SolicitudCompartir? solicitud, string? versionPrograma = null, CancellationToken ct = default)
    {
        var filas = solicitud?.Cambios ?? [];
        if (filas.Count > MaximoFilas) throw new ValidationException($"Envía máximo {MaximoFilas} registros por vez.");
        if (filas.Any(f => f is null || Array.IndexOf(Replicacion.Orden, f.Tabla) < 0))
            throw new ValidationException("Tabla no permitida.");
        var desde = Math.Max(0, solicitud?.Desde ?? 0);

        if (await licencias.LicenciaDePuestoAsync(token, ct) is not { } firmada)
            return (ResultadoSubida.PuestoDesconocido, null, null, "Puesto no activado o desactivado.");
        var datos = JsonSerializer.Deserialize<DatosLicencia>(firmada.Datos, LicenciasService.Json)!;
        if (datos.Estado != "activa")
            return (ResultadoSubida.LicenciaNoVigente, null, firmada, "La licencia está suspendida. Comunícate con STAT.");
        if (datos.Vence < licencias.Hoy())
            return (ResultadoSubida.LicenciaNoVigente, null, firmada, "La licencia está vencida. Comunícate con STAT para renovarla.");

        Guid licenciaId;
        await using (var c = await db.AbrirAsync(ct))
        await using (var q = new NpgsqlCommand("SELECT licencia_id FROM puestos WHERE id = $1 AND tipo = 'pc'", c))
        {
            q.Parameters.AddWithValue(datos.PuestoId);
            if (await q.ExecuteScalarAsync(ct) is not Guid l)
                return (ResultadoSubida.PuestoDesconocido, null, null, "Puesto no activado o desactivado.");
            licenciaId = l;
        }

        var central = await nube.CentralAsync(licenciaId, ct);
        var origen = datos.PuestoId.ToString();
        var (remaps, hasta, cambios, hayMas) = await nube.ConBaseAsync(central, b =>
        {
            var rep = new Replicacion(b);
            var remaps = rep.Aplicar(filas, servidor: true, origen);
            // Si la base central es nueva (p. ej. se volvió a crear la licencia), el PC empieza a bajar desde cero.
            var inicio = desde > rep.UltimoCambio() ? 0 : desde;
            var (hasta, cambios, hayMas) = rep.Leer(inicio, excluirOrigen: origen);
            return (remaps, hasta, cambios, hayMas);
        }, ct);
        await nube.ActivarSiFaltaAsync(central, ct);

        await using (var c = await db.AbrirAsync(ct))
        await using (var tx = await c.BeginTransactionAsync(ct))
        {
            // El edificio se ve en la web desde la base central: la copia que este PC enviaba antes ya no hace falta.
            await using (var d = new NpgsqlCommand("DELETE FROM datos_edificio WHERE puesto_id = $1", c, tx))
            {
                d.Parameters.AddWithValue(datos.PuestoId);
                await d.ExecuteNonQueryAsync(ct);
            }
            await using (var u = new NpgsqlCommand("UPDATE puestos SET ultima_sync = now(), programa_version = $2 WHERE id = $1", c, tx))
            {
                u.Parameters.AddWithValue(datos.PuestoId);
                u.Parameters.AddWithValue(SyncService.VersionValida(versionPrograma) ?? (object)DBNull.Value);
                await u.ExecuteNonQueryAsync(ct);
            }
            await tx.CommitAsync(ct);
        }
        // El panel web lee la copia de la base central: se actualiza ya para que lo vea de inmediato.
        if (filas.Count > 0) await nube.SincronizarAsync(central, ct);
        return (ResultadoSubida.Aceptada, new RespuestaCompartir(firmada, remaps, cambios, hasta, hayMas), firmada, null);
    }
}
