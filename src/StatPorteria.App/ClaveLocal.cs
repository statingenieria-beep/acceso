using System.Security.Cryptography;

namespace StatPorteria.App;

/// <summary>
/// Clave aleatoria de 32 bytes guardada protegida con DPAPI (usuario actual de Windows).
/// Cifra las copias automáticas de este PC. Para otro PC se usan copias con contraseña.
/// </summary>
internal static class ClaveLocal
{
    private static readonly byte[] Entropia = "STAT Porteria clave local v1"u8.ToArray();

    /// <summary>Clave para cifrar las copias automáticas de este PC.</summary>
    public static byte[] Obtener(string carpetaDatos) => Obtener(carpetaDatos, "clave.local");

    /// <summary>Clave de datos: cifra cédulas y fotos. Viaja dentro de las copias de seguridad.</summary>
    public static byte[] ObtenerDatos(string carpetaDatos) => Obtener(carpetaDatos, "clave.datos");

    /// <summary>Reemplaza la clave de datos (al restaurar una copia de otro PC).</summary>
    public static void GuardarDatos(string carpetaDatos, byte[] clave)
    {
        var path = Path.Combine(carpetaDatos, "clave.datos");
        var temp = path + ".tmp";
        File.WriteAllBytes(temp, ProtectedData.Protect(clave, Entropia, DataProtectionScope.CurrentUser));
        File.Move(temp, path, overwrite: true);
    }

    private static byte[] Obtener(string carpetaDatos, string nombre)
    {
        Directory.CreateDirectory(carpetaDatos);
        var path = Path.Combine(carpetaDatos, nombre);
        if (File.Exists(path))
            return ProtectedData.Unprotect(File.ReadAllBytes(path), Entropia, DataProtectionScope.CurrentUser);

        var clave = RandomNumberGenerator.GetBytes(32);
        var temp = path + ".tmp";
        File.WriteAllBytes(temp, ProtectedData.Protect(clave, Entropia, DataProtectionScope.CurrentUser));
        File.Move(temp, path, overwrite: false);
        return clave;
    }
}
