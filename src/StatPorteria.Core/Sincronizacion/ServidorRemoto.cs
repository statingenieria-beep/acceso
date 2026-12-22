using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using StatPorteria.Core.Licencias;

namespace StatPorteria.Core.Sincronizacion;

/// <summary>Un registro para el servidor. Datos null significa que se borró en este PC.</summary>
public sealed record CambioSync(string Tabla, long Id, IReadOnlyDictionary<string, object?>? Datos);

public sealed record RespuestaActivacion(string Token, LicenciaFirmada Licencia);

/// <summary>Cambio pedido desde el panel web para que este PC lo aplique (p. ej. editar el directorio).</summary>
public sealed record ComandoRemoto(long Id, string Tipo, long UsuarioLocal, System.Text.Json.JsonElement Datos);

/// <summary>Resultado de aplicar un comando, que se informa al servidor en el siguiente envío.</summary>
public sealed record ResultadoComando(long Id, string? Error);

public sealed record RespuestaSubida(LicenciaFirmada Licencia, IReadOnlyList<ComandoRemoto> Comandos);

/// <summary>Respuesta de los datos compartidos: licencia, uids que cambiaron y lo nuevo de las demás porterías.</summary>
public sealed record RespuestaCompartir(LicenciaFirmada Licencia, IReadOnlyList<CambioUid> Remaps, IReadOnlyList<FilaReplica> Cambios,
    long Hasta, bool HayMas);

/// <summary>Última versión del programa en el servidor; la versión y la huella van firmadas con la clave de las licencias.</summary>
public sealed record InfoActualizacion(string? Version, string? Sha256, long Tamano, string? Firma);

/// <summary>El servidor respondió, pero rechazó la solicitud (puesto desactivado, licencia suspendida, código malo…).</summary>
public sealed class RechazoServidorException(string message, HttpStatusCode codigo, LicenciaFirmada? licencia = null)
    : Exception(message)
{
    public HttpStatusCode Codigo { get; } = codigo;

    /// <summary>Licencia actual que el servidor envía junto al rechazo, si la hay (p. ej. suspendida).</summary>
    public LicenciaFirmada? Licencia { get; } = licencia;
}

/// <summary>Lo que el programa necesita del servidor de STAT (separado para poder probarlo).</summary>
public interface IServidorRemoto
{
    Task<string> ClavePublicaAsync(CancellationToken ct = default);

    Task<RespuestaActivacion> ActivarAsync(string codigo, string nombrePuesto, CancellationToken ct = default);

    /// <summary>
    /// Activa indicando el edificio al que pertenecen los datos que ya tiene este PC: el servidor rechaza un código de
    /// otro edificio sin gastar un puesto, para que los datos de dos edificios nunca se mezclen.
    /// </summary>
    Task<RespuestaActivacion> ActivarAsync(string codigo, string nombrePuesto, Guid? edificioDatos, CancellationToken ct = default) =>
        ActivarAsync(codigo, nombrePuesto, ct);

    /// <summary>Envía un lote de cambios y los resultados de comandos aplicados; devuelve la licencia renovada y comandos nuevos.</summary>
    Task<RespuestaSubida> SubirAsync(string token, IReadOnlyList<CambioSync> cambios, IReadOnlyList<ResultadoComando> aplicados,
        CancellationToken ct = default);

    /// <summary>
    /// Datos compartidos del edificio: sube los registros de este PC y baja los de las demás porterías desde
    /// <paramref name="desde"/>. Un servidor que no lo conoce responde NotSupportedException o 404.
    /// </summary>
    Task<RespuestaCompartir> CompartirAsync(string token, IReadOnlyList<FilaReplica> cambios, long desde, CancellationToken ct = default) =>
        throw new NotSupportedException();

    /// <summary>Última versión del programa que ofrece el servidor (null en Version si no hay).</summary>
    Task<InfoActualizacion> ActualizacionAsync(string token, CancellationToken ct = default) => throw new NotSupportedException();

    /// <summary>Descarga el instalador de la última versión al archivo dado.</summary>
    Task DescargarActualizacionAsync(string token, string destino, CancellationToken ct = default) => throw new NotSupportedException();

    /// <summary>Confirma el correo y la clave del dueño de la cuenta de este edificio; devuelve su nombre.</summary>
    Task<string> VerificarCuentaAsync(string token, string correo, string clave, CancellationToken ct = default) =>
        throw new NotSupportedException();

    /// <summary>Enlace personal de visitas de un residente (por el uid del contacto), para reenviarlo por WhatsApp.</summary>
    Task<EnlaceResidente> EnlaceResidenteAsync(string token, string contactoUid, CancellationToken ct = default) =>
        throw new NotSupportedException();
}

/// <summary>Enlace personal del residente y el mensaje listo para WhatsApp (WhatsApp es null si no tiene número válido).</summary>
public sealed record EnlaceResidente(string Url, string Nombre, string Mensaje, string? WhatsApp);

/// <summary>Cliente HTTP del servidor (el NAS o, más adelante, el dominio con Cloudflare).</summary>
/// <param name="largo">Cliente sin tiempo de espera corto para descargar el instalador (si falta, se usa <paramref name="http"/>).</param>
public sealed class ServidorHttp(HttpClient http, HttpClient? largo = null) : IServidorRemoto
{
    private static readonly JsonSerializerOptions Json = VerificadorLicencia.Json;

    /// <summary>Versión del programa que se está ejecutando (por ejemplo 1.2.1).</summary>
    public static string VersionPrograma { get; } =
        (System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version ?? new Version(0, 0, 0)).ToString(3);

    /// <summary>Crea un cliente para la dirección dada, con tiempo de espera corto para no colgar la portería.</summary>
    public static ServidorHttp Para(string url)
    {
        var baseUrl = new Uri(SincronizacionService.NormalizarUrl(url) + "/");
        return new(new HttpClient { BaseAddress = baseUrl, Timeout = TimeSpan.FromSeconds(30) },
            new HttpClient { BaseAddress = baseUrl, Timeout = Timeout.InfiniteTimeSpan });
    }

    public async Task<string> ClavePublicaAsync(CancellationToken ct = default)
    {
        using var r = await http.GetAsync("api/licencia/clave-publica", ct);
        await Revisar(r, ct);
        var pem = await r.Content.ReadAsStringAsync(ct);
        if (!pem.Contains("BEGIN PUBLIC KEY", StringComparison.Ordinal))
            throw new RechazoServidorException("Esa dirección no parece ser un servidor de STAT Portería.", r.StatusCode);
        return pem;
    }

    public Task<RespuestaActivacion> ActivarAsync(string codigo, string nombrePuesto, CancellationToken ct = default) =>
        ActivarAsync(codigo, nombrePuesto, null, ct);

    public async Task<RespuestaActivacion> ActivarAsync(string codigo, string nombrePuesto, Guid? edificioDatos, CancellationToken ct = default)
    {
        using var r = await http.PostAsJsonAsync("api/puestos/activar", new { codigo, nombre = nombrePuesto, edificio = edificioDatos }, Json, ct);
        await Revisar(r, ct);
        return await r.Content.ReadFromJsonAsync<RespuestaActivacion>(Json, ct)
            ?? throw new RechazoServidorException("Respuesta vacía del servidor.", r.StatusCode);
    }

    public async Task<RespuestaSubida> SubirAsync(string token, IReadOnlyList<CambioSync> cambios, IReadOnlyList<ResultadoComando> aplicados,
        CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "api/sync/subir")
        {
            Content = JsonContent.Create(new { cambios, aplicados }, options: Json),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        // El servidor anota la versión para avisar en la web si el PC necesita actualizarse.
        req.Headers.TryAddWithoutValidation("X-Stat-Programa", VersionPrograma);
        using var r = await http.SendAsync(req, ct);
        await Revisar(r, ct);
        var cuerpo = await r.Content.ReadFromJsonAsync<CuerpoSubida>(Json, ct);
        if (cuerpo?.Licencia is null) throw new RechazoServidorException("Respuesta vacía del servidor.", r.StatusCode);
        return new RespuestaSubida(cuerpo.Licencia, cuerpo.Comandos ?? []);
    }

    public async Task<RespuestaCompartir> CompartirAsync(string token, IReadOnlyList<FilaReplica> cambios, long desde, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "api/sync/compartir")
        {
            Content = JsonContent.Create(new { cambios, desde }, options: Json),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.TryAddWithoutValidation("X-Stat-Programa", VersionPrograma);
        using var r = await http.SendAsync(req, ct);
        await Revisar(r, ct);
        return await r.Content.ReadFromJsonAsync<RespuestaCompartir>(Json, ct) is { Licencia: not null } cuerpo
            ? cuerpo with { Remaps = cuerpo.Remaps ?? [], Cambios = cuerpo.Cambios ?? [] }
            : throw new RechazoServidorException("Respuesta vacía del servidor.", r.StatusCode);
    }

    public async Task<InfoActualizacion> ActualizacionAsync(string token, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "api/puestos/actualizacion");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var r = await http.SendAsync(req, ct);
        if (r.StatusCode == HttpStatusCode.NotFound) throw new NotSupportedException(); // servidor anterior
        await Revisar(r, ct);
        return await r.Content.ReadFromJsonAsync<InfoActualizacion>(Json, ct) ?? new InfoActualizacion(null, null, 0, null);
    }

    public async Task DescargarActualizacionAsync(string token, string destino, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "api/puestos/actualizacion/descargar");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        // El instalador pesa decenas de MB: más tiempo que una sincronización normal.
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromMinutes(20));
        using var r = await (largo ?? http).SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        await Revisar(r, cts.Token);
        await using var origen = await r.Content.ReadAsStreamAsync(cts.Token);
        await using var archivo = File.Create(destino);
        await origen.CopyToAsync(archivo, cts.Token);
    }

    public async Task<string> VerificarCuentaAsync(string token, string correo, string clave, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "api/puestos/cuenta")
        {
            Content = JsonContent.Create(new { correo, clave }, options: Json),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var r = await http.SendAsync(req, ct);
        if (r.StatusCode == HttpStatusCode.NotFound) throw new NotSupportedException(); // servidor anterior
        await Revisar(r, ct);
        return (await r.Content.ReadFromJsonAsync<CuerpoCuenta>(Json, ct))?.Nombre ?? "";
    }

    public async Task<EnlaceResidente> EnlaceResidenteAsync(string token, string contactoUid, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "api/puestos/enlace-residente")
        {
            Content = JsonContent.Create(new { contactoUid }, options: Json),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var r = await http.SendAsync(req, ct);
        if (r.StatusCode == HttpStatusCode.NotFound) throw new NotSupportedException(); // servidor anterior
        await Revisar(r, ct);
        return (await r.Content.ReadFromJsonAsync<EnlaceResidente>(Json, ct))!;
    }

    private sealed record CuerpoCuenta(string? Nombre);

    private sealed record CuerpoSubida(int Recibidos, LicenciaFirmada? Licencia, List<ComandoRemoto>? Comandos);

    private sealed record RespuestaError(string? Error, LicenciaFirmada? Licencia);

    private static async Task Revisar(HttpResponseMessage r, CancellationToken ct)
    {
        if (r.IsSuccessStatusCode) return;
        RespuestaError? error = null;
        try { error = await r.Content.ReadFromJsonAsync<RespuestaError>(Json, ct); }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException) { }
        var mensaje = error?.Error ?? r.StatusCode switch
        {
            HttpStatusCode.NotFound => "Esa dirección no parece ser un servidor de STAT Portería.",
            HttpStatusCode.TooManyRequests => "Demasiados intentos. Espera un minuto.",
            _ => $"El servidor respondió con un error ({(int)r.StatusCode}).",
        };
        throw new RechazoServidorException(mensaje, r.StatusCode, error?.Licencia);
    }
}
