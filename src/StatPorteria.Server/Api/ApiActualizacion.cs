using System.Security.Cryptography;
using StatPorteria.Server.Licencias;

namespace StatPorteria.Server.Api;

/// <summary>
/// Actualización automática del programa de portería. El NAS trae el instalador de la última versión; cada PC activado
/// pregunta si hay una versión nueva, la descarga y la instala. La versión y la huella SHA-256 del instalador van
/// firmadas con la misma clave de las licencias, que el PC guardó al activarse: aunque el PC use una dirección sin https,
/// solo instala lo que firmó este servidor.
/// </summary>
public static class ApiActualizacion
{
    public const string ArchivoVersion = "programa-version.txt";

    private static (string Ruta, DateTime Modificado, string Sha256, long Tamano)? _cache;
    private static readonly Lock Candado = new();

    /// <summary>Texto que se firma (el PC arma el mismo para verificar).</summary>
    public static string TextoFirmado(string version, string sha256) => Core.Sincronizacion.SincronizacionService.TextoActualizacion(version, sha256);

    public static void MapApiActualizacion(this WebApplication app)
    {
        app.MapGet("/api/puestos/actualizacion", async (HttpContext ctx, LicenciasService l, FirmaLicencias firma, IConfiguration config,
            CancellationToken ct) =>
        {
            if (await l.LicenciaDePuestoAsync(Token(ctx), ct) is null)
                return Results.Json(new { error = "Puesto no activado o desactivado." }, statusCode: StatusCodes.Status401Unauthorized);
            if (Disponible(config) is not { } a) return Results.Ok(new { version = (string?)null });
            return Results.Ok(new { a.Version, sha256 = a.Sha256, tamano = a.Tamano, firma = firma.Firmar(TextoFirmado(a.Version, a.Sha256)) });
        });

        app.MapGet("/api/puestos/actualizacion/descargar", async (HttpContext ctx, LicenciasService l, IConfiguration config, CancellationToken ct) =>
        {
            if (await l.LicenciaDePuestoAsync(Token(ctx), ct) is null)
                return Results.Json(new { error = "Puesto no activado o desactivado." }, statusCode: StatusCodes.Status401Unauthorized);
            return Disponible(config) is { } a
                ? Results.File(a.Ruta, "application/vnd.microsoft.portable-executable", Cuentas.ApiCuentas.ArchivoPrograma)
                : Results.NotFound(new { error = "No hay instalador en el servidor." });
        });
    }

    /// <summary>Instalador y versión que trae la imagen del servidor, si los hay.</summary>
    public static (string Ruta, string Version, string Sha256, long Tamano)? Disponible(IConfiguration config)
    {
        if (Cuentas.ApiCuentas.RutaPrograma(config) is not { } ruta) return null;
        var archivoVersion = Path.Combine(Path.GetDirectoryName(ruta)!, ArchivoVersion);
        if (!File.Exists(archivoVersion)) return null;
        var version = File.ReadAllText(archivoVersion).Trim();
        if (!Version.TryParse(version, out _)) return null;
        var info = new FileInfo(ruta);
        lock (Candado)
        {
            if (_cache is not { } c || c.Ruta != ruta || c.Modificado != info.LastWriteTimeUtc || c.Tamano != info.Length)
            {
                using var f = File.OpenRead(ruta);
                _cache = c = (ruta, info.LastWriteTimeUtc, Convert.ToHexStringLower(SHA256.HashData(f)), info.Length);
            }
            return (ruta, version, c.Sha256, c.Tamano);
        }
    }

    private static string? Token(HttpContext ctx)
    {
        var auth = ctx.Request.Headers.Authorization.ToString();
        return auth.StartsWith("Bearer ", StringComparison.Ordinal) ? auth[7..].Trim() : null;
    }
}
