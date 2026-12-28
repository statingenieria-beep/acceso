using Microsoft.Data.Sqlite;
using Npgsql;
using QRCoder;
using StatPorteria.Core.Common;
using StatPorteria.Core.Datos;
using StatPorteria.Core.Directorio;
using StatPorteria.Core.Visitas;
using StatPorteria.Server.Datos;
using StatPorteria.Server.Nube;
using StatPorteria.Server.Seguridad;

namespace StatPorteria.Server.Residente;

public sealed record SolicitudPase(string? Nombres, string? Apellidos, string? Documento, string? Placa, DateOnly? Desde, DateOnly? Hasta,
    bool VariasVeces);

public sealed record SolicitudEnlacePuesto(string? ContactoUid);

public sealed record SolicitudBloqueo(string? Tipo, string? Valor, string? Nombre, string? Motivo, long? PlaceId);

/// <summary>El residente detrás de un enlace personal: quién es y en qué edificio.</summary>
public sealed record ResidenteEnlace(Guid PorteriaId, string Edificio, long ContactId, string Nombre, long PlaceId, string Destino);

/// <summary>
/// Visitantes preautorizados y lista de no autorizados:
/// - /residente: página del residente (con su enlace personal) para crear pases y bloquear personas de su apartamento.
/// - /pase: lo que ve el visitante (código y QR).
/// - /api/edificio/...: el administrador manda los enlaces, ve los pases y maneja la lista del edificio.
/// </summary>
public static class ApiResidente
{
    public const string CabeceraToken = "X-Residente";

    public static void MapApiResidente(this WebApplication app)
    {
        var g = app.MapGroup("/api/residente").RequireRateLimiting(Api.Api.LimiteEnlaces);

        g.MapGet("/yo", async (HttpContext ctx, BaseServidor db, PorteriasNube nube, CancellationToken ct) =>
            await ResidenteAsync(ctx, db, nube, ct) is { } r
                ? Results.Ok(new { r.Edificio, r.Nombre, r.Destino })
                : NoValido());

        g.MapGet("/pases", async (HttpContext ctx, BaseServidor db, PorteriasNube nube, CancellationToken ct) =>
        {
            if (await ResidenteAsync(ctx, db, nube, ct) is not { } r) return NoValido();
            var hoy = PasesService.HoyColombia();
            var pases = new PasesService(await nube.BaseAsync(r.PorteriaId, ct)).DeDestino(r.PlaceId);
            return Results.Ok(pases.Select(p => VistaPase(p, hoy, r.PorteriaId)));
        });

        g.MapPost("/pases", async (SolicitudPase s, HttpContext ctx, BaseServidor db, PorteriasNube nube, CancellationToken ct) =>
        {
            if (await ResidenteAsync(ctx, db, nube, ct) is not { } r) return NoValido();
            var hoy = PasesService.HoyColombia();
            var pase = new PasesService(await nube.BaseAsync(r.PorteriaId, ct)).Crear(new NuevoPase
            {
                PlaceId = r.PlaceId, ContactId = r.ContactId, Nombres = s.Nombres, Apellidos = s.Apellidos, Documento = s.Documento,
                Placa = s.Placa, Desde = s.Desde ?? hoy, Hasta = s.Hasta ?? s.Desde ?? hoy, VariasVeces = s.VariasVeces, AutorizadoPor = r.Nombre,
            });
            nube.SincronizarLuego(r.PorteriaId);
            return Results.Ok(VistaPase(pase, hoy, r.PorteriaId));
        });

        g.MapPost("/pases/{uid}/cancelar", async (string uid, HttpContext ctx, BaseServidor db, PorteriasNube nube, CancellationToken ct) =>
        {
            if (await ResidenteAsync(ctx, db, nube, ct) is not { } r) return NoValido();
            new PasesService(await nube.BaseAsync(r.PorteriaId, ct)).Cancelar(r.PlaceId, uid);
            nube.SincronizarLuego(r.PorteriaId);
            return Results.NoContent();
        });

        // El residente bloquea a alguien solo para su apartamento.
        g.MapGet("/bloqueos", async (HttpContext ctx, BaseServidor db, PorteriasNube nube, CancellationToken ct) =>
        {
            if (await ResidenteAsync(ctx, db, nube, ct) is not { } r) return NoValido();
            return Results.Ok(new NoAutorizadosService(await nube.BaseAsync(r.PorteriaId, ct)).Listar(r.PlaceId).Select(VistaBloqueo));
        });

        g.MapPost("/bloqueos", async (SolicitudBloqueo s, HttpContext ctx, BaseServidor db, PorteriasNube nube, CancellationToken ct) =>
        {
            if (await ResidenteAsync(ctx, db, nube, ct) is not { } r) return NoValido();
            var b = new NoAutorizadosService(await nube.BaseAsync(r.PorteriaId, ct)).Agregar(new NuevoNoAutorizado
            {
                Tipo = Tipo(s.Tipo), Valor = s.Valor, Nombre = s.Nombre, Motivo = s.Motivo, PlaceId = r.PlaceId, AgregadoPor = r.Nombre,
            });
            nube.SincronizarLuego(r.PorteriaId);
            return Results.Ok(VistaBloqueo(b));
        });

        g.MapPost("/bloqueos/{uid}/quitar", async (string uid, HttpContext ctx, BaseServidor db, PorteriasNube nube, CancellationToken ct) =>
        {
            if (await ResidenteAsync(ctx, db, nube, ct) is not { } r) return NoValido();
            new NoAutorizadosService(await nube.BaseAsync(r.PorteriaId, ct)).Quitar(uid, r.PlaceId);
            nube.SincronizarLuego(r.PorteriaId);
            return Results.NoContent();
        });

        // Lo que ve el visitante: el uid del pase (aleatorio, 128 bits) es la llave del enlace.
        app.MapGet("/api/pase/{porteria:guid}/{uid}", async (Guid porteria, string uid, BaseServidor db, PorteriasNube nube, CancellationToken ct) =>
        {
            if (!UidValido(uid) || await EdificioAsync(db, porteria, ct) is not { } edificio) return Results.NotFound();
            var p = new PasesService(await nube.BaseAsync(porteria, ct)).PorUid(uid);
            if (p is null) return Results.NotFound();
            var hoy = PasesService.HoyColombia();
            return Results.Ok(new
            {
                edificio, destino = p.Destino, visitante = p.NombreCompleto, p.Codigo, desde = p.Desde, hasta = p.Hasta,
                variasVeces = p.VariasVeces, estado = p.Estado(hoy), autorizadoPor = p.AutorizadoPor,
            });
        }).RequireRateLimiting(Api.Api.LimiteEnlaces);

        app.MapGet("/api/pase/{porteria:guid}/{uid}/qr.svg", async (Guid porteria, string uid, PorteriasNube nube, BaseServidor db, CancellationToken ct) =>
        {
            if (!UidValido(uid) || await EdificioAsync(db, porteria, ct) is null) return Results.NotFound();
            var p = new PasesService(await nube.BaseAsync(porteria, ct)).PorUid(uid);
            return p is null ? Results.NotFound() : Results.Text(Qr(p.Codigo), "image/svg+xml");
        }).RequireRateLimiting(Api.Api.LimiteEnlaces);
    }

    /// <summary>
    /// El programa del PC (vigilante o administrador) reenvía el enlace de visitas de un residente. Es el mismo enlace
    /// que ya tiene; solo la administración puede cambiarlo desde la web.
    /// </summary>
    public static void MapPuesto(WebApplication app)
    {
        app.MapPost("/api/puestos/enlace-residente", async (SolicitudEnlacePuesto s, HttpContext ctx, BaseServidor db, PorteriasNube nube,
            Cofre cofre, CancellationToken ct) =>
        {
            var auth = ctx.Request.Headers.Authorization.ToString();
            var token = auth.StartsWith("Bearer ", StringComparison.Ordinal) ? auth[7..].Trim() : "";
            if (token.Length is < 20 or > 100 || string.IsNullOrWhiteSpace(s.ContactoUid) || s.ContactoUid.Length > 64)
                return Results.Json(new { error = "Puesto no activado o desactivado." }, statusCode: StatusCodes.Status401Unauthorized);
            Guid licencia;
            await using (var c = await db.AbrirAsync(ct))
            await using (var q = new NpgsqlCommand(
                """
                SELECT l.id FROM puestos p JOIN licencias l ON l.id = p.licencia_id JOIN edificios e ON e.id = l.edificio_id
                WHERE p.token_hash = $1 AND p.activo AND p.tipo = 'pc' AND l.estado = 'activa' AND e.activo
                """, c))
            {
                q.Parameters.AddWithValue(Tokens.Hash(token));
                if (await q.ExecuteScalarAsync(ct) is not Guid l)
                    return Results.Json(new { error = "Puesto no activado o licencia no vigente." }, statusCode: StatusCodes.Status401Unauthorized);
                licencia = l;
            }
            var porteria = await nube.CentralAsync(licencia, ct);
            var contacto = ContactoPorUid(await nube.BaseAsync(porteria, ct), s.ContactoUid)
                ?? throw new ValidationException("Esa persona aún no ha llegado al servidor. Espera unos segundos e intenta de nuevo.");
            return Results.Ok(await EnlaceAsync(db, cofre, porteria, contacto, Origen(ctx), nuevo: false, ct));
        }).RequireRateLimiting(Api.Api.LimiteEnlaces);
    }

    /// <summary>Lo del administrador del edificio (dentro del grupo /api/edificio, ya con sesión).</summary>
    public static void MapAdmin(RouteGroupBuilder g)
    {
        // Enlace personal del residente para preautorizar visitas. Reenviarlo manda el mismo; con nuevo=true se cambia
        // (el anterior deja de servir), por si el residente lo compartió.
        g.MapPost("/contactos/{id:long}/enlace", async (long id, bool? nuevo, HttpContext ctx, BaseServidor db, PorteriasNube nube, Cofre cofre,
            CancellationToken ct) =>
        {
            var porteria = await CentralAsync(ctx, nube, ct);
            var contacto = Contacto(await nube.BaseAsync(porteria, ct), id) ?? throw new ValidationException("Esa persona ya no está en el directorio.");
            return Results.Ok(await EnlaceAsync(db, cofre, porteria, contacto, Origen(ctx), nuevo == true, ct));
        });

        g.MapGet("/pases", async (HttpContext ctx, PorteriasNube nube, CancellationToken ct) =>
        {
            var porteria = await CentralAsync(ctx, nube, ct);
            var hoy = PasesService.HoyColombia();
            return Results.Ok(new PasesService(await nube.BaseAsync(porteria, ct)).Recientes().Select(p => VistaPase(p, hoy, porteria)));
        });

        g.MapGet("/no-autorizados", async (HttpContext ctx, PorteriasNube nube, CancellationToken ct) =>
        {
            var s = new NoAutorizadosService(await nube.BaseAsync(await CentralAsync(ctx, nube, ct), ct));
            return Results.Ok(new { lista = s.Listar().Select(VistaBloqueo), intentos = s.Intentos(50) });
        });

        g.MapPost("/no-autorizados", async (SolicitudBloqueo b, HttpContext ctx, PorteriasNube nube, CancellationToken ct) =>
        {
            var porteria = await CentralAsync(ctx, nube, ct);
            var a = Edificio.ApiEdificio.Actual(ctx);
            var r = new NoAutorizadosService(await nube.BaseAsync(porteria, ct)).Agregar(new NuevoNoAutorizado
            {
                Tipo = Tipo(b.Tipo), Valor = b.Valor, Nombre = b.Nombre, Motivo = b.Motivo, PlaceId = b.PlaceId,
                AgregadoPor = $"Administración ({a.Nombre})",
            });
            nube.SincronizarLuego(porteria);
            return Results.Ok(VistaBloqueo(r));
        });

        g.MapPost("/no-autorizados/{uid}/quitar", async (string uid, HttpContext ctx, PorteriasNube nube, CancellationToken ct) =>
        {
            var porteria = await CentralAsync(ctx, nube, ct);
            new NoAutorizadosService(await nube.BaseAsync(porteria, ct)).Quitar(uid);
            nube.SincronizarLuego(porteria);
            return Results.NoContent();
        });
    }

    public static object VistaPase(Pase p, DateOnly hoy, Guid porteria) => new
    {
        p.Uid, p.Codigo, p.Destino, visitante = p.NombreCompleto, cedula = p.DocumentoEnmascarado, p.Placa, desde = p.Desde, hasta = p.Hasta,
        variasVeces = p.VariasVeces, usos = p.Usos, ultimoUso = p.UltimoUso, estado = p.Estado(hoy), autorizadoPor = p.AutorizadoPor,
        enlace = $"/pase/#{porteria}/{p.Uid}",
    };

    public static object VistaBloqueo(NoAutorizado b) => new
    {
        b.Uid, tipo = b.Tipo == TipoBloqueo.Placa ? "placa" : "cedula", b.Valor, b.Nombre, b.Motivo, b.Destino, alcance = b.Alcance,
        agregadoPor = b.AgregadoPor, creado = b.Creado, intentos = b.Intentos, ultimoIntento = b.UltimoIntento,
    };

    public static TipoBloqueo Tipo(string? t) => t switch
    {
        "placa" => TipoBloqueo.Placa,
        "cedula" => TipoBloqueo.Cedula,
        _ => throw new ValidationException("Elige cédula o placa."),
    };

    /// <summary>QR del código, en SVG (se ve nítido en cualquier pantalla).</summary>
    public static string Qr(string codigo)
    {
        using var gen = new QRCodeGenerator();
        using var datos = gen.CreateQrCode(codigo, QRCodeGenerator.ECCLevel.M);
        return new SvgQRCode(datos).GetGraphic(8);
    }

    private static IResult NoValido() =>
        Results.Json(new { error = "Este enlace ya no sirve. Pídele el nuevo a la portería o a la administración del edificio." }, statusCode: 401);

    private static bool UidValido(string uid) => uid.Length is >= 8 and <= 64 && uid.All(char.IsAsciiLetterOrDigit);

    /// <summary>
    /// Enlace de visitas de un residente: el activo si ya tiene uno (para que el que guardó siga sirviendo) o uno nuevo.
    /// Con <paramref name="nuevo"/> siempre se crea otro y el anterior deja de servir.
    /// </summary>
    public static async Task<object> EnlaceAsync(BaseServidor db, Cofre cofre, Guid porteria,
        (string Uid, string Nombre, string Telefono, bool WhatsApp) contacto, string origen, bool nuevo, CancellationToken ct)
    {
        string? token = null;
        await using (var c = await db.AbrirAsync(ct))
        {
            if (!nuevo)
            {
                await using var q = new NpgsqlCommand(
                    """
                    SELECT token_cifrado FROM enlaces_residente
                    WHERE porteria_id = $1 AND contacto_uid = $2 AND activo AND token_cifrado IS NOT NULL ORDER BY creado DESC LIMIT 1
                    """, c);
                q.Parameters.AddWithValue(porteria);
                q.Parameters.AddWithValue(contacto.Uid);
                if (await q.ExecuteScalarAsync(ct) is byte[] cifrado)
                {
                    try { token = System.Text.Encoding.UTF8.GetString(cofre.Descifrar(cifrado)); }
                    catch (System.Security.Cryptography.CryptographicException) { token = null; }
                }
            }
            if (token is null)
            {
                token = Tokens.Nuevo();
                await using var tx = await c.BeginTransactionAsync(ct);
                await using (var off = new NpgsqlCommand("UPDATE enlaces_residente SET activo = false WHERE porteria_id = $1 AND contacto_uid = $2", c, tx))
                {
                    off.Parameters.AddWithValue(porteria);
                    off.Parameters.AddWithValue(contacto.Uid);
                    await off.ExecuteNonQueryAsync(ct);
                }
                await using (var ins = new NpgsqlCommand(
                    "INSERT INTO enlaces_residente(id, token_hash, porteria_id, contacto_uid, token_cifrado) VALUES ($1, $2, $3, $4, $5)", c, tx))
                {
                    ins.Parameters.AddWithValue(Guid.NewGuid());
                    ins.Parameters.AddWithValue(Tokens.Hash(token));
                    ins.Parameters.AddWithValue(porteria);
                    ins.Parameters.AddWithValue(contacto.Uid);
                    ins.Parameters.AddWithValue(cofre.Cifrar(System.Text.Encoding.UTF8.GetBytes(token)));
                    await ins.ExecuteNonQueryAsync(ct);
                }
                await tx.CommitAsync(ct);
            }
        }
        var url = $"{origen}/residente/#{token}";
        string? numero = null;
        try { numero = contacto.WhatsApp ? Reglas.WhatsAppNumber(contacto.Telefono) : null; } catch (ValidationException) { }
        var mensaje = $"Hola {contacto.Nombre.Split(' ')[0]}, este es tu enlace personal para autorizar visitas en portería. " +
                      "Con él registras a tus visitantes y les envías un código para entrar más rápido. " +
                      $"Guárdalo o agrégalo a la pantalla de inicio de tu celular, y no lo compartas: {url}";
        return new
        {
            url, nombre = contacto.Nombre, mensaje,
            whatsapp = numero is null ? null : $"https://wa.me/{numero}?text={Uri.EscapeDataString(mensaje)}",
        };
    }

    /// <summary>
    /// Dirección para los enlaces que se mandan a los residentes. Si la solicitud llega por la red local (el PC o el
    /// panel en la LAN), se usa la dirección pública, porque el residente abre el enlace desde internet.
    /// </summary>
    public static string Origen(HttpContext ctx)
    {
        var host = ctx.Request.Host.Host;
        var local = host is "localhost" || (System.Net.IPAddress.TryParse(host, out var ip) &&
            (System.Net.IPAddress.IsLoopback(ip) || EsPrivada(ip)));
        if (local)
            return (ctx.RequestServices.GetService<IConfiguration>()?["STAT_URL_PUBLICA"] ?? "https://porteria.mystatapp.com").TrimEnd('/');
        var proto = ctx.Request.Headers["X-Forwarded-Proto"].FirstOrDefault() ?? ctx.Request.Scheme;
        return $"{proto}://{ctx.Request.Host}";
    }

    private static bool EsPrivada(System.Net.IPAddress ip)
    {
        var b = ip.MapToIPv4().GetAddressBytes();
        return ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
               (b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168));
    }

    private static async Task<Guid> CentralAsync(HttpContext ctx, PorteriasNube nube, CancellationToken ct) =>
        await nube.PorteriaDePuestoAsync(Edificio.ApiEdificio.Actual(ctx).PuestoId, ct)
        ?? throw new ValidationException("Este edificio todavía no comparte datos con el servidor. Actualiza el programa de portería.");

    /// <summary>Nombre del edificio de una portería en la nube, si su licencia está vigente.</summary>
    private static async Task<string?> EdificioAsync(BaseServidor db, Guid porteria, CancellationToken ct)
    {
        await using var c = await db.AbrirAsync(ct);
        await using var q = new NpgsqlCommand(
            """
            SELECT e.nombre FROM porterias_nube n JOIN licencias l ON l.id = n.licencia_id JOIN edificios e ON e.id = l.edificio_id
            WHERE n.id = $1 AND e.activo AND l.estado = 'activa'
            """, c);
        q.Parameters.AddWithValue(porteria);
        return await q.ExecuteScalarAsync(ct) as string;
    }

    private static async Task<ResidenteEnlace?> ResidenteAsync(HttpContext ctx, BaseServidor db, PorteriasNube nube, CancellationToken ct)
    {
        var token = ctx.Request.Headers[CabeceraToken].ToString();
        if (token.Length is < 20 or > 100) return null;
        Guid porteria;
        string uid;
        await using (var c = await db.AbrirAsync(ct))
        await using (var q = new NpgsqlCommand(
            "UPDATE enlaces_residente SET ultimo_uso = now() WHERE token_hash = $1 AND activo RETURNING porteria_id, contacto_uid", c))
        {
            q.Parameters.AddWithValue(Tokens.Hash(token));
            await using var r = await q.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) return null;
            (porteria, uid) = (r.GetGuid(0), r.GetString(1));
        }
        if (await EdificioAsync(db, porteria, ct) is not { } edificio) return null;
        var central = await nube.BaseAsync(porteria, ct);
        using var cn = central.Abrir();
        using var cmd = cn.CreateCommand();
        cmd.CommandText = """
            SELECT x.id, x.full_name, p.id, p.label FROM contacts x JOIN places p ON p.id = x.place_id
            WHERE x.uid = $u AND x.active = 1 AND p.active = 1
            """;
        cmd.Parameters.AddWithValue("$u", uid);
        using var rd = cmd.ExecuteReader();
        return rd.Read() ? new ResidenteEnlace(porteria, edificio, rd.GetInt64(0), rd.GetString(1), rd.GetInt64(2), rd.GetString(3)) : null;
    }

    public static (string Uid, string Nombre, string Telefono, bool WhatsApp)? Contacto(BaseDeDatos central, long id) =>
        ContactoPor(central, "id = $v", id);

    public static (string Uid, string Nombre, string Telefono, bool WhatsApp)? ContactoPorUid(BaseDeDatos central, string uid) =>
        ContactoPor(central, "uid = $v", uid);

    private static (string Uid, string Nombre, string Telefono, bool WhatsApp)? ContactoPor(BaseDeDatos central, string filtro, object valor)
    {
        using var cn = central.Abrir();
        using var cmd = cn.CreateCommand();
        cmd.CommandText = $"SELECT uid, full_name, phone, whatsapp_opt_in FROM contacts WHERE {filtro} AND active = 1 AND uid IS NOT NULL";
        cmd.Parameters.AddWithValue("$v", valor);
        using SqliteDataReader r = cmd.ExecuteReader();
        return r.Read() ? (r.GetString(0), r.GetString(1), r.GetString(2), r.GetBoolean(3)) : null;
    }
}
