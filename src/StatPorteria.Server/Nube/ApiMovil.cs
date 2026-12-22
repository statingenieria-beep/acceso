using Npgsql;
using StatPorteria.Core.Common;
using StatPorteria.Core.Correspondencia;
using StatPorteria.Core.Datos;
using StatPorteria.Core.Directorio;
using StatPorteria.Core.Licencias;
using StatPorteria.Core.Usuarios;
using StatPorteria.Core.Visitas;
using StatPorteria.Server.Datos;
using StatPorteria.Server.Seguridad;

namespace StatPorteria.Server.Nube;

public sealed record SolicitudActivarCelular(string? Codigo, string? Nombre, PrimerAdministrador? Admin);
public sealed record SolicitudSesionMovil(string? Usuario, string? Clave);
public sealed record SolicitudIngreso(string? Documento, string? Nombres, string? Apellidos, long PlaceId, long? ContactId,
    bool AutorizoVisitado, string? Autorizador, bool ConVehiculo, string? Placa, string? Foto, bool AceptoDatos = false,
    string? CodigoPase = null, bool Confirmado = false);
public sealed record SolicitudRecibir(long PlaceId, long ContactId, string? Remitente, string? Descripcion, string? Guia);
public sealed record SolicitudAviso(string? Canal);
public sealed record SolicitudEntregar(string? Recibe);
public sealed record SolicitudClaveMovil(string? Actual, string? Nueva);
public sealed record SolicitudUsuarioMovil(string? Usuario, string? Nombre, int Rol, string? Clave);
public sealed record SolicitudRestablecer(string? Clave);

/// <summary>Contexto de cada solicitud de la app del celular: celular, portería y usuario con sesión.</summary>
public sealed record SesionMovil(Celular Celular, BaseDeDatos Base, Usuario Usuario);

/// <summary>App del celular para porterías sin PC: /movil (página instalable) y /api/movil/* (datos).</summary>
public static class ApiMovil
{
    public const string CookieCelular = "stat_celular";
    public const string CookieSesion = "stat_movil";
    public static readonly TimeSpan DuracionSesion = TimeSpan.FromHours(12);
    private const string Clave = "stat.movil";

    private static SesionMovil Actual(HttpContext ctx) => (SesionMovil)ctx.Items[Clave]!;

    private static void Cookie(HttpContext ctx, string nombre, string valor, TimeSpan duracion) =>
        ctx.Response.Cookies.Append(nombre, valor, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Secure = ctx.Request.IsHttps || ctx.Request.Headers["X-Forwarded-Proto"] == "https",
            Path = "/",
            MaxAge = duracion,
        });

    private static bool SinCsrf(HttpContext ctx) => ctx.Request.Headers[Api.Api.CabeceraCsrf] != "1";

    private static IResult Rechazo(string error, int codigo) => Results.Json(new { error }, statusCode: codigo);

    public static void MapApiMovil(this WebApplication app)
    {
        app.MapPost("/api/movil/activar", async (SolicitudActivarCelular s, PorteriasNube nube, HttpContext ctx, CancellationToken ct) =>
        {
            if (SinCsrf(ctx)) return Rechazo("Solicitud rechazada.", 403);
            try
            {
                var (token, celular) = await nube.ActivarCelularAsync(s.Codigo, s.Nombre, s.Admin, ct);
                Cookie(ctx, CookieCelular, token, TimeSpan.FromDays(400));
                return Results.Ok(new { celular = celular.Nombre, celular.Edificio });
            }
            catch (ValidationException e) when (e.Message == PorteriasNube.FaltaAdministrador)
            {
                return Results.Json(new { error = e.Message, necesitaAdministrador = true }, statusCode: 400);
            }
        }).RequireRateLimiting("acceso");

        app.MapGet("/api/movil/estado", async (PorteriasNube nube, BaseServidor db, HttpContext ctx, CancellationToken ct) =>
        {
            if (await nube.CelularAsync(ctx.Request.Cookies[CookieCelular], ct) is not { } celular)
                return Results.Ok(new { celular = (object?)null, usuario = (object?)null });
            var u = await UsuarioDeSesionAsync(ctx, db, nube, celular, ct);
            return Results.Ok(new
            {
                celular = new { nombre = celular.Nombre, edificio = celular.Edificio },
                usuario = u is { } x ? new { x.Usuario.Nombre, usuario = x.Usuario.NombreUsuario, rol = x.Usuario.Rol.ToString(), debeCambiar = x.DebeCambiar } : null,
            });
        });

        app.MapPost("/api/movil/sesion", async (SolicitudSesionMovil s, PorteriasNube nube, BaseServidor db, HttpContext ctx, CancellationToken ct) =>
        {
            if (SinCsrf(ctx)) return Rechazo("Solicitud rechazada.", 403);
            if (await nube.CelularAsync(ctx.Request.Cookies[CookieCelular], ct) is not { } celular)
                return Rechazo("Este celular no está activado o fue desactivado.", 401);
            var base_ = await nube.BaseAsync(celular.PorteriaId, ct);
            var usuarios = new UsuariosService(base_);
            Usuario u;
            if (UsuariosService.EsCorreo(s.Usuario))
            {
                // El dueño de la cuenta entra con el correo y la clave de la web; su usuario administrador se crea o se
                // pone al día en la portería.
                var cuentas = ctx.RequestServices.GetRequiredService<Cuentas.CuentasService>();
                var nombre = await cuentas.VerificarDuenoAsync(celular.EdificioId, s.Usuario, s.Clave, ct);
                u = usuarios.AsegurarDuenoCuenta(s.Usuario, nombre, s.Clave);
            }
            else u = usuarios.IniciarSesion(s.Usuario, s.Clave);
            var token = Tokens.Nuevo();
            await using (var c = await db.AbrirAsync(ct))
            {
                await using (var limpiar = new NpgsqlCommand("DELETE FROM sesiones_movil WHERE expira < now()", c))
                    await limpiar.ExecuteNonQueryAsync(ct);
                await using var ins = new NpgsqlCommand(
                    "INSERT INTO sesiones_movil(token_hash, puesto_id, usuario_local, expira) VALUES ($1, $2, $3, $4)", c);
                ins.Parameters.AddWithValue(Tokens.Hash(token));
                ins.Parameters.AddWithValue(celular.PuestoId);
                ins.Parameters.AddWithValue(u.Id);
                ins.Parameters.AddWithValue(DateTime.UtcNow + DuracionSesion);
                await ins.ExecuteNonQueryAsync(ct);
            }
            Cookie(ctx, CookieSesion, token, DuracionSesion);
            nube.SincronizarLuego(celular.PorteriaId);
            return Results.Ok(new { u.Nombre, rol = u.Rol.ToString(), debeCambiar = usuarios.DebeCambiarContrasena(u) });
        }).RequireRateLimiting("acceso");

        app.MapDelete("/api/movil/sesion", async (BaseServidor db, HttpContext ctx, CancellationToken ct) =>
        {
            if (SinCsrf(ctx)) return Rechazo("Solicitud rechazada.", 403);
            if (ctx.Request.Cookies[CookieSesion] is { Length: > 0 and <= 100 } token)
            {
                await using var c = await db.AbrirAsync(ct);
                await using var d = new NpgsqlCommand("DELETE FROM sesiones_movil WHERE token_hash = $1", c);
                d.Parameters.AddWithValue(Tokens.Hash(token));
                await d.ExecuteNonQueryAsync(ct);
            }
            ctx.Response.Cookies.Delete(CookieSesion);
            return Results.NoContent();
        });

        // ---------- Con celular activado y sesión iniciada ----------
        var g = app.MapGroup("/api/movil/p").AddEndpointFilter(async (fc, next) =>
        {
            var http = fc.HttpContext;
            var nube = http.RequestServices.GetRequiredService<PorteriasNube>();
            var db = http.RequestServices.GetRequiredService<BaseServidor>();
            if (await nube.CelularAsync(http.Request.Cookies[CookieCelular], http.RequestAborted) is not { } celular)
                return Results.Json(new { error = "Este celular no está activado o fue desactivado.", activar = true }, statusCode: 401);
            if (await UsuarioDeSesionAsync(http, db, nube, celular, http.RequestAborted) is not { } u)
                return Rechazo("Inicia sesión.", 401);
            if (!HttpMethods.IsGet(http.Request.Method) && SinCsrf(http)) return Rechazo("Solicitud rechazada.", 403);
            if (u.DebeCambiar && http.Request.Path != "/api/movil/p/clave") return Rechazo("Primero cambia tu contraseña.", 403);
            http.Items[Clave] = new SesionMovil(celular, await nube.BaseAsync(celular.PorteriaId, http.RequestAborted), u.Usuario);
            var resultado = await next(fc);
            if (!HttpMethods.IsGet(http.Request.Method)) nube.SincronizarLuego(celular.PorteriaId);
            return resultado;
        });

        // Ley 1581: aviso de privacidad para mostrarle al visitante antes de registrar sus datos.
        g.MapGet("/privacidad", (HttpContext ctx) => Results.Ok(new { texto = AvisoPrivacidad.Texto(Actual(ctx).Celular.Edificio) }));

        g.MapGet("/inicio", (HttpContext ctx) =>
        {
            var s = Actual(ctx);
            var visitas = new VisitasService(s.Base, s.Usuario) { Porteria = s.Celular.Nombre };
            var lic = new ControlLicencia(s.Base).Evaluar();
            return Results.Ok(new
            {
                dentro = visitas.ContarDentro(),
                ingresosHoy = visitas.ContarIngresosDesde(DateTime.Today),
                pendientes = new CorrespondenciaService(s.Base, s.Usuario).ContarPendientes(),
                licencia = new { lic.PermiteRegistrar, lic.PermiteOperar, nivel = lic.Nivel.ToString(), lic.Mensaje },
                usuario = new { s.Usuario.Nombre, rol = s.Usuario.Rol.ToString() },
                celular = s.Celular.Nombre, edificio = s.Celular.Edificio,
            });
        });

        g.MapGet("/directorio", (HttpContext ctx) =>
        {
            var s = Actual(ctx);
            var dir = new DirectorioService(s.Base, s.Usuario);
            var contactos = dir.ListarContactos().ToLookup(c => c.PlaceId);
            return Results.Ok(dir.ListarDestinos().Select(p => new
            {
                p.Id, destino = p.DisplayName,
                contactos = contactos[p.Id].Select(c => new { c.Id, nombre = c.FullName, telefono = c.Phone, whatsapp = c.WhatsAppOptIn, correo = c.EmailOptIn }),
            }));
        });

        // El vigilante reenvía al residente su enlace de visitas (el mismo que ya tiene) por WhatsApp.
        g.MapPost("/contactos/{id:long}/enlace", async (long id, HttpContext ctx, BaseServidor db, Seguridad.Cofre cofre, CancellationToken ct) =>
        {
            var s = Actual(ctx);
            var contacto = Residente.ApiResidente.Contacto(s.Base, id) ?? throw new ValidationException("Esa persona ya no está en el directorio.");
            return Results.Ok(await Residente.ApiResidente.EnlaceAsync(db, cofre, s.Celular.PorteriaId, contacto,
                Residente.ApiResidente.Origen(ctx), nuevo: false, ct));
        });

        g.MapGet("/cedula", (string? doc, HttpContext ctx) =>
        {
            var s = Actual(ctx);
            var r = new VisitasService(s.Base, s.Usuario) { Porteria = s.Celular.Nombre }.ConsultarCedula(doc);
            // Alerta de la lista de no autorizados del edificio (sin anotar aún: el intento se anota al registrar).
            var alertas = new NoAutorizadosService(s.Base).Revisar(TipoBloqueo.Cedula, r.Documento, null, s.Usuario, s.Celular.Nombre, registrar: false);
            return Results.Ok(new
            {
                r.Documento, r.Nombres, r.Apellidos,
                dentro = r.IngresoActivo is { } v ? new { v.Id, v.Destino, v.Ingreso } : null,
                alerta = alertas.Count > 0 ? NoAutorizadosService.TextoAlerta(alertas) : null,
            });
        });

        // Pase de un visitante preautorizado por un residente: datos para llenar el ingreso.
        g.MapGet("/pase", (string? codigo, HttpContext ctx) =>
        {
            var s = Actual(ctx);
            var p = new PasesService(s.Base).Buscar(codigo);
            return Results.Ok(new
            {
                p.Codigo, documento = p.Documento, nombres = p.Nombres, apellidos = p.Apellidos, placeId = p.PlaceId, contactId = p.ContactId,
                placa = p.Placa, destino = p.Destino, visitado = p.Visitado, autorizadoPor = p.AutorizadoPor,
                autorizacion = PasesService.TextoAutorizacion(p), desde = p.Desde, hasta = p.Hasta, variasVeces = p.VariasVeces,
            });
        });

        g.MapPost("/visitas", (SolicitudIngreso n, HttpContext ctx) =>
        {
            var s = Actual(ctx);
            byte[]? foto = null;
            if (!string.IsNullOrEmpty(n.Foto))
            {
                var b64 = n.Foto.Contains(',') ? n.Foto[(n.Foto.IndexOf(',') + 1)..] : n.Foto;
                try { foto = Convert.FromBase64String(b64); } catch (FormatException) { throw new ValidationException("La foto no es válida."); }
                if (foto.Length > FotoStore.MaxBytes) throw new ValidationException("La foto es muy grande.");
                if (foto.Length < 3 || foto[0] != 0xFF || foto[1] != 0xD8) throw new ValidationException("La foto debe ser JPG.");
            }
            // Pase preautorizado: se valida otra vez al registrar (pudo usarse o cancelarse mientras tanto).
            var pases = new PasesService(s.Base);
            var pase = string.IsNullOrWhiteSpace(n.CodigoPase) ? null : pases.Buscar(n.CodigoPase);
            // Lista de no autorizados: alerta roja; el vigilante decide y queda anotado el intento.
            if (!n.Confirmado)
            {
                var alertas = new NoAutorizadosService(s.Base).RevisarIngreso(n.Documento, n.ConVehiculo ? n.Placa : null, n.PlaceId, s.Usuario,
                    s.Celular.Nombre, registrar: true);
                if (alertas.Count > 0)
                    return Results.Json(new { error = "Persona o vehículo NO AUTORIZADO", alerta = NoAutorizadosService.TextoAlerta(alertas) }, statusCode: 409);
            }
            var v = new VisitasService(s.Base, s.Usuario) { Porteria = s.Celular.Nombre }.RegistrarIngreso(new NuevoIngreso
            {
                Documento = n.Documento, Nombres = n.Nombres ?? "", Apellidos = n.Apellidos ?? "", PlaceId = n.PlaceId, ContactId = n.ContactId,
                AutorizoVisitado = pase is null && n.AutorizoVisitado, AceptoDatos = n.AceptoDatos,
                Autorizador = pase is not null ? PasesService.TextoAutorizacion(pase) : n.Autorizador, ConVehiculo = n.ConVehiculo, Placa = n.Placa, FotoJpg = foto,
            });
            if (pase is not null) pases.MarcarUso(pase.Id);
            return Results.Ok(new { v.Id, visitante = v.NombreCompleto, v.Destino });
        });

        g.MapGet("/visitas", (string? texto, bool? dentro, HttpContext ctx) =>
        {
            var s = Actual(ctx);
            var lista = new VisitasService(s.Base, s.Usuario) { Porteria = s.Celular.Nombre }.Listar(new FiltroVisitas
            {
                Texto = Corto(texto), SoloDentro = dentro == true, Limite = 200,
            });
            return Results.Ok(lista.Select(v => new
            {
                v.Id, visitante = v.NombreCompleto, cedula = v.DocumentoEnmascarado, v.Destino, v.Visitado, v.Placa, v.Ingreso, v.Salida,
                v.Dentro, foto = v.Foto is not null, porteriaEntrada = v.PorteriaIngreso, porteriaSalida = v.PorteriaSalida,
            }));
        });

        g.MapPost("/visitas/{id:long}/salida", (long id, HttpContext ctx) =>
        {
            var s = Actual(ctx);
            var v = new VisitasService(s.Base, s.Usuario) { Porteria = s.Celular.Nombre }.RegistrarSalida(id);
            return Results.Ok(new { v.Id, v.Salida });
        });

        g.MapPost("/correspondencia", (SolicitudRecibir n, HttpContext ctx) =>
        {
            var s = Actual(ctx);
            var e = new CorrespondenciaService(s.Base, s.Usuario).Recibir(new NuevaCorrespondencia
            {
                PlaceId = n.PlaceId, ContactId = n.ContactId, Remitente = n.Remitente, Descripcion = n.Descripcion ?? "", Guia = n.Guia,
            });
            return Results.Ok(new { e.Id, e.Destino, e.Destinatario });
        });

        g.MapGet("/correspondencia", (string? texto, bool? pendientes, HttpContext ctx) =>
        {
            var s = Actual(ctx);
            var lista = new CorrespondenciaService(s.Base, s.Usuario).Listar(new FiltroEnvios
            {
                Texto = Corto(texto), SoloPendientes = pendientes == true, Limite = 200,
            });
            return Results.Ok(lista.Select(e => new
            {
                e.Id, e.Destino, e.Destinatario, e.Remitente, e.Descripcion, e.Guia, e.Recibido, e.Entregado, e.EntregadoA,
                e.Avisos, e.Estado, e.Pendiente,
            }));
        });

        // Avisos: la app abre WhatsApp o el correo con el mensaje listo; portería lo envía y confirma.
        g.MapGet("/correspondencia/{id:long}/avisos", (long id, HttpContext ctx) =>
        {
            var s = Actual(ctx);
            var servicio = new CorrespondenciaService(s.Base, s.Usuario);
            return Results.Ok(servicio.CanalesAutorizados(id).Select(canal =>
            {
                var b = servicio.PrepararAviso(id, canal);
                return new { canal = canal.ToString(), b.Direccion, b.Enlace };
            }));
        });

        g.MapPost("/correspondencia/{id:long}/aviso", (long id, SolicitudAviso a, HttpContext ctx) =>
        {
            var s = Actual(ctx);
            if (!Enum.TryParse<CanalAviso>(a.Canal, out var canal)) throw new ValidationException("Canal de aviso no válido.");
            var e = new CorrespondenciaService(s.Base, s.Usuario).ConfirmarAviso(id, canal);
            return Results.Ok(new { e.Id, e.Avisos, e.Estado });
        });

        g.MapPost("/correspondencia/{id:long}/entregar", (long id, SolicitudEntregar a, HttpContext ctx) =>
        {
            var s = Actual(ctx);
            var e = new CorrespondenciaService(s.Base, s.Usuario).Entregar(id, a.Recibe);
            return Results.Ok(new { e.Id, e.Estado });
        });

        g.MapPost("/clave", async (SolicitudClaveMovil c, HttpContext ctx, BaseServidor db, CancellationToken ct) =>
        {
            var s = Actual(ctx);
            new UsuariosService(s.Base).CambiarMiContrasena(s.Usuario, c.Actual, c.Nueva);
            // Las demás sesiones de ese usuario en esta portería se cierran.
            await using var cn = await db.AbrirAsync(ct);
            await using var d = new NpgsqlCommand(
                """
                DELETE FROM sesiones_movil m USING puestos p, puestos yo
                WHERE m.usuario_local = $1 AND m.token_hash <> $2 AND p.id = m.puesto_id AND yo.id = $3 AND p.licencia_id = yo.licencia_id
                """, cn);
            d.Parameters.AddWithValue(s.Usuario.Id);
            d.Parameters.AddWithValue(Tokens.Hash(ctx.Request.Cookies[CookieSesion]!));
            d.Parameters.AddWithValue(s.Celular.PuestoId);
            await d.ExecuteNonQueryAsync(ct);
            return Results.NoContent();
        });

        // ---------- Usuarios (solo administrador) ----------
        g.MapGet("/usuarios", (HttpContext ctx) =>
        {
            var s = Actual(ctx);
            return Results.Ok(new UsuariosService(s.Base).Listar(s.Usuario).Select(u => new
            {
                u.Id, usuario = u.NombreUsuario, u.Nombre, rol = u.Rol.ToString(), u.Activo, debeCambiar = u.DebeCambiarContrasena,
            }));
        });

        g.MapPost("/usuarios", (SolicitudUsuarioMovil u, HttpContext ctx) =>
        {
            var s = Actual(ctx);
            if (!Enum.IsDefined((Rol)u.Rol)) throw new ValidationException("Elige el rol.");
            var nuevo = new UsuariosService(s.Base).Crear(s.Usuario, u.Usuario, u.Nombre, (Rol)u.Rol, u.Clave);
            return Results.Ok(new { nuevo.Id });
        });

        g.MapPost("/usuarios/{id:long}/desactivar", (long id, HttpContext ctx) =>
        {
            var s = Actual(ctx);
            new UsuariosService(s.Base).Desactivar(s.Usuario, id);
            return Results.NoContent();
        });

        g.MapPost("/usuarios/{id:long}/reactivar", (long id, HttpContext ctx) =>
        {
            var s = Actual(ctx);
            new UsuariosService(s.Base).Reactivar(s.Usuario, id);
            return Results.NoContent();
        });

        g.MapPost("/usuarios/{id:long}/restablecer", (long id, SolicitudRestablecer r, HttpContext ctx) =>
        {
            var s = Actual(ctx);
            new UsuariosService(s.Base).RestablecerContrasena(s.Usuario, id, r.Clave);
            return Results.NoContent();
        });
    }

    /// <summary>Usuario de la sesión del celular, si la sesión es de este celular y el usuario sigue activo.</summary>
    private static async Task<(Usuario Usuario, bool DebeCambiar)?> UsuarioDeSesionAsync(HttpContext ctx, BaseServidor db, PorteriasNube nube,
        Celular celular, CancellationToken ct)
    {
        if (ctx.Request.Cookies[CookieSesion] is not { Length: > 0 and <= 100 } token) return null;
        long usuarioLocal;
        await using (var c = await db.AbrirAsync(ct))
        await using (var q = new NpgsqlCommand(
            "SELECT usuario_local FROM sesiones_movil WHERE token_hash = $1 AND puesto_id = $2 AND expira > now()", c))
        {
            q.Parameters.AddWithValue(Tokens.Hash(token));
            q.Parameters.AddWithValue(celular.PuestoId);
            if (await q.ExecuteScalarAsync(ct) is not long id) return null;
            usuarioLocal = id;
        }
        return PorteriasNube.UsuarioActivo(await nube.BaseAsync(celular.PorteriaId, ct), usuarioLocal);
    }

    private static string? Corto(string? texto) => texto is { Length: > 100 } ? texto[..100] : texto;
}
