using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using StatPorteria.Core.Correspondencia;
using StatPorteria.Core.Datos;
using StatPorteria.Core.Directorio;
using StatPorteria.Core.Sincronizacion;
using StatPorteria.Core.Usuarios;
using StatPorteria.Core.Visitas;

namespace StatPorteria.Server.Tests;

/// <summary>Panel web del administrador del edificio, con datos que llegan de un programa de portería real.</summary>
[Collection(ColeccionServidor.Nombre)]
public sealed class PanelEdificioTests(ServidorFixture f) : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "stat-panel-" + Guid.NewGuid().ToString("N"));
    private readonly string _admin = "adm" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _vigilante = "vig" + Guid.NewGuid().ToString("N")[..8];
    private const string Clave = "Clave-Admin-1";
    private SincronizacionService _sync = null!;
    private BaseDeDatos _db = null!;
    private Usuario _adminLocal = null!;

    private sealed record EdificioDto(Guid Id);
    private sealed record LicenciaDto(Guid Id);
    private sealed record CreadaDto(LicenciaDto Licencia, string Codigo);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    /// <summary>Edificio con licencia, PC activado con un admin, un vigilante, una visita y un paquete, ya sincronizado.</summary>
    private async Task<(HttpClient Op, Guid Licencia)> PreparadoAsync(string carpeta = "a", string? edificio = null, string clave = Clave)
    {
        var op = await f.OperadorAsync();
        var e = await (await op.PostAsJsonAsync("/api/edificios", new { nombre = edificio ?? "Panel " + Guid.NewGuid().ToString("N")[..8] }))
            .Content.ReadFromJsonAsync<EdificioDto>();
        var lic = await (await op.PostAsJsonAsync($"/api/edificios/{e!.Id}/licencias",
            new { puestos = 1, vence = DateTime.UtcNow.AddYears(1).ToString("yyyy-MM-dd") })).Content.ReadFromJsonAsync<CreadaDto>();

        var db = new BaseDeDatos(Path.Combine(_dir, carpeta, "porteria.db"), System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        var usuarios = new UsuariosService(db) { Iteraciones = 10_000 };
        var admin = usuarios.CrearPrimerAdministrador(_admin, "Ana Administradora", clave);
        usuarios.Crear(admin, _vigilante, "Victor Vigilante", Rol.Vigilante, "temporal1");
        var dir = new DirectorioService(db, admin);
        var apto = dir.GuardarDestino(new Place { Kind = PlaceKind.Apartamento, Label = "Torre 1 - 101" });
        var ana = dir.GuardarContacto(new Contact { PlaceId = apto.Id, Kind = ContactKind.Residente, FullName = "Luisa Gómez", Phone = "3001234567", WhatsAppOptIn = true });
        new VisitasService(db, admin).RegistrarIngreso(new NuevoIngreso
        { AceptoDatos = true,
            Documento = "1.020.304.050", Nombres = "Carlos", Apellidos = "Rojas", PlaceId = apto.Id, ContactId = ana.Id,
            AutorizoVisitado = true, ConVehiculo = true, Placa = "ABC123",
        });
        new CorrespondenciaService(db, admin).Recibir(new NuevaCorrespondencia { PlaceId = apto.Id, ContactId = ana.Id, Descripcion = "Caja", Remitente = "Servientrega" });

        var sync = new SincronizacionService(db);
        await sync.ActivarAsync(admin, "http://localhost", lic!.Codigo, "Portería", _ => new ServidorHttp(f.Cliente()));
        Assert.Null((await sync.SincronizarAsync(new ServidorHttp(f.Cliente()))).Error);
        (_sync, _db, _adminLocal) = (sync, db, admin);
        return (op, lic.Licencia.Id);
    }

    private async Task<HttpClient> EntrarAsync(string usuario, string clave = Clave)
    {
        var c = f.Cliente();
        var r = await c.PostAsJsonAsync("/api/edificio/sesion", new { usuario, clave });
        Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
        c.DefaultRequestHeaders.Add("X-Stat", "1");
        return c;
    }

    private async Task<string> ErrorAsync(string usuario, string clave)
    {
        var r = await f.Cliente().PostAsJsonAsync("/api/edificio/sesion", new { usuario, clave });
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        return (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString()!;
    }

    [Fact]
    public async Task Administrador_de_varios_edificios_elige_cual_ver()
    {
        var sufijo = Guid.NewGuid().ToString("N")[..6];
        await PreparadoAsync("a", "Alfa " + sufijo);
        await PreparadoAsync("b", "Beta " + sufijo);
        await PreparadoAsync("c", "Gamma " + sufijo, "Otra-Clave-9"); // misma persona, otra contraseña: no entra con esta

        var c = await EntrarAsync(_admin);
        var accesos = (await c.GetFromJsonAsync<JsonElement>("/api/edificio/accesos")).EnumerateArray().ToList();
        Assert.Equal(["Alfa " + sufijo, "Beta " + sufijo], accesos.Select(a => a.GetProperty("edificio").GetString()));
        Assert.Single(accesos, a => a.GetProperty("actual").GetBoolean());

        var otro = accesos.First(a => !a.GetProperty("actual").GetBoolean());
        (await c.PostAsJsonAsync("/api/edificio/elegir", new { puestoId = otro.GetProperty("puestoId").GetGuid() })).EnsureSuccessStatusCode();
        var yo = await c.GetFromJsonAsync<JsonElement>("/api/edificio/yo");
        Assert.Equal(otro.GetProperty("edificio").GetString(), yo.GetProperty("edificio").GetString());
        Assert.Equal("activa", yo.GetProperty("licencia").GetProperty("estado").GetString());
        Assert.Equal(1, (await c.GetFromJsonAsync<JsonElement>("/api/edificio/resumen")).GetProperty("dentro").GetInt32());

        // No puede saltar a una portería que no validó al entrar.
        var ajeno = await c.PostAsJsonAsync("/api/edificio/elegir", new { puestoId = Guid.NewGuid() });
        Assert.Equal(HttpStatusCode.BadRequest, ajeno.StatusCode);
    }

    [Fact]
    public async Task El_administrador_ve_su_edificio_y_descarga_el_reporte()
    {
        await PreparadoAsync();
        var c = await EntrarAsync(_admin.ToUpperInvariant()); // sin distinguir mayúsculas

        var yo = await c.GetFromJsonAsync<JsonElement>("/api/edificio/yo");
        Assert.Equal("Ana Administradora", yo.GetProperty("nombre").GetString());
        // Sin el programa en el servidor, la descarga avisa (en la imagen del NAS sí está).
        if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "descargas", Cuentas.ApiCuentas.ArchivoPrograma)))
            Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync("/api/edificio/descargar")).StatusCode);

        var resumen = await c.GetFromJsonAsync<JsonElement>("/api/edificio/resumen");
        Assert.Equal(1, resumen.GetProperty("dentro").GetInt32());
        Assert.Equal(1, resumen.GetProperty("pendientes").GetInt32());

        var visitas = await c.GetFromJsonAsync<JsonElement>("/api/edificio/visitas?dentro=true");
        var v = Assert.Single(visitas.EnumerateArray());
        Assert.Equal("Carlos Rojas", v.GetProperty("visitante").GetString());
        Assert.Equal("••••••4050", v.GetProperty("cedula").GetString());
        Assert.Equal(1, (await c.GetFromJsonAsync<JsonElement>("/api/edificio/visitas?texto=abc123")).GetArrayLength());

        var envios = await c.GetFromJsonAsync<JsonElement>("/api/edificio/correspondencia?pendientes=true");
        Assert.Equal("Luisa Gómez", Assert.Single(envios.EnumerateArray()).GetProperty("destinatario").GetString());

        var dir = await c.GetFromJsonAsync<JsonElement>("/api/edificio/directorio");
        Assert.Equal("Luisa Gómez", dir[0].GetProperty("contactos")[0].GetProperty("nombre").GetString());

        var hoy = DateTime.Now;
        var reporte = await c.GetAsync($"/api/edificio/reporte?anio={hoy.Year}&mes={hoy.Month}");
        Assert.Equal(HttpStatusCode.OK, reporte.StatusCode);
        var bytes = await reporte.Content.ReadAsByteArrayAsync();
        Assert.Equal((byte)'P', bytes[0]); // xlsx = zip
        Assert.Equal((byte)'K', bytes[1]);
    }

    [Fact]
    public async Task Vigilantes_y_claves_malas_no_entran()
    {
        await PreparadoAsync();
        Assert.Equal("Usuario o contraseña incorrectos.", await ErrorAsync(_admin, "mala"));
        Assert.Equal("Usuario o contraseña incorrectos.", await ErrorAsync("nadie-" + _admin, Clave));
        Assert.Contains("solo para administradores", await ErrorAsync(_vigilante, "temporal1"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await f.Cliente().GetAsync("/api/edificio/visitas")).StatusCode);
        // El panel de STAT no se abre con la sesión del edificio, ni al revés.
        var c = await EntrarAsync(_admin);
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.GetAsync("/api/edificios")).StatusCode);
        var op = await f.OperadorAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, (await op.GetAsync("/api/edificio/yo")).StatusCode);
    }

    [Fact]
    public async Task Bloquea_tras_cinco_intentos_fallidos()
    {
        await PreparadoAsync();
        for (var i = 0; i < 5; i++) await ErrorAsync(_admin, "mala" + i);
        Assert.Contains("Demasiados intentos", await ErrorAsync(_admin, Clave));
    }

    [Fact]
    public async Task Suspender_la_licencia_corta_el_acceso_web()
    {
        var (op, licencia) = await PreparadoAsync();
        var c = await EntrarAsync(_admin);
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/api/edificio/yo")).StatusCode);
        (await op.PostAsync($"/api/licencias/{licencia}/suspender", null)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.GetAsync("/api/edificio/yo")).StatusCode);
    }

    [Fact]
    public async Task Cerrar_sesion_exige_cabecera_y_borra_la_sesion()
    {
        await PreparadoAsync();
        var c = await EntrarAsync(_admin);
        var sinCabecera = new HttpRequestMessage(HttpMethod.Delete, "/api/edificio/sesion");
        c.DefaultRequestHeaders.Remove("X-Stat");
        Assert.Equal(HttpStatusCode.Forbidden, (await c.SendAsync(sinCabecera)).StatusCode);
        c.DefaultRequestHeaders.Add("X-Stat", "1");
        Assert.Equal(HttpStatusCode.NoContent, (await c.DeleteAsync("/api/edificio/sesion")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.GetAsync("/api/edificio/yo")).StatusCode);
    }

    [Fact]
    public async Task Cambios_al_directorio_desde_la_web_llegan_al_pc_y_vuelven()
    {
        await PreparadoAsync();
        var c = await EntrarAsync(_admin);
        var dir = await c.GetFromJsonAsync<JsonElement>("/api/edificio/directorio");
        var apto = dir[0];
        var luisa = apto.GetProperty("contactos")[0];

        (await c.PostAsJsonAsync("/api/edificio/destinos", new { tipo = 2, nombre = "301" })).EnsureSuccessStatusCode();
        (await c.PostAsJsonAsync("/api/edificio/contactos", new
        {
            id = luisa.GetProperty("id").GetInt64(), destinoId = apto.GetProperty("id").GetInt64(), tipo = 1,
            nombre = "Luisa Gómez Díaz", telefono = "3001234567", whatsapp = true,
        })).EnsureSuccessStatusCode();
        // Quedan aplicados de una vez en los datos del edificio (la base central).
        var aplicados = await c.GetFromJsonAsync<JsonElement>("/api/edificio/cambios");
        Assert.Equal(2, aplicados.GetArrayLength());
        Assert.All(aplicados.EnumerateArray(), x => Assert.NotEqual(JsonValueKind.Null, x.GetProperty("aplicado").ValueKind));

        // El PC los recibe en su sincronización.
        Assert.Null((await _sync.SincronizarAsync(new ServidorHttp(f.Cliente()))).Error);
        // El programa informa su versión; la web deja de mostrar el aviso de actualizar.
        Assert.True((await c.GetFromJsonAsync<JsonElement>("/api/edificio/yo")).GetProperty("recibeCambios").GetBoolean());
        var local = new DirectorioService(_db, _adminLocal);
        Assert.Contains(local.ListarDestinos(), p => p.Label == "301" && p.Kind == PlaceKind.Oficina);
        Assert.Contains(local.ListarContactos(), x => x.FullName == "Luisa Gómez Díaz");

        var cambios = await c.GetFromJsonAsync<JsonElement>("/api/edificio/cambios");
        Assert.All(cambios.EnumerateArray(), x =>
        {
            Assert.NotEqual(JsonValueKind.Null, x.GetProperty("aplicado").ValueKind);
            Assert.Equal(JsonValueKind.Null, x.GetProperty("error").ValueKind);
        });
        var nuevo = await c.GetFromJsonAsync<JsonElement>("/api/edificio/directorio");
        Assert.Contains(nuevo.EnumerateArray(), p => p.GetProperty("destino").GetString() == "Oficina 301");
    }

    private static async Task<(HttpStatusCode Estado, JsonElement Datos)> ImportarAsync(HttpClient c, byte[] archivo, bool aplicar)
    {
        var r = await c.PostAsync($"/api/edificio/directorio/importar?aplicar={(aplicar ? "true" : "false")}", new ByteArrayContent(archivo));
        return (r.StatusCode, await r.Content.ReadFromJsonAsync<JsonElement>());
    }

    private static byte[] Llenar(byte[] plantilla, params string[][] filas)
    {
        using var wb = new ClosedXML.Excel.XLWorkbook(new MemoryStream(plantilla));
        var ws = wb.Worksheet("Directorio");
        for (var f = 0; f < filas.Length; f++)
            for (var k = 0; k < filas[f].Length; k++) ws.Cell(f + 2, k + 1).Value = filas[f][k];
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }

    [Fact]
    public async Task Cargue_masivo_del_directorio_desde_la_web_llega_al_pc()
    {
        await PreparadoAsync();
        var c = await EntrarAsync(_admin);
        var plantilla = await c.GetByteArrayAsync("/api/edificio/directorio/plantilla");
        var excel = Llenar(plantilla,
            ["Apartamento", "Torre 1 - 101", "Residente", "Luisa Gómez", "3009998877", "luisa@correo.com", "Sí", "Sí"],
            ["Apartamento", "Torre 1 - 102", "Residente", "Mario Ruiz", "3105556677", "", "Sí", "No"],
            ["Oficina", "301", "Empleado", "Nora Díaz", "6015550000", "", "No", "No"]);

        // La vista previa cuenta los cambios y no guarda nada.
        var (estado, previa) = await ImportarAsync(c, excel, aplicar: false);
        Assert.Equal(HttpStatusCode.OK, estado);
        Assert.False(previa.GetProperty("aplicado").GetBoolean());
        Assert.Equal(2, previa.GetProperty("destinosNuevos").GetArrayLength());
        Assert.Equal(2, previa.GetProperty("contactosNuevos").GetArrayLength());
        Assert.Equal(1, previa.GetProperty("contactosActualizados").GetArrayLength());
        Assert.Equal(1, (await c.GetFromJsonAsync<JsonElement>("/api/edificio/directorio")).GetArrayLength());

        // Con una fila mala no se aplica ninguna, aunque se pida aplicar.
        var mala = Llenar(plantilla,
            ["Apartamento", "103", "Residente", "Eva Paz", "3105556677", "", "No", "No"],
            ["Casa", "104", "Residente", "Iván Sol", "3105556678", "", "No", "No"]);
        var (_, rechazada) = await ImportarAsync(c, mala, aplicar: true);
        Assert.False(rechazada.GetProperty("aplicado").GetBoolean());
        Assert.Equal(3, Assert.Single(rechazada.GetProperty("errores").EnumerateArray()).GetProperty("fila").GetInt32());
        Assert.Equal(1, (await c.GetFromJsonAsync<JsonElement>("/api/edificio/directorio")).GetArrayLength());

        var (_, final) = await ImportarAsync(c, excel, aplicar: true);
        Assert.True(final.GetProperty("aplicado").GetBoolean());
        var dir = (await c.GetFromJsonAsync<JsonElement>("/api/edificio/directorio")).EnumerateArray().ToList();
        Assert.Equal(3, dir.Count);
        // Lo importado se puede editar enseguida desde la web.
        var nora = dir.Single(p => p.GetProperty("destino").GetString() == "Oficina 301");
        (await c.PostAsJsonAsync("/api/edificio/contactos", new
        {
            id = nora.GetProperty("contactos")[0].GetProperty("id").GetInt64(), destinoId = nora.GetProperty("id").GetInt64(), tipo = 2,
            nombre = "Nora Díaz", telefono = "6015550001",
        })).EnsureSuccessStatusCode();

        // El PC de portería lo recibe, sin duplicar a quien ya existía.
        Assert.Null((await _sync.SincronizarAsync(new ServidorHttp(f.Cliente()))).Error);
        var contactos = new DirectorioService(_db, _adminLocal).ListarContactos();
        Assert.Equal(3, contactos.Count);
        Assert.Equal("3009998877", contactos.Single(x => x.FullName == "Luisa Gómez").Phone);
        Assert.Equal("6015550001", contactos.Single(x => x.FullName == "Nora Díaz").Phone);
    }

    [Fact]
    public async Task Cargue_masivo_rechaza_archivos_malos_y_sin_permiso()
    {
        await PreparadoAsync();
        var c = await EntrarAsync(_admin);
        Assert.Equal(HttpStatusCode.BadRequest, (await ImportarAsync(c, [1, 2, 3, 4], false)).Estado);
        Assert.Equal(HttpStatusCode.BadRequest, (await ImportarAsync(c, [], false)).Estado);
        Assert.Equal(HttpStatusCode.BadRequest, (await ImportarAsync(c, new byte[Edificio.ImportacionWeb.MaxBytes + 1], false)).Estado);

        // Un zip pequeño que se infla a más del límite.
        using var ms = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        using (var s = zip.CreateEntry("xl/workbook.xml").Open())
        {
            var ceros = new byte[1024 * 1024];
            for (var i = 0; i < 65; i++) s.Write(ceros);
        }
        var (estado, datos) = await ImportarAsync(c, ms.ToArray(), false);
        Assert.Equal(HttpStatusCode.BadRequest, estado);
        Assert.Contains("demasiado grande", datos.GetProperty("error").GetString());

        Assert.Equal(HttpStatusCode.Unauthorized, (await f.Cliente().GetAsync("/api/edificio/directorio/plantilla")).StatusCode);
        c.DefaultRequestHeaders.Remove("X-Stat");
        Assert.Equal(HttpStatusCode.Forbidden, (await ImportarAsync(c, [1], true)).Estado);
    }

    [Fact]
    public async Task El_administrador_maneja_los_usuarios_desde_la_web()
    {
        await PreparadoAsync();
        var c = await EntrarAsync(_admin);
        var lista = await c.GetFromJsonAsync<JsonElement>("/api/edificio/usuarios");
        Assert.Contains(lista.EnumerateArray(), u => u.GetProperty("yo").GetBoolean() && u.GetProperty("rol").GetString() == "Administrador");

        var nuevo = "web" + Guid.NewGuid().ToString("N")[..6];
        var r = await c.PostAsJsonAsync("/api/edificio/usuarios", new { usuario = nuevo, nombre = "Vigilante Web", rol = "Vigilante", clave = "temporal9" });
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var id = (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt64();
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync("/api/edificio/usuarios",
            new { usuario = nuevo + "x", nombre = "Otro", rol = "Jefe", clave = "temporal9" })).StatusCode);
        // Sin la cabecera de la página no se acepta (CSRF).
        var sinCabecera = await EntrarAsync(_admin);
        sinCabecera.DefaultRequestHeaders.Remove("X-Stat");
        Assert.Equal(HttpStatusCode.Forbidden, (await sinCabecera.PostAsync($"/api/edificio/usuarios/{id}/desactivar", null)).StatusCode);

        // El PC lo recibe: el vigilante entra con la contraseña temporal y debe cambiarla.
        Assert.Null((await _sync.SincronizarAsync(new ServidorHttp(f.Cliente()))).Error);
        var usuarios = new UsuariosService(_db);
        var vigilante = usuarios.IniciarSesion(nuevo, "temporal9");
        Assert.True(usuarios.DebeCambiarContrasena(vigilante));

        // Desactivado en la web, ya no entra en el PC.
        Assert.Equal(HttpStatusCode.NoContent, (await c.PostAsync($"/api/edificio/usuarios/{id}/desactivar", null)).StatusCode);
        Assert.Null((await _sync.SincronizarAsync(new ServidorHttp(f.Cliente()))).Error);
        Assert.Throws<StatPorteria.Core.Common.ValidationException>(() => usuarios.IniciarSesion(nuevo, "temporal9"));
    }

    [Fact]
    public async Task Metricas_mensuales_y_busqueda_por_cedula_y_placa()
    {
        await PreparadoAsync();
        var c = await EntrarAsync(_admin);

        var metricas = await c.GetFromJsonAsync<JsonElement>("/api/edificio/metricas?meses=3");
        Assert.Equal(3, metricas.GetArrayLength());
        var mes = metricas[0];
        Assert.Equal(DateTime.Now.Month, mes.GetProperty("mes").GetInt32());
        Assert.Equal(1, mes.GetProperty("ingresos").GetInt32());
        Assert.Equal(1, mes.GetProperty("ingresosConVehiculo").GetInt32());
        Assert.Equal(1, mes.GetProperty("paquetesRecibidos").GetInt32());
        Assert.Equal(0, mes.GetProperty("paquetesEntregados").GetInt32());

        async Task<int> Contar(string q) => (await c.GetFromJsonAsync<JsonElement>("/api/edificio/visitas?" + q)).GetArrayLength();
        Assert.Equal(1, await Contar("cedula=1020304050"));
        Assert.Equal(1, await Contar("cedula=" + Uri.EscapeDataString("1.020.304.050")));
        Assert.Equal(0, await Contar("cedula=99999999"));
        Assert.Equal(1, await Contar("placa=abc-123"));
        Assert.Equal(1, await Contar("placa=c12"));
        Assert.Equal(0, await Contar("placa=XYZ999"));

        // Lo que registra el PC se ve de inmediato en la web (lee la base del edificio, sin copias).
        var contacto = new DirectorioService(_db, _adminLocal).ListarContactos().First();
        new VisitasService(_db, _adminLocal).RegistrarIngreso(new NuevoIngreso
        {
            AceptoDatos = true, Documento = "52.111.222", Nombres = "Marta", Apellidos = "Lopez", PlaceId = contacto.PlaceId,
            ContactId = contacto.Id, AutorizoVisitado = true,
        });
        Assert.Null((await _sync.SincronizarAsync(new ServidorHttp(f.Cliente()))).Error);
        Assert.Equal(1, await Contar("cedula=52111222"));
        Assert.Equal(2, (await c.GetFromJsonAsync<JsonElement>("/api/edificio/metricas"))[0].GetProperty("ingresos").GetInt32());
    }

    [Fact]
    public async Task Residente_crea_pase_con_su_enlace_y_la_porteria_lo_usa()
    {
        await PreparadoAsync();
        var c = await EntrarAsync(_admin);
        var directorio = await c.GetFromJsonAsync<JsonElement>("/api/edificio/directorio");
        var contactoId = directorio[0].GetProperty("contactos")[0].GetProperty("id").GetInt64();

        var enlace = await (await c.PostAsync($"/api/edificio/contactos/{contactoId}/enlace", null)).Content.ReadFromJsonAsync<JsonElement>();
        var url = enlace.GetProperty("url").GetString()!;
        Assert.Contains("/residente/#", url);
        Assert.StartsWith("https://wa.me/573001234567?text=", enlace.GetProperty("whatsapp").GetString());
        var token = url[(url.IndexOf('#') + 1)..];

        var r = f.Cliente();
        r.DefaultRequestHeaders.Add("X-Residente", token);
        var yo = await r.GetFromJsonAsync<JsonElement>("/api/residente/yo");
        Assert.Equal("Luisa Gómez", yo.GetProperty("nombre").GetString());
        Assert.Equal("Torre 1 - 101", yo.GetProperty("destino").GetString());

        var hoy = PasesService.HoyColombia();
        var creado = await r.PostAsJsonAsync("/api/residente/pases", new
        {
            nombres = "Pedro", apellidos = "Pérez", documento = "79.555.444", placa = "kjh-321", desde = hoy.ToString("yyyy-MM-dd"), hasta = hoy.ToString("yyyy-MM-dd"),
        });
        Assert.True(creado.IsSuccessStatusCode, await creado.Content.ReadAsStringAsync());
        var pase = await creado.Content.ReadFromJsonAsync<JsonElement>();
        var codigo = pase.GetProperty("codigo").GetString()!;
        Assert.Equal("Vigente", pase.GetProperty("estado").GetString());
        Assert.EndsWith("5444", pase.GetProperty("cedula").GetString());

        // El visitante abre su pase (sin sesión) y ve el código y el QR.
        var ruta = pase.GetProperty("enlace").GetString()!.Replace("/pase/#", "");
        var publico = await f.Cliente().GetFromJsonAsync<JsonElement>("/api/pase/" + ruta);
        Assert.Equal(codigo, publico.GetProperty("codigo").GetString());
        Assert.Equal("Luisa Gómez", publico.GetProperty("autorizadoPor").GetString());
        Assert.Contains("<svg", await f.Cliente().GetStringAsync("/api/pase/" + ruta + "/qr.svg"));
        Assert.Equal(HttpStatusCode.NotFound, (await f.Cliente().GetAsync("/api/pase/" + ruta[..^4] + "zzzz")).StatusCode);

        // El PC recibe el pase al sincronizar y lo encuentra por el código, con la cédula completa.
        Assert.Null((await _sync.SincronizarAsync(new ServidorHttp(f.Cliente()))).Error);
        var enPc = new PasesService(_db).Buscar(codigo);
        Assert.Equal("79555444", enPc.Documento);
        Assert.Equal("KJH321", enPc.Placa);
        new VisitasService(_db, _adminLocal).RegistrarIngreso(new NuevoIngreso
            { Nombres = enPc.Nombres, PlaceId = enPc.PlaceId, PaseId = enPc.Id, Autorizador = PasesService.TextoAutorizacion(enPc), AceptoDatos = true });
        Assert.Null((await _sync.SincronizarAsync(new ServidorHttp(f.Cliente()))).Error);
        var lista = await r.GetFromJsonAsync<JsonElement>("/api/residente/pases");
        Assert.Equal("Usado", lista[0].GetProperty("estado").GetString());
        Assert.Equal(1, (await c.GetFromJsonAsync<JsonElement>("/api/edificio/pases")).GetArrayLength());

        // Lista de no autorizados: la administración y el residente (solo su apartamento).
        var na = await c.PostAsJsonAsync("/api/edificio/no-autorizados", new { tipo = "cedula", valor = "80.123.456", motivo = "Exempleado" });
        Assert.True(na.IsSuccessStatusCode, await na.Content.ReadAsStringAsync());
        Assert.True((await r.PostAsJsonAsync("/api/residente/bloqueos", new { tipo = "placa", valor = "XYZ987", motivo = "Expareja" })).IsSuccessStatusCode);
        Assert.Equal(1, (await r.GetFromJsonAsync<JsonElement>("/api/residente/bloqueos")).GetArrayLength());
        Assert.Null((await _sync.SincronizarAsync(new ServidorHttp(f.Cliente()))).Error);
        var alerta = new NoAutorizadosService(_db).RevisarIngreso("80123456", "XYZ-987", enPc.PlaceId, _adminLocal, "Portería", registrar: true);
        Assert.Equal(2, alerta.Count);
        Assert.Null((await _sync.SincronizarAsync(new ServidorHttp(f.Cliente()))).Error);
        var vista = await c.GetFromJsonAsync<JsonElement>("/api/edificio/no-autorizados");
        Assert.Equal(2, vista.GetProperty("lista").GetArrayLength());
        Assert.Equal(2, vista.GetProperty("intentos").GetArrayLength());

        // Reenviarlo (web o PC del vigilante) da el mismo enlace, con la dirección pública aunque se pida desde la red local.
        Assert.StartsWith("https://porteria.mystatapp.com/residente/#", url);
        var otraVez = await (await c.PostAsync($"/api/edificio/contactos/{contactoId}/enlace", null)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(url, otraVez.GetProperty("url").GetString());
        long localId;
        using (var cn = _db.Abrir())
        using (var cmd = cn.CreateCommand())
        {
            cmd.CommandText = "SELECT id FROM contacts WHERE full_name = 'Luisa Gómez'";
            localId = (long)cmd.ExecuteScalar()!;
        }
        var desdePc = await _sync.EnlaceResidenteAsync(new ServidorHttp(f.Cliente()), localId);
        Assert.Equal(url, desdePc.Url);
        Assert.StartsWith("https://wa.me/573001234567?text=", desdePc.WhatsApp);
        Assert.Equal(HttpStatusCode.OK, (await r.GetAsync("/api/residente/yo")).StatusCode);

        // Solo la administración lo cambia: el anterior deja de servir.
        var cambiado = await (await c.PostAsync($"/api/edificio/contactos/{contactoId}/enlace?nuevo=true", null)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.NotEqual(url, cambiado.GetProperty("url").GetString());
        Assert.Equal(HttpStatusCode.Unauthorized, (await r.GetAsync("/api/residente/yo")).StatusCode);
    }

    [Fact]
    public async Task Copia_diaria_de_las_bases_de_los_edificios()
    {
        await PreparadoAsync();
        var nube = f.Fabrica.Services.GetRequiredService<Nube.PorteriasNube>();
        var archivo = await nube.CopiarBasesAsync(new DateTime(2001, 1, 1));
        try
        {
            Assert.True(File.Exists(archivo));
            await using var gz = new System.IO.Compression.GZipStream(File.OpenRead(archivo), System.IO.Compression.CompressionMode.Decompress);
            using var tar = new System.Formats.Tar.TarReader(gz);
            var nombres = new List<string>();
            while (await tar.GetNextEntryAsync() is { } e) nombres.Add(e.Name);
            Assert.NotEmpty(nombres);
            Assert.All(nombres, n => Assert.EndsWith(".db", n));
        }
        finally { File.Delete(archivo); }
    }

    [Fact]
    public async Task El_administrador_elimina_usuarios_desde_la_web()
    {
        await PreparadoAsync();
        var c = await EntrarAsync(_admin);
        async Task<long> CrearAsync(string usuario)
        {
            var r = await c.PostAsJsonAsync("/api/edificio/usuarios", new { usuario, nombre = "Vigilante Web", rol = "Vigilante", clave = "temporal9" });
            Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
            return (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt64();
        }
        async Task<bool> EliminarAsync(long id)
        {
            var r = await c.PostAsync($"/api/edificio/usuarios/{id}/eliminar", null);
            Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
            return (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("borrado").GetBoolean();
        }
        async Task<string[]> ListaAsync() => [.. (await c.GetFromJsonAsync<JsonElement>("/api/edificio/usuarios")).EnumerateArray()
            .Select(u => u.GetProperty("usuario").GetString()!)];

        var sinRegistros = "sin" + Guid.NewGuid().ToString("N")[..6];
        var conRegistros = "con" + Guid.NewGuid().ToString("N")[..6];
        var idSin = await CrearAsync(sinRegistros);
        var idCon = await CrearAsync(conRegistros);
        Assert.Null((await _sync.SincronizarAsync(new ServidorHttp(f.Cliente()))).Error);

        // Los dos entran al PC (queda en la bitácora del PC); uno además recibe un paquete.
        var usuarios = new UsuariosService(_db);
        usuarios.IniciarSesion(sinRegistros, "temporal9");
        var vig = usuarios.IniciarSesion(conRegistros, "temporal9");
        var contacto = new DirectorioService(_db, _adminLocal).ListarContactos().First();
        new CorrespondenciaService(_db, vig).Recibir(new NuevaCorrespondencia { PlaceId = contacto.PlaceId, ContactId = contacto.Id, Descripcion = "Sobre", Remitente = "Coordinadora" });
        Assert.Null((await _sync.SincronizarAsync(new ServidorHttp(f.Cliente()))).Error);

        // Sin registros se borra; con registros se conserva para el historial pero sale de la lista.
        Assert.True(await EliminarAsync(idSin));
        Assert.False(await EliminarAsync(idCon));
        var lista = await ListaAsync();
        Assert.DoesNotContain(sinRegistros, lista);
        Assert.DoesNotContain(lista, u => u.StartsWith(conRegistros, StringComparison.Ordinal));

        // En el PC ninguno de los dos puede entrar ni aparece en la lista.
        var rs = await _sync.SincronizarAsync(new ServidorHttp(f.Cliente()));
        Assert.Null(rs.Error);
        Assert.Throws<StatPorteria.Core.Common.ValidationException>(() => usuarios.IniciarSesion(sinRegistros, "temporal9"));
        Assert.Throws<StatPorteria.Core.Common.ValidationException>(() => usuarios.IniciarSesion(conRegistros, "temporal9"));
        Assert.DoesNotContain(usuarios.Listar(_adminLocal), u => u.NombreUsuario.StartsWith(sinRegistros, StringComparison.Ordinal)
                                                               || u.NombreUsuario.StartsWith(conRegistros, StringComparison.Ordinal));

        // El nombre de usuario queda libre; no se puede eliminar a sí mismo.
        await CrearAsync(conRegistros);
        var yo = (await c.GetFromJsonAsync<JsonElement>("/api/edificio/usuarios")).EnumerateArray().Single(u => u.GetProperty("yo").GetBoolean());
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsync($"/api/edificio/usuarios/{yo.GetProperty("id").GetInt64()}/eliminar", null)).StatusCode);
    }

    [Fact]
    public async Task El_dueno_de_la_cuenta_abre_su_edificio_sin_otra_clave()
    {
        async Task<(HttpClient Cliente, string Correo)> CuentaAprobadaAsync()
        {
            var c = f.Cliente();
            c.DefaultRequestHeaders.Add("X-Stat", "1");
            var correo = $"duena{Guid.NewGuid().ToString("N")[..8]}@ejemplo.com";
            (await c.PostAsJsonAsync("/api/cuenta/registro", new { nombre = "Diana Dueña", correo, clave = "Clave-Cuenta-1" })).EnsureSuccessStatusCode();
            var op = await f.OperadorAsync();
            var id = (await op.GetFromJsonAsync<JsonElement>("/api/cuentas")).EnumerateArray()
                .Single(x => x.GetProperty("correo").GetString() == correo).GetProperty("id").GetGuid();
            (await op.PostAsync($"/api/cuentas/{id}/aprobar", null)).EnsureSuccessStatusCode();
            return (c, correo);
        }

        var (cuenta, correo) = await CuentaAprobadaAsync();
        var creado = await (await cuenta.PostAsJsonAsync("/api/cuenta/edificios", new { nombre = "Robles " + Guid.NewGuid().ToString("N")[..6] }))
            .Content.ReadFromJsonAsync<JsonElement>();
        var edificio = creado.GetProperty("edificio").GetProperty("id").GetGuid();

        // Sin programa instalado todavía no hay datos que ver.
        var antes = await cuenta.PostAsync($"/api/cuenta/edificios/{edificio}/panel", null);
        Assert.Equal(HttpStatusCode.BadRequest, antes.StatusCode);
        Assert.Contains("instala el programa", (await antes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());

        // La portería activa el programa con el código y crea su administrador.
        var db = new BaseDeDatos(Path.Combine(_dir, "cuenta", "porteria.db"), System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        var admin = new UsuariosService(db) { Iteraciones = 10_000 }.CrearPrimerAdministrador(_admin, "Ana Administradora", Clave);
        new DirectorioService(db, admin).GuardarDestino(new Place { Kind = PlaceKind.Apartamento, Label = "Torre 1 - 101" });
        var sync = new SincronizacionService(db);
        await sync.ActivarAsync(admin, "http://localhost", creado.GetProperty("codigo").GetString()!, "Portería", _ => new ServidorHttp(f.Cliente()));
        Assert.Null((await sync.SincronizarAsync(new ServidorHttp(f.Cliente()))).Error);

        (await cuenta.PostAsync($"/api/cuenta/edificios/{edificio}/panel", null)).EnsureSuccessStatusCode();
        var yo = await cuenta.GetFromJsonAsync<JsonElement>("/api/edificio/yo");
        Assert.True(yo.GetProperty("desdeCuenta").GetBoolean());
        Assert.Equal(correo, yo.GetProperty("usuario").GetString());
        Assert.Single((await cuenta.GetFromJsonAsync<JsonElement>("/api/edificio/directorio")).EnumerateArray());

        // Sus cambios al directorio llegan al PC.
        (await cuenta.PostAsJsonAsync("/api/edificio/destinos", new { tipo = 2, nombre = "302" })).EnsureSuccessStatusCode();
        Assert.Null((await sync.SincronizarAsync(new ServidorHttp(f.Cliente()))).Error);
        Assert.Contains(new DirectorioService(db, admin).ListarDestinos(), p => p.Label == "302");

        // Otra cuenta no puede abrirlo.
        var (otra, _) = await CuentaAprobadaAsync();
        Assert.Equal(HttpStatusCode.BadRequest, (await otra.PostAsync($"/api/cuenta/edificios/{edificio}/panel", null)).StatusCode);

        // Si STAT elimina la cuenta, ese acceso se corta.
        var op = await f.OperadorAsync();
        var idCuenta = (await op.GetFromJsonAsync<JsonElement>("/api/cuentas")).EnumerateArray()
            .Single(x => x.GetProperty("correo").GetString() == correo).GetProperty("id").GetGuid();
        (await op.DeleteAsync($"/api/cuentas/{idCuenta}")).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, (await cuenta.GetAsync("/api/edificio/yo")).StatusCode);
    }

    [Fact]
    public async Task Cambios_web_invalidos_se_rechazan_enseguida()
    {
        await PreparadoAsync();
        var c = await EntrarAsync(_admin);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync("/api/edificio/destinos", new { tipo = 9, nombre = "X" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync("/api/edificio/destinos/99999/desactivar", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync("/api/edificio/contactos",
            new { destinoId = 99999, tipo = 1, nombre = "Pedro Pérez", telefono = "3001112233" })).StatusCode);
        var sinCabecera = f.Cliente();
        Assert.Equal(HttpStatusCode.Unauthorized, (await sinCabecera.PostAsJsonAsync("/api/edificio/destinos", new { tipo = 1, nombre = "Torre 9 - 1" })).StatusCode);
    }

    [Fact]
    public async Task La_pagina_del_edificio_se_sirve()
    {
        var r = await f.Cliente().GetAsync("/edificio/");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Contains("Mi edificio", await r.Content.ReadAsStringAsync());
    }
}
