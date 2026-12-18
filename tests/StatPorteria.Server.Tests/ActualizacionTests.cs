using System.Net;
using System.Net.Http.Json;
using StatPorteria.Core.Datos;
using StatPorteria.Core.Sincronizacion;
using StatPorteria.Core.Usuarios;

namespace StatPorteria.Server.Tests;

/// <summary>Actualización automática del programa del PC desde el servidor.</summary>
[Collection(ColeccionServidor.Nombre)]
public sealed class ActualizacionTests(ServidorFixture f) : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "stat-actualiza-" + Guid.NewGuid().ToString("N"));
    private static readonly string Descargas = Path.Combine(AppContext.BaseDirectory, "descargas");
    private static readonly string Instalador = Path.Combine(Descargas, Cuentas.ApiCuentas.ArchivoPrograma);
    private static readonly string ArchivoVersion = Path.Combine(Descargas, Api.ApiActualizacion.ArchivoVersion);

    private sealed record EdificioDto(Guid Id);
    private sealed record CreadaDto(string Codigo);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
        try { File.Delete(Instalador); File.Delete(ArchivoVersion); } catch (IOException) { }
    }

    private async Task<SincronizacionService> PcActivadoAsync()
    {
        var op = await f.OperadorAsync();
        var e = await (await op.PostAsJsonAsync("/api/edificios", new { nombre = "Actualiza " + Guid.NewGuid().ToString("N")[..8] }))
            .Content.ReadFromJsonAsync<EdificioDto>();
        var lic = await (await op.PostAsJsonAsync($"/api/edificios/{e!.Id}/licencias",
            new { puestos = 1, vence = DateTime.UtcNow.AddYears(1).ToString("yyyy-MM-dd") })).Content.ReadFromJsonAsync<CreadaDto>();
        var db = new BaseDeDatos(Path.Combine(_dir, "porteria.db"), System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        var admin = new UsuariosService(db) { Iteraciones = 10_000 }.CrearPrimerAdministrador("adm" + Guid.NewGuid().ToString("N")[..8], "Ana", "Clave-Admin-1");
        var sync = new SincronizacionService(db);
        await sync.ActivarAsync(admin, "http://localhost", lic!.Codigo, "Portería", _ => new ServidorHttp(f.Cliente()));
        return sync;
    }

    [Fact]
    public async Task El_pc_descarga_e_instala_solo_una_version_nueva_firmada_por_el_servidor()
    {
        var sync = await PcActivadoAsync();
        var servidor = new ServidorHttp(f.Cliente());
        var carpeta = Path.Combine(_dir, "actualizaciones");

        // Sin instalador en el servidor no hay nada que hacer.
        if (File.Exists(Instalador)) File.Delete(Instalador);
        Assert.Null(await sync.PrepararActualizacionAsync(servidor, "1.0.0", carpeta));

        byte[] contenido = [0x4D, 0x5A, 9, 8, 7, 6];
        Directory.CreateDirectory(Descargas);
        await File.WriteAllBytesAsync(Instalador, contenido);
        await File.WriteAllTextAsync(ArchivoVersion, "99.1.0\n");

        var lista = await sync.PrepararActualizacionAsync(servidor, "1.0.0", carpeta);
        Assert.NotNull(lista);
        Assert.Equal("99.1.0", lista.Value.Version);
        Assert.Equal(contenido, await File.ReadAllBytesAsync(lista.Value.Instalador));

        // Misma versión o más nueva instalada: no se actualiza.
        Assert.Null(await sync.PrepararActualizacionAsync(servidor, "99.1.0", carpeta));
        Assert.Null(await sync.PrepararActualizacionAsync(servidor, "100.0.0", carpeta));

        // Un servidor que no firma con la clave de la licencia (o un instalador alterado) no se instala.
        File.Delete(lista.Value.Instalador);
        Assert.Null(await sync.PrepararActualizacionAsync(new Alterado(servidor, firmaMala: true), "1.0.0", carpeta));
        Assert.Null(await sync.PrepararActualizacionAsync(new Alterado(servidor, firmaMala: false), "1.0.0", carpeta));
        Assert.Empty(Directory.GetFiles(carpeta, "*.exe"));
    }

    [Fact]
    public async Task Sin_token_de_puesto_no_hay_actualizacion()
    {
        var c = f.Cliente();
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.GetAsync("/api/puestos/actualizacion")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.GetAsync("/api/puestos/actualizacion/descargar")).StatusCode);
        c.DefaultRequestHeaders.Authorization = new("Bearer", "token-inventado");
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.GetAsync("/api/puestos/actualizacion")).StatusCode);
    }

    /// <summary>Servidor que cambia la firma o el archivo descargado.</summary>
    private sealed class Alterado(IServidorRemoto real, bool firmaMala) : IServidorRemoto
    {
        public Task<string> ClavePublicaAsync(CancellationToken ct = default) => real.ClavePublicaAsync(ct);
        public Task<RespuestaActivacion> ActivarAsync(string codigo, string nombrePuesto, CancellationToken ct = default) => real.ActivarAsync(codigo, nombrePuesto, ct);
        public Task<RespuestaSubida> SubirAsync(string token, IReadOnlyList<CambioSync> cambios, IReadOnlyList<ResultadoComando> aplicados,
            CancellationToken ct = default) => real.SubirAsync(token, cambios, aplicados, ct);

        public async Task<InfoActualizacion> ActualizacionAsync(string token, CancellationToken ct = default)
        {
            var i = await real.ActualizacionAsync(token, ct);
            return firmaMala ? i with { Firma = Convert.ToBase64String(new byte[64]) } : i;
        }

        public async Task DescargarActualizacionAsync(string token, string destino, CancellationToken ct = default)
        {
            await real.DescargarActualizacionAsync(token, destino, ct);
            await File.AppendAllTextAsync(destino, "virus", ct);
        }
    }
}
