using System.Text.Json;
using Npgsql;
using StatPorteria.Core.Common;
using StatPorteria.Core.Licencias;
using StatPorteria.Core.Sincronizacion;
using StatPorteria.Server.Datos;
using StatPorteria.Server.Seguridad;

namespace StatPorteria.Server.Licencias;

public sealed record Edificio(Guid Id, string Nombre, string? Nit, string? Contacto, bool Activo, DateTime Creado);

public sealed record Licencia(Guid Id, Guid EdificioId, int Puestos, DateOnly Vence, string Estado, string? Nota,
    int PuestosActivos, DateTime Creada, bool CodigoGuardado = false);

/// <summary>Fila del resumen de licencias de STAT (todas las licencias con su edificio).</summary>
public sealed record LicenciaResumen(Guid Id, Guid EdificioId, string Edificio, int Puestos, int PuestosActivos, DateOnly Vence,
    string Estado, string? Nota, DateTime? UltimoContacto);

public sealed record Puesto(Guid Id, Guid LicenciaId, string Nombre, bool Activo, DateTime Activado, DateTime? UltimoContacto, string Tipo = "pc");

/// <summary>Edificios, licencias y puestos (PC de portería activados).</summary>
public sealed class LicenciasService(BaseServidor db, FirmaLicencias firma, Cofre cofre)
{
    /// <summary>Días que el programa sigue funcionando sin poder renovar la licencia con el servidor.</summary>
    public static readonly TimeSpan GraciaSinConexion = TimeSpan.FromDays(15);

    public TimeProvider Reloj { get; init; } = TimeProvider.System;

    // ---------- Edificios ----------

    public async Task<IReadOnlyList<Edificio>> ListarEdificiosAsync(CancellationToken ct = default)
    {
        await using var c = await db.AbrirAsync(ct);
        await using var q = new NpgsqlCommand(
            "SELECT id, nombre, nit, contacto, activo, creado FROM edificios ORDER BY activo DESC, lower(nombre)", c);
        await using var r = await q.ExecuteReaderAsync(ct);
        var list = new List<Edificio>();
        while (await r.ReadAsync(ct))
            list.Add(new Edificio(r.GetGuid(0), r.GetString(1), Nulo(r, 2), Nulo(r, 3), r.GetBoolean(4), r.GetDateTime(5)));
        return list;
    }

    public async Task<Edificio> GuardarEdificioAsync(Operador actor, Guid? id, string? nombre, string? nit, string? contacto,
        CancellationToken ct = default)
    {
        var n = Texto(nombre, "el nombre del edificio", 3, 120, true)!;
        var ni = Texto(nit, "el NIT", 0, 30, false);
        var co = Texto(contacto, "el contacto", 0, 160, false);
        await using var c = await db.AbrirAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        var nuevoId = id ?? Guid.NewGuid();
        try
        {
            await using var cmd = new NpgsqlCommand(id is null
                ? "INSERT INTO edificios(id, nombre, nit, contacto) VALUES ($1, $2, $3, $4)"
                : "UPDATE edificios SET nombre = $2, nit = $3, contacto = $4, actualizado = now() WHERE id = $1", c, tx);
            cmd.Parameters.AddWithValue(nuevoId);
            cmd.Parameters.AddWithValue(n);
            cmd.Parameters.AddWithValue((object?)ni ?? DBNull.Value);
            cmd.Parameters.AddWithValue((object?)co ?? DBNull.Value);
            if (await cmd.ExecuteNonQueryAsync(ct) == 0) throw new ValidationException("El edificio ya no existe.");
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new ValidationException("Ya existe un edificio activo con ese nombre.");
        }
        await db.AuditarAsync(c, tx, actor.Id, nuevoId, id is null ? "Edificio creado" : "Edificio editado", n, ct);
        await tx.CommitAsync(ct);
        return (await ListarEdificiosAsync(ct)).Single(e => e.Id == nuevoId);
    }

    // ---------- Licencias ----------

    public async Task<IReadOnlyList<Licencia>> ListarLicenciasAsync(Guid edificioId, CancellationToken ct = default)
    {
        await using var c = await db.AbrirAsync(ct);
        await using var q = new NpgsqlCommand(
            """
            SELECT l.id, l.edificio_id, l.puestos, l.vence, l.estado, l.nota,
                   (SELECT count(*) FROM puestos p WHERE p.licencia_id = l.id AND p.activo AND p.tipo <> 'nube')::int, l.creada,
                   l.codigo_cifrado IS NOT NULL
            FROM licencias l WHERE l.edificio_id = $1 ORDER BY l.creada DESC
            """, c);
        q.Parameters.AddWithValue(edificioId);
        await using var r = await q.ExecuteReaderAsync(ct);
        var list = new List<Licencia>();
        while (await r.ReadAsync(ct))
            list.Add(new Licencia(r.GetGuid(0), r.GetGuid(1), r.GetInt32(2), r.GetFieldValue<DateOnly>(3), r.GetString(4),
                Nulo(r, 5), r.GetInt32(6), r.GetDateTime(7), r.GetBoolean(8)));
        return list;
    }

    /// <summary>Todas las licencias de edificios activos, las que vencen primero arriba.</summary>
    public async Task<IReadOnlyList<LicenciaResumen>> ResumenLicenciasAsync(CancellationToken ct = default)
    {
        await using var c = await db.AbrirAsync(ct);
        await using var q = new NpgsqlCommand(
            """
            SELECT l.id, l.edificio_id, e.nombre, l.puestos,
                   (SELECT count(*) FROM puestos p WHERE p.licencia_id = l.id AND p.activo AND p.tipo <> 'nube')::int,
                   l.vence, l.estado, l.nota,
                   (SELECT max(p.ultimo_contacto) FROM puestos p WHERE p.licencia_id = l.id AND p.activo AND p.tipo <> 'nube')
            FROM licencias l JOIN edificios e ON e.id = l.edificio_id
            WHERE e.activo
            ORDER BY l.vence, e.nombre
            """, c);
        await using var r = await q.ExecuteReaderAsync(ct);
        var list = new List<LicenciaResumen>();
        while (await r.ReadAsync(ct))
            list.Add(new LicenciaResumen(r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetInt32(3), r.GetInt32(4),
                r.GetFieldValue<DateOnly>(5), r.GetString(6), Nulo(r, 7), r.IsDBNull(8) ? null : r.GetDateTime(8)));
        return list;
    }

    /// <summary>Crea una licencia y devuelve su código de activación. El código solo se muestra esta vez.</summary>
    public async Task<(Licencia Licencia, string Codigo)> CrearLicenciaAsync(Operador actor, Guid edificioId, int puestos,
        DateOnly vence, string? nota, CancellationToken ct = default)
    {
        ValidarLicencia(puestos, vence);
        var n = Texto(nota, "la nota", 0, 200, false);
        var codigo = Tokens.CodigoActivacion();
        var id = Guid.NewGuid();
        await using var c = await db.AbrirAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        await using (var q = new NpgsqlCommand("SELECT activo FROM edificios WHERE id = $1", c, tx))
        {
            q.Parameters.AddWithValue(edificioId);
            if (await q.ExecuteScalarAsync(ct) is not true) throw new ValidationException("Elige un edificio activo.");
        }
        await using (var cmd = new NpgsqlCommand(
            "INSERT INTO licencias(id, edificio_id, puestos, vence, estado, codigo_hash, nota, codigo_cifrado) VALUES ($1, $2, $3, $4, 'activa', $5, $6, $7)", c, tx))
        {
            cmd.Parameters.AddWithValue(id);
            cmd.Parameters.AddWithValue(edificioId);
            cmd.Parameters.AddWithValue(puestos);
            cmd.Parameters.AddWithValue(vence);
            cmd.Parameters.AddWithValue(Tokens.Hash(Tokens.NormalizarCodigo(codigo)));
            cmd.Parameters.AddWithValue((object?)n ?? DBNull.Value);
            cmd.Parameters.AddWithValue(CifrarCodigo(codigo));
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await db.AuditarAsync(c, tx, actor.Id, edificioId, "Licencia creada", $"{puestos} puesto(s), vence {vence:yyyy-MM-dd}", ct);
        await tx.CommitAsync(ct);
        return ((await ListarLicenciasAsync(edificioId, ct)).Single(l => l.Id == id), codigo);
    }

    /// <summary>Cambia vencimiento y número de puestos (renovar o ampliar).</summary>
    public async Task ActualizarLicenciaAsync(Operador actor, Guid licenciaId, int puestos, DateOnly vence, CancellationToken ct = default)
    {
        ValidarLicencia(puestos, vence);
        await using var c = await db.AbrirAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        var edificio = await EdificioDeLicenciaAsync(c, tx, licenciaId, ct);
        await using (var q = new NpgsqlCommand(
            "SELECT count(*) FROM puestos WHERE licencia_id = $1 AND activo AND tipo <> 'nube'", c, tx))
        {
            q.Parameters.AddWithValue(licenciaId);
            if ((long)(await q.ExecuteScalarAsync(ct))! > puestos)
                throw new ValidationException("Hay más puestos activados que los que quieres permitir. Desactiva alguno primero.");
        }
        await using (var u = new NpgsqlCommand(
            "UPDATE licencias SET puestos = $2, vence = $3, actualizada = now() WHERE id = $1", c, tx))
        {
            u.Parameters.AddWithValue(licenciaId);
            u.Parameters.AddWithValue(puestos);
            u.Parameters.AddWithValue(vence);
            await u.ExecuteNonQueryAsync(ct);
        }
        await db.AuditarAsync(c, tx, actor.Id, edificio, "Licencia actualizada", $"{puestos} puesto(s), vence {vence:yyyy-MM-dd}", ct);
        await tx.CommitAsync(ct);
    }

    public async Task CambiarEstadoAsync(Operador actor, Guid licenciaId, bool activa, CancellationToken ct = default)
    {
        await using var c = await db.AbrirAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        var edificio = await EdificioDeLicenciaAsync(c, tx, licenciaId, ct);
        await using (var u = new NpgsqlCommand("UPDATE licencias SET estado = $2, actualizada = now() WHERE id = $1", c, tx))
        {
            u.Parameters.AddWithValue(licenciaId);
            u.Parameters.AddWithValue(activa ? "activa" : "suspendida");
            await u.ExecuteNonQueryAsync(ct);
        }
        await db.AuditarAsync(c, tx, actor.Id, edificio, activa ? "Licencia reactivada" : "Licencia suspendida", null, ct);
        await tx.CommitAsync(ct);
    }

    /// <summary>
    /// Borra la licencia, sus puestos y lo que esos puestos subieron al servidor (copia de datos, sesiones web y cambios
    /// pendientes, y la portería en la nube con sus celulares). Los PC que la usaban dejan de sincronizar; sus datos locales no se tocan. El edificio se conserva.
    /// </summary>
    public async Task EliminarLicenciaAsync(Operador actor, Guid licenciaId, CancellationToken ct = default)
    {
        await using var c = await db.AbrirAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        var edificio = await EdificioDeLicenciaAsync(c, tx, licenciaId, ct);
        const string Puestos = "SELECT id FROM puestos WHERE licencia_id = $1";
        string[] pasos =
        [
            $"DELETE FROM comandos_puesto WHERE puesto_id IN ({Puestos})",
            $"DELETE FROM sesiones_edificio_accesos WHERE puesto_id IN ({Puestos})",
            $"DELETE FROM sesiones_edificio WHERE puesto_id IN ({Puestos})",
            $"DELETE FROM datos_edificio WHERE puesto_id IN ({Puestos})",
            $"DELETE FROM sesiones_movil WHERE puesto_id IN ({Puestos})",
            "DELETE FROM porterias_nube WHERE licencia_id = $1",
            "DELETE FROM puestos WHERE licencia_id = $1",
            "DELETE FROM licencias WHERE id = $1",
        ];
        foreach (var sql in pasos)
        {
            await using var d = new NpgsqlCommand(sql, c, tx);
            d.Parameters.AddWithValue(licenciaId);
            await d.ExecuteNonQueryAsync(ct);
        }
        await db.AuditarAsync(c, tx, actor.Id, edificio, "Licencia eliminada", null, ct);
        await tx.CommitAsync(ct);
    }

    /// <summary>
    /// Elimina el edificio con todas sus licencias, puestos y datos en el servidor. Pide escribir el nombre exacto
    /// para confirmar. La bitácora de STAT se conserva. Devuelve las licencias borradas (para soltar sus bases en la nube).
    /// </summary>
    public async Task<IReadOnlyList<Guid>> EliminarEdificioAsync(Operador actor, Guid edificioId, string? confirmacion,
        CancellationToken ct = default)
    {
        string nombre;
        var licenciasIds = new List<Guid>();
        await using (var c = await db.AbrirAsync(ct))
        {
            await using (var q = new NpgsqlCommand("SELECT nombre FROM edificios WHERE id = $1", c))
            {
                q.Parameters.AddWithValue(edificioId);
                nombre = await q.ExecuteScalarAsync(ct) as string ?? throw new ValidationException("El edificio ya no existe.");
            }
            if (!string.Equals(TextKeys.Clean(confirmacion), nombre, StringComparison.OrdinalIgnoreCase))
                throw new ValidationException($"Para confirmar, escribe el nombre del edificio tal como aparece: {nombre}");
            await using (var q = new NpgsqlCommand("SELECT id FROM licencias WHERE edificio_id = $1", c))
            {
                q.Parameters.AddWithValue(edificioId);
                await using var r = await q.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct)) licenciasIds.Add(r.GetGuid(0));
            }
        }
        foreach (var id in licenciasIds) await EliminarLicenciaAsync(actor, id, ct);

        await using (var c = await db.AbrirAsync(ct))
        await using (var tx = await c.BeginTransactionAsync(ct))
        {
            string[] pasos =
            [
                "DELETE FROM sesiones_edificio_accesos WHERE edificio_id = $1",
                "DELETE FROM sesiones_edificio WHERE edificio_id = $1",
                "DELETE FROM datos_edificio WHERE edificio_id = $1",
                "DELETE FROM edificios WHERE id = $1",
            ];
            // La bitácora se conserva con el nombre del edificio en el detalle.
            await using (var a = new NpgsqlCommand(
                "UPDATE auditoria SET edificio_id = NULL, detalle = trim(coalesce(detalle, '') || ' [' || $2 || ']') WHERE edificio_id = $1", c, tx))
            {
                a.Parameters.AddWithValue(edificioId);
                a.Parameters.AddWithValue(nombre);
                await a.ExecuteNonQueryAsync(ct);
            }
            foreach (var sql in pasos)
            {
                await using var d = new NpgsqlCommand(sql, c, tx);
                d.Parameters.AddWithValue(edificioId);
                await d.ExecuteNonQueryAsync(ct);
            }
            await db.AuditarAsync(c, tx, actor.Id, null, "Edificio eliminado", nombre, ct);
            await tx.CommitAsync(ct);
        }
        return licenciasIds;
    }

    /// <summary>Genera un código nuevo (el anterior deja de servir). Los puestos ya activados siguen funcionando.</summary>
    public async Task<string> NuevoCodigoAsync(Operador actor, Guid licenciaId, CancellationToken ct = default)
    {
        var codigo = Tokens.CodigoActivacion();
        await using var c = await db.AbrirAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        var edificio = await EdificioDeLicenciaAsync(c, tx, licenciaId, ct);
        await using (var u = new NpgsqlCommand(
            "UPDATE licencias SET codigo_hash = $2, codigo_cifrado = $3, actualizada = now() WHERE id = $1", c, tx))
        {
            u.Parameters.AddWithValue(licenciaId);
            u.Parameters.AddWithValue(Tokens.Hash(Tokens.NormalizarCodigo(codigo)));
            u.Parameters.AddWithValue(CifrarCodigo(codigo));
            await u.ExecuteNonQueryAsync(ct);
        }
        await db.AuditarAsync(c, tx, actor.Id, edificio, "Código de activación renovado", null, ct);
        await tx.CommitAsync(ct);
        return codigo;
    }

    // ---------- Código de activación guardado (cifrado) ----------

    /// <summary>Lo que se responde cuando el código se creó antes de guardarse cifrado (solo existe su huella).</summary>
    public const string SinCodigoGuardado =
        "Este código se creó antes de que el servidor pudiera guardarlo y no se puede mostrar. Usa «Nuevo código» una vez y desde entonces podrás verlo con tu contraseña.";

    /// <summary>Cifra el código con la clave maestra del servidor para poder mostrarlo después a quien confirme su contraseña.</summary>
    public byte[] CifrarCodigo(string codigo) => cofre.Cifrar(System.Text.Encoding.UTF8.GetBytes(codigo));

    public string DescifrarCodigo(byte[] blob) => System.Text.Encoding.UTF8.GetString(cofre.Descifrar(blob));

    /// <summary>Código actual de la licencia para STAT (el operador ya confirmó su contraseña).</summary>
    public async Task<string> VerCodigoAsync(Operador actor, Guid licenciaId, CancellationToken ct = default)
    {
        await using var c = await db.AbrirAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        Guid edificio; byte[]? blob;
        await using (var q = new NpgsqlCommand("SELECT edificio_id, codigo_cifrado FROM licencias WHERE id = $1", c, tx))
        {
            q.Parameters.AddWithValue(licenciaId);
            await using var r = await q.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) throw new ValidationException("No existe esa licencia.");
            edificio = r.GetGuid(0);
            blob = r.IsDBNull(1) ? null : (byte[])r[1];
        }
        if (blob is null) throw new ValidationException(SinCodigoGuardado);
        await db.AuditarAsync(c, tx, actor.Id, edificio, "Código de activación consultado", null, ct);
        await tx.CommitAsync(ct);
        return DescifrarCodigo(blob);
    }

    // ---------- Puestos ----------

    public async Task<IReadOnlyList<Puesto>> ListarPuestosAsync(Guid licenciaId, CancellationToken ct = default)
    {
        await using var c = await db.AbrirAsync(ct);
        await using var q = new NpgsqlCommand(
            "SELECT id, licencia_id, nombre, activo, activado, ultimo_contacto, tipo FROM puestos WHERE licencia_id = $1 AND tipo <> 'nube' ORDER BY activado", c);
        q.Parameters.AddWithValue(licenciaId);
        await using var r = await q.ExecuteReaderAsync(ct);
        var list = new List<Puesto>();
        while (await r.ReadAsync(ct))
            list.Add(new Puesto(r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetBoolean(3), r.GetDateTime(4),
                r.IsDBNull(5) ? null : r.GetDateTime(5), r.GetString(6)));
        return list;
    }

    public async Task DesactivarPuestoAsync(Operador actor, Guid puestoId, CancellationToken ct = default)
    {
        await using var c = await db.AbrirAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        Guid edificio;
        await using (var q = new NpgsqlCommand(
            "UPDATE puestos p SET activo = false FROM licencias l WHERE p.id = $1 AND l.id = p.licencia_id AND p.activo RETURNING l.edificio_id", c, tx))
        {
            q.Parameters.AddWithValue(puestoId);
            edificio = await q.ExecuteScalarAsync(ct) as Guid? ?? throw new ValidationException("El puesto ya estaba desactivado.");
        }
        await db.AuditarAsync(c, tx, actor.Id, edificio, "Puesto desactivado", puestoId.ToString(), ct);
        await tx.CommitAsync(ct);
    }

    /// <summary>
    /// Activa un PC de portería con el código de la licencia. Devuelve el token secreto del puesto (el programa lo
    /// guarda cifrado) y la licencia firmada.
    /// </summary>
    public async Task<(string Token, LicenciaFirmada Licencia)> ActivarPuestoAsync(string? codigo, string? nombrePuesto,
        CancellationToken ct = default) => await ActivarPuestoAsync(codigo, nombrePuesto, "pc", ct);

    /// <summary>Activa un puesto del tipo dado: pc, celular o nube (la portería sin PC que guarda el servidor; no cuenta).</summary>
    /// <param name="edificioDatos">Edificio al que pertenecen los datos del PC: un código de otro edificio se rechaza.</param>
    public async Task<(string Token, LicenciaFirmada Licencia)> ActivarPuestoAsync(string? codigo, string? nombrePuesto, string tipo,
        CancellationToken ct = default, Guid? edificioDatos = null)
    {
        if (tipo is not ("pc" or "celular" or "nube")) throw new ArgumentOutOfRangeException(nameof(tipo));
        var normal = Tokens.NormalizarCodigo(codigo);
        if (normal.Length != 16) throw new ValidationException("El código de activación no es válido.");
        return await ActivarAsync("l.codigo_hash = $1", Tokens.Hash(normal), nombrePuesto, tipo, ct, edificioDatos);
    }

    /// <summary>Activa el puesto de la base central de una licencia (lo hace el servidor mismo; no necesita el código).</summary>
    public Task<(string Token, LicenciaFirmada Licencia)> ActivarPuestoNubeAsync(Guid licenciaId, string nombrePuesto, CancellationToken ct = default) =>
        ActivarAsync("l.id = $1", licenciaId, nombrePuesto, "nube", ct);

    public const string OtroEdificio = SincronizacionService.MensajeOtroEdificio;

    private async Task<(string Token, LicenciaFirmada Licencia)> ActivarAsync(string donde, object valor, string? nombrePuesto, string tipo,
        CancellationToken ct, Guid? edificioDatos = null)
    {
        const string Invalido = "El código de activación no es válido.";
        var nombre = Texto(nombrePuesto, "el nombre del puesto", 2, 60, true)!;

        await using var c = await db.AbrirAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        Guid licenciaId, edificioId; int puestos; DateOnly vence; string estado; bool edificioActivo;
        await using (var q = new NpgsqlCommand(
            $"""
            SELECT l.id, l.edificio_id, l.puestos, l.vence, l.estado, e.activo
            FROM licencias l JOIN edificios e ON e.id = l.edificio_id WHERE {donde} FOR UPDATE OF l
            """, c, tx))
        {
            q.Parameters.AddWithValue(valor);
            await using var r = await q.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) throw new ValidationException(Invalido);
            licenciaId = r.GetGuid(0); edificioId = r.GetGuid(1); puestos = r.GetInt32(2);
            vence = r.GetFieldValue<DateOnly>(3); estado = r.GetString(4); edificioActivo = r.GetBoolean(5);
        }
        if (edificioDatos is { } e && e != edificioId) throw new ValidationException(OtroEdificio);
        if (estado != "activa" || !edificioActivo) throw new ValidationException("La licencia está suspendida. Comunícate con STAT.");
        if (vence < Hoy()) throw new ValidationException("La licencia está vencida. Comunícate con STAT para renovarla.");
        await using (var q = new NpgsqlCommand("SELECT count(*) FROM puestos WHERE licencia_id = $1 AND activo AND tipo <> 'nube'", c, tx))
        {
            q.Parameters.AddWithValue(licenciaId);
            if (tipo != "nube" && (long)(await q.ExecuteScalarAsync(ct))! >= puestos)
                throw new ValidationException($"Esta licencia ya tiene {puestos} puesto(s) activado(s). Pide a STAT ampliarla o desactivar uno.");
        }

        var token = Tokens.Nuevo();
        var puestoId = Guid.NewGuid();
        await using (var ins = new NpgsqlCommand(
            "INSERT INTO puestos(id, licencia_id, nombre, token_hash, ultimo_contacto, tipo) VALUES ($1, $2, $3, $4, now(), $5)", c, tx))
        {
            ins.Parameters.AddWithValue(puestoId);
            ins.Parameters.AddWithValue(licenciaId);
            ins.Parameters.AddWithValue(nombre);
            ins.Parameters.AddWithValue(Tokens.Hash(token));
            ins.Parameters.AddWithValue(tipo);
            await ins.ExecuteNonQueryAsync(ct);
        }
        await db.AuditarAsync(c, tx, null, edificioId, tipo == "celular" ? "Celular activado" : "Puesto activado", nombre, ct);
        await tx.CommitAsync(ct);
        return (token, await LicenciaDePuestoAsync(token, ct) ?? throw new InvalidOperationException());
    }

    /// <summary>Licencia firmada y actualizada para el puesto dueño del token; null si el token no sirve.</summary>
    public async Task<LicenciaFirmada?> LicenciaDePuestoAsync(string? token, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 100) return null;
        await using var c = await db.AbrirAsync(ct);
        await using var q = new NpgsqlCommand(
            """
            UPDATE puestos p SET ultimo_contacto = now()
            FROM licencias l JOIN edificios e ON e.id = l.edificio_id
            WHERE p.token_hash = $1 AND p.activo AND l.id = p.licencia_id
            RETURNING l.id, e.id, e.nombre, p.id, p.nombre, l.puestos, l.vence,
                      CASE WHEN e.activo THEN l.estado ELSE 'suspendida' END
            """, c);
        q.Parameters.AddWithValue(Tokens.Hash(token));
        await using var r = await q.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        var ahora = Reloj.GetUtcNow().UtcDateTime;
        var datos = new DatosLicencia(r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetGuid(3), r.GetString(4), r.GetInt32(5),
            r.GetFieldValue<DateOnly>(6), r.GetString(7), ahora, ahora.Add(GraciaSinConexion));
        var json = JsonSerializer.Serialize(datos, Json);
        return new LicenciaFirmada(json, firma.Firmar(json));
    }

    /// <summary>Edificio del puesto dueño del token (activo); null si el token no sirve.</summary>
    public async Task<Guid?> EdificioDePuestoAsync(string? token, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 100) return null;
        await using var c = await db.AbrirAsync(ct);
        await using var q = new NpgsqlCommand(
            "SELECT l.edificio_id FROM puestos p JOIN licencias l ON l.id = p.licencia_id WHERE p.token_hash = $1 AND p.activo", c);
        q.Parameters.AddWithValue(Tokens.Hash(token));
        return await q.ExecuteScalarAsync(ct) as Guid?;
    }

    public static JsonSerializerOptions Json => VerificadorLicencia.Json;

    // ---------- Internos ----------

    public DateOnly Hoy() => DateOnly.FromDateTime(Reloj.GetUtcNow().UtcDateTime.AddHours(-5)); // hora de Colombia

    private void ValidarLicencia(int puestos, DateOnly vence)
    {
        if (puestos is < 1 or > 50) throw new ValidationException("Los puestos deben estar entre 1 y 50.");
        if (vence < Hoy()) throw new ValidationException("La fecha de vencimiento ya pasó.");
        if (vence > Hoy().AddYears(5)) throw new ValidationException("El vencimiento no puede ser a más de 5 años.");
    }

    private static async Task<Guid> EdificioDeLicenciaAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid licenciaId, CancellationToken ct)
    {
        await using var q = new NpgsqlCommand("SELECT edificio_id FROM licencias WHERE id = $1 FOR UPDATE", c, tx);
        q.Parameters.AddWithValue(licenciaId);
        return await q.ExecuteScalarAsync(ct) as Guid? ?? throw new ValidationException("La licencia ya no existe.");
    }

    private static string? Texto(string? valor, string campo, int min, int max, bool requerido)
    {
        var t = TextKeys.Clean(valor);
        if (t.Length == 0)
        {
            if (requerido) throw new ValidationException($"Escribe {campo}.");
            return null;
        }
        if (t.Length < min || t.Length > max) throw new ValidationException($"Revisa {campo}: de {min} a {max} caracteres.");
        if (t.Any(char.IsControl)) throw new ValidationException($"Revisa {campo}: tiene caracteres no válidos.");
        return t;
    }

    private static string? Nulo(NpgsqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
}
