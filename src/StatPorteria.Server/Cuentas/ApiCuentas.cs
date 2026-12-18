using StatPorteria.Server.Seguridad;

namespace StatPorteria.Server.Cuentas;

public sealed record SolicitudRegistro(string? Nombre, string? Correo, string? Telefono, string? Empresa, string? Clave);
public sealed record SolicitudCuentaSesion(string? Correo, string? Clave);
public sealed record SolicitudEdificioCuenta(string? Nombre, string? Direccion);
public sealed record SolicitudClaveCuenta(string? Actual, string? Nueva);
public sealed record SolicitudClaveTemporal(string? Clave);

/// <summary>
/// Registro y cuenta de clientes en la web (/api/cuenta/*), y la revisión de cuentas en el panel de STAT
/// (/api/cuentas/*, solo red local).
/// </summary>
public static class ApiCuentas
{
    private const string Clave = "stat.cuenta";
    public const string ArchivoPrograma = "Instalar-Porteria-STAT.exe";
    public const string NombreDescarga = "Instalar Porteria STAT.exe";

    private static Cuenta Actual(HttpContext ctx) => (Cuenta)ctx.Items[Clave]!;

    private static void Cookie(HttpContext ctx, string token) =>
        ctx.Response.Cookies.Append(CuentasService.Cookie, token, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Secure = ctx.Request.IsHttps || ctx.Request.Headers["X-Forwarded-Proto"] == "https",
            Path = "/",
            MaxAge = CuentasService.DuracionSesion,
        });

    private static object Vista(Cuenta c) => new { c.Nombre, c.Correo, c.Empresa, c.Estado, c.DebeCambiar };

    /// <summary>Ruta del programa para descargar, si está en la imagen.</summary>
    public static string? RutaPrograma(IConfiguration config)
    {
        var carpeta = config["STAT_DESCARGAS"] ?? Path.Combine(AppContext.BaseDirectory, "descargas");
        var ruta = Path.Combine(carpeta, ArchivoPrograma);
        return File.Exists(ruta) ? ruta : null;
    }

    public static void MapApiCuentas(this WebApplication app)
    {
        app.MapPost("/api/cuenta/registro", async (SolicitudRegistro s, CuentasService cuentas, HttpContext ctx, CancellationToken ct) =>
        {
            if (ctx.Request.Headers[Api.Api.CabeceraCsrf] != "1")
                return Results.Json(new { error = "Solicitud rechazada." }, statusCode: StatusCodes.Status403Forbidden);
            var (cuenta, token) = await cuentas.RegistrarAsync(s.Nombre, s.Correo, s.Telefono, s.Empresa, s.Clave, ct);
            Cookie(ctx, token);
            return Results.Ok(Vista(cuenta));
        }).RequireRateLimiting("acceso");

        app.MapPost("/api/cuenta/sesion", async (SolicitudCuentaSesion s, CuentasService cuentas, HttpContext ctx, CancellationToken ct) =>
        {
            if (ctx.Request.Headers[Api.Api.CabeceraCsrf] != "1")
                return Results.Json(new { error = "Solicitud rechazada." }, statusCode: StatusCodes.Status403Forbidden);
            var (cuenta, token) = await cuentas.IniciarSesionAsync(s.Correo, s.Clave, ct);
            Cookie(ctx, token);
            return Results.Ok(Vista(cuenta));
        }).RequireRateLimiting("acceso");

        var g = app.MapGroup("/api/cuenta").AddEndpointFilter(async (ctx, next) =>
        {
            var http = ctx.HttpContext;
            var cuentas = http.RequestServices.GetRequiredService<CuentasService>();
            if (await cuentas.DeTokenAsync(http.Request.Cookies[CuentasService.Cookie], http.RequestAborted) is not { } cuenta)
                return Results.Json(new { error = "Inicia sesión." }, statusCode: StatusCodes.Status401Unauthorized);
            if (!HttpMethods.IsGet(http.Request.Method) && http.Request.Headers[Api.Api.CabeceraCsrf] != "1")
                return Results.Json(new { error = "Solicitud rechazada." }, statusCode: StatusCodes.Status403Forbidden);
            // Con contraseña temporal solo puede ver sus datos, cambiarla o salir.
            if (cuenta.DebeCambiar && http.Request.Path != "/api/cuenta/yo" && http.Request.Path != "/api/cuenta/clave"
                && !HttpMethods.IsDelete(http.Request.Method))
                return Results.Json(new { error = "Primero cambia tu contraseña." }, statusCode: StatusCodes.Status403Forbidden);
            http.Items[Clave] = cuenta;
            return await next(ctx);
        });

        g.MapDelete("/sesion", async (CuentasService cuentas, HttpContext ctx, CancellationToken ct) =>
        {
            await cuentas.CerrarSesionAsync(ctx.Request.Cookies[CuentasService.Cookie], ct);
            ctx.Response.Cookies.Delete(CuentasService.Cookie);
            return Results.NoContent();
        });

        g.MapGet("/yo", (HttpContext ctx, IConfiguration config) => Results.Ok(new
        {
            cuenta = Vista(Actual(ctx)),
            diasPrueba = CuentasService.DiasPrueba,
            programaDisponible = RutaPrograma(config) is not null,
        }));

        g.MapPost("/clave", async (SolicitudClaveCuenta s, CuentasService cuentas, HttpContext ctx, CancellationToken ct) =>
        {
            await cuentas.CambiarClaveAsync(Actual(ctx), s.Actual, s.Nueva, ctx.Request.Cookies[CuentasService.Cookie]!, ct);
            return Results.NoContent();
        });

        g.MapGet("/edificios", async (CuentasService cuentas, HttpContext ctx, CancellationToken ct) =>
            Results.Ok(await cuentas.EdificiosAsync(Actual(ctx), ct)));

        g.MapPost("/edificios", async (SolicitudEdificioCuenta s, CuentasService cuentas, HttpContext ctx, CancellationToken ct) =>
        {
            var (edificio, codigo) = await cuentas.CrearEdificioAsync(Actual(ctx), s.Nombre, s.Direccion, ct);
            return Results.Ok(new { edificio, codigo, prueba = codigo is not null });
        });

        // El dueño de la cuenta abre el panel del edificio (visitas, correspondencia, directorio, reporte) sin otra clave.
        g.MapPost("/edificios/{id:guid}/panel", async (Guid id, Edificio.AdminsEdificio admins, HttpContext ctx, CancellationToken ct) =>
        {
            var cuenta = Actual(ctx);
            if (cuenta.Estado != "aprobada")
                return Results.Json(new { error = "Tu cuenta aún está en revisión." }, statusCode: StatusCodes.Status403Forbidden);
            var (admin, token) = await admins.IniciarDesdeCuentaAsync(cuenta.Id, id, ct);
            Edificio.ApiEdificio.PonerCookie(ctx, token);
            return Results.Ok(new { admin.Edificio });
        });

        g.MapPost("/licencias/{id:guid}/codigo", async (Guid id, CuentasService cuentas, HttpContext ctx, CancellationToken ct) =>
            Results.Ok(new { codigo = await cuentas.NuevoCodigoAsync(Actual(ctx), id, ct) }));

        // Ver el código actual de una licencia: pide otra vez la contraseña de la cuenta.
        g.MapPost("/licencias/{id:guid}/ver-codigo", async (Guid id, SolicitudClaveTemporal s, CuentasService cuentas, HttpContext ctx,
            CancellationToken ct) => Results.Ok(new { codigo = await cuentas.VerCodigoAsync(Actual(ctx), id, s.Clave, ct) }))
            .RequireRateLimiting("acceso");

        g.MapGet("/descargar", (HttpContext ctx, IConfiguration config) =>
        {
            if (Actual(ctx).Estado != "aprobada")
                return Results.Json(new { error = "Tu cuenta aún está en revisión." }, statusCode: StatusCodes.Status403Forbidden);
            return RutaPrograma(config) is { } ruta
                ? Results.File(ruta, "application/vnd.microsoft.portable-executable", NombreDescarga, enableRangeProcessing: true)
                : Results.Json(new { error = "El programa aún no está disponible para descargar. Comunícate con STAT." },
                    statusCode: StatusCodes.Status404NotFound);
        });
    }

    /// <summary>Revisión de cuentas desde el panel de STAT (se registran dentro del grupo protegido del panel).</summary>
    public static void MapRevisionCuentas(this RouteGroupBuilder panel, Func<HttpContext, Operador> actual)
    {
        panel.MapGet("/cuentas", async (CuentasService cuentas, CancellationToken ct) => Results.Ok(await cuentas.ListarAsync(ct)));

        panel.MapPost("/cuentas/{id:guid}/aprobar", async (Guid id, CuentasService cuentas, HttpContext ctx, CancellationToken ct) =>
        {
            await cuentas.RevisarAsync(actual(ctx), id, aprobar: true, ct);
            return Results.NoContent();
        });

        panel.MapPost("/cuentas/{id:guid}/clave", async (Guid id, SolicitudClaveTemporal s, CuentasService cuentas, HttpContext ctx, CancellationToken ct) =>
        {
            await cuentas.RestablecerClaveAsync(actual(ctx), id, s.Clave, ct);
            return Results.NoContent();
        });

        panel.MapDelete("/cuentas/{id:guid}", async (Guid id, CuentasService cuentas, HttpContext ctx, CancellationToken ct) =>
            Results.Ok(new { edificios = await cuentas.EliminarAsync(actual(ctx), id, ct) }));

        panel.MapPost("/cuentas/{id:guid}/rechazar", async (Guid id, CuentasService cuentas, HttpContext ctx, CancellationToken ct) =>
        {
            await cuentas.RevisarAsync(actual(ctx), id, aprobar: false, ct);
            return Results.NoContent();
        });
    }
}
