using StatPorteria.Core.Datos;

namespace StatPorteria.Core.Tests;

public sealed class TestDb : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "stat-tests-" + Guid.NewGuid().ToString("N"));

    public TestDb()
    {
        Directory.CreateDirectory(_dir);
        Db = new BaseDeDatos(Path.Combine(_dir, "porteria.db"), Clave);
    }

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
