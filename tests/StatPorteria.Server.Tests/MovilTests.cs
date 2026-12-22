using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using StatPorteria.Server.Nube;

namespace StatPorteria.Server.Tests;

/// <summary>App del celular para porterías sin PC: la portería vive en el servidor y cada celular ocupa un puesto.</summary>
[Collection(ColeccionServidor.Nombre)]
public sealed class MovilTests(ServidorFixture f)
{
    private const string ClaveAdmin = "Clave-Admin-1";
    private readonly string _admin = "adm" + Guid.NewGuid().ToString("N")[..8];

    private sealed record EdificioDto(Guid Id);
    private sealed record LicenciaDto(Guid Id);
    private sealed record CreadaDto(LicenciaDto Licencia, string Codigo);

    private async Task<(HttpClient Op, Guid Licencia, string Codigo)> LicenciaAsync(int puestos)
    {
        var op = await f.OperadorAsync();
        var e = await (await op.PostAsJsonAsync("/api/edificios", new { nombre = "Movil " + Guid.NewGuid().ToString("N")[..8] }))
            .Content.ReadFromJsonAsync<EdificioDto>();
        var lic = await (await op.PostAsJsonAsync($"/api/edificios/{e!.Id}/licencias",
            new { puestos, vence = DateTime.UtcNow.AddYears(1).ToString("yyyy-MM-dd") })).Content.ReadFromJsonAsync<CreadaDto>();
        _licencia = lic!.Licencia.Id;
        return (op, lic.Licencia.Id, lic.Codigo);
    }

    private Guid _licencia;

    private HttpClient Celular()
    {
        var c = f.Cliente();
        c.DefaultRequestHeaders.Add("X-Stat", "1");
        return c;
    }

    private async Task SincronizarNubeAsync()
    {
        var nube = f.Fabrica.Services.GetRequiredService<PorteriasNube>();
        if (await nube.PorteriaDeLicenciaAsync(_licencia) is { } id) Assert.Null((await nube.SincronizarAsync(id)).Error);
    }

    private static async Task<string> ErrorAsync(HttpResponseMessage r, HttpStatusCode codigo = HttpStatusCode.BadRequest)
    {
        Assert.Equal(codigo, r.StatusCode);
        return (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString()!;
    }

    private static async Task<JsonElement> OkAsync(HttpResponseMessage r)
    {
        Assert.True(r.IsSuccessStatusCode, $"{(int)r.StatusCode} {await r.Content.ReadAsStringAsync()}");
        return r.StatusCode == HttpStatusCode.NoContent ? default : await r.Content.ReadFromJsonAsync<JsonElement>();
    }

    [Fact]
    public async Task Porteria_sin_PC_funciona_desde_el_celular()
    {
        var (op, licencia, codigo) = await LicenciaAsync(puestos: 2);
        var cel = Celular();

        // El primer celular crea la portería: pide el administrador.
        var sinAdmin = await cel.PostAsJsonAsync("/api/movil/activar", new { codigo, nombre = "Celular 1" });
        Assert.Equal(HttpStatusCode.BadRequest, sinAdmin.StatusCode);
        Assert.True((await sinAdmin.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("necesitaAdministrador").GetBoolean());
        await OkAsync(await cel.PostAsJsonAsync("/api/movil/activar",
            new { codigo, nombre = "Celular 1", admin = new { usuario = _admin, nombre = "Ana Administradora", clave = ClaveAdmin } }));

        var estado = await cel.GetFromJsonAsync<JsonElement>("/api/movil/estado");
        Assert.Equal("Celular 1", estado.GetProperty("celular").GetProperty("nombre").GetString());
        Assert.Equal(JsonValueKind.Null, estado.GetProperty("usuario").ValueKind);
        Assert.Equal(HttpStatusCode.Unauthorized, (await cel.GetAsync("/api/movil/p/inicio")).StatusCode);
        await OkAsync(await cel.PostAsJsonAsync("/api/movil/sesion", new { usuario = _admin, clave = ClaveAdmin }));

        // El directorio se arma desde el panel web, con el mismo usuario administrador.
        await SincronizarNubeAsync();
        var web = f.Cliente();
        await OkAsync(await web.PostAsJsonAsync("/api/edificio/sesion", new { usuario = _admin, clave = ClaveAdmin }));
        web.DefaultRequestHeaders.Add("X-Stat", "1");
        await OkAsync(await web.PostAsJsonAsync("/api/edificio/destinos", new { tipo = 1, nombre = "501" }));
        await SincronizarNubeAsync();
        var destino = (await cel.GetFromJsonAsync<JsonElement>("/api/movil/p/directorio")).EnumerateArray().Single();
        var placeId = destino.GetProperty("id").GetInt64();
        await OkAsync(await web.PostAsJsonAsync("/api/edificio/contactos",
            new { destinoId = placeId, tipo = 1, nombre = "Rosa Pérez", telefono = "3001112233", whatsapp = true, avisoCorreo = false }));
        await SincronizarNubeAsync();
        var contacto = (await cel.GetFromJsonAsync<JsonElement>("/api/movil/p/directorio")).EnumerateArray().Single()
            .GetProperty("contactos").EnumerateArray().Single();
        var contactId = contacto.GetProperty("id").GetInt64();

        // Visitante con foto.
        var foto = "data:image/jpeg;base64," + Convert.ToBase64String([0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 0xFF, 0xD9]);
        // Ley 1581: sin la autorización del visitante no se registra; el aviso trae el nombre del edificio.
        Assert.Contains("aviso de privacidad", await ErrorAsync(await cel.PostAsJsonAsync("/api/movil/p/visitas",
            new { nombres = "Pedro", placeId, contactId, autorizoVisitado = true })));
        Assert.Contains("Movil ", (await cel.GetFromJsonAsync<JsonElement>("/api/movil/p/privacidad")).GetProperty("texto").GetString());
        var v = await OkAsync(await cel.PostAsJsonAsync("/api/movil/p/visitas", new
        {
            documento = "1.098.765.432", nombres = "Pedro", apellidos = "Gómez", placeId, contactId, autorizoVisitado = true,
            conVehiculo = true, placa = "XYZ987", foto, aceptoDatos = true,
        }));
        var ced = await cel.GetFromJsonAsync<JsonElement>("/api/movil/p/cedula?doc=1098765432");
        Assert.Equal("Pedro", ced.GetProperty("nombres").GetString());
        Assert.NotEqual(JsonValueKind.Null, ced.GetProperty("dentro").ValueKind);
        var inicio = await cel.GetFromJsonAsync<JsonElement>("/api/movil/p/inicio");
        Assert.Equal(1, inicio.GetProperty("dentro").GetInt32());
        Assert.True(inicio.GetProperty("licencia").GetProperty("permiteRegistrar").GetBoolean());
        await OkAsync(await cel.PostAsync($"/api/movil/p/visitas/{v.GetProperty("id").GetInt64()}/salida", null));
        Assert.Empty((await cel.GetFromJsonAsync<JsonElement>("/api/movil/p/visitas?dentro=true")).EnumerateArray());

        // Paquete: aviso por WhatsApp y entrega.
        var e = await OkAsync(await cel.PostAsJsonAsync("/api/movil/p/correspondencia",
            new { placeId, contactId, remitente = "Servientrega", descripcion = "Caja mediana" }));
        var envio = e.GetProperty("id").GetInt64();
        var aviso = (await cel.GetFromJsonAsync<JsonElement>($"/api/movil/p/correspondencia/{envio}/avisos")).EnumerateArray().Single();
        Assert.Equal("WhatsApp", aviso.GetProperty("canal").GetString());
        Assert.StartsWith("https://wa.me/", aviso.GetProperty("enlace").GetString());
        await OkAsync(await cel.PostAsJsonAsync($"/api/movil/p/correspondencia/{envio}/aviso", new { canal = "WhatsApp" }));
        await OkAsync(await cel.PostAsJsonAsync($"/api/movil/p/correspondencia/{envio}/entregar", new { recibe = "Rosa Pérez" }));

        // Lo registrado en el celular llega al panel web del edificio.
        await SincronizarNubeAsync();
        var visitasWeb = await web.GetFromJsonAsync<JsonElement>("/api/edificio/visitas");
        Assert.Contains(visitasWeb.EnumerateArray(), x => x.GetProperty("visitante").GetString() == "Pedro Gómez");

        // El administrador crea un vigilante; el vigilante entra en un segundo celular y debe cambiar la contraseña.
        var vig = "vig" + Guid.NewGuid().ToString("N")[..8];
        await OkAsync(await cel.PostAsJsonAsync("/api/movil/p/usuarios", new { usuario = vig, nombre = "Víctor Vigilante", rol = 2, clave = "temporal1" }));
        var cel2 = Celular();
        await OkAsync(await cel2.PostAsJsonAsync("/api/movil/activar", new { codigo, nombre = "Celular 2" })); // ya no pide administrador
        var sesion = await OkAsync(await cel2.PostAsJsonAsync("/api/movil/sesion", new { usuario = vig, clave = "temporal1" }));
        Assert.True(sesion.GetProperty("debeCambiar").GetBoolean());
        Assert.Contains("cambia tu contraseña", await ErrorAsync(await cel2.GetAsync("/api/movil/p/inicio"), HttpStatusCode.Forbidden));
        await OkAsync(await cel2.PostAsJsonAsync("/api/movil/p/clave", new { actual = "temporal1", nueva = "Vigila-2026" }));
        await OkAsync(await cel2.GetAsync("/api/movil/p/inicio"));
        Assert.Contains("administrador", await ErrorAsync(await cel2.GetAsync("/api/movil/p/usuarios")));

        // La licencia es de 2 puestos: ya están los dos celulares (la portería en la nube no cuenta).
        Assert.Contains("ya tiene 2 puesto", await ErrorAsync(await Celular().PostAsJsonAsync("/api/movil/activar", new { codigo, nombre = "Celular 3" })));
        var puestos = await op.GetFromJsonAsync<JsonElement>($"/api/licencias/{licencia}/puestos");
        Assert.Equal(2, puestos.GetArrayLength());
        Assert.All(puestos.EnumerateArray(), p => Assert.Equal("celular", p.GetProperty("tipo").GetString()));

        // STAT desactiva el segundo celular: queda por fuera.
        var p2 = puestos.EnumerateArray().Single(p => p.GetProperty("nombre").GetString() == "Celular 2").GetProperty("id").GetGuid();
        await OkAsync(await op.PostAsync($"/api/puestos/{p2}/desactivar", null));
        var fuera = await cel2.GetAsync("/api/movil/p/inicio");
        Assert.Equal(HttpStatusCode.Unauthorized, fuera.StatusCode);
        Assert.True((await fuera.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("activar").GetBoolean());
    }

    [Fact]
    public async Task El_celular_usa_pases_y_alerta_no_autorizados()
    {
        var (_, _, codigo) = await LicenciaAsync(puestos: 2);
        var cel = Celular();
        await OkAsync(await cel.PostAsJsonAsync("/api/movil/activar",
            new { codigo, nombre = "Celular 1", admin = new { usuario = _admin, nombre = "Ana Administradora", clave = ClaveAdmin } }));
        await OkAsync(await cel.PostAsJsonAsync("/api/movil/sesion", new { usuario = _admin, clave = ClaveAdmin }));
        await SincronizarNubeAsync();
        var web = f.Cliente();
        await OkAsync(await web.PostAsJsonAsync("/api/edificio/sesion", new { usuario = _admin, clave = ClaveAdmin }));
        web.DefaultRequestHeaders.Add("X-Stat", "1");
        await OkAsync(await web.PostAsJsonAsync("/api/edificio/destinos", new { tipo = 1, nombre = "302" }));
        var placeId = (await web.GetFromJsonAsync<JsonElement>("/api/edificio/directorio"))[0].GetProperty("id").GetInt64();
        await OkAsync(await web.PostAsJsonAsync("/api/edificio/contactos",
            new { destinoId = placeId, tipo = 1, nombre = "Rosa Pérez", telefono = "3001112233", whatsapp = true, avisoCorreo = false }));
        var contactId = (await web.GetFromJsonAsync<JsonElement>("/api/edificio/directorio"))[0].GetProperty("contactos")[0].GetProperty("id").GetInt64();

        var enlace = await OkAsync(await web.PostAsync($"/api/edificio/contactos/{contactId}/enlace", null));
        var url = enlace.GetProperty("url").GetString()!;
        var res = f.Cliente();
        res.DefaultRequestHeaders.Add("X-Residente", url[(url.IndexOf('#') + 1)..]);
        // La portería (celular) le reenvía el mismo enlace: el que el residente guardó sigue sirviendo.
        var reenvio = await OkAsync(await cel.PostAsync($"/api/movil/p/contactos/{contactId}/enlace", null));
        Assert.Equal(url, reenvio.GetProperty("url").GetString());
        Assert.StartsWith("https://wa.me/573001112233?text=", reenvio.GetProperty("whatsapp").GetString());
        var pase = await OkAsync(await res.PostAsJsonAsync("/api/residente/pases", new { nombres = "Lina", apellidos = "Mora", documento = "1.111.222" }));
        var cod = pase.GetProperty("codigo").GetString();

        var datos = await cel.GetFromJsonAsync<JsonElement>("/api/movil/p/pase?codigo=" + cod);
        Assert.Equal("1111222", datos.GetProperty("documento").GetString());
        Assert.Equal(contactId, datos.GetProperty("contactId").GetInt64());
        await OkAsync(await cel.PostAsJsonAsync("/api/movil/p/visitas", new
        {
            documento = "1111222", nombres = "Lina", apellidos = "Mora", placeId, contactId, autorizoVisitado = true, aceptoDatos = true, codigoPase = cod,
        }));
        Assert.Contains("ya se usó", await ErrorAsync(await cel.GetAsync("/api/movil/p/pase?codigo=" + cod)));

        // No autorizado: alerta al consultar la cédula; al registrar responde 409 y con confirmación sí registra.
        await OkAsync(await web.PostAsJsonAsync("/api/edificio/no-autorizados", new { tipo = "cedula", valor = "33.444.555", motivo = "Hurto" }));
        var ced = await cel.GetFromJsonAsync<JsonElement>("/api/movil/p/cedula?doc=33444555");
        Assert.Contains("Hurto", ced.GetProperty("alerta").GetString());
        var ingreso = new { documento = "33444555", nombres = "Juan", apellidos = "Paz", placeId, contactId, autorizoVisitado = true, aceptoDatos = true, confirmado = false };
        var r = await cel.PostAsJsonAsync("/api/movil/p/visitas", ingreso);
        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
        Assert.Contains("Hurto", (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("alerta").GetString());
        await OkAsync(await cel.PostAsJsonAsync("/api/movil/p/visitas", ingreso with { confirmado = true }));
        var intentos = (await web.GetFromJsonAsync<JsonElement>("/api/edificio/no-autorizados")).GetProperty("intentos");
        Assert.Equal(1, intentos.GetArrayLength());
    }

    [Fact]
    public async Task Eliminar_licencia_borra_la_porteria_en_la_nube()
    {
        var (op, licencia, codigo) = await LicenciaAsync(puestos: 1);
        var cel = Celular();
        await OkAsync(await cel.PostAsJsonAsync("/api/movil/activar",
            new { codigo, nombre = "Celular 1", admin = new { usuario = _admin, nombre = "Ana Administradora", clave = ClaveAdmin } }));
        var nube = f.Fabrica.Services.GetRequiredService<PorteriasNube>();
        var porteria = await nube.PorteriaDeLicenciaAsync(licencia);
        Assert.NotNull(porteria);

        await OkAsync(await op.DeleteAsync($"/api/licencias/{licencia}"));

        Assert.Null(await nube.PorteriaDeLicenciaAsync(licencia));
        Assert.DoesNotContain(porteria!.Value, await nube.TodasAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, (await cel.GetAsync("/api/movil/p/inicio")).StatusCode);
    }

    [Fact]
    public async Task El_PC_y_los_celulares_comparten_los_datos_del_edificio()
    {
        var (op, licencia, codigo) = await LicenciaAsync(puestos: 3);
        // El PC de portería ya tiene directorio y está sincronizado.
        var carpeta = Path.Combine(Path.GetTempPath(), "stat-movil-pc-" + Guid.NewGuid().ToString("N"));
        try
        {
            var db = new StatPorteria.Core.Datos.BaseDeDatos(Path.Combine(carpeta, "porteria.db"), System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
            var adminPc = new StatPorteria.Core.Usuarios.UsuariosService(db) { Iteraciones = 10_000 }.CrearPrimerAdministrador(_admin, "Admin PC", ClaveAdmin);
            var dir = new StatPorteria.Core.Directorio.DirectorioService(db, adminPc);
            var apto = dir.GuardarDestino(new StatPorteria.Core.Directorio.Place { Kind = StatPorteria.Core.Directorio.PlaceKind.Apartamento, Label = "Torre 2 - 202" });
            dir.GuardarContacto(new StatPorteria.Core.Directorio.Contact
            {
                PlaceId = apto.Id, Kind = StatPorteria.Core.Directorio.ContactKind.Residente, FullName = "Marta Díaz", Phone = "3009998877",
            });
            var sync = new StatPorteria.Core.Sincronizacion.SincronizacionService(db);
            await sync.ActivarAsync(adminPc, "http://localhost", codigo, "PC portería", _ => new StatPorteria.Core.Sincronizacion.ServidorHttp(f.Cliente()));
            Assert.Null((await sync.SincronizarAsync(new StatPorteria.Core.Sincronizacion.ServidorHttp(f.Cliente()))).Error);

            // El celular entra con los mismos usuarios del PC (no pide crear administrador) y ve el mismo directorio.
            var cel = Celular();
            await OkAsync(await cel.PostAsJsonAsync("/api/movil/activar", new { codigo, nombre = "Celular norte" }));
            await OkAsync(await cel.PostAsJsonAsync("/api/movil/sesion", new { usuario = _admin, clave = ClaveAdmin }));
            var destino = (await cel.GetFromJsonAsync<JsonElement>("/api/movil/p/directorio")).EnumerateArray().Single();
            Assert.Contains("202", destino.GetProperty("destino").GetString());
            var contacto = destino.GetProperty("contactos").EnumerateArray().Single();
            Assert.Equal("Marta Díaz", contacto.GetProperty("nombre").GetString());

            // Entra por el celular y sale por el PC.
            var v = await OkAsync(await cel.PostAsJsonAsync("/api/movil/p/visitas", new
            {
                documento = "1.098.765.432", nombres = "Pedro", apellidos = "Gómez", placeId = destino.GetProperty("id").GetInt64(),
                contactId = contacto.GetProperty("id").GetInt64(), autorizoVisitado = true, aceptoDatos = true,
            }));
            Assert.Null((await sync.SincronizarAsync(new StatPorteria.Core.Sincronizacion.ServidorHttp(f.Cliente()))).Error);
            var enPc = new StatPorteria.Core.Visitas.VisitasService(db, adminPc) { Porteria = "PC portería" };
            var visita = enPc.ConsultarCedula("1098765432").IngresoActivo;
            Assert.NotNull(visita);
            Assert.Equal("Celular norte", visita!.PorteriaIngreso);
            enPc.RegistrarSalida(visita.Id);
            Assert.Null((await sync.SincronizarAsync(new StatPorteria.Core.Sincronizacion.ServidorHttp(f.Cliente()))).Error);
            var lista = await cel.GetFromJsonAsync<JsonElement>("/api/movil/p/visitas?dentro=true");
            Assert.Equal(0, lista.GetArrayLength());

            // En la web, un solo edificio con los datos de todas las porterías.
            var web = f.Cliente();
            await OkAsync(await web.PostAsJsonAsync("/api/edificio/sesion", new { usuario = _admin, clave = ClaveAdmin }));
            web.DefaultRequestHeaders.Add("X-Stat", "1");
            var edificios = await web.GetFromJsonAsync<JsonElement>("/api/edificio/accesos");
            Assert.Equal(1, edificios.GetArrayLength());
            var enWeb = (await web.GetFromJsonAsync<JsonElement>("/api/edificio/visitas")).EnumerateArray().Single();
            Assert.Equal("Celular norte", enWeb.GetProperty("porteriaEntrada").GetString());
            Assert.Equal("PC portería", enWeb.GetProperty("porteriaSalida").GetString());

            // PC + 2 celulares = 3 puestos; el cuarto no entra.
            await OkAsync(await Celular().PostAsJsonAsync("/api/movil/activar", new { codigo, nombre = "Celular sur" }));
            Assert.Contains("ya tiene 3 puesto", await ErrorAsync(await Celular().PostAsJsonAsync("/api/movil/activar", new { codigo, nombre = "Celular 4" })));
            var puestos = await op.GetFromJsonAsync<JsonElement>($"/api/licencias/{licencia}/puestos");
            Assert.Equal(3, puestos.GetArrayLength());
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(carpeta, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Activar_celular_exige_cabecera_y_codigo_valido()
    {
        var sinCabecera = await f.Cliente().PostAsJsonAsync("/api/movil/activar", new { codigo = "AAAA-BBBB-CCCC-DDDD", nombre = "Celular" });
        Assert.Equal(HttpStatusCode.Forbidden, sinCabecera.StatusCode);
        Assert.Contains("no es válido", await ErrorAsync(await Celular().PostAsJsonAsync("/api/movil/activar", new { codigo = "AAAA-BBBB-CCCC-DDDD", nombre = "Celular" })));
    }

    [Fact]
    public async Task La_app_del_celular_se_abre_desde_internet()
    {
        var c = f.Cliente();
        c.DefaultRequestHeaders.Add("CF-Connecting-IP", "203.0.113.5");
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/movil/")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/api/movil/estado")).StatusCode);
    }
}
