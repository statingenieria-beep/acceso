using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;
using StatPorteria.Core.Common;
using StatPorteria.Server.Datos;

namespace StatPorteria.Server.Seguridad;

/// <summary>Equipo de Cloudflare Zero Trust y AUD de la aplicación de Access que protege el panel de STAT.</summary>
public sealed record ConfigAccess(string Equipo, string Aud);

/// <summary>
/// Panel de STAT desde internet: solo se abre si la petición trae un token de Cloudflare Access válido (la persona ya
/// pasó el código que llega a su correo). Se revisa la firma RS256 con las claves públicas del equipo, el emisor, la
/// audiencia de la aplicación y el vencimiento. Encima sigue pidiendo el usuario y la contraseña del panel.
/// </summary>
public sealed class CloudflareAccess(BaseServidor db, IHttpClientFactory http, ILogger<CloudflareAccess> log)
{
    public const string Cabecera = "Cf-Access-Jwt-Assertion";
    private const string ClaveEquipo = "access_equipo";
    private const string ClaveAud = "access_aud";

    private ConfigAccess? _config;
    private bool _cargada;
    private Dictionary<string, RSAParameters> _llaves = [];
    private DateTime _llavesHasta = DateTime.MinValue;
    private DateTime _ultimaDescarga = DateTime.MinValue;
    private readonly SemaphoreSlim _candado = new(1, 1);

    /// <summary>Para las pruebas: claves públicas fijas en vez de descargarlas de Cloudflare.</summary>
    public Func<ConfigAccess, CancellationToken, Task<string>>? DescargarCerts { get; set; }

    public TimeProvider Reloj { get; set; } = TimeProvider.System;

    public async Task<ConfigAccess?> ConfigAsync(CancellationToken ct = default)
    {
        if (_cargada) return _config;
        await using var c = await db.AbrirAsync(ct);
        await using var q = new NpgsqlCommand("SELECT nombre, valor FROM claves WHERE nombre IN ($1, $2)", c);
        q.Parameters.AddWithValue(ClaveEquipo);
        q.Parameters.AddWithValue(ClaveAud);
        string? equipo = null, aud = null;
        await using (var r = await q.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct))
            {
                var v = Encoding.UTF8.GetString((byte[])r[1]);
                if (r.GetString(0) == ClaveEquipo) equipo = v; else aud = v;
            }
        _config = equipo is not null && aud is not null ? new ConfigAccess(equipo, aud) : null;
        _cargada = true;
        return _config;
    }

    /// <summary>Guarda (o quita, con valores vacíos) la configuración. El equipo puede venir como nombre o como dominio.</summary>
    public async Task GuardarAsync(string? equipo, string? aud, CancellationToken ct = default)
    {
        var e = NormalizarEquipo(equipo);
        var a = (aud ?? "").Trim().ToLowerInvariant();
        var quitar = e.Length == 0 && a.Length == 0;
        if (!quitar)
        {
            if (e.Length is < 1 or > 63 || !e.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '-'))
                throw new ValidationException("Escribe el nombre del equipo de Cloudflare Zero Trust (lo que va antes de .cloudflareaccess.com).");
            if (a.Length is < 32 or > 128 || !a.All(char.IsAsciiHexDigit))
                throw new ValidationException("El AUD de la aplicación son letras y números (a-f, 0-9). Cópialo tal cual de Cloudflare.");
        }
        await using var c = await db.AbrirAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        await using (var d = new NpgsqlCommand("DELETE FROM claves WHERE nombre IN ($1, $2)", c, tx))
        {
            d.Parameters.AddWithValue(ClaveEquipo);
            d.Parameters.AddWithValue(ClaveAud);
            await d.ExecuteNonQueryAsync(ct);
        }
        if (!quitar)
            foreach (var (k, v) in new[] { (ClaveEquipo, e), (ClaveAud, a) })
            {
                await using var ins = new NpgsqlCommand("INSERT INTO claves(nombre, valor) VALUES ($1, $2)", c, tx);
                ins.Parameters.AddWithValue(k);
                ins.Parameters.AddWithValue(Encoding.UTF8.GetBytes(v));
                await ins.ExecuteNonQueryAsync(ct);
            }
        await tx.CommitAsync(ct);
        _config = quitar ? null : new ConfigAccess(e, a);
        _cargada = true;
        _llaves = [];
        _llavesHasta = DateTime.MinValue;
        _ultimaDescarga = DateTime.MinValue;
    }

    private static string NormalizarEquipo(string? equipo)
    {
        var e = (equipo ?? "").Trim().ToLowerInvariant();
        if (e.StartsWith("https://", StringComparison.Ordinal)) e = e[8..];
        e = e.TrimEnd('/');
        if (e.EndsWith(".cloudflareaccess.com", StringComparison.Ordinal)) e = e[..^".cloudflareaccess.com".Length];
        return e;
    }

    /// <summary>Correo de la persona si el token de Access es válido para esta aplicación; si no, null.</summary>
    public async Task<string?> ValidarAsync(string? token, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 8192) return null;
        if (await ConfigAsync(ct) is not { } cfg) return null;
        var partes = token.Split('.');
        if (partes.Length != 3) return null;
        try
        {
            using var cabecera = JsonDocument.Parse(Base64Url(partes[0]));
            if (!cabecera.RootElement.TryGetProperty("alg", out var alg) || alg.GetString() != "RS256") return null;
            if (!cabecera.RootElement.TryGetProperty("kid", out var kidEl) || kidEl.GetString() is not { } kid) return null;
            if (await LlaveAsync(cfg, kid, ct) is not { } llave) return null;

            using var rsa = RSA.Create();
            rsa.ImportParameters(llave);
            var firmado = Encoding.ASCII.GetBytes(partes[0] + "." + partes[1]);
            if (!rsa.VerifyData(firmado, Base64Url(partes[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)) return null;

            using var cuerpo = JsonDocument.Parse(Base64Url(partes[1]));
            var d = cuerpo.RootElement;
            var ahora = Reloj.GetUtcNow().ToUnixTimeSeconds();
            if (!d.TryGetProperty("exp", out var exp) || exp.GetInt64() < ahora - 30) return null;
            if (d.TryGetProperty("nbf", out var nbf) && nbf.GetInt64() > ahora + 30) return null;
            if (!d.TryGetProperty("iss", out var iss) || iss.GetString() != $"https://{cfg.Equipo}.cloudflareaccess.com") return null;
            if (!d.TryGetProperty("aud", out var aud)) return null;
            var auds = aud.ValueKind == JsonValueKind.Array ? aud.EnumerateArray().Select(x => x.GetString()) : [aud.GetString()];
            if (!auds.Contains(cfg.Aud)) return null;
            return d.TryGetProperty("email", out var email) ? email.GetString() ?? "" : "";
        }
        catch (Exception e) when (e is JsonException or FormatException or CryptographicException or InvalidOperationException)
        {
            return null;
        }
    }

    private async Task<RSAParameters?> LlaveAsync(ConfigAccess cfg, string kid, CancellationToken ct)
    {
        var ahora = Reloj.GetUtcNow().UtcDateTime;
        if (ahora < _llavesHasta && _llaves.TryGetValue(kid, out var k)) return k;
        // Llave desconocida: Cloudflare las rota; se vuelven a descargar, como mucho una vez por minuto.
        await _candado.WaitAsync(ct);
        try
        {
            if (ahora < _llavesHasta && _llaves.TryGetValue(kid, out k)) return k;
            if (ahora - _ultimaDescarga < TimeSpan.FromMinutes(1) && ahora < _llavesHasta) return null;
            _ultimaDescarga = ahora;
            try
            {
                var json = DescargarCerts is { } f ? await f(cfg, ct)
                    : await http.CreateClient().GetStringAsync($"https://{cfg.Equipo}.cloudflareaccess.com/cdn-cgi/access/certs", ct);
                _llaves = LeerLlaves(json);
                _llavesHasta = ahora.AddHours(1);
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException)
            {
                log.LogWarning(e, "No se pudieron descargar las claves de Cloudflare Access");
                return null;
            }
            return _llaves.TryGetValue(kid, out k) ? k : null;
        }
        finally { _candado.Release(); }
    }

    /// <summary>Lee las claves RSA públicas (formato JWK, lista "keys") que publica Cloudflare.</summary>
    public static Dictionary<string, RSAParameters> LeerLlaves(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var llaves = new Dictionary<string, RSAParameters>();
        if (!doc.RootElement.TryGetProperty("keys", out var keys)) return llaves;
        foreach (var k in keys.EnumerateArray())
        {
            if (k.TryGetProperty("kty", out var kty) && kty.GetString() != "RSA") continue;
            if (k.GetProperty("kid").GetString() is not { } kid) continue;
            llaves[kid] = new RSAParameters
            {
                Modulus = Base64Url(k.GetProperty("n").GetString()!),
                Exponent = Base64Url(k.GetProperty("e").GetString()!),
            };
        }
        return llaves;
    }

    private static byte[] Base64Url(string s)
    {
        var t = s.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(t.PadRight(t.Length + (4 - t.Length % 4) % 4, '='));
    }
}
