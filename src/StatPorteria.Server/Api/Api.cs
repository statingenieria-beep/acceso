using System.Reflection;
using StatPorteria.Server.Cuentas;
using StatPorteria.Server.Datos;
using StatPorteria.Server.Licencias;
using StatPorteria.Server.Nube;
using StatPorteria.Server.Seguridad;
using StatPorteria.Server.Sincronizacion;

namespace StatPorteria.Server.Api;

public sealed record SolicitudSesion(string? Usuario, string? Clave);
public sealed record SolicitudCuentaPuesto(string? Correo, string? Clave);
public sealed record SolicitudClave(string? Actual, string? Nueva);
public sealed record SolicitudConfirmarClave(string? Clave);
public sealed record SolicitudEliminarEdificio(string? Nombre);
public sealed record SolicitudOperador(string? Usuario, string? Nombre, string? Clave);
public sealed record SolicitudEdificio(string? Nombre, string? Nit, string? Contacto);
public sealed record SolicitudLicencia(int Puestos, DateOnly Vence, string? Nota);
/// <param name="Edificio">Edificio al que pertenecen los datos que ya tiene el PC (si tiene).</param>
public sealed record SolicitudAccess(string? Equipo, string? Aud);

public sealed record SolicitudActivacion(string? Codigo, string? Nombre, Guid? Edificio = null);

public static class Api
{
    private const string ClaveOperador = "stat.operador";
    public const string CabeceraCsrf = "X-Stat";
    public const string LimiteEnlaces = "enlaces";

    public static string Version { get; } =
        typeof(Api).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "1.0.0";

    public static string IpCliente(HttpContext ctx) =>
        ctx.Request.Headers["CF-Connecting-IP"].FirstOrDefault()
        ?? ctx.Connection.RemoteIpAddress?.ToString()
        ?? "desconocida";

    private static Operador Actual(HttpContext ctx) => (Operador)ctx.Items[ClaveOperador]!;

    private static void Cookie(HttpContext ctx, string token) =>
        ctx.Response.Cookies.Append(Operadores.Cookie, token, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Secure = ctx.Request.IsHttps || ctx.Request.Headers["X-Forwarded-Proto"] == "https",
            Path = "/",
            MaxAge = Operadores.DuracionSesion,
        });

    public static void MapApi(this WebApplication app)
    {
        app.MapGet("/salud", () => Results.Ok(new { estado = "ok", version = Version }));

        app.MapGet("/api/licencia/clave-publica", (FirmaLicencias f) => Results.Text(f.ClavePublicaPem, "text/plain"));

        // ---------- Sesión del panel de STAT ----------
        // Primer uso: mientras no haya operadores, el panel pide crear el administrador.
        app.MapGet("/api/estado", async (Operadores ops, CancellationToken ct) =>
            Results.Ok(new { configurado = await ops.HayOperadoresAsync(ct), version = Version }));

        app.MapPost("/api/configurar", async (SolicitudOperador s, Operadores ops, HttpContext ctx, CancellationToken ct) =>
        {
            await ops.CrearPrimeroAsync(s.Usuario, s.Nombre, s.Clave, ct);
            var (op, token) = await ops.IniciarSesionAsync(s.Usuario, s.Clave, ct);
            Cookie(ctx, token);
            return Results.Ok(new { op.Usuario, op.Nombre });
        }).RequireRateLimiting("acceso");

        app.MapPost("/api/sesion", async (SolicitudSesion s, Operadores ops, HttpContext ctx, CancellationToken ct) =>
        {
            var (op, token) = await ops.IniciarSesionAsync(s.Usuario, s.Clave, ct);
            Cookie(ctx, token);
            return Results.Ok(new { op.Usuario, op.Nombre });
        }).RequireRateLimiting("acceso");

        var panel = app.MapGroup("/api").AddEndpointFilter(async (ctx, next) =>
        {
            var http = ctx.HttpContext;
            var ops = http.RequestServices.GetRequiredService<Operadores>();
            var token = http.Request.Cookies[Operadores.Cookie];
            if (await ops.DeTokenAsync(token, http.RequestAborted) is not { } op)
                return Results.Json(new { error = "Inicia sesión." }, statusCode: StatusCodes.Status401Unauthorized);
            // Protección CSRF: los cambios exigen una cabecera que un formulario de otro sitio no puede enviar.
            if (!HttpMethods.IsGet(http.Request.Method) && http.Request.Headers[CabeceraCsrf] != "1")
                return Results.Json(new { error = "Solicitud rechazada." }, statusCode: StatusCodes.Status403Forbidden);
            http.Items[ClaveOperador] = op;
            return await next(ctx);
        });

        panel.MapDelete("/sesion", async (Operadores ops, HttpContext ctx, CancellationToken ct) =>
        {
            await ops.CerrarSesionAsync(ctx.Request.Cookies[Operadores.Cookie], ct);
            ctx.Response.Cookies.Delete(Operadores.Cookie);
            return Results.NoContent();
        });

        panel.MapGet("/yo", (HttpContext ctx) => { var o = Actual(ctx); return Results.Ok(new { o.Usuario, o.Nombre }); });

        panel.MapPost("/yo/clave", async (SolicitudClave s, Operadores ops, HttpContext ctx, CancellationToken ct) =>
        {
            await ops.CambiarClaveAsync(Actual(ctx), s.Actual, s.Nueva, ct);
            ctx.Response.Cookies.Delete(Operadores.Cookie);
            return Results.NoContent();
        });

        panel.MapPost("/operadores", async (SolicitudOperador s, Operadores ops, HttpContext ctx, CancellationToken ct) =>
        {
            var o = await ops.CrearAsync(Actual(ctx), s.Usuario, s.Nombre, s.Clave, ct);
            return Results.Ok(new { o.Usuario, o.Nombre });
        });

        // Panel de STAT desde internet con Cloudflare Access. Se configura solo desde la red local.
        panel.MapGet("/acceso-internet", async (CloudflareAccess access, HttpContext ctx, CancellationToken ct) =>
        {
            var cfg = await access.ConfigAsync(ct);
            return Results.Ok(new { equipo = cfg?.Equipo, aud = cfg?.Aud, desdeInternet = AccesoInternet.DesdeInternet(ctx.Request) });
        });
        panel.MapPut("/acceso-internet", async (SolicitudAccess s, CloudflareAccess access, HttpContext ctx, CancellationToken ct) =>
        {
            if (AccesoInternet.DesdeInternet(ctx.Request))
                return Results.Json(new { error = "Esto solo se cambia desde la red local." }, statusCode: StatusCodes.Status403Forbidden);
            await access.GuardarAsync(s.Equipo, s.Aud, ct);
            var bd = ctx.RequestServices.GetRequiredService<BaseServidor>();
            await using (var c = await bd.AbrirAsync(ct))
                await bd.AuditarAsync(c, null, Actual(ctx).Id, null,
                    string.IsNullOrWhiteSpace(s.Equipo) ? "Panel desde internet desactivado" : "Panel desde internet configurado", s.Equipo, ct);
            return Results.NoContent();
        });

        panel.MapGet("/auditoria", async (BaseServidor db, CancellationToken ct) => Results.Ok(await db.AuditoriaAsync(300, ct)));

        // ---------- Edificios y licencias ----------
        panel.MapGet("/edificios", async (LicenciasService l, CancellationToken ct) => Results.Ok(await l.ListarEdificiosAsync(ct)));

        panel.MapPost("/edificios", async (SolicitudEdificio s, LicenciasService l, HttpContext ctx, CancellationToken ct) =>
            Results.Ok(await l.GuardarEdificioAsync(Actual(ctx), null, s.Nombre, s.Nit, s.Contacto, ct)));

        panel.MapPut("/edificios/{id:guid}", async (Guid id, SolicitudEdificio s, LicenciasService l, HttpContext ctx, CancellationToken ct) =>
            Results.Ok(await l.GuardarEdificioAsync(Actual(ctx), id, s.Nombre, s.Nit, s.Contacto, ct)));

        panel.MapPost("/edificios/{id:guid}/eliminar", async (Guid id, SolicitudEliminarEdificio s, LicenciasService l, PorteriasNube nube,
            HttpContext ctx, CancellationToken ct) =>
        {
            var porterias = new List<Guid>();
            foreach (var lic in await l.ListarLicenciasAsync(id, ct))
                if (await nube.PorteriaDeLicenciaAsync(lic.Id, ct) is { } p) porterias.Add(p);
            await l.EliminarEdificioAsync(Actual(ctx), id, s.Nombre, ct);
            foreach (var p in porterias) nube.Olvidar(p);
            return Results.NoContent();
        });

        panel.MapGet("/edificios/{id:guid}/licencias", async (Guid id, LicenciasService l, CancellationToken ct) =>
            Results.Ok(await l.ListarLicenciasAsync(id, ct)));

        panel.MapPost("/edificios/{id:guid}/licencias", async (Guid id, SolicitudLicencia s, LicenciasService l, HttpContext ctx, CancellationToken ct) =>
        {
            var (licencia, codigo) = await l.CrearLicenciaAsync(Actual(ctx), id, s.Puestos, s.Vence, s.Nota, ct);
            return Results.Ok(new { licencia, codigo });
        });

        panel.MapGet("/licencias", async (LicenciasService l, CancellationToken ct) =>
            Results.Ok(new { hoy = l.Hoy(), licencias = await l.ResumenLicenciasAsync(ct) }));
        panel.MapPut("/licencias/{id:guid}", async (Guid id, SolicitudLicencia s, LicenciasService l, HttpContext ctx, CancellationToken ct) =>
        {
            await l.ActualizarLicenciaAsync(Actual(ctx), id, s.Puestos, s.Vence, ct);
            return Results.NoContent();
        });

        panel.MapDelete("/licencias/{id:guid}", async (Guid id, LicenciasService l, PorteriasNube nube, HttpContext ctx, CancellationToken ct) =>
        {
            var porteria = await nube.PorteriaDeLicenciaAsync(id, ct);
            await l.EliminarLicenciaAsync(Actual(ctx), id, ct);
            if (porteria is { } p) nube.Olvidar(p);
            return Results.NoContent();
        });

        panel.MapPost("/licencias/{id:guid}/suspender", async (Guid id, LicenciasService l, HttpContext ctx, CancellationToken ct) =>
        {
            await l.CambiarEstadoAsync(Actual(ctx), id, activa: false, ct);
            return Results.NoContent();
        });

        panel.MapPost("/licencias/{id:guid}/reactivar", async (Guid id, LicenciasService l, HttpContext ctx, CancellationToken ct) =>
        {
            await l.CambiarEstadoAsync(Actual(ctx), id, activa: true, ct);
            return Results.NoContent();
        });

        panel.MapPost("/licencias/{id:guid}/codigo", async (Guid id, LicenciasService l, HttpContext ctx, CancellationToken ct) =>
            Results.Ok(new { codigo = await l.NuevoCodigoAsync(Actual(ctx), id, ct) }));

        // Ver el código actual: pide otra vez la contraseña del operador.
        panel.MapPost("/licencias/{id:guid}/ver-codigo", async (Guid id, SolicitudConfirmarClave s, LicenciasService l, Operadores ops,
            HttpContext ctx, CancellationToken ct) =>
        {
            await ops.ConfirmarClaveAsync(Actual(ctx), s.Clave, ct);
            return Results.Ok(new { codigo = await l.VerCodigoAsync(Actual(ctx), id, ct) });
        }).RequireRateLimiting("acceso");

        panel.MapGet("/licencias/{id:guid}/puestos", async (Guid id, LicenciasService l, CancellationToken ct) =>
            Results.Ok(await l.ListarPuestosAsync(id, ct)));

        panel.MapPost("/puestos/{id:guid}/desactivar", async (Guid id, LicenciasService l, HttpContext ctx, CancellationToken ct) =>
        {
            await l.DesactivarPuestoAsync(Actual(ctx), id, ct);
            return Results.NoContent();
        });

        // ---------- Cuentas de clientes (registro web) ----------
        panel.MapRevisionCuentas(Actual);

        // ---------- Programa de portería (puestos) ----------
        app.MapPost("/api/puestos/activar", async (SolicitudActivacion s, LicenciasService l, CancellationToken ct) =>
        {
            var (token, licencia) = await l.ActivarPuestoAsync(s.Codigo, s.Nombre, "pc", ct, s.Edificio);
            return Results.Ok(new { token, licencia });
        }).RequireRateLimiting("acceso");

        app.MapGet("/api/puestos/licencia", async (HttpContext ctx, LicenciasService l, CancellationToken ct) =>
        {
            return await l.LicenciaDePuestoAsync(TokenPuesto(ctx), ct) is { } licencia
                ? Results.Ok(licencia)
                : Results.Json(new { error = "Puesto no activado o desactivado." }, statusCode: StatusCodes.Status401Unauthorized);
        });

        // El dueño de la cuenta de cliente entra al programa del PC con el correo y la clave de la web.
        app.MapPost("/api/puestos/cuenta", async (SolicitudCuentaPuesto s, HttpContext ctx, LicenciasService l, Cuentas.CuentasService cuentas,
            CancellationToken ct) =>
        {
            if (await l.EdificioDePuestoAsync(TokenPuesto(ctx), ct) is not { } edificio)
                return Results.Json(new { error = "Puesto no activado o desactivado." }, statusCode: StatusCodes.Status401Unauthorized);
            var nombre = await cuentas.VerificarDuenoAsync(edificio, s.Correo, s.Clave, ct);
            return Results.Ok(new { nombre });
        }).RequireRateLimiting("acceso");

        // El programa envía lotes de cambios; la respuesta trae la licencia renovada.
        app.MapPost("/api/sync/subir", async (SolicitudSubida s, HttpContext ctx, SyncService sync, CancellationToken ct) =>
        {
            var (resultado, recibidos, licencia, mensaje, comandos) = await sync.SubirAsync(TokenPuesto(ctx), s.Cambios, s.Aplicados,
                ctx.Request.Headers["X-Stat-Programa"].ToString(), ct);
            return resultado switch
            {
                ResultadoSubida.Aceptada => Results.Ok(new { recibidos, licencia, comandos }),
                ResultadoSubida.LicenciaNoVigente => Results.Json(new { error = mensaje, licencia }, statusCode: StatusCodes.Status403Forbidden),
                _ => Results.Json(new { error = mensaje }, statusCode: StatusCodes.Status401Unauthorized),
            };
        });

        // Datos compartidos: el PC sube sus registros y baja los de las demás porterías del edificio.
        app.MapPost("/api/sync/compartir", async (SolicitudCompartir s, HttpContext ctx, CompartirService compartir, CancellationToken ct) =>
        {
            var (resultado, respuesta, licencia, mensaje) = await compartir.CompartirAsync(TokenPuesto(ctx), s,
                ctx.Request.Headers["X-Stat-Programa"].ToString(), ct);
            return resultado switch
            {
                ResultadoSubida.Aceptada => Results.Ok(respuesta),
                ResultadoSubida.LicenciaNoVigente => Results.Json(new { error = mensaje, licencia }, statusCode: StatusCodes.Status403Forbidden),
                _ => Results.Json(new { error = mensaje }, statusCode: StatusCodes.Status401Unauthorized),
            };
        });

        panel.MapGet("/edificios/{id:guid}/datos", async (Guid id, SyncService sync, CancellationToken ct) =>
            Results.Ok(await sync.ResumenAsync(id, ct)));
    }

    private static string? TokenPuesto(HttpContext ctx)
    {
        var auth = ctx.Request.Headers.Authorization.ToString();
        return auth.StartsWith("Bearer ", StringComparison.Ordinal) ? auth[7..].Trim() : null;
    }
}
