using System.Security.Cryptography;
using System.Text;

namespace StatPorteria.Core.Common;

/// <summary>
/// Protege datos sensibles con la clave de datos de la instalación (32 bytes).
/// - Huella: HMAC-SHA256 para buscar una cédula sin guardarla en claro.
/// - Cifrado: AES-256-GCM (nonce de 12 bytes + texto cifrado + etiqueta de 16 bytes).
/// Las subclaves se derivan con HKDF para no usar la misma clave en ambos usos.
/// </summary>
public sealed class Cifrador
{
    private static readonly byte[] Magic = "STF1"u8.ToArray();
    private readonly byte[] _mac;
    private readonly byte[] _enc;

    public Cifrador(byte[] claveDatos)
    {
        if (claveDatos is not { Length: 32 }) throw new ArgumentException("La clave de datos debe tener 32 bytes.");
        Clave = (byte[])claveDatos.Clone();
        _mac = HKDF.DeriveKey(HashAlgorithmName.SHA256, claveDatos, 32, info: "stat-porteria/huella"u8.ToArray());
        _enc = HKDF.DeriveKey(HashAlgorithmName.SHA256, claveDatos, 32, info: "stat-porteria/cifrado"u8.ToArray());
    }

    public byte[] Clave { get; }

    public string Huella(string valor) =>
        Convert.ToHexString(HMACSHA256.HashData(_mac, Encoding.UTF8.GetBytes(valor)));

    public byte[] Cifrar(byte[] datos)
    {
        var output = new byte[Magic.Length + 12 + datos.Length + 16];
        Magic.CopyTo(output, 0);
        var nonce = output.AsSpan(Magic.Length, 12);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(_enc, 16);
        aes.Encrypt(nonce, datos, output.AsSpan(Magic.Length + 12, datos.Length), output.AsSpan(output.Length - 16), Magic);
        return output;
    }

    public byte[] Descifrar(byte[] datos)
    {
        if (datos.Length < Magic.Length + 28 || !datos.AsSpan(0, Magic.Length).SequenceEqual(Magic))
            throw new CryptographicException("Datos cifrados no válidos.");
        var len = datos.Length - Magic.Length - 28;
        var plain = new byte[len];
        using var aes = new AesGcm(_enc, 16);
        aes.Decrypt(datos.AsSpan(Magic.Length, 12), datos.AsSpan(Magic.Length + 12, len), datos.AsSpan(datos.Length - 16), plain, Magic);
        return plain;
    }

    public string CifrarTexto(string valor) => Convert.ToBase64String(Cifrar(Encoding.UTF8.GetBytes(valor)));

    public string DescifrarTexto(string valor) => Encoding.UTF8.GetString(Descifrar(Convert.FromBase64String(valor)));
}
