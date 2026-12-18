using System.IO.Compression;
using Microsoft.Data.Sqlite;
using StatPorteria.Core.Common;
using StatPorteria.Core.Datos;
using StatPorteria.Core.Usuarios;

namespace StatPorteria.Core.Respaldo;

public sealed record CopiaAutomatica(string Ruta, DateTime Fecha, long Bytes);

public sealed record ResumenCopia(DateTime? Fecha, int Destinos, int Contactos, int Visitas, int Envios, int Fotos);

/// <summary>
/// Copias de seguridad: base de datos y fotos en un zip cifrado.
/// - Con contraseña: para guardar fuera del PC y restaurar en otro equipo.
/// - Automáticas: cifradas con una clave local (protegida por Windows), una por día, se conservan 14.
/// </summary>
/// <summary>
/// Copias de seguridad. Crear, revisar y restaurar copias con contraseña es solo para administradores;
/// la copia automática diaria la hace la aplicación con cualquier usuario.
/// </summary>
public sealed class Respaldos(BaseDeDatos db, Usuario usuario)
{
    public const string Extension = ".statbk";
    public const int MinContrasena = 8;
    public const int CopiasAutomaticasConservadas = 14;
    private const string ArchivoClave = "clave.datos";

    private string Carpeta => Path.GetDirectoryName(db.Path)!;
    public string CarpetaAutomaticas => Path.Combine(Carpeta, "Copias");

    public static void ValidarContrasena(string? contrasena)
    {
        if (string.IsNullOrEmpty(contrasena) || contrasena.Length < MinContrasena)
            throw new ValidationException($"La contraseña debe tener al menos {MinContrasena} caracteres.");
    }

    public void CrearConContrasena(string destino, string contrasena)
    {
        usuario.ExigirAdministrador();
        ValidarContrasena(contrasena);
        if (!destino.EndsWith(Extension, StringComparison.OrdinalIgnoreCase))
            throw new ValidationException($"Guarda la copia con la extensión {Extension}.");
        if (string.Equals(Path.GetFullPath(destino), db.Path, StringComparison.OrdinalIgnoreCase))
            throw new ValidationException("Escoge un archivo distinto de la base de datos activa.");
        Crear(destino, zip => ArchivoCifrado.CifrarConContrasena(zip, Temp(destino), contrasena));
        using var c = db.Abrir();
        UsuariosService.Auditar(c, null, usuario.Id, "Copia de seguridad creada", Path.GetFileName(destino));
    }

    /// <summary>Crea la copia automática del día si aún no existe y borra las más antiguas.</summary>
    public string? CopiaAutomaticaDiaria(byte[] claveLocal, DateTime? ahora = null)
    {
        var hoy = (ahora ?? DateTime.Now).ToString("yyyyMMdd");
        Directory.CreateDirectory(CarpetaAutomaticas);
        var destino = Path.Combine(CarpetaAutomaticas, $"auto-{hoy}{Extension}");
        if (File.Exists(destino)) return null;

        Crear(destino, zip => ArchivoCifrado.CifrarConClave(zip, Temp(destino), claveLocal));

        foreach (var vieja in ListarAutomaticas().Skip(CopiasAutomaticasConservadas))
        {
            try { File.Delete(vieja.Ruta); } catch (IOException) { }
        }
        return destino;
    }

    /// <summary>Copia completa (cifrada con la clave de este PC) antes de borrar los datos para usarlo en otro edificio.</summary>
    public string CopiaAntesDeBorrar(byte[] claveLocal, DateTime? ahora = null)
    {
        usuario.ExigirAdministrador();
        Directory.CreateDirectory(CarpetaAutomaticas);
        var destino = Path.Combine(CarpetaAutomaticas, $"antes-de-borrar-{(ahora ?? DateTime.Now):yyyyMMdd-HHmmss}{Extension}");
        Crear(destino, zip => ArchivoCifrado.CifrarConClave(zip, Temp(destino), claveLocal));
        return destino;
    }

    public IReadOnlyList<CopiaAutomatica> ListarAutomaticas()
    {
        if (!Directory.Exists(CarpetaAutomaticas)) return [];
        return new DirectoryInfo(CarpetaAutomaticas).GetFiles("auto-*" + Extension)
            .OrderByDescending(f => f.Name, StringComparer.Ordinal)
            .Select(f => new CopiaAutomatica(f.FullName, f.LastWriteTime, f.Length))
            .ToList();
    }

    /// <summary>Descifra y revisa una copia sin aplicarla. Devuelve qué contiene.</summary>
    public ResumenCopia Revisar(string origen, string? contrasena, byte[]? claveLocal)
    {
        usuario.ExigirAdministrador();
        var dir = Desempacar(origen, contrasena, claveLocal);
        try { return Resumen(Path.Combine(dir, BaseDeDatos.NombreArchivo)); }
        finally { BorrarCarpeta(dir); }
    }

    /// <summary>
    /// Reemplaza los datos actuales por los de la copia. Antes guarda una copia automática del estado actual
    /// (si hay clave local) para poder deshacer. Devuelve la clave de datos de la copia (null si es de una
    /// versión sin cifrado): quien llama debe guardarla protegida y reiniciar la aplicación.
    /// </summary>
    public byte[]? Restaurar(string origen, string? contrasena, byte[]? claveLocal)
    {
        usuario.ExigirAdministrador();
        var dir = Desempacar(origen, contrasena, claveLocal);
        try
        {
            Resumen(Path.Combine(dir, BaseDeDatos.NombreArchivo)); // valida antes de tocar nada
            using (var c = db.Abrir())
                UsuariosService.Auditar(c, null, usuario.Id, "Copia de seguridad restaurada", Path.GetFileName(origen));

            if (claveLocal is not null)
            {
                Directory.CreateDirectory(CarpetaAutomaticas);
                var antes = Path.Combine(CarpetaAutomaticas, $"antes-de-restaurar-{DateTime.Now:yyyyMMdd-HHmmss}{Extension}");
                Crear(antes, zip => ArchivoCifrado.CifrarConClave(zip, Temp(antes), claveLocal));
            }

            SqliteConnection.ClearAllPools();
            foreach (var sufijo in new[] { "-wal", "-shm" })
                if (File.Exists(db.Path + sufijo)) File.Delete(db.Path + sufijo);
            File.Copy(Path.Combine(dir, BaseDeDatos.NombreArchivo), db.Path, overwrite: true);

            var fotos = Path.Combine(Carpeta, "Fotos");
            var fotosAnteriores = fotos + ".anterior-" + DateTime.Now.ToString("yyyyMMddHHmmss");
            if (Directory.Exists(fotos)) Directory.Move(fotos, fotosAnteriores);
            var fotosCopia = Path.Combine(dir, "Fotos");
            if (Directory.Exists(fotosCopia)) Directory.Move(fotosCopia, fotos);
            if (Directory.Exists(fotosAnteriores)) BorrarCarpeta(fotosAnteriores);

            var clave = Path.Combine(dir, ArchivoClave);
            return File.Exists(clave) ? File.ReadAllBytes(clave) : null;
        }
        finally { BorrarCarpeta(dir); }
    }

    // ---------- Internos ----------

    private void Crear(string destino, Action<string> cifrar)
    {
        var trabajo = Path.Combine(Carpeta, ".respaldo-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(trabajo);
        var temp = Temp(destino);
        try
        {
            // Copia consistente de la base de datos aunque la app esté en uso.
            var copiaDb = Path.Combine(trabajo, BaseDeDatos.NombreArchivo);
            using (var origen = db.Abrir())
            using (var copia = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = copiaDb, Pooling = false }.ToString()))
            {
                copia.Open();
                origen.BackupDatabase(copia);
            }

            var zip = Path.Combine(trabajo, "copia.zip");
            using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
            {
                archive.CreateEntryFromFile(copiaDb, BaseDeDatos.NombreArchivo, CompressionLevel.Optimal);
                // La clave de datos viaja dentro de la copia (que va cifrada) para poder restaurar en otro PC.
                using (var s = archive.CreateEntry(ArchivoClave, CompressionLevel.NoCompression).Open())
                    s.Write(db.Cifrador.Clave);
                var fotos = Path.Combine(Carpeta, "Fotos");
                if (Directory.Exists(fotos))
                {
                    foreach (var f in ArchivosDeFotos(fotos))
                    {
                        var rel = Path.GetRelativePath(Carpeta, f).Replace('\\', '/');
                        archive.CreateEntryFromFile(f, rel, CompressionLevel.NoCompression);
                    }
                }
            }

            if (File.Exists(temp)) File.Delete(temp);
            cifrar(zip);
            File.Move(temp, destino, overwrite: true);
        }
        catch (IOException ex) when (ex is not FileNotFoundException)
        {
            throw new ValidationException("No se pudo guardar la copia. Escoge una ubicación con espacio y permisos de escritura.");
        }
        catch (UnauthorizedAccessException)
        {
            throw new ValidationException("No se pudo guardar la copia. Escoge una ubicación con espacio y permisos de escritura.");
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
            BorrarCarpeta(trabajo);
        }
    }

    private static string Temp(string destino) => destino + ".tmp";

    private string Desempacar(string origen, string? contrasena, byte[]? claveLocal)
    {
        var dir = Path.Combine(Carpeta, ".restaurar-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var zip = Path.Combine(dir, "copia.zip");
            ArchivoCifrado.Descifrar(origen, zip, contrasena, claveLocal);

            using (var archive = ZipFile.OpenRead(zip))
            {
                long total = 0;
                var raiz = Path.GetFullPath(dir) + Path.DirectorySeparatorChar;
                foreach (var entry in archive.Entries)
                {
                    var name = entry.FullName.Replace('\\', '/');
                    var permitido = name == BaseDeDatos.NombreArchivo ||
                                    (name == ArchivoClave && entry.Length == 32) ||
                                    (name.StartsWith("Fotos/", StringComparison.Ordinal) &&
                                     (name.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                                      name.EndsWith(".stf", StringComparison.OrdinalIgnoreCase)));
                    if (!permitido) throw new ValidationException("La copia de seguridad contiene archivos no esperados.");
                    var target = Path.GetFullPath(Path.Combine(dir, name));
                    if (!target.StartsWith(raiz, StringComparison.OrdinalIgnoreCase))
                        throw new ValidationException("La copia de seguridad contiene rutas no válidas.");
                    total += entry.Length;
                    if (total > 8L * 1024 * 1024 * 1024)
                        throw new ValidationException("La copia de seguridad es demasiado grande.");
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    entry.ExtractToFile(target, overwrite: false);
                }
            }
            File.Delete(zip);
            if (!File.Exists(Path.Combine(dir, BaseDeDatos.NombreArchivo)))
                throw new ValidationException("La copia de seguridad no contiene la base de datos.");
            return dir;
        }
        catch
        {
            BorrarCarpeta(dir);
            throw;
        }
    }

    private static ResumenCopia Resumen(string dbPath)
    {
        try
        {
            using var c = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = dbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false,
            }.ToString());
            c.Open();
            if (Convert.ToString(Sql.Scalar(c, null, "PRAGMA quick_check;")) != "ok")
                throw new ValidationException("La base de datos de la copia está dañada.");
            var version = Convert.ToInt32(Sql.Scalar(c, null, "PRAGMA user_version;"));
            if (version < 1 || version > BaseDeDatos.VersionEsquema)
                throw new ValidationException("La copia es de una versión no compatible de STAT Portería.");

            int Count(string table) =>
                Convert.ToInt32(Sql.Scalar(c, null,
                    $"SELECT CASE WHEN EXISTS (SELECT 1 FROM sqlite_master WHERE type='table' AND name='{table}') " +
                    $"THEN (SELECT COUNT(*) FROM {table}) ELSE 0 END"));

            string? ultima = null;
            foreach (var (table, col) in new[] { ("visits", "entered_at"), ("parcels", "received_at") })
            {
                if (Count(table) == 0) continue;
                var v = Convert.ToString(Sql.Scalar(c, null, $"SELECT MAX({col}) FROM {table}"));
                if (v is not null && (ultima is null || string.CompareOrdinal(v, ultima) > 0)) ultima = v;
            }

            var fotos = Path.Combine(Path.GetDirectoryName(dbPath)!, "Fotos");
            return new ResumenCopia(
                ultima is null ? null : Sql.Utc(ultima).ToLocalTime(),
                Count("places"), Count("contacts"), Count("visits"), Count("parcels"),
                Directory.Exists(fotos) ? ArchivosDeFotos(fotos).Count() : 0);
        }
        catch (SqliteException)
        {
            throw new ValidationException("La base de datos de la copia está dañada.");
        }
    }

    private static IEnumerable<string> ArchivosDeFotos(string carpeta) =>
        Directory.EnumerateFiles(carpeta, "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".stf", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase));

    private static void BorrarCarpeta(string dir)
    {
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
