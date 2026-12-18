using System.Text.RegularExpressions;
using Npgsql;
using StatPorteria.Core.Common;
using StatPorteria.Core.Usuarios;
using StatPorteria.Server.Datos;
using StatPorteria.Server.Licencias;
using StatPorteria.Server.Seguridad;

namespace StatPorteria.Server.Cuentas;

/// <summary>Cuenta de un cliente (administradora, constructora o dueño) registrada desde la web.</summary>
public sealed record Cuenta(Guid Id, string Correo, string Nombre, string? Telefono, string? Empresa, string Estado, DateTime Creada,
    bool DebeCambiar = false);

/// <summary>Cuenta tal como la ve STAT en su panel, con cuántos edificios tiene.</summary>
public sealed record CuentaResumen(Guid Id, string Correo, string Nombre, string? Telefono, string? Empresa, string Estado,
    DateTime Creada, DateTime? Revisada, int Edificios);

public sealed record LicenciaCuenta(Guid Id, int Puestos, int PuestosActivos, DateOnly Vence, string Estado, DateTime? UltimoContacto,
    bool CodigoGuardado = false);

public sealed record EdificioCuenta(Guid Id, string Nombre, string? Direccion, IReadOnlyList<LicenciaCuenta> Licencias);

/// <summary>
/// Registro de clientes en la web. STAT revisa y aprueba cada cuenta una sola vez; después, cada edificio que la cuenta
/// crea recibe automáticamente una licencia de prueba (1 portería, 30 días). Ampliar o renovar lo hace STAT.
/// </summary>
public sealed partial class CuentasService(BaseServidor db, LicenciasService licencias)
{
    public const string Cookie = "stat_cuenta";
    public static readonly TimeSpan DuracionSesion = TimeSpan.FromHours(8);
    public const int DiasPrueba = 30;
    public const int MaximoEdificios = 20;
    public const int MaximoPendientes = 200;
    private const string Generico = "Correo o contraseña incorrectos.";

    /// <summary>Iteraciones del hash; las pruebas las bajan para ir más rápido.</summary>
    public int Iteraciones { get; init; } = Contrasenas.Iteraciones;

    private static readonly Lazy<string> HuellaFicticia = new(() => Contrasenas.Hash(Tokens.Nuevo()));

    [GeneratedRegex(@"^[^@\s]+@[^@\s]+\.[a-z]{2,}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FormatoCorreo();

    // ---------- Cliente ----------

    /// <summary>Crea la cuenta (queda pendiente de aprobación) e inicia sesión de una vez.</summary>
    public async Task<(Cuenta Cuenta, string Token)> RegistrarAsync(string? nombre, string? correo, string? telefono, string? empresa,
        string? clave, CancellationToken ct = default)
    {
        var n = Texto(nombre, "tu nombre", 3, 80, true)!;
        var co = Correo(correo);
        var te = Texto(telefono, "el teléfono", 7, 30, false);
        if (te is not null && !te.All(ch => char.IsAsciiDigit(ch) || ch is ' ' or '+' or '-' or '(' or ')'))
            throw new ValidationException("Revisa el teléfono: solo números, espacios, +, - y paréntesis.");
        var em = Texto(empresa, "la empresa", 2, 120, false);
        UsuariosService.ValidarContrasena(clave, Rol.Administrador);

        var id = Guid.NewGuid();
        await using var c = await db.AbrirAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        await using (var q = new NpgsqlCommand("SELECT count(*) FROM cuentas WHERE estado = 'pendiente'", c, tx))
            if ((long)(await q.ExecuteScalarAsync(ct))! >= MaximoPendientes)
                throw new ValidationException("En este momento no podemos recibir más registros. Comunícate con STAT.");
        try
        {
            await using var cmd = new NpgsqlCommand(
                "INSERT INTO cuentas(id, correo, nombre, telefono, empresa, pass_hash) VALUES ($1, $2, $3, $4, $5, $6)", c, tx);
            cmd.Parameters.AddWithValue(id);
            cmd.Parameters.AddWithValue(co);
            cmd.Parameters.AddWithValue(n);
            cmd.Parameters.AddWithValue((object?)te ?? DBNull.Value);
            cmd.Parameters.AddWithValue((object?)em ?? DBNull.Value);
            cmd.Parameters.AddWithValue(Contrasenas.Hash(clave!, Iteraciones));
            await cmd.ExecuteNonQueryAsync(ct);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new ValidationException("Ya existe una cuenta con ese correo. Inicia sesión.");
        }
        var token = await NuevaSesionAsync(c, tx, id, ct);
        await db.AuditarAsync(c, tx, null, null, "Cuenta registrada", co, ct);
        await tx.CommitAsync(ct);
        return ((await CuentaAsync(id, ct))!, token);
    }

    public async Task<(Cuenta Cuenta, string Token)> IniciarSesionAsync(string? correo, string? clave, CancellationToken ct = default)
    {
        await using var c = await db.AbrirAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        var (id, _) = await VerificarClaveAsync(c, tx, correo, clave, ct);
        var token = await NuevaSesionAsync(c, tx, id, ct);
        await tx.CommitAsync(ct);
        return ((await CuentaAsync(id, ct))!, token);
    }

    /// <summary>
    /// El dueño de la cuenta entra en el programa del PC o en el celular de uno de sus edificios con el correo y la
    /// clave de la web. Devuelve su nombre; falla si la clave no es correcta o el edificio no es de esa cuenta.
    /// </summary>
    public async Task<string> VerificarDuenoAsync(Guid edificioId, string? correo, string? clave, CancellationToken ct = default)
    {
        await using var c = await db.AbrirAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        var (id, estado) = await VerificarClaveAsync(c, tx, correo, clave, ct);
        await tx.CommitAsync(ct);
        var cuenta = (await CuentaAsync(id, ct))!;
        if (estado != "aprobada") throw new ValidationException("Tu cuenta aún no está aprobada por STAT.");
        if (cuenta.DebeCambiar) throw new ValidationException("Primero cambia la contraseña temporal de tu cuenta en la página web.");
        await using var q = new NpgsqlCommand("SELECT 1 FROM edificios WHERE id = $1 AND cuenta_id = $2 AND activo", c);
        q.Parameters.AddWithValue(edificioId);
        q.Parameters.AddWithValue(id);
        if (await q.ExecuteScalarAsync(ct) is null) throw new ValidationException("Este edificio no pertenece a esa cuenta.");
        return cuenta.Nombre;
    }

    /// <summary>Correo y clave de una cuenta, con bloqueo de 5 minutos tras varios intentos fallidos.</summary>
    private async Task<(Guid Id, string Estado)> VerificarClaveAsync(NpgsqlConnection c, NpgsqlTransaction tx, string? correo, string? clave,
        CancellationToken ct)
    {
        var co = TextKeys.Clean(correo).ToLowerInvariant();
        if (co.Length is 0 or > 160 || string.IsNullOrEmpty(clave) || clave.Length > 200) throw new ValidationException(Generico);

        Guid id; string hash, estado; int intentos; DateTime? bloqueado;
        await using (var q = new NpgsqlCommand(
            "SELECT id, pass_hash, estado, intentos, bloqueado_hasta FROM cuentas WHERE lower(correo) = $1 FOR UPDATE", c, tx))
        {
            q.Parameters.AddWithValue(co);
            await using var r = await q.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct))
            {
                await r.DisposeAsync();
                Contrasenas.Verificar(clave, HuellaFicticia.Value); // tiempo similar
                throw new ValidationException(Generico);
            }
            id = r.GetGuid(0); hash = r.GetString(1); estado = r.GetString(2);
            intentos = r.GetInt32(3); bloqueado = r.IsDBNull(4) ? null : r.GetDateTime(4);
        }

        var ahora = DateTime.UtcNow;
        if (bloqueado is { } hasta && hasta > ahora)
            throw new ValidationException("Demasiados intentos fallidos. Espera 5 minutos e intenta de nuevo.");
        if (!Contrasenas.Verificar(clave, hash))
        {
            intentos++;
            var bloquear = intentos >= Operadores.IntentosAntesDeBloquear;
            await using (var u = new NpgsqlCommand("UPDATE cuentas SET intentos = $1, bloqueado_hasta = $2 WHERE id = $3", c, tx))
            {
                u.Parameters.AddWithValue(bloquear ? 0 : intentos);
                u.Parameters.AddWithValue(bloquear ? ahora.Add(Operadores.TiempoBloqueo) : DBNull.Value);
                u.Parameters.AddWithValue(id);
                await u.ExecuteNonQueryAsync(ct);
            }
            await tx.CommitAsync(ct);
            throw new ValidationException(bloquear ? "Demasiados intentos fallidos. La cuenta queda bloqueada 5 minutos." : Generico);
        }
        if (estado == "rechazada")
            throw new ValidationException("Tu cuenta no fue aprobada. Comunícate con STAT.");

        await using (var u = new NpgsqlCommand("UPDATE cuentas SET intentos = 0, bloqueado_hasta = NULL WHERE id = $1", c, tx))
        {
            u.Parameters.AddWithValue(id);
            await u.ExecuteNonQueryAsync(ct);
        }
        return (id, estado);
    }

    public async Task<Cuenta?> DeTokenAsync(string? token, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 100) return null;
        await using var c = await db.AbrirAsync(ct);
        await using var q = new NpgsqlCommand(
            $"""
            SELECT {Columnas} FROM sesiones_cuenta s JOIN cuentas a ON a.id = s.cuenta_id
            WHERE s.token_hash = $1 AND s.expira > now() AND a.estado <> 'rechazada'
            """, c);
        q.Parameters.AddWithValue(Tokens.Hash(token));
        await using var r = await q.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? LeerCuenta(r) : null;
    }

    public async Task CerrarSesionAsync(string? token, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(token)) return;
        await using var c = await db.AbrirAsync(ct);
        await using var cmd = new NpgsqlCommand("DELETE FROM sesiones_cuenta WHERE token_hash = $1 OR expira < now()", c);
        cmd.Parameters.AddWithValue(Tokens.Hash(token));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Edificios de la cuenta con sus licencias.</summary>
    public async Task<IReadOnlyList<EdificioCuenta>> EdificiosAsync(Cuenta cuenta, CancellationToken ct = default)
    {
        await using var c = await db.AbrirAsync(ct);
        await using var q = new NpgsqlCommand(
            """
            SELECT e.id, e.nombre, e.contacto, l.id, l.puestos,
                   (SELECT count(*) FROM puestos p WHERE p.licencia_id = l.id AND p.activo AND p.tipo <> 'nube')::int,
                   l.vence, l.estado,
                   (SELECT max(p.ultimo_contacto) FROM puestos p WHERE p.licencia_id = l.id AND p.activo AND p.tipo <> 'nube'),
                   l.codigo_cifrado IS NOT NULL
            FROM edificios e LEFT JOIN licencias l ON l.edificio_id = e.id
            WHERE e.cuenta_id = $1 AND e.activo
            ORDER BY lower(e.nombre), e.id, l.vence DESC
            """, c);
        q.Parameters.AddWithValue(cuenta.Id);
        await using var r = await q.ExecuteReaderAsync(ct);
        var lista = new List<(Guid Id, string Nombre, string? Dir, List<LicenciaCuenta> Lic)>();
        while (await r.ReadAsync(ct))
        {
            var id = r.GetGuid(0);
            if (lista.Count == 0 || lista[^1].Id != id) lista.Add((id, r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), []));
            if (!r.IsDBNull(3))
                lista[^1].Lic.Add(new LicenciaCuenta(r.GetGuid(3), r.GetInt32(4), r.GetInt32(5), r.GetFieldValue<DateOnly>(6),
                    r.GetString(7), r.IsDBNull(8) ? null : r.GetDateTime(8), r.GetBoolean(9)));
        }
        return lista.Select(x => new EdificioCuenta(x.Id, x.Nombre, x.Dir, x.Lic)).ToList();
    }

    /// <summary>
    /// Crea un edificio. Solo el primero de cada correo recibe la licencia de prueba (1 portería, 30 días) y su código
    /// de activación; los demás quedan sin licencia hasta que STAT la cree (Codigo null).
    /// </summary>
    public async Task<(EdificioCuenta Edificio, string? Codigo)> CrearEdificioAsync(Cuenta cuenta, string? nombre, string? direccion,
        CancellationToken ct = default)
    {
        var n = Texto(nombre, "el nombre del edificio", 3, 120, true)!;
        var d = Texto(direccion, "la dirección", 0, 160, false);
        var codigo = Tokens.CodigoActivacion();
        var edificioId = Guid.NewGuid();
        var vence = licencias.Hoy().AddDays(DiasPrueba);

        await using var c = await db.AbrirAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        await using (var q = new NpgsqlCommand("SELECT estado FROM cuentas WHERE id = $1 FOR UPDATE", c, tx))
        {
            q.Parameters.AddWithValue(cuenta.Id);
            if (await q.ExecuteScalarAsync(ct) is not "aprobada")
                throw new ValidationException("Tu cuenta aún está en revisión. Cuando STAT la apruebe podrás crear tus edificios.");
        }
        await using (var q = new NpgsqlCommand("SELECT count(*) FROM edificios WHERE cuenta_id = $1 AND activo", c, tx))
        {
            q.Parameters.AddWithValue(cuenta.Id);
            if ((long)(await q.ExecuteScalarAsync(ct))! >= MaximoEdificios)
                throw new ValidationException($"Llegaste al máximo de {MaximoEdificios} edificios. Comunícate con STAT para ampliarlo.");
        }
        try
        {
            await using var cmd = new NpgsqlCommand(
                "INSERT INTO edificios(id, nombre, contacto, cuenta_id) VALUES ($1, $2, $3, $4)", c, tx);
            cmd.Parameters.AddWithValue(edificioId);
            cmd.Parameters.AddWithValue(n);
            cmd.Parameters.AddWithValue((object?)d ?? DBNull.Value);
            cmd.Parameters.AddWithValue(cuenta.Id);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new ValidationException("Ya tienes un edificio con ese nombre.");
        }
        await db.AuditarAsync(c, tx, null, edificioId, "Edificio creado por el cliente", $"{n} · {cuenta.Correo}", ct);

        // La prueba gratis es una sola vez por correo: no la recibe un segundo edificio de la cuenta, ni el correo que ya
        // la usó en una cuenta eliminada (también con variantes como nombre+1@ o puntos en Gmail).
        bool prueba;
        await using (var q = new NpgsqlCommand("SELECT count(*) FROM edificios WHERE cuenta_id = $1 AND id <> $2", c, tx))
        {
            q.Parameters.AddWithValue(cuenta.Id);
            q.Parameters.AddWithValue(edificioId);
            prueba = (long)(await q.ExecuteScalarAsync(ct))! == 0;
        }
        if (prueba)
        {
            // Se guarda la forma normalizada y la exacta (las cuentas anteriores a esta regla quedaron con la exacta).
            string[] formas = [.. new[] { CorreoPrueba(cuenta.Correo), cuenta.Correo.Trim().ToLowerInvariant() }.Distinct()];
            await using var u = new NpgsqlCommand(
                "INSERT INTO pruebas_usadas(correo) SELECT unnest($1::text[]) ON CONFLICT DO NOTHING", c, tx);
            u.Parameters.AddWithValue(formas);
            prueba = await u.ExecuteNonQueryAsync(ct) == formas.Length;
        }
        if (!prueba)
        {
            await tx.CommitAsync(ct);
            return ((await EdificiosAsync(cuenta, ct)).Single(e => e.Id == edificioId), null);
        }

        await using (var cmd = new NpgsqlCommand(
            "INSERT INTO licencias(id, edificio_id, puestos, vence, estado, codigo_hash, nota, codigo_cifrado) VALUES ($1, $2, 1, $3, 'activa', $4, $5, $6)", c, tx))
        {
            cmd.Parameters.AddWithValue(Guid.NewGuid());
            cmd.Parameters.AddWithValue(edificioId);
            cmd.Parameters.AddWithValue(vence);
            cmd.Parameters.AddWithValue(Tokens.Hash(Tokens.NormalizarCodigo(codigo)));
            cmd.Parameters.AddWithValue($"Prueba {DiasPrueba} días (registro web de {cuenta.Correo})");
            cmd.Parameters.AddWithValue(licencias.CifrarCodigo(codigo));
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await db.AuditarAsync(c, tx, null, edificioId, "Licencia de prueba", $"1 puesto, vence {vence:yyyy-MM-dd}", ct);
        await tx.CommitAsync(ct);
        return ((await EdificiosAsync(cuenta, ct)).Single(e => e.Id == edificioId), codigo);
    }

    /// <summary>
    /// Forma del correo con la que se recuerda la prueba gratis: sin mayúsculas, sin lo que va después de «+» y, en
    /// Gmail, sin puntos (nombre.apellido+1@gmail.com y nombreapellido@gmail.com son el mismo buzón).
    /// </summary>
    public static string CorreoPrueba(string correo)
    {
        var c = correo.Trim().ToLowerInvariant();
        var arroba = c.LastIndexOf('@');
        if (arroba <= 0) return c;
        var (local, dominio) = (c[..arroba], c[(arroba + 1)..]);
        var mas = local.IndexOf('+');
        if (mas > 0) local = local[..mas];
        if (dominio is "gmail.com" or "googlemail.com") { local = local.Replace(".", ""); dominio = "gmail.com"; }
        return local + "@" + dominio;
    }

    /// <summary>Código actual de una licencia de la cuenta; pide otra vez la contraseña y cuenta los intentos fallidos.</summary>
    public async Task<string> VerCodigoAsync(Cuenta cuenta, Guid licenciaId, string? clave, CancellationToken ct = default)
    {
        await using var c = await db.AbrirAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        string hash; int intentos; DateTime? bloqueado;
        await using (var q = new NpgsqlCommand("SELECT pass_hash, intentos, bloqueado_hasta FROM cuentas WHERE id = $1 FOR UPDATE", c, tx))
        {
            q.Parameters.AddWithValue(cuenta.Id);
            await using var r = await q.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) throw new ValidationException("La contraseña no es correcta.");
            hash = r.GetString(0); intentos = r.GetInt32(1); bloqueado = r.IsDBNull(2) ? null : r.GetDateTime(2);
        }
        var ahora = DateTime.UtcNow;
        if (bloqueado is { } hasta && hasta > ahora)
            throw new ValidationException("Demasiados intentos fallidos. Espera 5 minutos e intenta de nuevo.");
        var bien = Contrasenas.Verificar(clave ?? "", hash);
        var bloquear = !bien && intentos + 1 >= Operadores.IntentosAntesDeBloquear;
        await using (var u = new NpgsqlCommand("UPDATE cuentas SET intentos = $1, bloqueado_hasta = $2 WHERE id = $3", c, tx))
        {
            u.Parameters.AddWithValue(bien || bloquear ? 0 : intentos + 1);
            u.Parameters.AddWithValue(bloquear ? ahora.Add(Operadores.TiempoBloqueo) : DBNull.Value);
            u.Parameters.AddWithValue(cuenta.Id);
            await u.ExecuteNonQueryAsync(ct);
        }
        if (!bien)
        {
            await tx.CommitAsync(ct);
            throw new ValidationException(bloquear ? "Demasiados intentos fallidos. La cuenta queda bloqueada 5 minutos." : "La contraseña no es correcta.");
        }

        Guid edificio; byte[]? blob;
        await using (var q = new NpgsqlCommand(
            """
            SELECT l.edificio_id, l.codigo_cifrado FROM licencias l JOIN edificios e ON e.id = l.edificio_id
            JOIN cuentas a ON a.id = e.cuenta_id AND a.estado = 'aprobada'
            WHERE l.id = $1 AND e.cuenta_id = $2 AND e.activo
            """, c, tx))
        {
            q.Parameters.AddWithValue(licenciaId);
            q.Parameters.AddWithValue(cuenta.Id);
            await using var r = await q.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) throw new ValidationException("Esa licencia no es de tu cuenta.");
            edificio = r.GetGuid(0);
            blob = r.IsDBNull(1) ? null : (byte[])r[1];
        }
        if (blob is null) { await tx.CommitAsync(ct); throw new ValidationException(LicenciasService.SinCodigoGuardado); }
        await db.AuditarAsync(c, tx, null, edificio, "Código de activación consultado por el cliente", cuenta.Correo, ct);
        await tx.CommitAsync(ct);
        return licencias.DescifrarCodigo(blob);
    }

    /// <summary>Código de activación nuevo para una licencia de la cuenta (el anterior deja de servir).</summary>
    public async Task<string> NuevoCodigoAsync(Cuenta cuenta, Guid licenciaId, CancellationToken ct = default)
    {
        var codigo = Tokens.CodigoActivacion();
        await using var c = await db.AbrirAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        Guid edificio;
        await using (var q = new NpgsqlCommand(
            """
            SELECT l.edificio_id FROM licencias l JOIN edificios e ON e.id = l.edificio_id
            JOIN cuentas a ON a.id = e.cuenta_id AND a.estado = 'aprobada'
            WHERE l.id = $1 AND e.cuenta_id = $2 AND e.activo
            FOR UPDATE OF l
            """, c, tx))
        {
            q.Parameters.AddWithValue(licenciaId);
            q.Parameters.AddWithValue(cuenta.Id);
            edificio = await q.ExecuteScalarAsync(ct) as Guid? ?? throw new ValidationException("Esa licencia no es de tu cuenta.");
        }
        await using (var u = new NpgsqlCommand(
            "UPDATE licencias SET codigo_hash = $2, codigo_cifrado = $3, actualizada = now() WHERE id = $1", c, tx))
        {
            u.Parameters.AddWithValue(licenciaId);
            u.Parameters.AddWithValue(Tokens.Hash(Tokens.NormalizarCodigo(codigo)));
            u.Parameters.AddWithValue(licencias.CifrarCodigo(codigo));
            await u.ExecuteNonQueryAsync(ct);
        }
        await db.AuditarAsync(c, tx, null, edificio, "Código de activación renovado por el cliente", cuenta.Correo, ct);
        await tx.CommitAsync(ct);
        return codigo;
    }

    // ---------- STAT ----------

    /// <summary>Todas las cuentas; las pendientes primero.</summary>
    public async Task<IReadOnlyList<CuentaResumen>> ListarAsync(CancellationToken ct = default)
    {
        await using var c = await db.AbrirAsync(ct);
        await using var q = new NpgsqlCommand(
            """
            SELECT a.id, a.correo, a.nombre, a.telefono, a.empresa, a.estado, a.creada, a.revisada,
                   (SELECT count(*) FROM edificios e WHERE e.cuenta_id = a.id AND e.activo)::int
            FROM cuentas a
            ORDER BY (a.estado = 'pendiente') DESC, a.creada DESC
            LIMIT 500
            """, c);
        await using var r = await q.ExecuteReaderAsync(ct);
        var lista = new List<CuentaResumen>();
        while (await r.ReadAsync(ct))
            lista.Add(new CuentaResumen(r.GetGuid(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3),
                r.IsDBNull(4) ? null : r.GetString(4), r.GetString(5), r.GetDateTime(6), r.IsDBNull(7) ? null : r.GetDateTime(7),
                r.GetInt32(8)));
        return lista;
    }

    /// <summary>STAT aprueba o rechaza la cuenta. Al rechazarla se cierran sus sesiones.</summary>
    public async Task RevisarAsync(Operador actor, Guid id, bool aprobar, CancellationToken ct = default)
    {
        await using var c = await db.AbrirAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        string correo;
        await using (var u = new NpgsqlCommand(
            "UPDATE cuentas SET estado = $2, revisada = now() WHERE id = $1 RETURNING correo", c, tx))
        {
            u.Parameters.AddWithValue(id);
            u.Parameters.AddWithValue(aprobar ? "aprobada" : "rechazada");
            correo = await u.ExecuteScalarAsync(ct) as string ?? throw new ValidationException("La cuenta ya no existe.");
        }
        if (!aprobar)
        {
            await using var d = new NpgsqlCommand("DELETE FROM sesiones_cuenta WHERE cuenta_id = $1", c, tx);
            d.Parameters.AddWithValue(id);
            await d.ExecuteNonQueryAsync(ct);
        }
        await db.AuditarAsync(c, tx, actor.Id, null, aprobar ? "Cuenta aprobada" : "Cuenta rechazada", correo, ct);
        await tx.CommitAsync(ct);
    }

    /// <summary>STAT da una contraseña temporal: se desbloquea la cuenta, se cierran sus sesiones y al entrar debe cambiarla.</summary>
    public async Task RestablecerClaveAsync(Operador actor, Guid id, string? temporal, CancellationToken ct = default)
    {
        UsuariosService.ValidarContrasena(temporal, Rol.Administrador);
        await using var c = await db.AbrirAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        string correo;
        await using (var u = new NpgsqlCommand(
            "UPDATE cuentas SET pass_hash = $2, debe_cambiar = true, intentos = 0, bloqueado_hasta = NULL WHERE id = $1 RETURNING correo", c, tx))
        {
            u.Parameters.AddWithValue(id);
            u.Parameters.AddWithValue(Contrasenas.Hash(temporal!, Iteraciones));
            correo = await u.ExecuteScalarAsync(ct) as string ?? throw new ValidationException("La cuenta ya no existe.");
        }
        await using (var d = new NpgsqlCommand("DELETE FROM sesiones_cuenta WHERE cuenta_id = $1", c, tx))
        {
            d.Parameters.AddWithValue(id);
            await d.ExecuteNonQueryAsync(ct);
        }
        await db.AuditarAsync(c, tx, actor.Id, null, "Contraseña temporal de cuenta", correo, ct);
        await tx.CommitAsync(ct);
    }

    /// <summary>
    /// Elimina la cuenta y sus sesiones. Sus edificios, licencias y datos NO se borran: quedan en el panel de STAT sin
    /// dueño (para no dejar porterías sin licencia por un clic).
    /// </summary>
    public async Task<int> EliminarAsync(Operador actor, Guid id, CancellationToken ct = default)
    {
        await using var c = await db.AbrirAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        int edificios;
        try
        {
            await using (var u = new NpgsqlCommand("UPDATE edificios SET cuenta_id = NULL, actualizado = now() WHERE cuenta_id = $1", c, tx))
            {
                u.Parameters.AddWithValue(id);
                edificios = await u.ExecuteNonQueryAsync(ct);
            }
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new ValidationException("Un edificio de esta cuenta tiene el mismo nombre que otro edificio sin dueño. Cámbiale el nombre primero.");
        }
        string correo;
        await using (var d = new NpgsqlCommand("DELETE FROM cuentas WHERE id = $1 RETURNING correo", c, tx))
        {
            d.Parameters.AddWithValue(id);
            correo = await d.ExecuteScalarAsync(ct) as string ?? throw new ValidationException("La cuenta ya no existe.");
        }
        await db.AuditarAsync(c, tx, actor.Id, null, "Cuenta eliminada", edificios > 0 ? $"{correo} · {edificios} edificio(s) quedan sin dueño" : correo, ct);
        await tx.CommitAsync(ct);
        return edificios;
    }

    /// <summary>El cliente cambia su contraseña (obligatorio después de una temporal).</summary>
    public async Task CambiarClaveAsync(Cuenta cuenta, string? actual, string? nueva, string tokenActual, CancellationToken ct = default)
    {
        await using var c = await db.AbrirAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        string hash;
        await using (var q = new NpgsqlCommand("SELECT pass_hash FROM cuentas WHERE id = $1 FOR UPDATE", c, tx))
        {
            q.Parameters.AddWithValue(cuenta.Id);
            hash = (string)(await q.ExecuteScalarAsync(ct))!;
        }
        if (!Contrasenas.Verificar(actual ?? "", hash)) throw new ValidationException("La contraseña actual no es correcta.");
        UsuariosService.ValidarContrasena(nueva, Rol.Administrador);
        if (nueva == actual) throw new ValidationException("La nueva contraseña debe ser distinta de la actual.");
        await using (var u = new NpgsqlCommand("UPDATE cuentas SET pass_hash = $2, debe_cambiar = false WHERE id = $1", c, tx))
        {
            u.Parameters.AddWithValue(cuenta.Id);
            u.Parameters.AddWithValue(Contrasenas.Hash(nueva!, Iteraciones));
            await u.ExecuteNonQueryAsync(ct);
        }
        // Se cierran las demás sesiones de la cuenta.
        await using (var d = new NpgsqlCommand("DELETE FROM sesiones_cuenta WHERE cuenta_id = $1 AND token_hash <> $2", c, tx))
        {
            d.Parameters.AddWithValue(cuenta.Id);
            d.Parameters.AddWithValue(Tokens.Hash(tokenActual));
            await d.ExecuteNonQueryAsync(ct);
        }
        await db.AuditarAsync(c, tx, null, null, "Cuenta cambió su contraseña", cuenta.Correo, ct);
        await tx.CommitAsync(ct);
    }

    // ---------- Internos ----------

    private const string Columnas = "a.id, a.correo, a.nombre, a.telefono, a.empresa, a.estado, a.creada, a.debe_cambiar";

    private static Cuenta LeerCuenta(NpgsqlDataReader r) =>
        new(r.GetGuid(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3),
            r.IsDBNull(4) ? null : r.GetString(4), r.GetString(5), r.GetDateTime(6), r.GetBoolean(7));

    private async Task<Cuenta?> CuentaAsync(Guid id, CancellationToken ct)
    {
        await using var c = await db.AbrirAsync(ct);
        await using var q = new NpgsqlCommand($"SELECT {Columnas} FROM cuentas a WHERE a.id = $1", c);
        q.Parameters.AddWithValue(id);
        await using var r = await q.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? LeerCuenta(r) : null;
    }

    private static async Task<string> NuevaSesionAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid cuenta, CancellationToken ct)
    {
        await using (var limpiar = new NpgsqlCommand("DELETE FROM sesiones_cuenta WHERE expira < now()", c, tx))
            await limpiar.ExecuteNonQueryAsync(ct);
        var token = Tokens.Nuevo();
        await using var s = new NpgsqlCommand("INSERT INTO sesiones_cuenta(token_hash, cuenta_id, expira) VALUES ($1, $2, $3)", c, tx);
        s.Parameters.AddWithValue(Tokens.Hash(token));
        s.Parameters.AddWithValue(cuenta);
        s.Parameters.AddWithValue(DateTime.UtcNow + DuracionSesion);
        await s.ExecuteNonQueryAsync(ct);
        return token;
    }

    private static string Correo(string? correo)
    {
        var co = TextKeys.Clean(correo).ToLowerInvariant();
        if (co.Length is 0) throw new ValidationException("Escribe tu correo.");
        if (co.Length > 160 || !FormatoCorreo().IsMatch(co)) throw new ValidationException("Revisa el correo: no parece válido.");
        return co;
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
}
