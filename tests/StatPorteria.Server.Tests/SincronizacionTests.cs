using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using StatPorteria.Core.Datos;
using StatPorteria.Core.Directorio;
using StatPorteria.Core.Sincronizacion;
using StatPorteria.Core.Usuarios;

namespace StatPorteria.Server.Tests;

/// <summary>De punta a punta: el núcleo del programa de portería contra el servidor real (PostgreSQL de pruebas).</summary>
[Collection(ColeccionServidor.Nombre)]
public sealed class SincronizacionTests(ServidorFixture f) : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "stat-sync-" + Guid.NewGuid().ToString("N"));

    private sealed record EdificioDto(Guid Id, string Nombre);
    private sealed record LicenciaDto(Guid Id);
    private sealed record CreadaDto(LicenciaDto Licencia, string Codigo);
    private sealed record PuestoDto(Guid Id);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private async Task<(HttpClient Op, Guid Edificio, CreadaDto Licencia)> EdificioAsync()
    {
        var op = await f.OperadorAsync();
        var e = await (await op.PostAsJsonAsync("/api/edificios", new { nombre = "Sync " + Guid.NewGuid().ToString("N")[..8] }))
            .Content.ReadFromJsonAsync<EdificioDto>();
        var r = await op.PostAsJsonAsync($"/api/edificios/{e!.Id}/licencias",
            new { puestos = 2, vence = DateTime.UtcNow.AddYears(1).ToString("yyyy-MM-dd") });
        return (op, e.Id, (await r.Content.ReadFromJsonAsync<CreadaDto>())!);
    }

    private (BaseDeDatos Db, Usuario Admin) Porteria()
    {
        var db = new BaseDeDatos(Path.Combine(_dir, "porteria.db"), System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        var admin = new UsuariosService(db) { Iteraciones = 10_000 }.CrearPrimerAdministrador("admin", "Admin Torre", "Clave-Admin-1");
        new DirectorioService(db, admin).GuardarDestino(new Place { Kind = PlaceKind.Apartamento, Label = "101" });
        return (db, admin);
    }

    private ServidorHttp Remoto() => new(f.Cliente());

    [Fact]
    public async Task Activa_envia_y_el_servidor_guarda_por_edificio()
    {
        var (op, edificio, licencia) = await EdificioAsync();
        var (db, admin) = Porteria();
        var sync = new SincronizacionService(db);

        var datos = await sync.ActivarAsync(admin, "http://localhost", licencia.Codigo, "Portería norte", _ => Remoto());
        Assert.Equal(edificio, datos.EdificioId);

        var r = await sync.SincronizarAsync(Remoto());
        Assert.Null(r.Error);
        Assert.Equal(0, r.Pendientes);

        var resumen = await op.GetFromJsonAsync<Dictionary<string, long>>($"/api/edificios/{edificio}/datos");
        Assert.Equal(1, resumen!["places"]);
        Assert.Equal(1, resumen["users"]);

        // Un destino desactivado se actualiza (no se duplica).
        var dir = new DirectorioService(db, admin);
        dir.DesactivarDestino(dir.ListarDestinos().Single().Id);
        Assert.Null((await sync.SincronizarAsync(Remoto())).Error);
        resumen = await op.GetFromJsonAsync<Dictionary<string, long>>($"/api/edificios/{edificio}/datos");
        Assert.Equal(1, resumen!["places"]);
    }

    [Fact]
    public async Task Licencia_suspendida_o_puesto_desactivado_detienen_el_envio()
    {
        var (op, _, licencia) = await EdificioAsync();
        var (db, admin) = Porteria();
        var sync = new SincronizacionService(db);
        await sync.ActivarAsync(admin, "http://localhost", licencia.Codigo, "Portería", _ => Remoto());

        (await op.PostAsync($"/api/licencias/{licencia.Licencia.Id}/suspender", null)).EnsureSuccessStatusCode();
        var r = await sync.SincronizarAsync(Remoto());
        Assert.Contains("suspendida", r.Error);
        Assert.Equal(EstadoLicencia.Suspendida, sync.ObtenerEstado().EstadoLicencia);
        Assert.True(r.Pendientes > 0);

        (await op.PostAsync($"/api/licencias/{licencia.Licencia.Id}/reactivar", null)).EnsureSuccessStatusCode();
        Assert.Null((await sync.SincronizarAsync(Remoto())).Error);
        Assert.Equal(EstadoLicencia.Vigente, sync.ObtenerEstado().EstadoLicencia);

        var puesto = (await op.GetFromJsonAsync<List<PuestoDto>>($"/api/licencias/{licencia.Licencia.Id}/puestos"))!.Single();
        (await op.PostAsync($"/api/puestos/{puesto.Id}/desactivar", null)).EnsureSuccessStatusCode();
        Assert.Contains("no reconoce", (await sync.SincronizarAsync(Remoto())).Error);
    }

    [Fact]
    public async Task Activacion_con_codigo_malo_da_mensaje_claro()
    {
        var (db, admin) = Porteria();
        var e = await Assert.ThrowsAsync<StatPorteria.Core.Common.ValidationException>(() =>
            new SincronizacionService(db).ActivarAsync(admin, "http://localhost", "AAAA-BBBB-CCCC-DDDD", "Portería", _ => Remoto()));
        Assert.Equal("El código de activación no es válido.", e.Message);
    }

    [Fact]
    public async Task Subida_valida_token_tablas_y_tamano()
    {
        var (_, _, licencia) = await EdificioAsync();
        var c = f.Cliente();
        var act = await (await c.PostAsJsonAsync("/api/puestos/activar", new { codigo = licencia.Codigo, nombre = "PC" }))
            .Content.ReadFromJsonAsync<JsonElement>();
        var token = act.GetProperty("token").GetString();

        async Task<HttpStatusCode> Subir(object cuerpo, string? t)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "/api/sync/subir") { Content = JsonContent.Create(cuerpo) };
            if (t is not null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", t);
            return (await c.SendAsync(req)).StatusCode;
        }

        Assert.Equal(HttpStatusCode.Unauthorized, await Subir(new { cambios = Array.Empty<object>() }, null));
        Assert.Equal(HttpStatusCode.Unauthorized, await Subir(new { cambios = Array.Empty<object>() }, "falso"));
        Assert.Equal(HttpStatusCode.OK, await Subir(new { cambios = Array.Empty<object>() }, token));
        Assert.Equal(HttpStatusCode.BadRequest, await Subir(new { cambios = new[] { new { tabla = "operadores", id = 1, datos = new { } } } }, token));
        Assert.Equal(HttpStatusCode.BadRequest, await Subir(new { cambios = new[] { new { tabla = "places", id = 0, datos = new { } } } }, token));
        Assert.Equal(HttpStatusCode.BadRequest, await Subir(new { cambios = new[] { new { tabla = "places", id = 1, datos = "texto" } } }, token));
        Assert.Equal(HttpStatusCode.BadRequest, await Subir(new { cambios = new[] { new { tabla = "places", id = 1, datos = new { label = new string('x', 20_000) } } } }, token));
        var muchos = Enumerable.Range(1, 501).Select(i => new { tabla = "places", id = i, datos = new { } }).ToArray();
        Assert.Equal(HttpStatusCode.BadRequest, await Subir(new { cambios = muchos }, token));
    }
}
