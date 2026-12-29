using Npgsql;
using StatPorteria.Core.Correspondencia;
using StatPorteria.Core.Directorio;
using StatPorteria.Core.Reportes;
using StatPorteria.Core.Visitas;
using StatPorteria.Server.Api;
using StatPorteria.Server.Datos;

namespace StatPorteria.Server.Edificio;

/// <summary>Panel web del administrador de cada edificio: /edificio (página) y /api/edificio/* (datos).</summary>
public static class ApiEdificio
{
    private const string Clave = "stat.admin-edificio";

    internal static AdminEdificio Actual(HttpContext ctx) => (AdminEdificio)ctx.Items[Clave]!;

    public static void PonerCookie(HttpContext ctx, string token) =>
        ctx.Response.Cookies.Append(AdminsEdificio.Cookie, token, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Secure = ctx.Request.IsHttps || ctx.Request.Headers["X-Forwarded-Proto"] == "https",
            Path = "/",
            MaxAge = AdminsEdificio.DuracionSesion,
        });

    public static void MapApiEdificio(this WebApplication app)
    {
        app.MapPost("/api/edificio/sesion", async (SolicitudSesion s, AdminsEdificio admins, HttpContext ctx, CancellationToken ct) =>
        {
            var (admin, token) = await admins.IniciarSesionAsync(s.Usuario, s.Clave, Api.Api.IpCliente(ctx), ct);
            PonerCookie(ctx, token);
            return Results.Ok(new { admin.Usuario, admin.Nombre, admin.Edificio });
        }).RequireRateLimiting("acceso");

        var g = app.MapGroup("/api/edificio").AddEndpointFilter(async (ctx, next) =>
        {
            var http = ctx.HttpContext;
            var admins = http.RequestServices.GetRequiredService<AdminsEdificio>();
            if (await admins.DeTokenAsync(http.Request.Cookies[AdminsEdificio.Cookie], http.RequestAborted) is not { } admin)
                return Results.Json(new { error = "Inicia sesión." }, statusCode: StatusCodes.Status401Unauthorized);
            if (!HttpMethods.IsGet(http.Request.Method) && http.Request.Headers[Api.Api.CabeceraCsrf] != "1")
                return Results.Json(new { error = "Solicitud rechazada." }, statusCode: StatusCodes.Status403Forbidden);
            http.Items[Clave] = admin;
            return await next(ctx);
        });
        Residente.ApiResidente.MapAdmin(g);

        g.MapDelete("/sesion", async (AdminsEdificio admins, HttpContext ctx, CancellationToken ct) =>
        {
            await admins.CerrarSesionAsync(ctx.Request.Cookies[AdminsEdificio.Cookie], ct);
            ctx.Response.Cookies.Delete(AdminsEdificio.Cookie);
            return Results.NoContent();
        });

        g.MapGet("/yo", async (HttpContext ctx, BaseServidor db, CancellationToken ct) =>
        {
            var a = Actual(ctx);
            await using var c = await db.AbrirAsync(ct);
            await using var q = new NpgsqlCommand(
                """
                SELECT p.ultima_sync, p.nombre, p.programa_version, l.vence, l.estado, l.puestos,
                       (SELECT count(*) FROM puestos x WHERE x.licencia_id = l.id AND x.activo AND x.tipo <> 'nube')::int
                FROM puestos p JOIN licencias l ON l.id = p.licencia_id WHERE p.id = $1
                """, c);
            q.Parameters.AddWithValue(a.PuestoId);
            await using var r = await q.ExecuteReaderAsync(ct);
            await r.ReadAsync(ct);
            return Results.Ok(new
            {
                a.Usuario, a.Nombre, a.Edificio, a.DesdeCuenta,
                puesto = r.GetString(1),
                ultimaSync = r.IsDBNull(0) ? (DateTime?)null : r.GetDateTime(0),
                programa = r.IsDBNull(2) ? null : r.GetString(2),
                // Los programas anteriores a 1.2.0 no envían versión ni aplican cambios del panel.
                recibeCambios = !r.IsDBNull(2) && Version.TryParse(r.GetString(2), out var v) && v >= new Version(1, 2, 0),
                licencia = new { vence = r.GetFieldValue<DateOnly>(3), estado = r.GetString(4), puestos = r.GetInt32(5), puestosActivos = r.GetInt32(6) },
            });
        });

        // El administrador también puede bajar el programa (para reinstalar o agregar otro PC de portería).
        g.MapGet("/descargar", (IConfiguration config) => Cuentas.ApiCuentas.RutaPrograma(config) is { } ruta
            ? Results.File(ruta, "application/vnd.microsoft.portable-executable", Cuentas.ApiCuentas.NombreDescarga, enableRangeProcessing: true)
            : Results.Json(new { error = "El programa aún no está disponible para descargar. Comunícate con STAT." }, statusCode: 404));

        g.MapGet("/accesos", async (AdminsEdificio admins, HttpContext ctx, CancellationToken ct) =>
            Results.Ok(await admins.AccesosAsync(ctx.Request.Cookies[AdminsEdificio.Cookie]!, Actual(ctx).PuestoId, ct)));

        g.MapPost("/elegir", async (SolicitudElegir s, AdminsEdificio admins, HttpContext ctx, CancellationToken ct) =>
        {
            var a = await admins.ElegirAsync(ctx.Request.Cookies[AdminsEdificio.Cookie]!, s.PuestoId, ct);
            return Results.Ok(new { a.Edificio });
        });

        g.MapGet("/resumen", async (HttpContext ctx, PorteriaVirtual pv, CancellationToken ct) =>
        {
            var a = Actual(ctx);
            var db = await DatosAsync(ctx, pv, ct);
            var visitas = new VisitasService(db, a.ComoUsuario);
            return Results.Ok(new
            {
                dentro = visitas.ContarDentro(),
                ingresosHoy = visitas.ContarIngresosDesde(DateTime.Today),
                pendientes = new CorrespondenciaService(db, a.ComoUsuario).ContarPendientes(),
            });
        });

        g.MapGet("/visitas", async (string? texto, bool? dentro, string? cedula, string? placa, HttpContext ctx, PorteriaVirtual pv, CancellationToken ct) =>
        {
            var a = Actual(ctx);
            var db = await DatosAsync(ctx, pv, ct);
            var lista = new VisitasService(db, a.ComoUsuario).Listar(new FiltroVisitas
            {
                Texto = Corto(texto), SoloDentro = dentro == true, Limite = 500, Placa = Corto(placa),
                Documento = string.IsNullOrWhiteSpace(cedula) ? null : Corto(cedula),
            });
            return Results.Ok(lista.Select(v => new
            {
                v.Id, visitante = v.NombreCompleto, cedula = v.DocumentoEnmascarado, v.Destino, v.Visitado, v.Autorizo, v.Placa,
                v.Ingreso, v.Salida, v.Dentro, prueba = v.EsPrueba, registro = v.RegistroIngreso, registroSalida = v.RegistroSalida,
                porteriaEntrada = v.PorteriaIngreso, porteriaSalida = v.PorteriaSalida,
            }));
        });

        g.MapGet("/correspondencia", async (string? texto, bool? pendientes, HttpContext ctx, PorteriaVirtual pv, CancellationToken ct) =>
        {
            var a = Actual(ctx);
            var db = await DatosAsync(ctx, pv, ct);
            var lista = new CorrespondenciaService(db, a.ComoUsuario).Listar(new FiltroEnvios { Texto = Corto(texto), SoloPendientes = pendientes == true, Limite = 500 });
            return Results.Ok(lista.Select(e => new
            {
                e.Id, e.Destino, e.Destinatario, e.Remitente, e.Descripcion, e.Guia, e.Recibido, e.Entregado, e.EntregadoA,
                e.UltimoAviso, canal = e.CanalUltimoAviso?.ToString(), e.Avisos, e.Estado, prueba = e.EsPrueba,
                recibidoPor = e.RecibidoPor, entregadoPor = e.EntregadoPor,
            }));
        });

        g.MapGet("/metricas", async (int? meses, HttpContext ctx, PorteriaVirtual pv, CancellationToken ct) =>
            Results.Ok(Metricas.Mensuales(await DatosAsync(ctx, pv, ct), meses ?? 12)));

        g.MapGet("/directorio", async (HttpContext ctx, PorteriaVirtual pv, CancellationToken ct) =>
        {
            var a = Actual(ctx);
            var db = await DatosAsync(ctx, pv, ct);
            var dir = new DirectorioService(db, a.ComoUsuario);
            var contactos = dir.ListarContactos().ToLookup(c => c.PlaceId);
            return Results.Ok(dir.ListarDestinos().Select(p => new
            {
                p.Id, destino = p.DisplayName, tipo = (int)p.Kind, nombre = p.Label,
                contactos = contactos[p.Id].Select(c => new
                {
                    c.Id, nombre = c.FullName, tipo = c.Kind.ToString(), tipoId = (int)c.Kind, telefono = c.Phone, correo = c.Email,
                    whatsapp = c.WhatsAppOptIn, avisoCorreo = c.EmailOptIn,
                }),
            }));
        });

        // ---------- Cambios al directorio (los aplica el PC de portería en su próxima sincronización) ----------
        // En una portería sin PC (en la nube) el cambio se aplica de una vez.
        g.MapPost("/destinos", async (SolicitudDestino s, CambiosWeb cw, Nube.PorteriasNube nube, HttpContext ctx, CancellationToken ct) =>
            await Aplicar(nube, ctx, await cw.GuardarDestinoAsync(Actual(ctx), s, ct)));
        g.MapPost("/destinos/{id:long}/desactivar", async (long id, CambiosWeb cw, Nube.PorteriasNube nube, HttpContext ctx, CancellationToken ct) =>
            await Aplicar(nube, ctx, await cw.DesactivarDestinoAsync(Actual(ctx), id, ct)));
        g.MapPost("/contactos", async (SolicitudContacto s, CambiosWeb cw, Nube.PorteriasNube nube, HttpContext ctx, CancellationToken ct) =>
            await Aplicar(nube, ctx, await cw.GuardarContactoAsync(Actual(ctx), s, ct)));
        g.MapPost("/destinos/{id:long}/eliminar", async (long id, CambiosWeb cw, Nube.PorteriasNube nube, HttpContext ctx, CancellationToken ct) =>
            await Aplicar(nube, ctx, await cw.EliminarDestinoAsync(Actual(ctx), id, ct)));
        g.MapPost("/contactos/{id:long}/eliminar", async (long id, CambiosWeb cw, Nube.PorteriasNube nube, HttpContext ctx, CancellationToken ct) =>
            await Aplicar(nube, ctx, await cw.EliminarContactoAsync(Actual(ctx), id, ct)));
        g.MapPost("/contactos/{id:long}/desactivar", async (long id, CambiosWeb cw, Nube.PorteriasNube nube, HttpContext ctx, CancellationToken ct) =>
            await Aplicar(nube, ctx, await cw.DesactivarContactoAsync(Actual(ctx), id, ct)));
        UsuariosWeb.Mapear(g);
        ImportacionWeb.Mapear(g);

        g.MapGet("/cambios", async (CambiosWeb cw, HttpContext ctx, CancellationToken ct) => Results.Ok(await cw.RecientesAsync(Actual(ctx), ct)));

        g.MapGet("/reporte", async (int anio, int mes, bool? pruebas, HttpContext ctx, PorteriaVirtual pv, BaseServidor bs, CancellationToken ct) =>
        {
            var a = Actual(ctx);
            var db = await DatosAsync(ctx, pv, ct);
            var reporte = ReporteMensual.Generar(db, a.ComoUsuario, anio, mes, pruebas == true);
            var archivo = Path.Combine(Path.GetTempPath(), $"stat-reporte-{Guid.NewGuid():N}.xlsx");
            try
            {
                reporte.Guardar(archivo);
                var bytes = await File.ReadAllBytesAsync(archivo, ct);
                await using (var c = await bs.AbrirAsync(ct))
                    await bs.AuditarAsync(c, null, null, a.EdificioId, "Reporte descargado (web)", $"{anio}-{mes:00} por {a.Usuario}", ct);
                return Results.File(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", reporte.NombreSugerido);
            }
            finally
            {
                try { File.Delete(archivo); } catch (IOException) { }
            }
        });
    }

    /// <summary>
    /// Datos que ve el panel: con datos compartidos, la base central del edificio directamente (siempre al día y sin
    /// rearmar copias); con un PC de versión anterior, la copia que ese PC envió.
    /// </summary>
    private static async Task<Core.Datos.BaseDeDatos> DatosAsync(HttpContext ctx, PorteriaVirtual pv, CancellationToken ct)
    {
        var a = Actual(ctx);
        var nube = ctx.RequestServices.GetRequiredService<Nube.PorteriasNube>();
        return await nube.PorteriaDePuestoAsync(a.PuestoId, ct) is { } central
            ? await nube.BaseAsync(central, ct)
            : await pv.ObtenerAsync(a.PuestoId, ct);
    }

    private static async Task<IResult> Aplicar(Nube.PorteriasNube nube, HttpContext ctx, long id)
    {
        await nube.SincronizarPuestoAsync(Actual(ctx).PuestoId, ctx.RequestAborted);
        return Results.Ok(new { id });
    }

    private static string? Corto(string? texto) => texto is { Length: > 100 } ? texto[..100] : texto;
}

public sealed record SolicitudElegir(Guid PuestoId);
