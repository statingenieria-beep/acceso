namespace StatPorteria.Server.Seguridad;

/// <summary>
/// Qué se puede usar cuando la solicitud llega por el túnel de Cloudflare (desde internet).
/// Cloudflare siempre agrega CF-Connecting-IP; alguien que la agregue a mano en la red local solo consigue más
/// restricciones, nunca menos.
/// </summary>
public static class AccesoInternet
{
    // Panel del administrador del edificio, cuentas de clientes (registro), programa de portería (activar, licencia, sincronizar) y salud.
    private static readonly string[] Prefijos =
    [
        "/edificio", "/residente", "/pase", "/api/residente", "/api/pase", "/privacidad", "/movil", "/api/movil", "/marca", "/api/edificio", "/api/cuenta", "/api/sync", "/api/puestos", "/api/licencia/clave-publica", "/salud", "/tutorial",
    ];

    // Archivos comunes que usa el panel del edificio.
    private static readonly HashSet<string> Archivos = new(StringComparer.OrdinalIgnoreCase) { "/estilos.css", "/favicon.ico" };

    public static bool DesdeInternet(HttpRequest r) => r.Headers.ContainsKey("CF-Connecting-IP") || r.Headers.ContainsKey("CF-Ray");

    public static bool Permitido(PathString ruta) =>
        Archivos.Contains(ruta.Value ?? "") || Prefijos.Any(p => ruta.StartsWithSegments(p, StringComparison.OrdinalIgnoreCase));
}
