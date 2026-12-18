using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using StatPorteria.Core.Licencias;
using StatPorteria.Server.Licencias;

namespace StatPorteria.Server.Tests;

[Collection(ColeccionServidor.Nombre)]
public sealed class ServidorTests(ServidorFixture f)
{
    private static string Nombre(string prefijo) => $"{prefijo} {Guid.NewGuid().ToString("N")[..8]}";
    private static string EnUnAnio => DateTime.UtcNow.AddYears(1).ToString("yyyy-MM-dd");

    private sealed record EdificioDto(Guid Id, string Nombre);
    private sealed record LicenciaDto(Guid Id, int Puestos, string Estado, int PuestosActivos);
    private sealed record CreadaDto(LicenciaDto Licencia, string Codigo);
    private sealed record FirmadaDto(string Datos, string Firma);
    private sealed record ActivacionDto(string Token, FirmadaDto Licencia);

    private async Task<(HttpClient Op, Guid Edificio, CreadaDto Licencia)> EdificioConLicenciaAsync(int puestos = 1)
    {
        var op = await f.OperadorAsync();
        var e = await (await op.PostAsJsonAsync("/api/edificios", new { nombre = Nombre("Torre"), nit = "900123456" }))
            .Content.ReadFromJsonAsync<EdificioDto>();
        var r = await op.PostAsJsonAsync($"/api/edificios/{e!.Id}/licencias", new { puestos, vence = EnUnAnio, nota = "Piloto" });
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return (op, e.Id, (await r.Content.ReadFromJsonAsync<CreadaDto>())!);
    }

    [Fact]
    public async Task Resumen_de_licencias_ordena_por_vencimiento()
    {
        var (op, edificio, creada) = await EdificioConLicenciaAsync();
        var pronto = DateTime.UtcNow.AddDays(10).ToString("yyyy-MM-dd");
        (await op.PutAsJsonAsync($"/api/licencias/{creada.Licencia.Id}", new { puestos = 2, vence = pronto })).EnsureSuccessStatusCode();
        var (_, _, otra) = await EdificioConLicenciaAsync();

        var r = await op.GetFromJsonAsync<JsonElement>("/api/licencias");
        Assert.Equal(JsonValueKind.String, r.GetProperty("hoy").ValueKind);
        var ids = r.GetProperty("licencias").EnumerateArray().Select(x => x.GetProperty("id").GetGuid()).ToList();
        Assert.True(ids.IndexOf(creada.Licencia.Id) < ids.IndexOf(otra.Licencia.Id));
        var mia = r.GetProperty("licencias").EnumerateArray().Single(x => x.GetProperty("id").GetGuid() == creada.Licencia.Id);
        Assert.Equal(edificio, mia.GetProperty("edificioId").GetGuid());
        Assert.Equal(pronto, mia.GetProperty("vence").GetString());
        Assert.Equal(2, mia.GetProperty("puestos").GetInt32());
        Assert.StartsWith("Torre", mia.GetProperty("edificio").GetString());
    }

    [Fact]
    public async Task Desde_internet_solo_se_abre_lo_de_edificios_y_porterias()
    {
        var op = await f.OperadorAsync();
        var c = f.Cliente();
        c.DefaultRequestHeaders.Add("CF-Connecting-IP", "203.0.113.7");
        op.DefaultRequestHeaders.Add("CF-Connecting-IP", "203.0.113.7");

        // El panel de STAT no responde desde internet, ni siquiera con sesión iniciada.
        Assert.Equal(HttpStatusCode.NotFound, (await op.GetAsync("/api/edificios")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.PostAsJsonAsync("/api/sesion", new { usuario = "x", clave = "y" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.PostAsJsonAsync("/api/configurar", new { usuario = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync("/app.js")).StatusCode);
        var raiz = await f.Fabrica.CreateClient(new() { AllowAutoRedirect = false }).SendAsync(
            new HttpRequestMessage(HttpMethod.Get, "/") { Headers = { { "CF-Connecting-IP", "203.0.113.7" } } });
        Assert.Equal(HttpStatusCode.Redirect, raiz.StatusCode);
        Assert.Equal("/edificio/", raiz.Headers.Location?.OriginalString);

        // Lo del edificio y los PC de portería sí, con HSTS.
        var salud = await c.GetAsync("/salud");
        Assert.Equal(HttpStatusCode.OK, salud.StatusCode);
        Assert.True(salud.Headers.Contains("Strict-Transport-Security"));
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/edificio/")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/privacidad/")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/estilos.css")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/api/licencia/clave-publica")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.GetAsync("/api/edificio/yo")).StatusCode);

        // En la red local el panel de STAT sigue normal.
        Assert.Equal(HttpStatusCode.OK, (await (await f.OperadorAsync()).GetAsync("/api/edificios")).StatusCode);
    }

    [Fact]
    public async Task Salud_responde()
    {
        var r = await f.Cliente().GetFromJsonAsync<JsonElement>("/salud");
        Assert.Equal("ok", r.GetProperty("estado").GetString());
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/edificio/")]
    [InlineData("/movil/")]
    [InlineData("/privacidad/")]
    [InlineData("/privacidad/aviso.html")]
    [InlineData("/residente/")]
    [InlineData("/pase/")]
    public async Task Las_paginas_piden_estilos_y_scripts_de_esta_version(string pagina)
    {
        // Así el navegador no se queda con archivos de una versión anterior después de actualizar el NAS.
        var version = (await f.Cliente().GetFromJsonAsync<JsonElement>("/salud")).GetProperty("version").GetString();
        var html = await f.Cliente().GetStringAsync(pagina);
        var recursos = System.Text.RegularExpressions.Regex.Matches(html, "(?:href|src)=\"([^\"]+\\.(?:css|js)[^\"]*)\"");
        Assert.NotEmpty(recursos);
        Assert.All(recursos, m => Assert.EndsWith("?v=" + version, m.Groups[1].Value));
    }

    [Fact]
    public async Task Panel_exige_sesion_y_cabecera_anti_csrf()
    {
        var anonimo = f.Cliente();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonimo.GetAsync("/api/edificios")).StatusCode);

        var sinCabecera = f.Cliente();
        (await sinCabecera.PostAsJsonAsync("/api/sesion", new { usuario = ServidorFixture.Admin, clave = ServidorFixture.ClaveAdmin }))
            .EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.OK, (await sinCabecera.GetAsync("/api/edificios")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await sinCabecera.PostAsJsonAsync("/api/edificios", new { nombre = "X Torre" })).StatusCode);
    }

    [Fact]
    public async Task Contrasena_incorrecta_da_error_generico()
    {
        var r = await f.Cliente().PostAsJsonAsync("/api/sesion", new { usuario = "nadie", clave = "x" });
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Equal("Usuario o contraseña incorrectos.", (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
    }

    [Fact]
    public async Task Responde_con_cabeceras_de_seguridad()
    {
        var r = await f.Cliente().GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal("DENY", r.Headers.GetValues("X-Frame-Options").Single());
        Assert.Contains("default-src 'self'", r.Headers.GetValues("Content-Security-Policy").Single());
    }

    [Fact]
    public async Task Activa_un_puesto_y_entrega_licencia_firmada_verificable()
    {
        var (_, edificio, creada) = await EdificioConLicenciaAsync();
        Assert.Matches("^[A-Z2-9]{4}-[A-Z2-9]{4}-[A-Z2-9]{4}-[A-Z2-9]{4}$", creada.Codigo);

        var porteria = f.Cliente();
        var r = await porteria.PostAsJsonAsync("/api/puestos/activar",
            new { codigo = creada.Codigo.ToLowerInvariant().Replace("-", " "), nombre = "PC Portería" });
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var act = (await r.Content.ReadFromJsonAsync<ActivacionDto>())!;

        var pem = await porteria.GetStringAsync("/api/licencia/clave-publica");
        Assert.True(FirmaLicencias.Verificar(pem, act.Licencia.Datos, act.Licencia.Firma));
        Assert.False(FirmaLicencias.Verificar(pem, act.Licencia.Datos.Replace("activa", "activo"), act.Licencia.Firma));

        var datos = JsonSerializer.Deserialize<DatosLicencia>(act.Licencia.Datos, LicenciasService.Json)!;
        Assert.Equal(edificio, datos.EdificioId);
        Assert.Equal("activa", datos.Estado);
        Assert.True(datos.ValidaSinConexionHasta > DateTime.UtcNow.AddDays(14));

        // El puesto renueva su licencia con su token.
        var renovar = new HttpRequestMessage(HttpMethod.Get, "/api/puestos/licencia");
        renovar.Headers.Authorization = new AuthenticationHeaderValue("Bearer", act.Token);
        Assert.Equal(HttpStatusCode.OK, (await porteria.SendAsync(renovar)).StatusCode);

        var falso = new HttpRequestMessage(HttpMethod.Get, "/api/puestos/licencia");
        falso.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "token-falso");
        Assert.Equal(HttpStatusCode.Unauthorized, (await porteria.SendAsync(falso)).StatusCode);
    }

    [Fact]
    public async Task No_permite_mas_puestos_que_los_de_la_licencia()
    {
        var (_, _, creada) = await EdificioConLicenciaAsync(puestos: 1);
        var c = f.Cliente();
        (await c.PostAsJsonAsync("/api/puestos/activar", new { codigo = creada.Codigo, nombre = "PC 1" })).EnsureSuccessStatusCode();
        var r = await c.PostAsJsonAsync("/api/puestos/activar", new { codigo = creada.Codigo, nombre = "PC 2" });
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
    }

    [Fact]
    public async Task Licencia_suspendida_se_refleja_en_la_firma_y_bloquea_activaciones()
    {
        var (op, _, creada) = await EdificioConLicenciaAsync(puestos: 2);
        var c = f.Cliente();
        var act = (await (await c.PostAsJsonAsync("/api/puestos/activar", new { codigo = creada.Codigo, nombre = "PC 1" }))
            .Content.ReadFromJsonAsync<ActivacionDto>())!;

        (await op.PostAsync($"/api/licencias/{creada.Licencia.Id}/suspender", null)).EnsureSuccessStatusCode();

        var renovar = new HttpRequestMessage(HttpMethod.Get, "/api/puestos/licencia");
        renovar.Headers.Authorization = new AuthenticationHeaderValue("Bearer", act.Token);
        var firmada = (await (await c.SendAsync(renovar)).Content.ReadFromJsonAsync<FirmadaDto>())!;
        Assert.Equal("suspendida", JsonSerializer.Deserialize<DatosLicencia>(firmada.Datos, LicenciasService.Json)!.Estado);

        var r = await c.PostAsJsonAsync("/api/puestos/activar", new { codigo = creada.Codigo, nombre = "PC 2" });
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
    }

    [Fact]
    public async Task Eliminar_licencia_borra_puestos_y_datos_pero_no_el_edificio()
    {
        var (op, edificio, creada) = await EdificioConLicenciaAsync(puestos: 2);
        var c = f.Cliente();
        var act = (await (await c.PostAsJsonAsync("/api/puestos/activar", new { codigo = creada.Codigo, nombre = "PC 1" }))
            .Content.ReadFromJsonAsync<ActivacionDto>())!;
        using (var subir = new HttpRequestMessage(HttpMethod.Post, "/api/sync/subir")
        {
            Content = JsonContent.Create(new { cambios = new[] { new { tabla = "places", id = 1, datos = new { label = "Apto 101" } } } }),
        })
        {
            subir.Headers.Authorization = new AuthenticationHeaderValue("Bearer", act.Token);
            (await c.SendAsync(subir)).EnsureSuccessStatusCode();
        }

        var r = await op.DeleteAsync($"/api/licencias/{creada.Licencia.Id}");
        Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());

        Assert.Empty((await op.GetFromJsonAsync<JsonElement>($"/api/edificios/{edificio}/licencias")).EnumerateArray());
        Assert.Contains((await op.GetFromJsonAsync<JsonElement>("/api/edificios")).EnumerateArray(), e => e.GetProperty("id").GetGuid() == edificio);
        var renovar = new HttpRequestMessage(HttpMethod.Get, "/api/puestos/licencia");
        renovar.Headers.Authorization = new AuthenticationHeaderValue("Bearer", act.Token);
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.SendAsync(renovar)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await c.PostAsJsonAsync("/api/puestos/activar", new { codigo = creada.Codigo, nombre = "PC 2" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await op.DeleteAsync($"/api/licencias/{creada.Licencia.Id}")).StatusCode);
    }

    [Fact]
    public async Task Eliminar_edificio_pide_su_nombre_y_borra_todo()
    {
        var (op, edificio, creada) = await EdificioConLicenciaAsync(puestos: 2);
        var nombre = (await op.GetFromJsonAsync<JsonElement>("/api/edificios")).EnumerateArray()
            .Single(e => e.GetProperty("id").GetGuid() == edificio).GetProperty("nombre").GetString()!;
        var c = f.Cliente();
        var act = (await (await c.PostAsJsonAsync("/api/puestos/activar", new { codigo = creada.Codigo, nombre = "PC 1" }))
            .Content.ReadFromJsonAsync<ActivacionDto>())!;

        Assert.Equal(HttpStatusCode.BadRequest, (await op.PostAsJsonAsync($"/api/edificios/{edificio}/eliminar", new { nombre = "otro" })).StatusCode);
        Assert.Contains((await op.GetFromJsonAsync<JsonElement>("/api/edificios")).EnumerateArray(), e => e.GetProperty("id").GetGuid() == edificio);

        var r = await op.PostAsJsonAsync($"/api/edificios/{edificio}/eliminar", new { nombre = nombre.ToUpperInvariant() });
        Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
        Assert.DoesNotContain((await op.GetFromJsonAsync<JsonElement>("/api/edificios")).EnumerateArray(), e => e.GetProperty("id").GetGuid() == edificio);
        var renovar = new HttpRequestMessage(HttpMethod.Get, "/api/puestos/licencia");
        renovar.Headers.Authorization = new AuthenticationHeaderValue("Bearer", act.Token);
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.SendAsync(renovar)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await c.PostAsJsonAsync("/api/puestos/activar", new { codigo = creada.Codigo, nombre = "PC 2" })).StatusCode);
        // Solo STAT puede hacerlo.
        Assert.NotEqual(HttpStatusCode.NoContent, (await f.Cliente().PostAsJsonAsync($"/api/edificios/{edificio}/eliminar", new { nombre })).StatusCode);
    }

    [Fact]
    public async Task Codigo_nuevo_invalida_el_anterior_y_puesto_desactivado_pierde_acceso()
    {
        var (op, _, creada) = await EdificioConLicenciaAsync(puestos: 3);
        var c = f.Cliente();
        var act = (await (await c.PostAsJsonAsync("/api/puestos/activar", new { codigo = creada.Codigo, nombre = "PC 1" }))
            .Content.ReadFromJsonAsync<ActivacionDto>())!;

        var nuevo = (await (await op.PostAsync($"/api/licencias/{creada.Licencia.Id}/codigo", null))
            .Content.ReadFromJsonAsync<JsonElement>()).GetProperty("codigo").GetString();
        Assert.Equal(HttpStatusCode.BadRequest,
            (await c.PostAsJsonAsync("/api/puestos/activar", new { codigo = creada.Codigo, nombre = "PC 2" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await c.PostAsJsonAsync("/api/puestos/activar", new { codigo = nuevo, nombre = "PC 2" })).StatusCode);

        var puestos = await op.GetFromJsonAsync<JsonElement>($"/api/licencias/{creada.Licencia.Id}/puestos");
        var pc1 = puestos.EnumerateArray().First(p => p.GetProperty("nombre").GetString() == "PC 1").GetProperty("id").GetGuid();
        (await op.PostAsync($"/api/puestos/{pc1}/desactivar", null)).EnsureSuccessStatusCode();

        var renovar = new HttpRequestMessage(HttpMethod.Get, "/api/puestos/licencia");
        renovar.Headers.Authorization = new AuthenticationHeaderValue("Bearer", act.Token);
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.SendAsync(renovar)).StatusCode);
    }

    [Fact]
    public async Task Valida_datos_de_edificio_y_licencia()
    {
        var op = await f.OperadorAsync();
        Assert.Equal(HttpStatusCode.BadRequest, (await op.PostAsJsonAsync("/api/edificios", new { nombre = "" })).StatusCode);
        var nombre = Nombre("Conjunto");
        (await op.PostAsJsonAsync("/api/edificios", new { nombre })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.BadRequest, (await op.PostAsJsonAsync("/api/edificios", new { nombre = nombre.ToUpperInvariant() })).StatusCode);

        var e = await (await op.PostAsJsonAsync("/api/edificios", new { nombre = Nombre("Torre") })).Content.ReadFromJsonAsync<EdificioDto>();
        Assert.Equal(HttpStatusCode.BadRequest,
            (await op.PostAsJsonAsync($"/api/edificios/{e!.Id}/licencias", new { puestos = 0, vence = EnUnAnio })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await op.PostAsJsonAsync($"/api/edificios/{e.Id}/licencias", new { puestos = 1, vence = "2020-01-01" })).StatusCode);
    }

    [Fact]
    public async Task Primer_uso_solo_se_puede_configurar_una_vez()
    {
        var c = f.Cliente();
        var estado = await c.GetFromJsonAsync<JsonElement>("/api/estado");
        Assert.True(estado.GetProperty("configurado").GetBoolean());
        var r = await c.PostAsJsonAsync("/api/configurar", new { usuario = "intruso", nombre = "Intruso Uno", clave = "Clave-Intruso-1" });
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
    }

    [Fact]
    public void Clave_maestra_se_genera_una_vez_y_se_reutiliza()
    {
        var dir = Path.Combine(Path.GetTempPath(), "stat-clave-" + Guid.NewGuid().ToString("N"));
        try
        {
            var a = StatPorteria.Server.Seguridad.ClaveMaestra.LeerOCrear(dir);
            Assert.True(a.Length >= 32);
            Assert.Equal(a, StatPorteria.Server.Seguridad.ClaveMaestra.LeerOCrear(dir));
            if (!OperatingSystem.IsWindows())
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite,
                    File.GetUnixFileMode(Path.Combine(dir, StatPorteria.Server.Seguridad.ClaveMaestra.Archivo)));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Registra_la_actividad()
    {
        await EdificioConLicenciaAsync();
        var op = await f.OperadorAsync();
        var actividad = await op.GetFromJsonAsync<JsonElement>("/api/auditoria");
        var acciones = actividad.EnumerateArray().Select(a => a.GetProperty("accion").GetString()).ToList();
        Assert.Contains("Edificio creado", acciones);
        Assert.Contains("Licencia creada", acciones);
        Assert.Contains("Inicio de sesión", acciones);
    }
}
