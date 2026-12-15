using System.Text.Json;
using Npgsql;
using StatPorteria.Core.Common;
using StatPorteria.Core.Usuarios;
using StatPorteria.Server.Datos;
using StatPorteria.Server.Licencias;
using StatPorteria.Server.Seguridad;

namespace StatPorteria.Server.Edificio;

/// <summary>Administrador de un edificio con sesión iniciada en el panel web.</summary>
public sealed record AdminEdificio(Guid EdificioId, string Edificio, Guid PuestoId, long UsuarioLocal, string Usuario, string Nombre)
{
    /// <summary>El mismo usuario, tal como lo entiende el núcleo del programa.</summary>
    public Usuario ComoUsuario => new(UsuarioLocal, Usuario, Nombre, Rol.Administrador);
}

/// <summary>
/// Inicio de sesión web de los administradores de cada edificio, con el mismo usuario y contraseña del programa
/// de portería (la huella PBKDF2 llega por la sincronización). Los vigilantes no entran al panel web.
/// </summary>
public sealed class AdminsEdificio(BaseServidor db, LicenciasService licencias)
{
    public const string Cookie = "stat_edificio";
    public static readonly TimeSpan DuracionSesion = TimeSpan.FromHours(8);
    private const string Generico = "Usuario o contraseña incorrectos.";

    // Para que la respuesta tarde lo mismo exista o no el usuario.
    private static readonly Lazy<string> HuellaFicticia = new(() => Contrasenas.Hash(Tokens.Nuevo()));

    private sealed record Candidato(Guid EdificioId, string Edificio, Guid PuestoId, long Id, string Usuario, string Nombre,
        int Rol, bool Activo, bool DebeCambiar, string Hash);

    public async Task<(AdminEdificio Admin, string Token)> IniciarSesionAsync(string? usuario, string? clave, CancellationToken ct = default)
    {
        var user = TextKeys.Clean(usuario);
        if (user.Length is 0 or > 60 || string.IsNullOrEmpty(clave) || clave.Length > 200) throw new ValidationException(Generico);
        var llave = "edificio:" + user.ToLowerInvariant();

        await using var c = await db.AbrirAsync(ct);
        if (await BloqueadoAsync(c, llave, ct))
            throw new ValidationException("Demasiados intentos fallidos. Espera 5 minutos e intenta de nuevo.");

        var candidatos = await CandidatosAsync(c, user, ct);
        var acierto = candidatos.FirstOrDefault(x => Contrasenas.Verificar(clave, x.Hash));
        if (candidatos.Count == 0) Contrasenas.Verificar(clave, HuellaFicticia.Value);

        if (acierto is null || !acierto.Activo)
        {
            await FalloAsync(c, llave, ct);
            throw new ValidationException(Generico);
        }
        await LimpiarAsync(c, llave, ct);
        if (acierto.Rol != (int)Rol.Administrador)
            throw new ValidationException("El panel web es solo para administradores. Los vigilantes usan el programa de portería.");
        if (acierto.DebeCambiar)
            throw new ValidationException("Primero cambia tu contraseña en el programa de portería y espera un minuto a que se sincronice.");

        var token = Tokens.Nuevo();
        await using (var ins = new NpgsqlCommand(
            "INSERT INTO sesiones_edificio(token_hash, edificio_id, puesto_id, usuario_local, expira) VALUES ($1, $2, $3, $4, $5)", c))
        {
            ins.Parameters.AddWithValue(Tokens.Hash(token));
            ins.Parameters.AddWithValue(acierto.EdificioId);
            ins.Parameters.AddWithValue(acierto.PuestoId);
            ins.Parameters.AddWithValue(acierto.Id);
            ins.Parameters.AddWithValue(DateTime.UtcNow + DuracionSesion);
            await ins.ExecuteNonQueryAsync(ct);
        }
        await db.AuditarAsync(c, null, null, acierto.EdificioId, "Ingreso al panel web", acierto.Usuario, ct);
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
            SELECT s.edificio_id, e.nombre, s.puesto_id, s.usuario_local, d.datos
            FROM sesiones_edificio s
            JOIN edificios e ON e.id = s.edificio_id AND e.activo
            JOIN puestos p ON p.id = s.puesto_id AND p.activo
            JOIN licencias l ON l.id = p.licencia_id AND l.estado = 'activa' AND l.vence >= $2
            JOIN datos_edificio d ON d.puesto_id = s.puesto_id AND d.tabla = 'users' AND d.local_id = s.usuario_local AND NOT d.borrado
            WHERE s.token_hash = $1 AND s.expira > now()
            """, c);
        q.Parameters.AddWithValue(Tokens.Hash(token));
        q.Parameters.AddWithValue(licencias.Hoy());
        await using var r = await q.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        var u = Leer(r.GetGuid(0), r.GetString(1), r.GetGuid(2), r.GetInt64(3), r.GetString(4));
        if (u is null || !u.Activo || u.Rol != (int)Rol.Administrador) return null;
        return new AdminEdificio(u.EdificioId, u.Edificio, u.PuestoId, u.Id, u.Usuario, u.Nombre);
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
            LIMIT 20
            """, c);
        q.Parameters.AddWithValue(usuario);
        q.Parameters.AddWithValue(licencias.Hoy());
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

    private static async Task FalloAsync(NpgsqlConnection c, string llave, CancellationToken ct)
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
        cmd.Parameters.AddWithValue(Operadores.IntentosAntesDeBloquear);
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
