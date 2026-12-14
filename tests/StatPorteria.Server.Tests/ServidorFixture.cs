using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Npgsql;

namespace StatPorteria.Server.Tests;

/// <summary>
/// Levanta el servidor contra una base PostgreSQL nueva y temporal. La conexión base se toma de STAT_TEST_PG
/// (por defecto, PostgreSQL local con usuario stat). Se comparte entre todas las pruebas de la colección.
/// </summary>
public sealed class ServidorFixture : IAsyncLifetime
{
    public const string Admin = "stat.admin";
    public const string ClaveAdmin = "Clave-Servidor-1";

    private readonly string _base = "stat_prueba_" + Guid.NewGuid().ToString("N")[..12];
    private readonly string _maestra = Environment.GetEnvironmentVariable("STAT_TEST_PG")
        ?? "Host=localhost;Username=stat;Password=stat-pruebas;Database=postgres";

    public WebApplicationFactory<Program> Fabrica { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await using (var c = new NpgsqlConnection(_maestra))
        {
            await c.OpenAsync();
            await using var cmd = new NpgsqlCommand($"CREATE DATABASE {_base}", c);
            await cmd.ExecuteNonQueryAsync();
        }
        var cadena = new NpgsqlConnectionStringBuilder(_maestra) { Database = _base }.ConnectionString;
        Environment.SetEnvironmentVariable("STAT_DB", cadena);
        Environment.SetEnvironmentVariable("STAT_CLAVE_MAESTRA", "clave-maestra-de-pruebas-0123456789abcdef");
        Environment.SetEnvironmentVariable("STAT_ADMIN_USUARIO", Admin);
        Environment.SetEnvironmentVariable("STAT_ADMIN_NOMBRE", "Operador Pruebas");
        Environment.SetEnvironmentVariable("STAT_ADMIN_CLAVE", ClaveAdmin);
        Environment.SetEnvironmentVariable("STAT_LIMITE_ACCESO_MINUTO", "1000");
        Fabrica = new WebApplicationFactory<Program>();
        _ = Fabrica.Server; // arranca: migra y crea el primer operador
    }

    /// <summary>Cliente sin sesión (como el programa de portería).</summary>
    public HttpClient Cliente() => Fabrica.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });

    /// <summary>Cliente con sesión de operador iniciada y la cabecera anti-CSRF.</summary>
    public async Task<HttpClient> OperadorAsync()
    {
        var c = Cliente();
        var r = await c.PostAsJsonAsync("/api/sesion", new { usuario = Admin, clave = ClaveAdmin });
        if (!r.IsSuccessStatusCode) throw new InvalidOperationException(await r.Content.ReadAsStringAsync());
        c.DefaultRequestHeaders.Add("X-Stat", "1");
        return c;
    }

    public async Task DisposeAsync()
    {
        await Fabrica.DisposeAsync();
        NpgsqlConnection.ClearAllPools();
        await using var c = new NpgsqlConnection(_maestra);
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand($"DROP DATABASE IF EXISTS {_base} WITH (FORCE)", c);
        await cmd.ExecuteNonQueryAsync();
    }
}

[CollectionDefinition(Nombre)]
public sealed class ColeccionServidor : ICollectionFixture<ServidorFixture>
{
    public const string Nombre = "Servidor";
}
