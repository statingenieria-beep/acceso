using Npgsql;
using StatPorteria.Core.Common;
using StatPorteria.Core.Usuarios;
using StatPorteria.Server.Datos;

namespace StatPorteria.Server.Seguridad;

/// <summary>Operador de STAT con sesión iniciada en el panel del servidor.</summary>
public sealed record Operador(long Id, string Usuario, string Nombre);

/// <summary>Cuentas de STAT (quienes manejan edificios y licencias) y sus sesiones.</summary>
public sealed class Operadores(BaseServidor db)
{
    public const string Cookie = "stat_sesion";
    public static readonly TimeSpan DuracionSesion = TimeSpan.FromHours(12);
    public const int IntentosAntesDeBloquear = 5;
    public static readonly TimeSpan TiempoBloqueo = TimeSpan.FromMinutes(5);

    /// <summary>Iteraciones del hash; las pruebas las bajan para ir más rápido.</summary>
    public int Iteraciones { get; init; } = Contrasenas.Iteraciones;

    public async Task<bool> HayOperadoresAsync(CancellationToken ct = default)
    {
        await using var c = await db.AbrirAsync(ct);
        await using var q = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM operadores)", c);
        return (bool)(await q.ExecuteScalarAsync(ct))!;
    }

    /// <summary>
    /// Crea el primer operador desde la configuración (STAT_ADMIN_*), solo si aún no existe ninguno. Sin esas
    /// variables no hace nada: el primer operador se crea desde el panel web (<see cref="CrearPrimeroAsync"/>).
    /// </summary>
    public async Task<bool> CrearInicialSiFaltaAsync(string? usuario, string? nombre, string? clave, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(usuario) || string.IsNullOrEmpty(clave)) return false;
        if (await HayOperadoresAsync(ct)) return false;
        await CrearPrimeroAsync(usuario, string.IsNullOrWhiteSpace(nombre) ? usuario : nombre, clave, ct);
        return true;
    }

    /// <summary>Primer uso: crea el primer operador. Falla si ya existe alguno.</summary>
    public async Task<Operador> CrearPrimeroAsync(string? usuario, string? nombre, string? clave, CancellationToken ct = default) =>
        await CrearAsync(null, usuario, nombre, clave, ct, soloSiNoHay: true);

    public Task<Operador> CrearAsync(Operador actor, string? usuario, string? nombre, string? clave, CancellationToken ct = default) =>
        CrearAsync(actor, usuario, nombre, clave, ct, soloSiNoHay: false);

    private async Task<Operador> CrearAsync(Operador? actor, string? usuario, string? nombre, string? clave, CancellationToken ct,
        bool soloSiNoHay)
    {
        var user = TextKeys.Clean(usuario).ToLowerInvariant();
        if (user.Length is < 3 or > 30 || !user.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-' or '_'))
            throw new ValidationException("El usuario debe tener de 3 a 30 caracteres: letras sin tildes, números, punto, guion o guion bajo.");
        var limpio = TextKeys.Clean(nombre);
        if (limpio.Length is < 3 or > 80)
            throw new ValidationException("Escribe el nombre completo (3 a 80 caracteres).");
        UsuariosService.ValidarContrasena(clave, Rol.Administrador);

        await using var c = await db.AbrirAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        if (soloSiNoHay)
        {
            // Bloqueo para que dos personas no creen el primer operador al mismo tiempo.
            await using var lk = new NpgsqlCommand("SELECT pg_advisory_xact_lock(7703)", c, tx);
            await lk.ExecuteNonQueryAsync(ct);
            await using var q = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM operadores)", c, tx);
            if ((bool)(await q.ExecuteScalarAsync(ct))!)
                throw new ValidationException("El servidor ya tiene un administrador. Inicia sesión.");
        }
        long id;
        try
        {
            await using var cmd = new NpgsqlCommand(
                "INSERT INTO operadores(usuario, nombre, pass_hash) VALUES ($1, $2, $3) RETURNING id", c, tx);
            cmd.Parameters.AddWithValue(user);
            cmd.Parameters.AddWithValue(limpio);
            cmd.Parameters.AddWithValue(Contrasenas.Hash(clave!, Iteraciones));
            id = (long)(await cmd.ExecuteScalarAsync(ct))!;
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new ValidationException("Ya existe un operador con ese usuario.");
        }
        await db.AuditarAsync(c, tx, actor?.Id ?? id, null, "Operador creado", user, ct);
        await tx.CommitAsync(ct);
        return new Operador(id, user, limpio);
    }

    /// <summary>Verifica usuario y contraseña. Devuelve el operador y el token de sesión.</summary>
    public async Task<(Operador Operador, string Token)> IniciarSesionAsync(string? usuario, string? clave, CancellationToken ct = default)
    {
        const string Generico = "Usuario o contraseña incorrectos.";
        var user = TextKeys.Clean(usuario).ToLowerInvariant();
        await using var c = await db.AbrirAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);

        long id; string nombre, hash; bool activo; int intentos; DateTime? bloqueado;
        await using (var q = new NpgsqlCommand(
            "SELECT id, nombre, pass_hash, activo, intentos, bloqueado_hasta FROM operadores WHERE usuario = $1 FOR UPDATE", c, tx))
        {
            q.Parameters.AddWithValue(user);
            await using var r = await q.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct))
            {
                await r.DisposeAsync();
                Contrasenas.Verificar(clave ?? "", Contrasenas.Ficticia(Iteraciones)); // tiempo similar
                await db.AuditarAsync(c, tx, null, null, "Ingreso fallido", "Usuario inexistente", ct);
                await tx.CommitAsync(ct);
                throw new ValidationException(Generico);
            }
            id = r.GetInt64(0); nombre = r.GetString(1); hash = r.GetString(2); activo = r.GetBoolean(3);
            intentos = r.GetInt32(4); bloqueado = r.IsDBNull(5) ? null : r.GetDateTime(5);
        }

        var ahora = DateTime.UtcNow;
        if (bloqueado is { } hasta && hasta > ahora)
        {
            await tx.CommitAsync(ct);
            throw new ValidationException("Usuario bloqueado por intentos fallidos. Intenta de nuevo en unos minutos.");
        }
        if (!activo || !Contrasenas.Verificar(clave ?? "", hash))
        {
            intentos++;
            var bloquear = intentos >= IntentosAntesDeBloquear;
            await using (var u = new NpgsqlCommand("UPDATE operadores SET intentos = $1, bloqueado_hasta = $2 WHERE id = $3", c, tx))
            {
                u.Parameters.AddWithValue(bloquear ? 0 : intentos);
                u.Parameters.AddWithValue(bloquear ? ahora.Add(TiempoBloqueo) : DBNull.Value);
                u.Parameters.AddWithValue(id);
                await u.ExecuteNonQueryAsync(ct);
            }
            await db.AuditarAsync(c, tx, id, null, bloquear ? "Operador bloqueado" : "Ingreso fallido", null, ct);
            await tx.CommitAsync(ct);
            throw new ValidationException(bloquear
                ? "Demasiados intentos fallidos. El usuario queda bloqueado 5 minutos."
                : Generico);
        }

        var token = Tokens.Nuevo();
        await using (var u = new NpgsqlCommand(
            "UPDATE operadores SET intentos = 0, bloqueado_hasta = NULL, ultimo_ingreso = now() WHERE id = $1", c, tx))
        {
            u.Parameters.AddWithValue(id);
            await u.ExecuteNonQueryAsync(ct);
        }
        await using (var limpiar = new NpgsqlCommand("DELETE FROM sesiones WHERE expira < now()", c, tx))
            await limpiar.ExecuteNonQueryAsync(ct);
        await using (var s = new NpgsqlCommand(
            "INSERT INTO sesiones(token_hash, operador_id, expira) VALUES ($1, $2, $3)", c, tx))
        {
            s.Parameters.AddWithValue(Tokens.Hash(token));
            s.Parameters.AddWithValue(id);
            s.Parameters.AddWithValue(ahora.Add(DuracionSesion));
            await s.ExecuteNonQueryAsync(ct);
        }
        await db.AuditarAsync(c, tx, id, null, "Inicio de sesión", null, ct);
        await tx.CommitAsync(ct);
        return (new Operador(id, user, nombre), token);
    }

    public async Task<Operador?> DeTokenAsync(string? token, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 100) return null;
        await using var c = await db.AbrirAsync(ct);
        await using var q = new NpgsqlCommand(
            """
            SELECT o.id, o.usuario, o.nombre FROM sesiones s JOIN operadores o ON o.id = s.operador_id
            WHERE s.token_hash = $1 AND s.expira > now() AND o.activo
            """, c);
        q.Parameters.AddWithValue(Tokens.Hash(token));
        await using var r = await q.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? new Operador(r.GetInt64(0), r.GetString(1), r.GetString(2)) : null;
    }

    public async Task CerrarSesionAsync(string? token, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(token)) return;
        await using var c = await db.AbrirAsync(ct);
        await using var q = new NpgsqlCommand("DELETE FROM sesiones WHERE token_hash = $1", c);
        q.Parameters.AddWithValue(Tokens.Hash(token));
        await q.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Confirma la contraseña del operador que ya tiene sesión (para ver datos sensibles, como un código de activación).
    /// Cuenta los intentos fallidos igual que el inicio de sesión.
    /// </summary>
    public async Task ConfirmarClaveAsync(Operador actor, string? clave, CancellationToken ct = default)
    {
        await using var c = await db.AbrirAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        string hash; int intentos; DateTime? bloqueado;
        await using (var q = new NpgsqlCommand("SELECT pass_hash, intentos, bloqueado_hasta FROM operadores WHERE id = $1 FOR UPDATE", c, tx))
        {
            q.Parameters.AddWithValue(actor.Id);
            await using var r = await q.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) throw new ValidationException("La contraseña no es correcta.");
            hash = r.GetString(0); intentos = r.GetInt32(1); bloqueado = r.IsDBNull(2) ? null : r.GetDateTime(2);
        }
        var ahora = DateTime.UtcNow;
        if (bloqueado is { } hasta && hasta > ahora)
            throw new ValidationException("Demasiados intentos fallidos. Espera 5 minutos e intenta de nuevo.");
        var bien = Contrasenas.Verificar(clave ?? "", hash);
        var bloquear = !bien && intentos + 1 >= IntentosAntesDeBloquear;
        await using (var u = new NpgsqlCommand("UPDATE operadores SET intentos = $1, bloqueado_hasta = $2 WHERE id = $3", c, tx))
        {
            u.Parameters.AddWithValue(bien || bloquear ? 0 : intentos + 1);
            u.Parameters.AddWithValue(bloquear ? ahora.Add(TiempoBloqueo) : DBNull.Value);
            u.Parameters.AddWithValue(actor.Id);
            await u.ExecuteNonQueryAsync(ct);
        }
        if (!bien) await db.AuditarAsync(c, tx, actor.Id, null, "Contraseña incorrecta al ver un código", null, ct);
        await tx.CommitAsync(ct);
        if (!bien)
            throw new ValidationException(bloquear ? "Demasiados intentos fallidos. El usuario queda bloqueado 5 minutos." : "La contraseña no es correcta.");
    }

    public async Task CambiarClaveAsync(Operador actor, string? actual, string? nueva, CancellationToken ct = default)
    {
        await using var c = await db.AbrirAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        string hash;
        await using (var q = new NpgsqlCommand("SELECT pass_hash FROM operadores WHERE id = $1 FOR UPDATE", c, tx))
        {
            q.Parameters.AddWithValue(actor.Id);
            hash = (string)(await q.ExecuteScalarAsync(ct))!;
        }
        if (!Contrasenas.Verificar(actual ?? "", hash))
            throw new ValidationException("La contraseña actual no es correcta.");
        UsuariosService.ValidarContrasena(nueva, Rol.Administrador);
        if (nueva == actual) throw new ValidationException("La nueva contraseña debe ser distinta de la actual.");
        await using (var u = new NpgsqlCommand("UPDATE operadores SET pass_hash = $1 WHERE id = $2", c, tx))
        {
            u.Parameters.AddWithValue(Contrasenas.Hash(nueva!, Iteraciones));
            u.Parameters.AddWithValue(actor.Id);
            await u.ExecuteNonQueryAsync(ct);
        }
        // Cierra todas las sesiones abiertas con la contraseña anterior.
        await using (var d = new NpgsqlCommand("DELETE FROM sesiones WHERE operador_id = $1", c, tx))
        {
            d.Parameters.AddWithValue(actor.Id);
            await d.ExecuteNonQueryAsync(ct);
        }
        await db.AuditarAsync(c, tx, actor.Id, null, "Contraseña cambiada", null, ct);
        await tx.CommitAsync(ct);
    }
}
