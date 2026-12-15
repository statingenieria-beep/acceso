using System.Security.Cryptography;

namespace StatPorteria.Server.Seguridad;

/// <summary>
/// Clave maestra generada por el propio servidor y guardada en su carpeta de datos (un volumen de Docker), para no
/// tener que escribirla a mano. La copia diaria la guarda junto a la base de datos.
/// </summary>
public static class ClaveMaestra
{
    public const string Archivo = "clave-maestra.txt";

    public static string LeerOCrear(string carpeta)
    {
        Directory.CreateDirectory(carpeta);
        var ruta = Path.Combine(carpeta, Archivo);
        if (File.Exists(ruta)) return File.ReadAllText(ruta).Trim();

        var clave = Convert.ToBase64String(RandomNumberGenerator.GetBytes(36));
        var opciones = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) opciones.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var f = new StreamWriter(ruta, System.Text.Encoding.ASCII, opciones)) f.Write(clave);
        return clave;
    }
}
