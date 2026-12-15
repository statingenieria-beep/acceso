using System.Security.Cryptography;
using System.Text;
using Npgsql;
using StatPorteria.Server.Datos;

namespace StatPorteria.Server.Licencias;

/// <summary>
/// Firma las licencias con ECDSA P-256. La clave privada se genera una sola vez y se guarda en la base
/// cifrada con AES-256-GCM usando STAT_CLAVE_MAESTRA, así viaja en las copias de la base pero no se puede usar sin
/// esa clave. El programa de portería verifica la firma con la clave pública y puede funcionar sin internet.
/// </summary>
public sealed class FirmaLicencias : IDisposable
{
    private const string Nombre = "firma-licencias";
    private readonly ECDsa _ecdsa;

    private FirmaLicencias(ECDsa ecdsa) => _ecdsa = ecdsa;

    public string ClavePublicaPem => _ecdsa.ExportSubjectPublicKeyInfoPem();

    public string Firmar(string datos) =>
        Convert.ToBase64String(_ecdsa.SignData(Encoding.UTF8.GetBytes(datos), HashAlgorithmName.SHA256));

    public static bool Verificar(string clavePublicaPem, string datos, string firma)
    {
        using var e = ECDsa.Create();
        e.ImportFromPem(clavePublicaPem);
        try { return e.VerifyData(Encoding.UTF8.GetBytes(datos), Convert.FromBase64String(firma), HashAlgorithmName.SHA256); }
        catch (FormatException) { return false; }
    }

    public static async Task<FirmaLicencias> CargarOCrearAsync(BaseServidor db, string claveMaestra, CancellationToken ct = default)
    {
        var llave = DerivarLlave(claveMaestra);
        await using var c = await db.AbrirAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        await using (var lk = new NpgsqlCommand("SELECT pg_advisory_xact_lock(7702)", c, tx))
            await lk.ExecuteNonQueryAsync(ct);

        await using (var q = new NpgsqlCommand("SELECT valor FROM claves WHERE nombre = $1", c, tx))
        {
            q.Parameters.AddWithValue(Nombre);
            if (await q.ExecuteScalarAsync(ct) is byte[] guardada)
            {
                await tx.CommitAsync(ct);
                var e = ECDsa.Create();
                try { e.ImportPkcs8PrivateKey(Descifrar(guardada, llave), out _); }
                catch (CryptographicException)
                {
                    throw new InvalidOperationException(
                        "STAT_CLAVE_MAESTRA no coincide con la que se usó al instalar el servidor. Usa la clave original.");
                }
                return new FirmaLicencias(e);
            }
        }

        var nueva = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        await using (var ins = new NpgsqlCommand("INSERT INTO claves(nombre, valor) VALUES ($1, $2)", c, tx))
        {
            ins.Parameters.AddWithValue(Nombre);
            ins.Parameters.AddWithValue(Cifrar(nueva.ExportPkcs8PrivateKey(), llave));
            await ins.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        return new FirmaLicencias(nueva);
    }

    public static void ValidarClaveMaestra(string? clave)
    {
        if (string.IsNullOrWhiteSpace(clave) || clave.Length < 32)
            throw new InvalidOperationException(
                "Falta STAT_CLAVE_MAESTRA o es muy corta (mínimo 32 caracteres). Genera una larga y guárdala en un lugar seguro.");
    }

    private static byte[] DerivarLlave(string claveMaestra)
    {
        ValidarClaveMaestra(claveMaestra);
        return HKDF.DeriveKey(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(claveMaestra), 32,
            info: Encoding.UTF8.GetBytes("STAT Porteria servidor v1"));
    }

    private static byte[] Cifrar(byte[] datos, byte[] llave)
    {
        var nonce = RandomNumberGenerator.GetBytes(12);
        var tag = new byte[16];
        var cifrado = new byte[datos.Length];
        using var aes = new AesGcm(llave, 16);
        aes.Encrypt(nonce, datos, cifrado, tag);
        return [.. nonce, .. tag, .. cifrado];
    }

    private static byte[] Descifrar(byte[] blob, byte[] llave)
    {
        if (blob.Length < 28) throw new CryptographicException();
        var datos = new byte[blob.Length - 28];
        using var aes = new AesGcm(llave, 16);
        aes.Decrypt(blob.AsSpan(0, 12), blob.AsSpan(28), blob.AsSpan(12, 16), datos);
        return datos;
    }

    public void Dispose() => _ecdsa.Dispose();
}
