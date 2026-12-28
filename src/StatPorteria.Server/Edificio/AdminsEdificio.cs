using System.Text.Json;
using Npgsql;
using StatPorteria.Core.Common;
using StatPorteria.Core.Usuarios;
using StatPorteria.Server.Datos;
using StatPorteria.Server.Licencias;
using StatPorteria.Server.Seguridad;

namespace StatPorteria.Server.Edificio;

/// <summary>Administrador de un edificio con sesión iniciada en el panel web.</summary>
public sealed record AdminEdificio(Guid EdificioId, string Edificio, Guid PuestoId, long UsuarioLocal, string Usuario, string Nombre,
    bool DesdeCuenta = false)
{
    /// <summary>El mismo usuario, tal como lo entiende el núcleo del programa.</summary>
    public Usuario ComoUsuario => new(UsuarioLocal, Usuario, Nombre, Rol.Administrador);
}

/// <summary>Edificio y portería a los que puede entrar el administrador con la sesión actual.</summary>
public sealed record AccesoEdificio(Guid PuestoId, Guid EdificioId, string Edificio, string Puesto, bool Actual);

/// <summary>
/// Inicio de sesión web de los administradores de cada edificio, con el mismo usuario y contraseña del programa
/// de portería (la huella PBKDF2 llega por la sincronización). Los vigilantes no entran al panel web.
/// </summary>
public sealed class AdminsEdificio(BaseServidor db, LicenciasService licencias)
{
    public const string Cookie = "stat_edificio";
    public static readonly TimeSpan DuracionSesion = TimeSpan.FromHours(8);
    private const string Generico = "Usuario o contraseña incorrectos.";

    // El mismo usuario (p. ej. "admin") puede existir en muchos edificios, y comprobar la clave en cada uno es costoso a
    // propósito: se atiende un inicio de sesión a la vez, repartido en los procesadores, para no detener las porterías.
    private static readonly SemaphoreSlim Comprobando = new(1, 1);
    private const int MaximoCandidatos = 500;

    /// <summary>Intentos fallidos de un usuario desde todas las direcciones antes de bloquearlo para todos.</summary>
    public const int IntentosTotales = 50;

    private sealed record Candidato(Guid EdificioId, string Edificio, Guid PuestoId, long Id, string Usuario, string Nombre,
        int Rol, bool Activo, bool DebeCambiar, string Hash);

    public async Task<(AdminEdificio Admin, string Token)> IniciarSesionAsync(string? usuario, string? clave, string ip, CancellationToken ct = default)
    {
        var user = TextKeys.Clean(usuario);
        if (user.Length is 0 or > 60 || string.IsNullOrEmpty(clave) || clave.Length > 200) throw new ValidationException(Generico);
        // Se bloquea el usuario para la dirección que falla (no para todos: cualquiera podría dejar por fuera a los
        // administradores con solo escribir mal su clave), y para todos si los fallos vienen de muchas direcciones.
        var llaveTotal = "edificio:" + user.ToLowerInvariant();
        var llave = llaveTotal + "|" + ip;

        await using var c = await db.AbrirAsync(ct);
        if (await BloqueadoAsync(c, llave, ct) || await BloqueadoAsync(c, llaveTotal, ct))
            throw new ValidationException("Demasiados intentos fallidos. Espera 5 minutos e intenta de nuevo.");

        var candidatos = await CandidatosAsync(c, user, ct);
        // Para que la respuesta tarde parecido exista o no el usuario.
        if (candidatos.Count == 0) Contrasenas.Verificar(clave, Contrasenas.Ficticia());
        // El mismo usuario puede existir en varios edificios: entra a todos donde la contraseña coincide.
        List<Candidato> aciertos;
        await Comprobando.WaitAsync(ct);
        try
        {
            aciertos = candidatos.AsParallel().AsOrdered().WithCancellation(ct)
                .Where(x => x.Activo && Contrasenas.Verificar(clave, x.Hash)).ToList();
        }
        finally { Comprobando.Release(); }

        if (aciertos.Count == 0)
        {
            await FalloAsync(c, llave, Operadores.IntentosAntesDeBloquear, ct);
            await FalloAsync(c, llaveTotal, IntentosTotales, ct);
            throw new ValidationException(Generico);
        }
        await LimpiarAsync(c, llave, ct);
        await LimpiarAsync(c, llaveTotal, ct);
        var validos = aciertos.Where(x => x.Rol == (int)Rol.Administrador && !x.DebeCambiar).DistinctBy(x => x.PuestoId).ToList();
        if (validos.Count == 0)
            throw new ValidationException(aciertos.Any(x => x.Rol == (int)Rol.Administrador)
                ? "Primero cambia tu contraseña en el programa de portería y espera un minuto a que se sincronice."
                : "El panel web es solo para administradores. Los vigilantes usan el programa de portería.");
        var acierto = validos[0];

        var token = Tokens.Nuevo();
        await using (var ins = new NpgsqlCommand(
            "INSERT INTO sesiones_edificio(token_hash, edificio_id, puesto_id, usuario_local, expira, clave_huella) VALUES ($1, $2, $3, $4, $5, $6)", c))
        {
            ins.Parameters.AddWithValue(Tokens.Hash(token));
            ins.Parameters.AddWithValue(acierto.EdificioId);
            ins.Parameters.AddWithValue(acierto.PuestoId);
            ins.Parameters.AddWithValue(acierto.Id);
            ins.Parameters.AddWithValue(DateTime.UtcNow + DuracionSesion);
            ins.Parameters.AddWithValue(Tokens.Hash(acierto.Hash));
            await ins.ExecuteNonQueryAsync(ct);
        }
        foreach (var v in validos)
        {
            await using var acc = new NpgsqlCommand(
                "INSERT INTO sesiones_edificio_accesos(token_hash, edificio_id, puesto_id, usuario_local, clave_huella) VALUES ($1, $2, $3, $4, $5)", c);
            acc.Parameters.AddWithValue(Tokens.Hash(token));
            acc.Parameters.AddWithValue(v.EdificioId);
            acc.Parameters.AddWithValue(v.PuestoId);
            acc.Parameters.AddWithValue(v.Id);
            acc.Parameters.AddWithValue(Tokens.Hash(v.Hash));
            await acc.ExecuteNonQueryAsync(ct);
        }
        foreach (var e in validos.DistinctBy(x => x.EdificioId))
            await db.AuditarAsync(c, null, null, e.EdificioId, "Ingreso al panel web", acierto.Usuario, ct);
        return (new AdminEdificio(acierto.EdificioId, acierto.Edificio, acierto.PuestoId, acierto.Id, acierto.Usuario, acierto.Nombre), token);
    }

    /// <summary>
    /// Sesión vigente. Se revisa en cada solicitud que el usuario siga activo y siendo administrador, y que la licencia
    /// del edificio siga vigente: si algo cambia en la portería, el acceso web se corta.
    /// </summary>
    public async Task<AdminEdificio?> DeTokenAsync(string? token, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 100) return null;
        await using var c = await db.AbrirAsync(ct);
        await using var q = new NpgsqlCommand(
            """
            SELECT s.edificio_id, e.nombre, s.puesto_id, s.usuario_local, d.datos, a.correo, a.nombre, s.clave_huella, a.pass_hash
            FROM sesiones_edificio s
            JOIN edificios e ON e.id = s.edificio_id AND e.activo
            JOIN puestos p ON p.id = s.puesto_id AND p.activo
            JOIN licencias l ON l.id = p.licencia_id AND l.estado = 'activa' AND l.vence >= $2
            JOIN datos_edificio d ON d.puesto_id = s.puesto_id AND d.tabla = 'users' AND d.local_id = s.usuario_local AND NOT d.borrado
            LEFT JOIN cuentas a ON a.id = s.cuenta_id
            WHERE s.token_hash = $1 AND s.expira > now()
              AND (s.cuenta_id IS NULL OR (e.cuenta_id = s.cuenta_id AND a.estado = 'aprobada' AND NOT a.debe_cambiar))
            """, c);
        q.Parameters.AddWithValue(Tokens.Hash(token));
        q.Parameters.AddWithValue(licencias.Hoy());
        await using var r = await q.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        var u = Leer(r.GetGuid(0), r.GetString(1), r.GetGuid(2), r.GetInt64(3), r.GetString(4));
        if (u is null || !u.Activo || u.Rol != (int)Rol.Administrador) return null;
        // La sesión vale mientras no cambie la contraseña con la que se abrió (la del usuario o la de la cuenta).
        if (!r.IsDBNull(7) && !((byte[])r[7]).AsSpan().SequenceEqual(Tokens.Hash(r.IsDBNull(8) ? u.Hash : r.GetString(8)))) return null;
        // Entró el dueño de la cuenta: los cambios del directorio se aplican en el PC a nombre de un administrador de la
        // portería, pero en el panel y en la actividad aparece el correo de la cuenta.
        if (!r.IsDBNull(5)) return new AdminEdificio(u.EdificioId, u.Edificio, u.PuestoId, u.Id, r.GetString(5), r.GetString(6), DesdeCuenta: true);
        return new AdminEdificio(u.EdificioId, u.Edificio, u.PuestoId, u.Id, u.Usuario, u.Nombre);
    }

    /// <summary>
    /// El dueño de una cuenta de cliente abre el panel de sus edificios sin el usuario del programa. Se puede ver cada
    /// portería que ya tenga un administrador creado en el programa (sincronizado al menos una vez).
    /// </summary>
    public async Task<(AdminEdificio Admin, string Token)> IniciarDesdeCuentaAsync(Guid cuentaId, Guid edificioId, CancellationToken ct = default)
    {
        await using var c = await db.AbrirAsync(ct);
        var porterias = new List<Candidato>();
        string? claveCuenta;
        await using (var e = new NpgsqlCommand(
            "SELECT a.pass_hash FROM edificios e JOIN cuentas a ON a.id = e.cuenta_id WHERE e.id = $1 AND e.cuenta_id = $2 AND e.activo", c))
        {
            e.Parameters.AddWithValue(edificioId);
            e.Parameters.AddWithValue(cuentaId);
            claveCuenta = await e.ExecuteScalarAsync(ct) as string;
        }
        if (claveCuenta is null) throw new ValidationException("Ese edificio no es de tu cuenta.");

        await using (var q = new NpgsqlCommand(
            """
            SELECT d.edificio_id, e.nombre, d.puesto_id, d.local_id, d.datos
            FROM datos_edificio d
            JOIN edificios e ON e.id = d.edificio_id AND e.activo AND e.cuenta_id = $1
            JOIN puestos p ON p.id = d.puesto_id AND p.activo
            JOIN licencias l ON l.id = p.licencia_id AND l.estado = 'activa' AND l.vence >= $2
            WHERE d.tabla = 'users' AND NOT d.borrado
            ORDER BY d.local_id
            """, c))
        {
            q.Parameters.AddWithValue(cuentaId);
            q.Parameters.AddWithValue(licencias.Hoy());
            await using var r = await q.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                if (Leer(r.GetGuid(0), r.GetString(1), r.GetGuid(2), r.GetInt64(3), r.GetString(4)) is { Activo: true, Rol: (int)Rol.Administrador } x)
                    porterias.Add(x);
        }
        // Un administrador por portería (el más antiguo).
        var validos = porterias.DistinctBy(x => x.PuestoId).ToList();
        var acierto = validos.FirstOrDefault(x => x.EdificioId == edificioId)
            ?? throw new ValidationException("Este edificio aún no tiene datos: instala el programa en la portería, actívalo con el código y crea el administrador. Al minuto aparecen aquí.");

        var token = Tokens.Nuevo();
        await using (var ins = new NpgsqlCommand(
            "INSERT INTO sesiones_edificio(token_hash, edificio_id, puesto_id, usuario_local, expira, cuenta_id, clave_huella) VALUES ($1, $2, $3, $4, $5, $6, $7)", c))
        {
            ins.Parameters.AddWithValue(Tokens.Hash(token));
            ins.Parameters.AddWithValue(acierto.EdificioId);
            ins.Parameters.AddWithValue(acierto.PuestoId);
            ins.Parameters.AddWithValue(acierto.Id);
            ins.Parameters.AddWithValue(DateTime.UtcNow + DuracionSesion);
            ins.Parameters.AddWithValue(cuentaId);
            ins.Parameters.AddWithValue(Tokens.Hash(claveCuenta));
            await ins.ExecuteNonQueryAsync(ct);
        }
        foreach (var v in validos)
        {
            await using var acc = new NpgsqlCommand(
                "INSERT INTO sesiones_edificio_accesos(token_hash, edificio_id, puesto_id, usuario_local) VALUES ($1, $2, $3, $4)", c);
            acc.Parameters.AddWithValue(Tokens.Hash(token));
            acc.Parameters.AddWithValue(v.EdificioId);
            acc.Parameters.AddWithValue(v.PuestoId);
            acc.Parameters.AddWithValue(v.Id);
            await acc.ExecuteNonQueryAsync(ct);
        }
        var admin = await DeTokenAsync(token, ct) ?? throw new ValidationException("No se pudo abrir el edificio.");
        await db.AuditarAsync(c, null, null, edificioId, "Ingreso al panel web", admin.Usuario, ct);
        return (admin, token);
    }

    /// <summary>Edificios y porterías de la sesión (los que se validaron con la contraseña al entrar).</summary>
    public async Task<IReadOnlyList<AccesoEdificio>> AccesosAsync(string token, Guid actual, CancellationToken ct = default)
    {
        await using var c = await db.AbrirAsync(ct);
        await using var q = new NpgsqlCommand(
            """
            SELECT a.puesto_id, a.edificio_id, e.nombre, p.nombre
            FROM sesiones_edificio_accesos a
            JOIN edificios e ON e.id = a.edificio_id AND e.activo
            JOIN puestos p ON p.id = a.puesto_id AND p.activo
            WHERE a.token_hash = $1
            ORDER BY e.nombre, p.nombre
            """, c);
        q.Parameters.AddWithValue(Tokens.Hash(token));
        await using var r = await q.ExecuteReaderAsync(ct);
        var lista = new List<AccesoEdificio>();
        while (await r.ReadAsync(ct))
            lista.Add(new AccesoEdificio(r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetString(3), r.GetGuid(0) == actual));
        return lista;
    }

    /// <summary>Cambia el edificio o portería que se está viendo. Solo entre los validados al entrar, y si sigue vigente.</summary>
    public async Task<AdminEdificio> ElegirAsync(string token, Guid puestoId, CancellationToken ct = default)
    {
        Guid anterior;
        await using (var c = await db.AbrirAsync(ct))
        {
            await using (var q = new NpgsqlCommand("SELECT puesto_id FROM sesiones_edificio WHERE token_hash = $1", c))
            {
                q.Parameters.AddWithValue(Tokens.Hash(token));
                anterior = (Guid)(await q.ExecuteScalarAsync(ct) ?? throw new ValidationException("Inicia sesión."));
            }
            await using var u = new NpgsqlCommand(
                """
                UPDATE sesiones_edificio s SET edificio_id = a.edificio_id, puesto_id = a.puesto_id, usuario_local = a.usuario_local,
                       clave_huella = coalesce(a.clave_huella, s.clave_huella)
                FROM sesiones_edificio_accesos a
                WHERE s.token_hash = $1 AND a.token_hash = s.token_hash AND a.puesto_id = $2
                """, c);
            u.Parameters.AddWithValue(Tokens.Hash(token));
            u.Parameters.AddWithValue(puestoId);
            if (await u.ExecuteNonQueryAsync(ct) == 0) throw new ValidationException("No tienes acceso a esa portería.");
        }
        if (await DeTokenAsync(token, ct) is { } admin) return admin;

        // Ese edificio ya no está disponible (licencia, usuario o puesto): se vuelve al anterior.
        await using (var c = await db.AbrirAsync(ct))
        await using (var v = new NpgsqlCommand(
            """
            UPDATE sesiones_edificio s SET edificio_id = a.edificio_id, puesto_id = a.puesto_id, usuario_local = a.usuario_local,
                       clave_huella = coalesce(a.clave_huella, s.clave_huella)
            FROM sesiones_edificio_accesos a
            WHERE s.token_hash = $1 AND a.token_hash = s.token_hash AND a.puesto_id = $2
            """, c))
        {
            v.Parameters.AddWithValue(Tokens.Hash(token));
            v.Parameters.AddWithValue(anterior);
            await v.ExecuteNonQueryAsync(ct);
        }
        throw new ValidationException("Ese edificio no está disponible ahora (licencia vencida o usuario desactivado).");
    }

    public async Task CerrarSesionAsync(string? token, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(token)) return;
        await using var c = await db.AbrirAsync(ct);
        await using var cmd = new NpgsqlCommand("DELETE FROM sesiones_edificio WHERE token_hash = $1 OR expira < now()", c);
        cmd.Parameters.AddWithValue(Tokens.Hash(token));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task<List<Candidato>> CandidatosAsync(NpgsqlConnection c, string usuario, CancellationToken ct)
    {
        await using var q = new NpgsqlCommand(
            """
            SELECT d.edificio_id, e.nombre, d.puesto_id, d.local_id, d.datos
            FROM datos_edificio d
            JOIN edificios e ON e.id = d.edificio_id AND e.activo
            JOIN puestos p ON p.id = d.puesto_id AND p.activo
            JOIN licencias l ON l.id = p.licencia_id AND l.estado = 'activa' AND l.vence >= $2
            WHERE d.tabla = 'users' AND NOT d.borrado AND lower(d.datos->>'username') = lower($1)
            ORDER BY p.ultima_sync DESC NULLS LAST
            LIMIT $3
            """, c);
        q.Parameters.AddWithValue(usuario);
        q.Parameters.AddWithValue(licencias.Hoy());
        q.Parameters.AddWithValue(MaximoCandidatos);
        await using var r = await q.ExecuteReaderAsync(ct);
        var lista = new List<Candidato>();
        while (await r.ReadAsync(ct))
            if (Leer(r.GetGuid(0), r.GetString(1), r.GetGuid(2), r.GetInt64(3), r.GetString(4)) is { } x) lista.Add(x);
        return lista;
    }

    private static Candidato? Leer(Guid edificio, string nombreEdificio, Guid puesto, long id, string json)
    {
        try
        {
            var d = JsonDocument.Parse(json).RootElement;
            static long N(JsonElement d, string k) => d.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : 0;
            static string S(JsonElement d, string k) => d.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
            return new Candidato(edificio, nombreEdificio, puesto, id, S(d, "username"), S(d, "full_name"), (int)N(d, "role"),
                N(d, "active") == 1, N(d, "must_change") == 1, S(d, "pass_hash"));
        }
        catch (JsonException) { return null; }
    }

    private static async Task<bool> BloqueadoAsync(NpgsqlConnection c, string llave, CancellationToken ct)
    {
        await using var q = new NpgsqlCommand("SELECT bloqueado_hasta > now() FROM intentos_web WHERE clave = $1", c);
        q.Parameters.AddWithValue(llave);
        return await q.ExecuteScalarAsync(ct) is true;
    }

    private static async Task FalloAsync(NpgsqlConnection c, string llave, int maximo, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(
            """
            INSERT INTO intentos_web(clave, intentos) VALUES ($1, 1)
            ON CONFLICT (clave) DO UPDATE SET
                intentos = CASE WHEN intentos_web.bloqueado_hasta < now() THEN 1 ELSE intentos_web.intentos + 1 END,
                bloqueado_hasta = CASE
                    WHEN intentos_web.bloqueado_hasta < now() THEN NULL
                    WHEN intentos_web.intentos + 1 >= $2 THEN now() + $3
                    ELSE intentos_web.bloqueado_hasta END
            """, c);
        cmd.Parameters.AddWithValue(llave);
        cmd.Parameters.AddWithValue(maximo);
        cmd.Parameters.AddWithValue(Operadores.TiempoBloqueo);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task LimpiarAsync(NpgsqlConnection c, string llave, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("DELETE FROM intentos_web WHERE clave = $1", c);
        cmd.Parameters.AddWithValue(llave);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
