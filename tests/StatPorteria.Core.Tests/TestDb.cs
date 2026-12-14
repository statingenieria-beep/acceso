using StatPorteria.Core.Datos;
using StatPorteria.Core.Usuarios;

namespace StatPorteria.Core.Tests;

public sealed class TestDb : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "stat-tests-" + Guid.NewGuid().ToString("N"));

    public TestDb()
    {
        Directory.CreateDirectory(_dir);
        Db = new BaseDeDatos(Path.Combine(_dir, "porteria.db"), Clave);
        Usuarios = new UsuariosService(Db) { Iteraciones = 10_000 };
        Admin = Usuarios.CrearPrimerAdministrador("admin", "Administrador Pruebas", "Clave-Admin-1");
        var cuenta = Usuarios.Crear(Admin, "vigilante", "Vigilante Pruebas", Rol.Vigilante, "temporal1");
        Vigilante = new Usuario(cuenta.Id, cuenta.NombreUsuario, cuenta.Nombre, cuenta.Rol);
    }

    public UsuariosService Usuarios { get; }

    /// <summary>Administrador creado en cada base de pruebas.</summary>
    public Usuario Admin { get; }

    public Usuario Vigilante { get; }

    public byte[] Clave { get; } = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);

    public BaseDeDatos Db { get; }

    public BaseDeDatos Reabrir(byte[]? clave = null) => new(Db.Path, clave ?? Clave);

    public string File(string name) => Path.Combine(_dir, name);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }
}
