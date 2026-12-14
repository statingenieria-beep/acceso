using System.Buffers.Binary;
using System.Security.Cryptography;
using StatPorteria.Core.Common;

namespace StatPorteria.Core.Respaldo;

/// <summary>
/// Cifrado de archivos por bloques con AES-256-GCM.
/// Cada bloque lleva su propia etiqueta de autenticación; el último se marca como final para detectar
/// archivos recortados. La clave sale de una contraseña (PBKDF2-SHA256) o de una clave local de 32 bytes.
/// </summary>
public static class ArchivoCifrado
{
    private static readonly byte[] Magic = "STATBK1\0"u8.ToArray();
    private const int ChunkSize = 1024 * 1024;
    private const int TagSize = 16;
    private const int NonceSize = 12;
    public const int Iteraciones = 600_000;

    public enum Tipo : byte
    {
        Contrasena = 1,
        ClaveLocal = 2,
    }

    public static Tipo LeerTipo(string path)
    {
        using var f = File.OpenRead(path);
        Span<byte> head = stackalloc byte[Magic.Length + 1];
        if (f.Read(head) != head.Length || !head[..Magic.Length].SequenceEqual(Magic))
            throw new ValidationException("El archivo no es una copia de seguridad de STAT Portería.");
        var tipo = (Tipo)head[Magic.Length];
        if (!Enum.IsDefined(tipo)) throw new ValidationException("La copia de seguridad tiene un formato desconocido.");
        return tipo;
    }

    public static void CifrarConContrasena(string origen, string destino, string contrasena)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var key = Derivar(contrasena, salt, Iteraciones);
        var extra = new byte[20];
        salt.CopyTo(extra, 0);
        BinaryPrimitives.WriteInt32LittleEndian(extra.AsSpan(16), Iteraciones);
        Cifrar(origen, destino, Tipo.Contrasena, extra, key);
    }

    public static void CifrarConClave(string origen, string destino, byte[] clave) =>
        Cifrar(origen, destino, Tipo.ClaveLocal, [], clave);

    public static void Descifrar(string origen, string destino, string? contrasena, byte[]? claveLocal)
    {
        using var input = File.OpenRead(origen);
        var reader = new BinaryReader(input);
        var magic = reader.ReadBytes(Magic.Length);
        if (!magic.AsSpan().SequenceEqual(Magic))
            throw new ValidationException("El archivo no es una copia de seguridad de STAT Portería.");
        var tipo = (Tipo)reader.ReadByte();

        byte[] extra;
        byte[] key;
        switch (tipo)
        {
            case Tipo.Contrasena:
                extra = reader.ReadBytes(20);
                if (extra.Length != 20) throw Danada();
                var iter = BinaryPrimitives.ReadInt32LittleEndian(extra.AsSpan(16));
                if (iter is < 100_000 or > 10_000_000) throw Danada();
                if (string.IsNullOrEmpty(contrasena))
                    throw new ValidationException("Esta copia requiere su contraseña.");
                key = Derivar(contrasena, extra[..16], iter);
                break;
            case Tipo.ClaveLocal:
                extra = [];
                key = claveLocal ?? throw new ValidationException("Esta copia automática solo se puede abrir en el PC donde se creó.");
                break;
            default:
                throw new ValidationException("La copia de seguridad tiene un formato desconocido.");
        }

        var baseNonce = reader.ReadBytes(NonceSize);
        if (baseNonce.Length != NonceSize) throw Danada();
        var header = Header(tipo, extra, baseNonce);

        using var aes = new AesGcm(key, TagSize);
        using var output = new FileStream(destino, FileMode.CreateNew, FileAccess.Write);
        var tag = new byte[TagSize];
        long index = 0;
        var final = false;
        while (!final)
        {
            var lenBytes = reader.ReadBytes(5);
            if (lenBytes.Length != 5) throw Danada();
            final = lenBytes[0] == 1;
            var len = BinaryPrimitives.ReadInt32LittleEndian(lenBytes.AsSpan(1));
            if (len is < 0 or > ChunkSize) throw Danada();
            var cipher = reader.ReadBytes(len);
            if (cipher.Length != len || reader.Read(tag, 0, TagSize) != TagSize) throw Danada();
            var plain = new byte[len];
            try
            {
                aes.Decrypt(Nonce(baseNonce, index), cipher, tag, plain, Aad(header, index, final));
            }
            catch (AuthenticationTagMismatchException)
            {
                throw index == 0 && tipo == Tipo.Contrasena
                    ? new ValidationException("La contraseña no es correcta.")
                    : Danada();
            }
            output.Write(plain);
            index++;
        }
        if (input.Position != input.Length) throw Danada();
    }

    private static void Cifrar(string origen, string destino, Tipo tipo, byte[] extra, byte[] key)
    {
        if (key.Length != 32) throw new ArgumentException("La clave debe tener 32 bytes.");
        var baseNonce = RandomNumberGenerator.GetBytes(NonceSize);
        var header = Header(tipo, extra, baseNonce);

        using var aes = new AesGcm(key, TagSize);
        using var input = File.OpenRead(origen);
        using var output = new FileStream(destino, FileMode.CreateNew, FileAccess.Write);
        output.Write(header);

        var buffer = new byte[ChunkSize];
        var next = new byte[ChunkSize];
        var len = ReadFull(input, buffer);
        long index = 0;
        var tag = new byte[TagSize];
        var lenBytes = new byte[5];
        while (true)
        {
            var nextLen = len == ChunkSize ? ReadFull(input, next) : 0;
            var final = nextLen == 0;
            var cipher = new byte[len];
            aes.Encrypt(Nonce(baseNonce, index), buffer.AsSpan(0, len), cipher, tag, Aad(header, index, final));
            lenBytes[0] = final ? (byte)1 : (byte)0;
            BinaryPrimitives.WriteInt32LittleEndian(lenBytes.AsSpan(1), len);
            output.Write(lenBytes);
            output.Write(cipher);
            output.Write(tag);
            if (final) break;
            (buffer, next) = (next, buffer);
            len = nextLen;
            index++;
        }
        output.Flush(flushToDisk: true);
    }

    private static int ReadFull(Stream s, byte[] buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var n = s.Read(buffer, total, buffer.Length - total);
            if (n == 0) break;
            total += n;
        }
        return total;
    }

    private static byte[] Derivar(string contrasena, byte[] salt, int iter) =>
        Rfc2898DeriveBytes.Pbkdf2(contrasena, salt, iter, HashAlgorithmName.SHA256, 32);

    private static byte[] Header(Tipo tipo, byte[] extra, byte[] nonce) =>
        [.. Magic, (byte)tipo, .. extra, .. nonce];

    private static byte[] Nonce(byte[] baseNonce, long index)
    {
        var n = (byte[])baseNonce.Clone();
        Span<byte> counter = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(counter, index);
        for (var i = 0; i < 8; i++) n[4 + i] ^= counter[i];
        return n;
    }

    private static byte[] Aad(byte[] header, long index, bool final)
    {
        var aad = new byte[header.Length + 9];
        header.CopyTo(aad, 0);
        BinaryPrimitives.WriteInt64LittleEndian(aad.AsSpan(header.Length), index);
        aad[^1] = final ? (byte)1 : (byte)0;
        return aad;
    }

    private static ValidationException Danada() =>
        new("La copia de seguridad está dañada o incompleta.");
}
