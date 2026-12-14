using System.Security.Cryptography;

namespace StatPorteria.App;

/// <summary>
/// Clave aleatoria de 32 bytes guardada protegida con DPAPI (usuario actual de Windows).
/// Cifra las copias automáticas de este PC. Para otro PC se usan copias con contraseña.
/// </summary>
internal static class ClaveLocal
{
    private static readonly byte[] Entropia = "STAT Porteria clave local v1"u8.ToArray();

    public static byte[] Obtener(string carpetaDatos)
    {
        var path = Path.Combine(carpetaDatos, "clave.local");
        if (File.Exists(path))
            return ProtectedData.Unprotect(File.ReadAllBytes(path), Entropia, DataProtectionScope.CurrentUser);

        var clave = RandomNumberGenerator.GetBytes(32);
        var temp = path + ".tmp";
        File.WriteAllBytes(temp, ProtectedData.Protect(clave, Entropia, DataProtectionScope.CurrentUser));
        File.Move(temp, path, overwrite: false);
        return clave;
    }
}
