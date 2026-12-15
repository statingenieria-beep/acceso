using System.Security.Cryptography;
using System.Text;

namespace StatPorteria.Server.Seguridad;

/// <summary>Tokens aleatorios. En la base solo se guarda su SHA-256, nunca el token.</summary>
public static class Tokens
{
    public static string Nuevo(int bytes = 32) => Base64Url(RandomNumberGenerator.GetBytes(bytes));

    public static byte[] Hash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

    /// <summary>Código de activación fácil de dictar: XXXX-XXXX-XXXX-XXXX (sin 0/O ni 1/I/L).</summary>
    public static string CodigoActivacion()
    {
        const string letras = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";
        var sb = new StringBuilder();
        for (var i = 0; i < 16; i++)
        {
            if (i > 0 && i % 4 == 0) sb.Append('-');
            sb.Append(letras[RandomNumberGenerator.GetInt32(letras.Length)]);
        }
        return sb.ToString();
    }

    /// <summary>Normaliza lo que el usuario escribe: mayúsculas, sin espacios ni guiones.</summary>
    public static string NormalizarCodigo(string? codigo) =>
        new((codigo ?? "").ToUpperInvariant().Where(char.IsLetterOrDigit).ToArray());

    private static string Base64Url(byte[] b) =>
        Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
