using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace StatPorteria.Server.Tests;

/// <summary>Registro de clientes en la web: STAT aprueba la cuenta y sus edificios reciben prueba de 30 días.</summary>
[Collection(ColeccionServidor.Nombre)]
public sealed class CuentasTests(ServidorFixture f)
{
    private const string Clave = "Clave-Cliente-1";

    private static string CorreoNuevo() => $"cliente{Guid.NewGuid().ToString("N")[..8]}@ejemplo.com";

    private HttpClient Cliente()
    {
        var c = f.Cliente();
        c.DefaultRequestHeaders.Add("X-Stat", "1");
        return c;
    }

    private async Task<(HttpClient Cliente, string Correo)> RegistradoAsync()
    {
        var c = Cliente();
        var correo = CorreoNuevo();
        var r = await c.PostAsJsonAsync("/api/cuenta/registro",
            new { nombre = "Marta Ruiz", correo = correo.ToUpperInvariant(), telefono = "300 123 4567", empresa = "Administra SAS", clave = Clave });
        Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
        return (c, correo);
    }

    private async Task<Guid> IdCuentaAsync(HttpClient op, string correo) =>
        (await op.GetFromJsonAsync<JsonElement>("/api/cuentas")).EnumerateArray()
            .Single(x => x.GetProperty("correo").GetString() == correo).GetProperty("id").GetGuid();

    private static async Task<string> ErrorAsync(HttpResponseMessage r)
    {
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        return (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString()!;
    }

    [Fact]
    public async Task Cliente_se_registra_STAT_aprueba_y_crea_edificio_con_prueba()
    {
        var (c, correo) = await RegistradoAsync();

        var yo = await c.GetFromJsonAsync<JsonElement>("/api/cuenta/yo");
        Assert.Equal("pendiente", yo.GetProperty("cuenta").GetProperty("estado").GetString());
        Assert.Equal(correo, yo.GetProperty("cuenta").GetProperty("correo").GetString()); // guardado en minúsculas

        // Mientras está pendiente no crea edificios ni descarga el programa.
        Assert.Contains("revisión", await ErrorAsync(await c.PostAsJsonAsync("/api/cuenta/edificios", new { nombre = "Edificio Pino" })));
        Assert.Equal(HttpStatusCode.Forbidden, (await c.GetAsync("/api/cuenta/descargar")).StatusCode);

        var op = await f.OperadorAsync();
        var id = await IdCuentaAsync(op, correo);
        (await op.PostAsync($"/api/cuentas/{id}/aprobar", null)).EnsureSuccessStatusCode();

        var nombre = "Pino " + Guid.NewGuid().ToString("N")[..6];
        var r = await c.PostAsJsonAsync("/api/cuenta/edificios", new { nombre, direccion = "Calle 1 # 2-3" });
        Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
        var creado = await r.Content.ReadFromJsonAsync<JsonElement>();
        var codigo = creado.GetProperty("codigo").GetString()!;
        var lic = Assert.Single(creado.GetProperty("edificio").GetProperty("licencias").EnumerateArray());
        Assert.Equal(1, lic.GetProperty("puestos").GetInt32());
        var vence = DateOnly.Parse(lic.GetProperty("vence").GetString()!);
        var hoy = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(-5));
        Assert.Equal(hoy.AddDays(30), vence);

        // El mismo nombre en la misma cuenta no se repite.
        Assert.Contains("ese nombre", await ErrorAsync(await c.PostAsJsonAsync("/api/cuenta/edificios", new { nombre })));

        // Con ese código se activa el PC de portería.
        var act = await f.Cliente().PostAsJsonAsync("/api/puestos/activar", new { codigo, nombre = "Portería" });
        Assert.True(act.IsSuccessStatusCode, await act.Content.ReadAsStringAsync());
        var edificios = await c.GetFromJsonAsync<JsonElement>("/api/cuenta/edificios");
        var e = Assert.Single(edificios.EnumerateArray());
        var licId = e.GetProperty("licencias")[0].GetProperty("id").GetGuid();
        Assert.Equal(1, e.GetProperty("licencias")[0].GetProperty("puestosActivos").GetInt32());

        // Código nuevo: el anterior deja de servir.
        var nuevo = (await (await c.PostAsync($"/api/cuenta/licencias/{licId}/codigo", null)).Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("codigo").GetString();
        Assert.NotEqual(codigo, nuevo);

        // Otra cuenta (aprobada) no puede tocar esa licencia.
        var (otra, correoOtra) = await RegistradoAsync();
        (await op.PostAsync($"/api/cuentas/{await IdCuentaAsync(op, correoOtra)}/aprobar", null)).EnsureSuccessStatusCode();
        Assert.Contains("no es de tu cuenta", await ErrorAsync(await otra.PostAsync($"/api/cuenta/licencias/{licId}/codigo", null)));
        Assert.Empty((await otra.GetFromJsonAsync<JsonElement>("/api/cuenta/edificios")).EnumerateArray());

        // STAT ve el edificio y su licencia de prueba.
        var resumen = (await op.GetFromJsonAsync<JsonElement>("/api/licencias")).GetProperty("licencias").EnumerateArray();
        Assert.Contains(resumen, l => l.GetProperty("edificio").GetString() == nombre && l.GetProperty("nota").GetString()!.StartsWith("Prueba 30 días"));
    }

    [Fact]
    public async Task El_dueno_de_la_cuenta_entra_al_PC_con_su_correo()
    {
        var correo = CorreoNuevo();
        var c = await AprobadaAsync(correo);
        var r = await c.PostAsJsonAsync("/api/cuenta/edificios", new { nombre = "Robles " + Guid.NewGuid().ToString("N")[..6] });
        Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
        var codigo = (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("codigo").GetString()!;

        var carpeta = Path.Combine(Path.GetTempPath(), "stat-cuenta-pc-" + Guid.NewGuid().ToString("N"));
        try
        {
            var db = new StatPorteria.Core.Datos.BaseDeDatos(Path.Combine(carpeta, "porteria.db"), System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
            var usuarios = new StatPorteria.Core.Usuarios.UsuariosService(db) { Iteraciones = 10_000 };
            var adminPc = usuarios.CrearPrimerAdministrador("porteria", "Admin PC", "Clave-PC-123");
            var sync = new StatPorteria.Core.Sincronizacion.SincronizacionService(db);
            StatPorteria.Core.Sincronizacion.ServidorHttp Servidor() => new(f.Cliente());
            await sync.ActivarAsync(adminPc, "http://localhost", codigo, "PC portería", _ => Servidor());

            // Clave equivocada u otro correo: no entra.
            var ex = await Assert.ThrowsAsync<StatPorteria.Core.Common.ValidationException>(() =>
                sync.EntrarConCuentaAsync(Servidor(), correo, "otra-clave-mala"));
            Assert.Contains("incorrect", ex.Message);
            var otro = CorreoNuevo();
            await AprobadaAsync(otro);
            ex = await Assert.ThrowsAsync<StatPorteria.Core.Common.ValidationException>(() => sync.EntrarConCuentaAsync(Servidor(), otro, Clave));
            Assert.Contains("no pertenece", ex.Message);

            // Con el correo y la clave de la web entra como administrador (en mayúsculas también).
            var dueno = await sync.EntrarConCuentaAsync(Servidor(), correo.ToUpperInvariant(), Clave);
            Assert.Equal(correo, dueno.NombreUsuario);
            Assert.Equal("Marta Ruiz", dueno.Nombre);
            Assert.Equal(StatPorteria.Core.Usuarios.Rol.Administrador, dueno.Rol);
            Assert.False(usuarios.DebeCambiarContrasena(dueno));

            // Después entra sin internet con lo guardado en el PC.
            Assert.Equal(dueno.Id, usuarios.IniciarSesion(correo, Clave).Id);

            // Si lo desactivan, al volver a entrar con la cuenta queda activo otra vez (no se queda por fuera).
            usuarios.Desactivar(adminPc, dueno.Id);
            Assert.Throws<StatPorteria.Core.Common.ValidationException>(() => usuarios.IniciarSesion(correo, Clave));
            Assert.Equal(dueno.Id, (await sync.EntrarConCuentaAsync(Servidor(), correo, Clave)).Id);
            Assert.Equal(dueno.Id, usuarios.IniciarSesion(correo, Clave).Id);

            // Sube al servidor como un usuario más del edificio.
            Assert.Null((await sync.SincronizarAsync(Servidor())).Error);

            // Sin token de puesto el servidor no responde.
            var sin = await f.Cliente().PostAsJsonAsync("/api/puestos/cuenta", new { correo, clave = Clave });
            Assert.Equal(HttpStatusCode.Unauthorized, sin.StatusCode);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(carpeta, true); } catch (IOException) { }
        }
    }

    private async Task<HttpClient> AprobadaAsync(string correo)
    {
        var c = Cliente();
        var r = await c.PostAsJsonAsync("/api/cuenta/registro", new { nombre = "Marta Ruiz", correo, clave = Clave });
        Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
        var op = await f.OperadorAsync();
        (await op.PostAsync($"/api/cuentas/{await IdCuentaAsync(op, correo.ToLowerInvariant())}/aprobar", null)).EnsureSuccessStatusCode();
        return c;
    }

    [Fact]
    public async Task La_prueba_gratis_es_una_sola_vez_por_correo()
    {
        var usuario = "prueba" + Guid.NewGuid().ToString("N")[..8];
        var c = await AprobadaAsync($"{usuario}@gmail.com");

        var primero = await (await c.PostAsJsonAsync("/api/cuenta/edificios", new { nombre = "Uno " + usuario })).Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(primero.GetProperty("prueba").GetBoolean());
        Assert.NotNull(primero.GetProperty("codigo").GetString());

        // El segundo edificio queda sin licencia: STAT se la crea.
        var segundo = await (await c.PostAsJsonAsync("/api/cuenta/edificios", new { nombre = "Dos " + usuario })).Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(segundo.GetProperty("prueba").GetBoolean());
        Assert.Equal(JsonValueKind.Null, segundo.GetProperty("codigo").ValueKind);
        Assert.Empty(segundo.GetProperty("edificio").GetProperty("licencias").EnumerateArray());

        // Ni borrando la cuenta y registrándose otra vez (tampoco con una variante del mismo Gmail).
        var op = await f.OperadorAsync();
        (await op.DeleteAsync($"/api/cuentas/{await IdCuentaAsync(op, $"{usuario}@gmail.com")}")).EnsureSuccessStatusCode();
        var variante = $"{usuario[..3]}.{usuario[3..]}+otra@gmail.com";
        var otra = await AprobadaAsync(variante);
        var tercero = await (await otra.PostAsJsonAsync("/api/cuenta/edificios", new { nombre = "Tres " + usuario })).Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(tercero.GetProperty("prueba").GetBoolean());

        // Un correo distinto sí recibe su prueba.
        var nueva = await AprobadaAsync(CorreoNuevo());
        Assert.True((await (await nueva.PostAsJsonAsync("/api/cuenta/edificios", new { nombre = "Cuatro " + usuario })).Content
            .ReadFromJsonAsync<JsonElement>()).GetProperty("prueba").GetBoolean());
    }

    [Fact]
    public async Task El_codigo_se_ve_solo_con_la_contrasena()
    {
        var correo = CorreoNuevo();
        var c = await AprobadaAsync(correo);
        var creado = await (await c.PostAsJsonAsync("/api/cuenta/edificios", new { nombre = "Ojo " + Guid.NewGuid().ToString("N")[..6] }))
            .Content.ReadFromJsonAsync<JsonElement>();
        var codigo = creado.GetProperty("codigo").GetString();
        var lic = creado.GetProperty("edificio").GetProperty("licencias")[0];
        Assert.True(lic.GetProperty("codigoGuardado").GetBoolean());
        var licId = lic.GetProperty("id").GetGuid();

        // La lista nunca trae el código.
        Assert.DoesNotContain(codigo!, await c.GetStringAsync("/api/cuenta/edificios"));

        Assert.Contains("no es correcta", await ErrorAsync(await c.PostAsJsonAsync($"/api/cuenta/licencias/{licId}/ver-codigo", new { clave = "mala-1234" })));
        var visto = await c.PostAsJsonAsync($"/api/cuenta/licencias/{licId}/ver-codigo", new { clave = Clave });
        Assert.True(visto.IsSuccessStatusCode, await visto.Content.ReadAsStringAsync());
        Assert.Equal(codigo, (await visto.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("codigo").GetString());

        // Tras pedir uno nuevo, se ve el nuevo.
        var nuevo = (await (await c.PostAsync($"/api/cuenta/licencias/{licId}/codigo", null)).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("codigo").GetString();
        Assert.Equal(nuevo, (await (await c.PostAsJsonAsync($"/api/cuenta/licencias/{licId}/ver-codigo", new { clave = Clave }))
            .Content.ReadFromJsonAsync<JsonElement>()).GetProperty("codigo").GetString());

        // Otra cuenta no lo ve aunque ponga su propia contraseña.
        var otra = await AprobadaAsync(CorreoNuevo());
        Assert.Contains("no es de tu cuenta", await ErrorAsync(await otra.PostAsJsonAsync($"/api/cuenta/licencias/{licId}/ver-codigo", new { clave = Clave })));

        // STAT también lo ve con la contraseña del operador.
        var op = await f.OperadorAsync();
        Assert.Contains("no es correcta", await ErrorAsync(await op.PostAsJsonAsync($"/api/licencias/{licId}/ver-codigo", new { clave = "mala-1234" })));
        Assert.Equal(nuevo, (await (await op.PostAsJsonAsync($"/api/licencias/{licId}/ver-codigo", new { clave = ServidorFixture.ClaveAdmin }))
            .Content.ReadFromJsonAsync<JsonElement>()).GetProperty("codigo").GetString());
    }

    [Theory]
    [InlineData("Nombre.Apellido+trabajo@Gmail.com", "nombreapellido@gmail.com")]
    [InlineData("nombre.apellido@googlemail.com", "nombreapellido@gmail.com")]
    [InlineData("ana.ruiz+x@empresa.co", "ana.ruiz@empresa.co")]
    public void Correo_de_prueba_normalizado(string correo, string esperado) =>
        Assert.Equal(esperado, Cuentas.CuentasService.CorreoPrueba(correo));

    [Fact]
    public async Task Descarga_el_programa_solo_si_esta_en_el_servidor()
    {
        var (c, correo) = await RegistradoAsync();
        var op = await f.OperadorAsync();
        (await op.PostAsync($"/api/cuentas/{await IdCuentaAsync(op, correo)}/aprobar", null)).EnsureSuccessStatusCode();

        var carpeta = Path.Combine(AppContext.BaseDirectory, "descargas");
        var archivo = Path.Combine(carpeta, Cuentas.ApiCuentas.ArchivoPrograma);
        if (File.Exists(archivo)) File.Delete(archivo);
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync("/api/cuenta/descargar")).StatusCode);
        Assert.False((await c.GetFromJsonAsync<JsonElement>("/api/cuenta/yo")).GetProperty("programaDisponible").GetBoolean());

        Directory.CreateDirectory(carpeta);
        await File.WriteAllBytesAsync(archivo, [0x4D, 0x5A, 1, 2, 3]);
        try
        {
            var r = await c.GetAsync("/api/cuenta/descargar");
            r.EnsureSuccessStatusCode();
            Assert.Equal([0x4D, 0x5A, 1, 2, 3], await r.Content.ReadAsByteArrayAsync());
            Assert.Equal(Cuentas.ApiCuentas.NombreDescarga, r.Content.Headers.ContentDisposition?.FileNameStar ?? r.Content.Headers.ContentDisposition?.FileName?.Trim('"'));
            Assert.Equal(HttpStatusCode.Unauthorized, (await f.Cliente().GetAsync("/api/cuenta/descargar")).StatusCode);
        }
        finally { File.Delete(archivo); }
    }

    [Fact]
    public async Task Registro_valida_datos_correo_repetido_y_csrf()
    {
        var (_, correo) = await RegistradoAsync();
        Assert.Contains("Ya existe", await ErrorAsync(await Cliente().PostAsJsonAsync("/api/cuenta/registro",
            new { nombre = "Otra Persona", correo, clave = Clave })));
        Assert.Contains("correo", await ErrorAsync(await Cliente().PostAsJsonAsync("/api/cuenta/registro",
            new { nombre = "Otra Persona", correo = "no-es-correo", clave = Clave })));
        Assert.Contains("contraseña", await ErrorAsync(await Cliente().PostAsJsonAsync("/api/cuenta/registro",
            new { nombre = "Otra Persona", correo = CorreoNuevo(), clave = "corta" })));

        var sinCabecera = await f.Cliente().PostAsJsonAsync("/api/cuenta/registro",
            new { nombre = "Otra Persona", correo = CorreoNuevo(), clave = Clave });
        Assert.Equal(HttpStatusCode.Forbidden, sinCabecera.StatusCode);
    }

    [Fact]
    public async Task Inicio_de_sesion_y_cuenta_rechazada()
    {
        var (c, correo) = await RegistradoAsync();

        Assert.Equal("Correo o contraseña incorrectos.", await ErrorAsync(
            await Cliente().PostAsJsonAsync("/api/cuenta/sesion", new { correo, clave = "Equivocada-1" })));
        Assert.Equal("Correo o contraseña incorrectos.", await ErrorAsync(
            await Cliente().PostAsJsonAsync("/api/cuenta/sesion", new { correo = CorreoNuevo(), clave = Clave })));

        var otra = Cliente();
        (await otra.PostAsJsonAsync("/api/cuenta/sesion", new { correo = correo.ToUpperInvariant(), clave = Clave })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.OK, (await otra.GetAsync("/api/cuenta/yo")).StatusCode);

        var op = await f.OperadorAsync();
        (await op.PostAsync($"/api/cuentas/{await IdCuentaAsync(op, correo)}/rechazar", null)).EnsureSuccessStatusCode();

        // Se cortan las sesiones abiertas y ya no puede entrar.
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.GetAsync("/api/cuenta/yo")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await otra.GetAsync("/api/cuenta/yo")).StatusCode);
        Assert.Contains("no fue aprobada", await ErrorAsync(
            await Cliente().PostAsJsonAsync("/api/cuenta/sesion", new { correo, clave = Clave })));
    }

    [Fact]
    public async Task Contrasena_temporal_obliga_a_cambiarla()
    {
        var (c, correo) = await RegistradoAsync();
        var op = await f.OperadorAsync();
        var id = await IdCuentaAsync(op, correo);
        (await op.PostAsync($"/api/cuentas/{id}/aprobar", null)).EnsureSuccessStatusCode();

        Assert.Contains("al menos", await ErrorAsync(await op.PostAsJsonAsync($"/api/cuentas/{id}/clave", new { clave = "corta" })));
        (await op.PostAsJsonAsync($"/api/cuentas/{id}/clave", new { clave = "Temporal-123" })).EnsureSuccessStatusCode();

        // La sesión abierta se cierra y la contraseña anterior ya no sirve.
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.GetAsync("/api/cuenta/yo")).StatusCode);
        Assert.Equal("Correo o contraseña incorrectos.", await ErrorAsync(
            await Cliente().PostAsJsonAsync("/api/cuenta/sesion", new { correo, clave = Clave })));

        var t = Cliente();
        (await t.PostAsJsonAsync("/api/cuenta/sesion", new { correo, clave = "Temporal-123" })).EnsureSuccessStatusCode();
        var yo = await t.GetFromJsonAsync<JsonElement>("/api/cuenta/yo");
        Assert.True(yo.GetProperty("cuenta").GetProperty("debeCambiar").GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, (await t.GetAsync("/api/cuenta/edificios")).StatusCode);

        Assert.Contains("no es correcta", await ErrorAsync(
            await t.PostAsJsonAsync("/api/cuenta/clave", new { actual = "Otra-cosa-1", nueva = "Nueva-Clave-9" })));
        (await t.PostAsJsonAsync("/api/cuenta/clave", new { actual = "Temporal-123", nueva = "Nueva-Clave-9" })).EnsureSuccessStatusCode();
        yo = await t.GetFromJsonAsync<JsonElement>("/api/cuenta/yo");
        Assert.False(yo.GetProperty("cuenta").GetProperty("debeCambiar").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await t.GetAsync("/api/cuenta/edificios")).StatusCode);
        (await Cliente().PostAsJsonAsync("/api/cuenta/sesion", new { correo, clave = "Nueva-Clave-9" })).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Eliminar_cuenta_deja_sus_edificios_sin_dueno()
    {
        var (c, correo) = await RegistradoAsync();
        var op = await f.OperadorAsync();
        var id = await IdCuentaAsync(op, correo);
        (await op.PostAsync($"/api/cuentas/{id}/aprobar", null)).EnsureSuccessStatusCode();
        var nombre = "Cedro " + Guid.NewGuid().ToString("N")[..6];
        (await c.PostAsJsonAsync("/api/cuenta/edificios", new { nombre })).EnsureSuccessStatusCode();

        var r = await op.DeleteAsync($"/api/cuentas/{id}");
        Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
        Assert.Equal(1, (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("edificios").GetInt32());

        Assert.Equal(HttpStatusCode.Unauthorized, (await c.GetAsync("/api/cuenta/yo")).StatusCode);
        Assert.Equal("Correo o contraseña incorrectos.", await ErrorAsync(
            await Cliente().PostAsJsonAsync("/api/cuenta/sesion", new { correo, clave = Clave })));
        Assert.DoesNotContain((await op.GetFromJsonAsync<JsonElement>("/api/cuentas")).EnumerateArray(),
            x => x.GetProperty("correo").GetString() == correo);
        // El edificio sigue en el panel de STAT.
        Assert.Contains((await op.GetFromJsonAsync<JsonElement>("/api/edificios")).EnumerateArray(),
            e => e.GetProperty("nombre").GetString() == nombre);
        Assert.Contains("ya no existe", await ErrorAsync(await op.DeleteAsync($"/api/cuentas/{id}")));
    }

    [Fact]
    public async Task Desde_internet_hay_registro_pero_no_revision_de_cuentas()
    {
        var c = Cliente();
        c.DefaultRequestHeaders.Add("CF-Connecting-IP", "203.0.113.9");
        var r = await c.PostAsJsonAsync("/api/cuenta/registro", new { nombre = "Desde Internet", correo = CorreoNuevo(), clave = Clave });
        Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());

        var op = await f.OperadorAsync();
        op.DefaultRequestHeaders.Add("CF-Connecting-IP", "203.0.113.9");
        Assert.Equal(HttpStatusCode.NotFound, (await op.GetAsync("/api/cuentas")).StatusCode);
    }
}
