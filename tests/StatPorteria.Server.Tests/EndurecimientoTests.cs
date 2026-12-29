using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using StatPorteria.Core.Datos;
using StatPorteria.Core.Directorio;
using StatPorteria.Core.Sincronizacion;
using StatPorteria.Core.Usuarios;
using StatPorteria.Core.Visitas;
using StatPorteria.Server.Datos;
using StatPorteria.Server.Nube;

namespace StatPorteria.Server.Tests;

/// <summary>Fallas encontradas en la revisión de funcionamiento, velocidad y seguridad (dic 2026).</summary>
[Collection(ColeccionServidor.Nombre)]
public sealed class EndurecimientoTests(ServidorFixture f)
{
    private const string Clave = "Clave-Admin-1";

    private static string Nuevo(string prefijo) => prefijo + Guid.NewGuid().ToString("N")[..8];

    private static async Task<JsonElement> OkAsync(HttpResponseMessage r)
    {
        Assert.True(r.IsSuccessStatusCode, $"{(int)r.StatusCode} {await r.Content.ReadAsStringAsync()}");
        return r.StatusCode == HttpStatusCode.NoContent ? default : await r.Content.ReadFromJsonAsync<JsonElement>();
    }

    private HttpClient Cliente()
    {
        var c = f.Cliente();
        c.DefaultRequestHeaders.Add("X-Stat", "1");
        return c;
    }

    private async Task<(Guid Edificio, string Codigo)> LicenciaAsync(HttpClient op, int puestos = 3)
    {
        var e = await OkAsync(await op.PostAsJsonAsync("/api/edificios", new { nombre = Nuevo("Edificio ") }));
        var id = e.GetProperty("id").GetGuid();
        var l = await OkAsync(await op.PostAsJsonAsync($"/api/edificios/{id}/licencias",
            new { puestos, vence = DateTime.UtcNow.AddYears(1).ToString("yyyy-MM-dd") }));
        return (id, l.GetProperty("codigo").GetString()!);
    }

    /// <summary>Portería sin PC con un administrador; devuelve el celular con la sesión iniciada.</summary>
    private async Task<(HttpClient Celular, Guid Porteria)> PorteriaAsync(HttpClient op, string admin)
    {
        var (_, codigo) = await LicenciaAsync(op);
        var cel = Cliente();
        await OkAsync(await cel.PostAsJsonAsync("/api/movil/activar",
            new { codigo, nombre = "Celular 1", admin = new { usuario = admin, nombre = "Ana Administradora", clave = Clave } }));
        await OkAsync(await cel.PostAsJsonAsync("/api/movil/sesion", new { usuario = admin, clave = Clave }));
        var nube = f.Fabrica.Services.GetRequiredService<PorteriasNube>();
        var porteria = (await nube.TodasAsync())[^1];
        Assert.Null((await nube.SincronizarAsync(porteria)).Error);
        return (cel, porteria);
    }

    [Fact]
    public async Task El_mismo_usuario_en_mas_de_20_edificios_puede_entrar_en_todos()
    {
        var op = await f.OperadorAsync();
        var admin = Nuevo("adm");
        await PorteriaAsync(op, admin);

        // 25 edificios más con un administrador que se llama igual pero tiene otra contraseña, sincronizados después.
        var db = f.Fabrica.Services.GetRequiredService<BaseServidor>();
        await using (var c = await db.AbrirAsync())
        await using (var cmd = new NpgsqlCommand(
            """
            WITH n AS MATERIALIZED (SELECT i, gen_random_uuid() e, gen_random_uuid() l, gen_random_uuid() p FROM generate_series(1, 25) i),
            a AS (INSERT INTO edificios(id, nombre) SELECT e, $1 || i FROM n RETURNING id),
            b AS (INSERT INTO licencias(id, edificio_id, puestos, vence, estado, codigo_hash)
                  SELECT l, e, 1, current_date + 100, 'activa', sha256(l::text::bytea) FROM n RETURNING id),
            d AS (INSERT INTO puestos(id, licencia_id, nombre, token_hash, tipo, ultima_sync)
                  SELECT p, l, 'Nube', sha256(p::text::bytea), 'nube', now() + interval '1 hour' FROM n RETURNING id)
            INSERT INTO datos_edificio(edificio_id, puesto_id, tabla, local_id, datos)
            SELECT e, p, 'users', 1, jsonb_build_object('username', $1, 'full_name', 'Otra Persona', 'role', 1, 'active', 1, 'must_change', 0, 'pass_hash', $2) FROM n
            """, c))
        {
            cmd.Parameters.AddWithValue(admin);
            cmd.Parameters.AddWithValue(Contrasenas.Hash("Otra-Clave-9", 10_000));
            await cmd.ExecuteNonQueryAsync();
        }

        await OkAsync(await Cliente().PostAsJsonAsync("/api/edificio/sesion", new { usuario = admin, clave = Clave }));
    }

    [Fact]
    public async Task Los_intentos_fallidos_de_un_extrano_no_bloquean_al_administrador()
    {
        var op = await f.OperadorAsync();
        var admin = Nuevo("adm");
        await PorteriaAsync(op, admin);
        var extrano = Cliente();
        extrano.DefaultRequestHeaders.Add("CF-Connecting-IP", "203.0.113.7");
        for (var i = 0; i < 6; i++)
            await extrano.PostAsJsonAsync("/api/edificio/sesion", new { usuario = admin, clave = "mala" + i });
        var bloqueado = await extrano.PostAsJsonAsync("/api/edificio/sesion", new { usuario = admin, clave = Clave });
        Assert.Contains("Demasiados intentos", await bloqueado.Content.ReadAsStringAsync());

        var dueno = Cliente();
        dueno.DefaultRequestHeaders.Add("CF-Connecting-IP", "198.51.100.20");
        await OkAsync(await dueno.PostAsJsonAsync("/api/edificio/sesion", new { usuario = admin, clave = Clave }));
    }

    [Fact]
    public async Task Cambiar_la_contrasena_cierra_las_sesiones_web_abiertas()
    {
        var op = await f.OperadorAsync();
        var admin = Nuevo("adm");
        var (cel, porteria) = await PorteriaAsync(op, admin);
        var web = Cliente();
        await OkAsync(await web.PostAsJsonAsync("/api/edificio/sesion", new { usuario = admin, clave = Clave }));
        await OkAsync(await web.GetAsync("/api/edificio/yo"));

        await OkAsync(await cel.PostAsJsonAsync("/api/movil/p/clave", new { actual = Clave, nueva = "Clave-Nueva-22" }));
        Assert.Null((await f.Fabrica.Services.GetRequiredService<PorteriasNube>().SincronizarAsync(porteria)).Error);

        Assert.Equal(HttpStatusCode.Unauthorized, (await web.GetAsync("/api/edificio/yo")).StatusCode);
        await OkAsync(await web.PostAsJsonAsync("/api/edificio/sesion", new { usuario = admin, clave = "Clave-Nueva-22" }));
        await OkAsync(await web.GetAsync("/api/edificio/yo"));
    }

    [Fact]
    public async Task Los_residentes_no_gastan_los_intentos_de_entrada_de_la_porteria()
    {
        // Con el límite real (10 por minuto) y todos detrás de la misma dirección (el WiFi del edificio).
        await using var fabrica = f.Fabrica.WithWebHostBuilder(b => b.UseSetting("STAT_LIMITE_ACCESO_MINUTO", "10"));
        var residente = fabrica.CreateClient();
        residente.DefaultRequestHeaders.Add("X-Residente", new string('a', 43));
        for (var i = 0; i < 40; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await residente.GetAsync("/api/residente/yo")).StatusCode);

        var porteria = fabrica.CreateClient();
        porteria.DefaultRequestHeaders.Add("X-Stat", "1");
        var r = await porteria.PostAsJsonAsync("/api/edificio/sesion", new { usuario = "nadie", clave = "x" });
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);

        // Adivinar contraseñas sigue limitado.
        HttpStatusCode ultimo = default;
        for (var i = 0; i < 11; i++)
            ultimo = (await porteria.PostAsJsonAsync("/api/edificio/sesion", new { usuario = "nadie", clave = "x" })).StatusCode;
        Assert.Equal(HttpStatusCode.TooManyRequests, ultimo);
    }

    [Fact]
    public async Task Un_pase_de_una_sola_vez_no_sirve_dos_veces_al_mismo_tiempo()
    {
        var op = await f.OperadorAsync();
        var admin = Nuevo("adm");
        var (cel, porteria) = await PorteriaAsync(op, admin);
        var base_ = await f.Fabrica.Services.GetRequiredService<PorteriasNube>().BaseAsync(porteria);
        var destino = new DirectorioService(base_, new Usuario(1, admin, "Ana", Rol.Administrador))
            .GuardarDestino(new Place { Kind = PlaceKind.Apartamento, Label = "501" });
        var hoy = PasesService.HoyColombia();
        for (var ronda = 0; ronda < 5; ronda++)
        {
            var pase = new PasesService(base_).Crear(new NuevoPase { PlaceId = destino.Id, Nombres = "Pedro", Desde = hoy, Hasta = hoy, AutorizadoPor = "Rosa" });
            var intentos = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => cel.PostAsJsonAsync("/api/movil/p/visitas",
                new { nombres = "Pedro", placeId = destino.Id, codigoPase = pase.Codigo, aceptoDatos = true })));
            Assert.Equal(1, intentos.Count(r => r.IsSuccessStatusCode));
        }
    }

    [Fact]
    public async Task Las_consultas_de_cada_PC_y_del_inicio_de_sesion_usan_indices()
    {
        var db = f.Fabrica.Services.GetRequiredService<BaseServidor>();
        await using var c = await db.AbrirAsync();
        await using (var off = new NpgsqlCommand("SET enable_seqscan = off", c)) await off.ExecuteNonQueryAsync();
        foreach (var sql in new[]
        {
            "DELETE FROM datos_edificio WHERE puesto_id = '00000000-0000-0000-0000-000000000001'",
            "SELECT 1 FROM datos_edificio d WHERE d.tabla = 'users' AND NOT d.borrado AND lower(d.datos->>'username') = 'admin'",
        })
        {
            await using var q = new NpgsqlCommand("EXPLAIN " + sql, c);
            await using var r = await q.ExecuteReaderAsync();
            var plan = "";
            while (await r.ReadAsync()) plan += r.GetString(0) + "\n";
            Assert.Contains("Index Cond", plan);
            Assert.DoesNotContain("ix_datos_edificio_tabla", plan);
        }
    }

    /// <summary>Lo único que se puede pedir sin haber iniciado sesión (cada una valida su propia clave, código o enlace).</summary>
    private static readonly HashSet<string> Publicas =
    [
        "GET /salud", "GET /tutorial", "GET /api/estado", "GET /api/licencia/clave-publica", "GET /api/movil/estado", "POST /api/configurar", "POST /api/sesion",
        "POST /api/edificio/sesion", "POST /api/cuenta/sesion", "POST /api/cuenta/registro", "POST /api/movil/activar", "POST /api/movil/sesion",
        "DELETE /api/movil/sesion", "POST /api/puestos/activar", "GET /api/pase/{porteria:guid}/{uid}", "GET /api/pase/{porteria:guid}/{uid}/qr.svg",
    ];

    [Fact]
    public async Task Todo_lo_demas_exige_sesion()
    {
        _ = f.Fabrica.Server;
        var rutas = f.Fabrica.Services.GetRequiredService<Microsoft.AspNetCore.Routing.EndpointDataSource>().Endpoints
            .OfType<Microsoft.AspNetCore.Routing.RouteEndpoint>()
            .SelectMany(e => (e.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.HttpMethodMetadata>()?.HttpMethods ?? [])
                .Select(m => (Metodo: m, Ruta: "/" + e.RoutePattern.RawText!.TrimStart('/'))))
            .ToList();
        Assert.True(rutas.Count > 80, $"Solo se encontraron {rutas.Count} rutas.");
        var abiertas = new List<string>();
        foreach (var (metodo, ruta) in rutas)
        {
            if (Publicas.Contains($"{metodo} {ruta}")) continue;
            var url = ruta.Replace("{id:long}", "1").Replace("{id:guid}", Guid.NewGuid().ToString()).Replace("{uid}", "abcdef0123456789");
            if (ruta.EndsWith("/reporte")) url += "?anio=2026&mes=1";
            using var m = new HttpRequestMessage(new HttpMethod(metodo), url);
            if (metodo is not ("GET" or "DELETE")) m.Content = JsonContent.Create(new { });
            var r = await Cliente().SendAsync(m);
            if (r.StatusCode != HttpStatusCode.Unauthorized) abiertas.Add($"{metodo} {url} → {(int)r.StatusCode}");
        }
        Assert.Empty(abiertas);
    }

    [Fact]
    public async Task El_vigilante_no_administra_y_nadie_ve_datos_de_otro_edificio()
    {
        var op = await f.OperadorAsync();
        var (adminA, adminB) = (Nuevo("adm"), Nuevo("adm"));
        var (celA, porteriaA) = await PorteriaAsync(op, adminA);
        var (celB, porteriaB) = await PorteriaAsync(op, adminB);
        var nube = f.Fabrica.Services.GetRequiredService<PorteriasNube>();
        async Task<HttpClient> Web(string admin)
        {
            var w = Cliente();
            await OkAsync(await w.PostAsJsonAsync("/api/edificio/sesion", new { usuario = admin, clave = Clave }));
            return w;
        }
        var (webA, webB) = (await Web(adminA), await Web(adminB));

        // El vigilante no maneja usuarios ni entra al panel web.
        await OkAsync(await celA.PostAsJsonAsync("/api/movil/p/usuarios", new { usuario = "vigilante", nombre = "Víctor Vigilante", rol = 2, clave = "temporal1" }));
        await OkAsync(await celA.PostAsJsonAsync("/api/movil/sesion", new { usuario = "vigilante", clave = "temporal1" }));
        Assert.Equal(HttpStatusCode.Forbidden, (await celA.GetAsync("/api/movil/p/inicio")).StatusCode); // debe cambiar la clave temporal
        await OkAsync(await celA.PostAsJsonAsync("/api/movil/p/clave", new { actual = "temporal1", nueva = "vigilante22" }));
        await OkAsync(await celA.GetAsync("/api/movil/p/inicio"));
        Assert.False((await celA.GetAsync("/api/movil/p/usuarios")).IsSuccessStatusCode);
        Assert.False((await celA.PostAsJsonAsync("/api/movil/p/usuarios", new { usuario = "intruso", nombre = "Otro Admin", rol = 1, clave = "Clave-Admin-9" })).IsSuccessStatusCode);
        foreach (var accion in new[] { "desactivar", "reactivar" })
            Assert.False((await celA.PostAsync($"/api/movil/p/usuarios/1/{accion}", null)).IsSuccessStatusCode);
        Assert.False((await celA.PostAsJsonAsync("/api/movil/p/usuarios/1/restablecer", new { clave = "Clave-Admin-9" })).IsSuccessStatusCode);
        Assert.Null((await nube.SincronizarAsync(porteriaA)).Error);
        Assert.Equal(HttpStatusCode.BadRequest, (await Cliente().PostAsJsonAsync("/api/edificio/sesion", new { usuario = "vigilante", clave = "vigilante22" })).StatusCode);

        // Dos apartamentos en A, uno en B.
        async Task<string> Residente(HttpClient web, Guid porteria, string apto)
        {
            await OkAsync(await web.PostAsJsonAsync("/api/edificio/destinos", new { tipo = 1, nombre = apto }));
            var p = (await web.GetFromJsonAsync<JsonElement>("/api/edificio/directorio")).EnumerateArray().Single(x => x.GetProperty("nombre").GetString() == apto);
            await OkAsync(await web.PostAsJsonAsync("/api/edificio/contactos",
                new { destinoId = p.GetProperty("id").GetInt64(), tipo = 1, nombre = "Rosa Pérez", telefono = "3001112233", whatsapp = true, avisoCorreo = false }));
            p = (await web.GetFromJsonAsync<JsonElement>("/api/edificio/directorio")).EnumerateArray().Single(x => x.GetProperty("nombre").GetString() == apto);
            var e = await OkAsync(await web.PostAsync($"/api/edificio/contactos/{p.GetProperty("contactos")[0].GetProperty("id").GetInt64()}/enlace", null));
            return e.GetProperty("url").GetString()!.Split('#')[1];
        }
        HttpClient ConEnlace(string t) { var c = f.Cliente(); c.DefaultRequestHeaders.Add("X-Residente", t); return c; }
        var r1 = ConEnlace(await Residente(webA, porteriaA, "101"));
        var r2 = ConEnlace(await Residente(webA, porteriaA, "102"));
        var rb = ConEnlace(await Residente(webB, porteriaB, "101"));
        var pase = await OkAsync(await r1.PostAsJsonAsync("/api/residente/pases", new { nombres = "Pedro", variasVeces = false }));
        var bloqueo = await OkAsync(await r1.PostAsJsonAsync("/api/residente/bloqueos", new { tipo = "placa", valor = "ABC123", motivo = "Prueba" }));
        foreach (var ajeno in new[] { r2, rb })
        {
            Assert.Equal(0, (await ajeno.GetFromJsonAsync<JsonElement>("/api/residente/pases")).GetArrayLength());
            Assert.Equal(0, (await ajeno.GetFromJsonAsync<JsonElement>("/api/residente/bloqueos")).GetArrayLength());
            Assert.False((await ajeno.PostAsync($"/api/residente/pases/{pase.GetProperty("uid").GetString()}/cancelar", null)).IsSuccessStatusCode);
            Assert.False((await ajeno.PostAsync($"/api/residente/bloqueos/{bloqueo.GetProperty("uid").GetString()}/quitar", null)).IsSuccessStatusCode);
        }
        Assert.False((await celB.GetAsync("/api/movil/p/pase?codigo=" + pase.GetProperty("codigo").GetString())).IsSuccessStatusCode);
        Assert.Equal(0, (await webB.GetFromJsonAsync<JsonElement>("/api/edificio/pases")).GetArrayLength());
        var puestoA = (await webA.GetFromJsonAsync<JsonElement>("/api/edificio/accesos"))[0].GetProperty("puestoId").GetGuid();
        Assert.False((await webB.PostAsJsonAsync("/api/edificio/elegir", new { puestoId = puestoA })).IsSuccessStatusCode);
        // La sesión de un edificio no sirve en el panel de STAT ni en la cuenta de clientes.
        Assert.Equal(HttpStatusCode.Unauthorized, (await webB.GetAsync("/api/licencias")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await webB.GetAsync("/api/cuenta/edificios")).StatusCode);
    }
}
