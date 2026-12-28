using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using StatPorteria.Core.Common;
using StatPorteria.Core.Datos;

namespace StatPorteria.Core.Usuarios;

/// <summary>Inicio de sesión, cuentas de usuario y registro de auditoría.</summary>
public sealed partial class UsuariosService(BaseDeDatos db)
{
    public const int MinContrasenaAdministrador = 8;
    public const int MinContrasenaVigilante = 6;
    public const int IntentosAntesDeBloquear = 5;
    public static readonly TimeSpan TiempoBloqueo = TimeSpan.FromMinutes(5);

    /// <summary>Iteraciones del hash; las pruebas pueden bajarlas para ir más rápido.</summary>
    public int Iteraciones { get; init; } = Contrasenas.Iteraciones;

    public bool HayUsuarios()
    {
        using var c = db.Abrir();
        return Convert.ToInt64(Sql.Scalar(c, null, "SELECT COUNT(*) FROM users")) > 0;
    }

    /// <summary>Solo funciona cuando aún no existe ningún usuario (primer uso).</summary>
    public Usuario CrearPrimerAdministrador(string? usuario, string? nombre, string? contrasena)
    {
        using var c = db.Abrir();
        using var tx = c.BeginTransaction();
        if (Convert.ToInt64(Sql.Scalar(c, tx, "SELECT COUNT(*) FROM users")) > 0)
            throw new ValidationException("Ya existe un administrador. Inicia sesión.");
        var id = Insertar(c, tx, usuario, nombre, Rol.Administrador, contrasena, debeCambiar: false);
        Auditar(c, tx, id, "Primer administrador creado", null);
        tx.Commit();
        return Leer(c, null, id)!.Usuario;
    }

    public Usuario IniciarSesion(string? usuario, string? contrasena)
    {
        const string Generico = "Usuario o contraseña incorrectos.";
        var nombre = TextKeys.Clean(usuario).ToLowerInvariant(); // los usuarios se guardan en minúsculas
        using var c = db.Abrir();
        using var tx = c.BeginTransaction();
        var fila = LeerPorNombre(c, tx, nombre);
        if (fila is null)
        {
            Contrasenas.Verificar(contrasena ?? "", Contrasenas.Ficticia(Iteraciones)); // tiempo similar
            Auditar(c, tx, null, "Ingreso fallido", "Usuario inexistente");
            tx.Commit();
            throw new ValidationException(Generico);
        }

        var ahora = DateTime.UtcNow;
        if (fila.Cuenta.BloqueadoHasta is { } hasta && hasta > ahora)
        {
            tx.Commit();
            throw new ValidationException($"Usuario bloqueado por intentos fallidos. Intenta de nuevo en {Math.Ceiling((hasta - ahora).TotalMinutes)} minuto(s) o pide a un administrador que restablezca la contraseña.");
        }
        if (!fila.Cuenta.Activo || !Contrasenas.Verificar(contrasena ?? "", fila.Hash))
        {
            var intentos = fila.Intentos + 1;
            var bloquear = intentos >= IntentosAntesDeBloquear;
            Sql.Exec(c, tx, "UPDATE users SET failed_attempts = $f, locked_until = $l WHERE id = $id",
                ("$f", bloquear ? 0 : intentos), ("$l", bloquear ? ahora.Add(TiempoBloqueo).ToString("O") : null), ("$id", fila.Cuenta.Id));
            Auditar(c, tx, fila.Cuenta.Id, bloquear ? "Usuario bloqueado" : "Ingreso fallido", null);
            tx.Commit();
            throw new ValidationException(bloquear
                ? $"Demasiados intentos fallidos. El usuario queda bloqueado {TiempoBloqueo.TotalMinutes:0} minutos."
                : Generico);
        }

        Sql.Exec(c, tx, "UPDATE users SET failed_attempts = 0, locked_until = NULL, last_login = $now WHERE id = $id",
            ("$now", ahora.ToString("O")), ("$id", fila.Cuenta.Id));
        Auditar(c, tx, fila.Cuenta.Id, "Inicio de sesión", null);
        tx.Commit();
        return fila.Usuario;
    }

    /// <summary>
    /// El dueño de la cuenta de cliente (correo) entra con la misma clave de la web. Después de que el servidor confirma
    /// el correo y la clave, se crea o se pone al día su usuario administrador local (aunque lo hubieran eliminado o
    /// desactivado), para que la próxima vez entre también sin internet. Así nunca se queda por fuera de su edificio.
    /// </summary>
    public Usuario AsegurarDuenoCuenta(string? correo, string? nombre, string? contrasena)
    {
        var user = TextKeys.Clean(correo).ToLowerInvariant();
        if (!CorreoPattern().IsMatch(user)) throw new ValidationException("Escribe el correo de la cuenta.");
        if (string.IsNullOrEmpty(contrasena) || contrasena.Length > 200) throw new ValidationException("Escribe la contraseña.");
        var limpio = TextKeys.Clean(nombre);
        if (limpio.Length is < 3 or > 80 || !limpio.Any(char.IsLetter)) limpio = "Administrador de la cuenta";
        var now = BaseDeDatos.Ahora();
        using var c = db.Abrir();
        // Si la clave no cambió se conserva su huella: una huella nueva cerraría las sesiones web abiertas.
        var hash = Sql.Scalar(c, null, "SELECT pass_hash FROM users WHERE username = $u", ("$u", user)) is string actual
            && Contrasenas.Verificar(contrasena, actual) ? actual : Contrasenas.Hash(contrasena, Iteraciones);
        using var tx = c.BeginTransaction();
        long id;
        if (Sql.Scalar(c, tx, "SELECT id FROM users WHERE username = $u", ("$u", user)) is long existente)
        {
            id = existente;
            Sql.Exec(c, tx,
                """
                UPDATE users SET full_name = $n, role = $r, pass_hash = $h, must_change = 0, active = 1, deleted = 0,
                                 failed_attempts = 0, locked_until = NULL, last_login = $now, updated_at = $now
                WHERE id = $id
                """,
                ("$n", limpio), ("$r", (int)Rol.Administrador), ("$h", hash), ("$now", now), ("$id", id));
        }
        else
        {
            id = (long)Sql.Scalar(c, tx,
                """
                INSERT INTO users(username, full_name, role, pass_hash, must_change, last_login, created_at, updated_at)
                VALUES ($u, $n, $r, $h, 0, $now, $now, $now) RETURNING id
                """,
                ("$u", user), ("$n", limpio), ("$r", (int)Rol.Administrador), ("$h", hash), ("$now", now))!;
        }
        Auditar(c, tx, id, "Inicio de sesión con la cuenta", user);
        tx.Commit();
        return Leer(c, null, id)!.Usuario;
    }

    /// <summary>Hay un usuario con ese nombre (activo o no) en este PC.</summary>
    public bool Existe(string? usuario)
    {
        using var c = db.Abrir();
        return Sql.Scalar(c, null, "SELECT 1 FROM users WHERE username = $u AND deleted = 0",
            ("$u", TextKeys.Clean(usuario).ToLowerInvariant())) is not null;
    }

    /// <summary>Lo escrito parece el correo de una cuenta de cliente (no un usuario del programa).</summary>
    public static bool EsCorreo(string? texto) => TextKeys.Clean(texto).Contains('@');

    public bool DebeCambiarContrasena(Usuario u)
    {
        using var c = db.Abrir();
        return Leer(c, null, u.Id)?.Cuenta.DebeCambiarContrasena ?? false;
    }

    public IReadOnlyList<CuentaUsuario> Listar(Usuario actor)
    {
        actor.ExigirAdministrador();
        using var c = db.Abrir();
        using var cmd = Sql.Command(c, null, Select + " WHERE deleted = 0 ORDER BY active DESC, role, username");
        using var r = cmd.ExecuteReader();
        var list = new List<CuentaUsuario>();
        while (r.Read()) list.Add(LeerFila(r).Cuenta);
        return list;
    }

    /// <summary>El administrador crea una cuenta. El usuario debe cambiar la contraseña al primer ingreso.</summary>
    public CuentaUsuario Crear(Usuario actor, string? usuario, string? nombre, Rol rol, string? contrasenaTemporal)
    {
        actor.ExigirAdministrador();
        using var c = db.Abrir();
        using var tx = c.BeginTransaction();
        var id = Insertar(c, tx, usuario, nombre, rol, contrasenaTemporal, debeCambiar: true);
        Auditar(c, tx, actor.Id, "Usuario creado", $"{TextKeys.Clean(usuario)} ({rol})");
        tx.Commit();
        return Leer(c, null, id)!.Cuenta;
    }

    public void CambiarRolYNombre(Usuario actor, long id, string? nombre, Rol rol)
    {
        actor.ExigirAdministrador();
        var limpio = ValidarNombre(nombre);
        if (!Enum.IsDefined(rol)) throw new ValidationException("Elige un rol.");
        using var c = db.Abrir();
        using var tx = c.BeginTransaction();
        var fila = Leer(c, tx, id) ?? throw new ValidationException("El usuario ya no existe.");
        if (fila.Cuenta.Rol == Rol.Administrador && rol != Rol.Administrador)
            ExigirOtroAdministradorActivo(c, tx, id);
        Sql.Exec(c, tx, "UPDATE users SET full_name = $n, role = $r, updated_at = $now WHERE id = $id",
            ("$n", limpio), ("$r", (int)rol), ("$now", BaseDeDatos.Ahora()), ("$id", id));
        Auditar(c, tx, actor.Id, "Usuario editado", $"{fila.Cuenta.NombreUsuario} ({rol})");
        tx.Commit();
    }

    /// <summary>El administrador asigna una contraseña temporal; el usuario la cambia al entrar. Desbloquea la cuenta.</summary>
    public void RestablecerContrasena(Usuario actor, long id, string? temporal)
    {
        actor.ExigirAdministrador();
        using var c = db.Abrir();
        using var tx = c.BeginTransaction();
        var fila = Leer(c, tx, id) ?? throw new ValidationException("El usuario ya no existe.");
        ValidarContrasena(temporal, fila.Cuenta.Rol);
        Sql.Exec(c, tx,
            "UPDATE users SET pass_hash = $h, must_change = 1, failed_attempts = 0, locked_until = NULL, updated_at = $now WHERE id = $id",
            ("$h", Contrasenas.Hash(temporal!, Iteraciones)), ("$now", BaseDeDatos.Ahora()), ("$id", id));
        Auditar(c, tx, actor.Id, "Contraseña restablecida", fila.Cuenta.NombreUsuario);
        tx.Commit();
    }

    /// <summary>Cada usuario cambia su propia contraseña conociendo la actual.</summary>
    public void CambiarMiContrasena(Usuario actor, string? actual, string? nueva)
    {
        using var c = db.Abrir();
        using var tx = c.BeginTransaction();
        var fila = Leer(c, tx, actor.Id) ?? throw new ValidationException("El usuario ya no existe.");
        if (!Contrasenas.Verificar(actual ?? "", fila.Hash))
            throw new ValidationException("La contraseña actual no es correcta.");
        ValidarContrasena(nueva, fila.Cuenta.Rol);
        if (nueva == actual) throw new ValidationException("La nueva contraseña debe ser distinta de la actual.");
        Sql.Exec(c, tx, "UPDATE users SET pass_hash = $h, must_change = 0, updated_at = $now WHERE id = $id",
            ("$h", Contrasenas.Hash(nueva!, Iteraciones)), ("$now", BaseDeDatos.Ahora()), ("$id", actor.Id));
        Auditar(c, tx, actor.Id, "Contraseña cambiada", null);
        tx.Commit();
    }

    public void Desactivar(Usuario actor, long id)
    {
        actor.ExigirAdministrador();
        if (id == actor.Id) throw new ValidationException("No puedes desactivar tu propio usuario.");
        using var c = db.Abrir();
        using var tx = c.BeginTransaction();
        var fila = Leer(c, tx, id) ?? throw new ValidationException("El usuario ya no existe.");
        if (fila.Cuenta.Rol == Rol.Administrador) ExigirOtroAdministradorActivo(c, tx, id);
        Sql.Exec(c, tx, "UPDATE users SET active = 0, updated_at = $now WHERE id = $id",
            ("$now", BaseDeDatos.Ahora()), ("$id", id));
        Auditar(c, tx, actor.Id, "Usuario desactivado", fila.Cuenta.NombreUsuario);
        tx.Commit();
    }

    /// <summary>
    /// Elimina el usuario. Si ya registró visitas, paquetes o avisos, se conserva para no perder quién hizo cada
    /// registro, pero queda desactivado, fuera de la lista y su nombre de usuario queda libre. Devuelve true si se borró.
    /// </summary>
    public bool Eliminar(Usuario actor, long id)
    {
        actor.ExigirAdministrador();
        if (id == actor.Id) throw new ValidationException("No puedes eliminar tu propio usuario.");
        using var c = db.Abrir();
        using var tx = c.BeginTransaction();
        var fila = Leer(c, tx, id) ?? throw new ValidationException("El usuario ya no existe.");
        if (fila.Cuenta.Rol == Rol.Administrador && fila.Cuenta.Activo) ExigirOtroAdministradorActivo(c, tx, id);
        var nombre = fila.Cuenta.NombreUsuario;
        var historial = Convert.ToInt64(Sql.Scalar(c, tx,
            """
            SELECT (SELECT count(*) FROM visits WHERE created_by = $id OR exited_by = $id)
                 + (SELECT count(*) FROM parcels WHERE received_by = $id OR delivered_by = $id)
                 + (SELECT count(*) FROM parcel_notices WHERE user_id = $id) + (SELECT count(*) FROM blocked_hits WHERE user_id = $id)
            """, ("$id", id)));
        if (historial == 0)
        {
            // La bitácora conserva el nombre en el detalle.
            Sql.Exec(c, tx, "UPDATE audit_log SET detail = trim(coalesce(detail, '') || ' [' || $n || ']'), user_id = NULL WHERE user_id = $id",
                ("$n", nombre), ("$id", id));
            Sql.Exec(c, tx, "DELETE FROM users WHERE id = $id", ("$id", id));
        }
        else
        {
            var uid = Sql.Scalar(c, tx, "SELECT coalesce(uid, '') FROM users WHERE id = $id", ("$id", id)) as string ?? "";
            Sql.Exec(c, tx,
                "UPDATE users SET active = 0, deleted = 1, username = $u, updated_at = $now WHERE id = $id",
                ("$u", $"{nombre}~{(uid.Length >= 6 ? uid[..6] : id.ToString())}"), ("$now", BaseDeDatos.Ahora()), ("$id", id));
        }
        Auditar(c, tx, actor.Id, historial == 0 ? "Usuario eliminado" : "Usuario eliminado (se conserva su historial)", nombre);
        tx.Commit();
        return historial == 0;
    }

    public void Reactivar(Usuario actor, long id)
    {
        actor.ExigirAdministrador();
        using var c = db.Abrir();
        using var tx = c.BeginTransaction();
        var fila = Leer(c, tx, id) ?? throw new ValidationException("El usuario ya no existe.");
        Sql.Exec(c, tx, "UPDATE users SET active = 1, failed_attempts = 0, locked_until = NULL, updated_at = $now WHERE id = $id",
            ("$now", BaseDeDatos.Ahora()), ("$id", id));
        Auditar(c, tx, actor.Id, "Usuario reactivado", fila.Cuenta.NombreUsuario);
        tx.Commit();
    }

    /// <summary>Registra una acción importante (exportar, copias, restaurar, cerrar sesión...).</summary>
    public void Auditar(Usuario? actor, string accion, string? detalle = null)
    {
        using var c = db.Abrir();
        Auditar(c, null, actor?.Id, accion, detalle);
    }

    public IReadOnlyList<(DateTime Fecha, string Usuario, string Accion, string? Detalle)> Auditoria(Usuario actor, int limite = 500)
    {
        actor.ExigirAdministrador();
        using var c = db.Abrir();
        using var cmd = Sql.Command(c, null,
            """
            SELECT a.at, COALESCE(u.username, ''), a.action, a.detail
            FROM audit_log a LEFT JOIN users u ON u.id = a.user_id
            ORDER BY a.id DESC LIMIT $l
            """, ("$l", limite));
        using var r = cmd.ExecuteReader();
        var list = new List<(DateTime, string, string, string?)>();
        while (r.Read()) list.Add((Sql.Utc(r.GetString(0)).ToLocalTime(), r.GetString(1), r.GetString(2), r.NullableString(3)));
        return list;
    }

    // ---------- Internos ----------

    internal static void Auditar(SqliteConnection c, SqliteTransaction? tx, long? userId, string accion, string? detalle) =>
        Sql.Exec(c, tx, "INSERT INTO audit_log(user_id, action, detail, at) VALUES ($u, $a, $d, $now)",
            ("$u", userId), ("$a", accion), ("$d", detalle), ("$now", BaseDeDatos.Ahora()));

    private long Insertar(SqliteConnection c, SqliteTransaction tx, string? usuario, string? nombre, Rol rol,
        string? contrasena, bool debeCambiar)
    {
        var user = TextKeys.Clean(usuario).ToLowerInvariant();
        if (!UserPattern().IsMatch(user))
            throw new ValidationException("El usuario debe tener de 3 a 30 caracteres: letras sin tildes, números, punto, guion o guion bajo.");
        var limpio = ValidarNombre(nombre);
        if (!Enum.IsDefined(rol)) throw new ValidationException("Elige un rol.");
        ValidarContrasena(contrasena, rol);
        if (Sql.Scalar(c, tx, "SELECT id FROM users WHERE username = $u", ("$u", user)) is not null)
            throw new ValidationException("Ya existe un usuario con ese nombre.");
        var now = BaseDeDatos.Ahora();
        return (long)Sql.Scalar(c, tx,
            """
            INSERT INTO users(username, full_name, role, pass_hash, must_change, created_at, updated_at)
            VALUES ($u, $n, $r, $h, $m, $now, $now) RETURNING id
            """,
            ("$u", user), ("$n", limpio), ("$r", (int)rol), ("$h", Contrasenas.Hash(contrasena!, Iteraciones)),
            ("$m", debeCambiar), ("$now", now))!;
    }

    private static string ValidarNombre(string? nombre)
    {
        var limpio = TextKeys.Clean(nombre);
        if (limpio.Length is < 3 or > 80 || !limpio.Any(char.IsLetter) || limpio.Any(char.IsControl))
            throw new ValidationException("Escribe el nombre completo de la persona (3 a 80 caracteres).");
        return limpio;
    }

    public static void ValidarContrasena(string? contrasena, Rol rol)
    {
        var min = rol == Rol.Administrador ? MinContrasenaAdministrador : MinContrasenaVigilante;
        if (string.IsNullOrEmpty(contrasena) || contrasena.Length < min)
            throw new ValidationException($"La contraseña debe tener al menos {min} caracteres.");
        if (contrasena.Length > 128)
            throw new ValidationException("La contraseña es demasiado larga (máximo 128 caracteres).");
        if (contrasena.Distinct().Count() < 3)
            throw new ValidationException("La contraseña es demasiado simple. Usa una combinación de caracteres distintos.");
    }

    private static void ExigirOtroAdministradorActivo(SqliteConnection c, SqliteTransaction tx, long exceptoId)
    {
        var otros = Convert.ToInt64(Sql.Scalar(c, tx,
            "SELECT COUNT(*) FROM users WHERE role = 1 AND active = 1 AND id <> $id", ("$id", exceptoId)));
        if (otros == 0) throw new ValidationException("Debe quedar al menos un administrador activo.");
    }

    private sealed record Fila(CuentaUsuario Cuenta, string Hash, int Intentos)
    {
        public Usuario Usuario => new(Cuenta.Id, Cuenta.NombreUsuario, Cuenta.Nombre, Cuenta.Rol);
    }

    private const string Select =
        "SELECT id, username, full_name, role, active, must_change, last_login, locked_until, pass_hash, failed_attempts FROM users";

    private static Fila? Leer(SqliteConnection c, SqliteTransaction? tx, long id)
    {
        using var cmd = Sql.Command(c, tx, Select + " WHERE id = $id", ("$id", id));
        using var r = cmd.ExecuteReader();
        return r.Read() ? LeerFila(r) : null;
    }

    private static Fila? LeerPorNombre(SqliteConnection c, SqliteTransaction? tx, string username)
    {
        using var cmd = Sql.Command(c, tx, Select + " WHERE username = $u", ("$u", username));
        using var r = cmd.ExecuteReader();
        return r.Read() ? LeerFila(r) : null;
    }

    private static Fila LeerFila(SqliteDataReader r) => new(
        new CuentaUsuario
        {
            Id = r.GetInt64(0),
            NombreUsuario = r.GetString(1),
            Nombre = r.GetString(2),
            Rol = (Rol)r.GetInt32(3),
            Activo = r.GetBoolean(4),
            DebeCambiarContrasena = r.GetBoolean(5),
            UltimoIngreso = r.IsDBNull(6) ? null : Sql.Utc(r.GetString(6)).ToLocalTime(),
            BloqueadoHasta = r.IsDBNull(7) ? null : Sql.Utc(r.GetString(7)),
        },
        r.GetString(8),
        r.GetInt32(9));

    [GeneratedRegex(@"\A[a-z0-9._-]{3,30}\z")]
    private static partial Regex UserPattern();

    [GeneratedRegex(@"\A[^@\s]{1,64}@[^@\s]{1,120}\.[a-z0-9-]{2,}\z")]
    private static partial Regex CorreoPattern();
}
