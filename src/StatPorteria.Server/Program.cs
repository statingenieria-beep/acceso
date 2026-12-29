using StatPorteria.Server.Residente;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.RateLimiting;
using Npgsql;
using StatPorteria.Core.Common;
using StatPorteria.Server.Api;
using StatPorteria.Server.Cuentas;
using StatPorteria.Server.Datos;
using StatPorteria.Server.Edificio;
using StatPorteria.Server.Licencias;
using StatPorteria.Server.Nube;
using StatPorteria.Server.Seguridad;
using StatPorteria.Server.Sincronizacion;

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;

// ---------- Configuración (variables de entorno del docker-compose) ----------
var conexion = config["STAT_DB"]
    ?? throw new InvalidOperationException("Falta STAT_DB (cadena de conexión a PostgreSQL).");
// Si no se define STAT_CLAVE_MAESTRA, el servidor genera una y la guarda en su carpeta de datos (volumen Docker).
var claveMaestra = string.IsNullOrWhiteSpace(config["STAT_CLAVE_MAESTRA"])
    ? ClaveMaestra.LeerOCrear(config["STAT_DATOS"] ?? "/datos")
    : config["STAT_CLAVE_MAESTRA"]!;
FirmaLicencias.ValidarClaveMaestra(claveMaestra);

// ---------- Base de datos, migraciones, primer operador y clave de firma ----------
var fuente = NpgsqlDataSource.Create(conexion);
var db = new BaseServidor(fuente);
await db.EsperarAsync(TimeSpan.FromSeconds(90));
await db.MigrarAsync();
var operadores = new Operadores(db);
await operadores.CrearInicialSiFaltaAsync(config["STAT_ADMIN_USUARIO"], config["STAT_ADMIN_NOMBRE"], config["STAT_ADMIN_CLAVE"]);
var firma = await FirmaLicencias.CargarOCrearAsync(db, claveMaestra);

builder.Services.AddSingleton(fuente);
builder.Services.AddSingleton(db);
builder.Services.AddSingleton(operadores);
builder.Services.AddSingleton(firma);
builder.Services.AddSingleton<LicenciasService>();
builder.Services.AddSingleton<SyncService>();
builder.Services.AddSingleton<AdminsEdificio>();
builder.Services.AddSingleton<PorteriaVirtual>();
builder.Services.AddSingleton<CambiosWeb>();
builder.Services.AddSingleton<CuentasService>();
builder.Services.AddSingleton(new Cofre(claveMaestra));
builder.Services.AddSingleton<PorteriasNube>();
builder.Services.AddSingleton<CompartirService>();
builder.Services.AddHttpClient();
builder.Services.AddSingleton<CloudflareAccess>();
builder.Services.AddHostedService<SincronizacionNube>();
// Los lotes de sincronización son pequeños (sin fotos); se limita el tamaño de cualquier solicitud.
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 8 * 1024 * 1024);
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase);

// Limita intentos de inicio de sesión y de activación por dirección IP (detrás de Cloudflare: CF-Connecting-IP).
var limiteAcceso = int.TryParse(config["STAT_LIMITE_ACCESO_MINUTO"], out var lim) && lim > 0 ? lim : 10;
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.AddPolicy("acceso", ctx => RateLimitPartition.GetFixedWindowLimiter(
        Api.IpCliente(ctx),
        _ => new FixedWindowRateLimiterOptions { PermitLimit = limiteAcceso, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    // Residentes, visitantes y envío de enlaces: entran con un enlace imposible de adivinar, no con contraseña. Tienen su
    // propio límite, alto, porque todo un edificio puede salir a internet por la misma dirección.
    o.AddPolicy(Api.LimiteEnlaces, ctx => RateLimitPartition.GetFixedWindowLimiter(
        "enlaces:" + Api.IpCliente(ctx),
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 300, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
});

var app = builder.Build();

// Errores de validación → 400 con mensaje en español; el resto → 500 sin detalles internos.
var manejador = new ExceptionHandlerOptions
{
    // Los errores de validación son respuestas normales al usuario: no se anotan como fallas del servidor.
    SuppressDiagnosticsCallback = e => e.Exception is ValidationException or BadHttpRequestException,
};
manejador.ExceptionHandler = async ctx =>
{
    var error = ctx.Features.Get<IExceptionHandlerFeature>()?.Error;
    (ctx.Response.StatusCode, var mensaje) = error switch
    {
        ValidationException v => (StatusCodes.Status400BadRequest, v.Message),
        BadHttpRequestException => (StatusCodes.Status400BadRequest, "La solicitud no es válida."),
        _ => (StatusCodes.Status500InternalServerError, "Error interno del servidor."),
    };
    if (ctx.Response.StatusCode == 500 && app.Environment.IsDevelopment()) mensaje += " " + error;
    await ctx.Response.WriteAsJsonAsync(new { error = mensaje });
};
app.UseExceptionHandler(manejador);

app.Use(async (ctx, next) =>
{
    var h = ctx.Response.Headers;
    h["X-Content-Type-Options"] = "nosniff";
    h["X-Frame-Options"] = "DENY";
    h["Referrer-Policy"] = "no-referrer";
    h["Content-Security-Policy"] = "default-src 'self'; img-src 'self' data: blob:; style-src 'self'; script-src 'self'; frame-ancestors 'none'; form-action 'self'";
    h["Cache-Control"] = ctx.Request.Path.StartsWithSegments("/api") ? "no-store" : "no-cache";
    await next();
});

// Desde internet (túnel de Cloudflare) solo se abre lo de los edificios y los PC de portería.
// El panel de STAT (edificios, licencias, operadores) se abre desde internet solo con un token válido de Cloudflare
// Access (código al correo), configurado desde la red local; o con STAT_PANEL_INTERNET=1.
var panelStatEnInternet = config["STAT_PANEL_INTERNET"] == "1";
app.Use(async (ctx, next) =>
{
    if (AccesoInternet.DesdeInternet(ctx.Request))
    {
        ctx.Response.Headers["Strict-Transport-Security"] = "max-age=31536000";
        if (!panelStatEnInternet && !AccesoInternet.Permitido(ctx.Request.Path)
            && await ctx.RequestServices.GetRequiredService<CloudflareAccess>()
                .ValidarAsync(ctx.Request.Headers[CloudflareAccess.Cabecera].ToString(), ctx.RequestAborted) is null)
        {
            if (ctx.Request.Path == "/" || ctx.Request.Path == "/index.html") { ctx.Response.Redirect("/edificio/"); return; }
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            await ctx.Response.WriteAsJsonAsync(new { error = "No disponible desde internet." });
            return;
        }
    }
    await next();
});

app.UseRateLimiter();
app.UseDefaultFiles();
app.UseStaticFiles();
// Video de ayuda. Las páginas, el celular y el programa del PC enlazan a /tutorial: si el video cambia, solo se cambia aquí.
app.MapGet("/tutorial", () => Results.Redirect("https://www.youtube.com/watch?v=ZxwN7aRNrg0"));
app.MapApi();
app.MapApiEdificio();
app.MapApiCuentas();
app.MapApiMovil();
app.MapApiResidente();
StatPorteria.Server.Residente.ApiResidente.MapPuesto(app);
app.MapApiActualizacion();

app.Run();

/// <summary>Visible para las pruebas (WebApplicationFactory).</summary>
public partial class Program;
