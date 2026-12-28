using System.Globalization;
using System.Security.Cryptography;

namespace StatPorteria.Core.Usuarios;

/// <summary>Hash de contraseñas con PBKDF2-SHA256 y sal aleatoria. Formato: pbkdf2-sha256$iteraciones$sal$hash.</summary>
public static class Contrasenas
{
    public const int Iteraciones = 600_000;

    public static string Hash(string contrasena, int iteraciones = Iteraciones)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(contrasena, salt, iteraciones, HashAlgorithmName.SHA256, 32);
        return $"pbkdf2-sha256${iteraciones}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    /// <summary>
    /// Huella que no corresponde a ninguna contraseña. Verificar contra ella cuando el usuario no existe hace que la
    /// respuesta tarde lo mismo, y así no se puede averiguar qué usuarios existen.
    /// </summary>
    public static string Ficticia(int iteraciones = Iteraciones) =>
        $"pbkdf2-sha256${iteraciones}${Convert.ToBase64String(new byte[16])}${Convert.ToBase64String(new byte[32])}";

    public static bool Verificar(string contrasena, string almacenado)
    {
        var partes = almacenado.Split('$');
        if (partes.Length != 4 || partes[0] != "pbkdf2-sha256") return false;
        if (!int.TryParse(partes[1], NumberStyles.None, CultureInfo.InvariantCulture, out var iter) || iter < 10_000) return false;
        byte[] salt, esperado;
        try
        {
            salt = Convert.FromBase64String(partes[2]);
            esperado = Convert.FromBase64String(partes[3]);
        }
        catch (FormatException) { return false; }
        var calculado = Rfc2898DeriveBytes.Pbkdf2(contrasena, salt, iter, HashAlgorithmName.SHA256, esperado.Length);
        return CryptographicOperations.FixedTimeEquals(calculado, esperado);
    }
}
