using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace StatPorteria.Core.Licencias;

/// <summary>Contenido firmado por el servidor que recibe el programa de portería.</summary>
public sealed record DatosLicencia(
    Guid LicenciaId, Guid EdificioId, string Edificio, Guid PuestoId, string Puesto, int Puestos,
    DateOnly Vence, string Estado, DateTime Emitida, DateTime ValidaSinConexionHasta);

/// <summary>Licencia tal como viaja: el JSON exacto que se firmó y su firma ECDSA P-256 (Base64).</summary>
public sealed record LicenciaFirmada(string Datos, string Firma);

public static class VerificadorLicencia
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static bool Verificar(string clavePublicaPem, string datos, string firma)
    {
        try
        {
            using var e = ECDsa.Create();
            e.ImportFromPem(clavePublicaPem);
            return e.VerifyData(Encoding.UTF8.GetBytes(datos), Convert.FromBase64String(firma), HashAlgorithmName.SHA256);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or CryptographicException)
        {
            return false;
        }
    }

    /// <summary>Devuelve los datos si la firma es válida con la clave pública dada; si no, null.</summary>
    public static DatosLicencia? Leer(string clavePublicaPem, LicenciaFirmada licencia)
    {
        if (!Verificar(clavePublicaPem, licencia.Datos, licencia.Firma)) return null;
        try { return JsonSerializer.Deserialize<DatosLicencia>(licencia.Datos, Json); }
        catch (JsonException) { return null; }
    }
}
