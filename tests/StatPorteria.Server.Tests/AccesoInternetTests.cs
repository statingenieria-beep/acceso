using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using StatPorteria.Server.Seguridad;

namespace StatPorteria.Server.Tests;

/// <summary>Panel de STAT desde internet: solo con un token válido de Cloudflare Access.</summary>
[Collection(ColeccionServidor.Nombre)]
public sealed class AccesoInternetTests(ServidorFixture f) : IDisposable
{
    private const string Equipo = "stat-pruebas";
    private const string Aud = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private readonly RSA _rsa = RSA.Create(2048);

    public void Dispose() => _rsa.Dispose();

    private static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private string Token(string aud = Aud, string iss = $"https://{Equipo}.cloudflareaccess.com", long? exp = null, RSA? firma = null)
    {
        var cab = B64(JsonSerializer.SerializeToUtf8Bytes(new { alg = "RS256", kid = "k1", typ = "JWT" }));
        var cuerpo = B64(JsonSerializer.SerializeToUtf8Bytes(new
        {
            aud = new[] { aud }, iss, email = "stat@ejemplo.com",
            exp = exp ?? DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds(), iat = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        }));
        var sig = (firma ?? _rsa).SignData(Encoding.ASCII.GetBytes(cab + "." + cuerpo), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return cab + "." + cuerpo + "." + B64(sig);
    }

    private HttpClient DesdeInternet(string? token)
    {
        var c = f.Cliente();
        c.DefaultRequestHeaders.Add("CF-Connecting-IP", "203.0.113.20");
        if (token is not null) c.DefaultRequestHeaders.Add(CloudflareAccess.Cabecera, token);
        return c;
    }

    [Fact]
    public async Task El_tutorial_se_abre_desde_internet_sin_cuenta()
    {
        var c = f.Fabrica.CreateClient(new() { AllowAutoRedirect = false });
        c.DefaultRequestHeaders.Add("CF-Connecting-IP", "203.0.113.20");
        var r = await c.GetAsync("/tutorial");
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        Assert.Equal("www.youtube.com", r.Headers.Location!.Host);
    }

    [Fact]
    public async Task El_panel_de_STAT_se_abre_desde_internet_solo_con_Cloudflare_Access()
    {
        var access = f.Fabrica.Services.GetRequiredService<CloudflareAccess>();
        var p = _rsa.ExportParameters(false);
        access.DescargarCerts = (_, _) => Task.FromResult(JsonSerializer.Serialize(new
        {
            keys = new[] { new { kid = "k1", kty = "RSA", alg = "RS256", n = B64(p.Modulus!), e = B64(p.Exponent!) } },
        }));
        var op = await f.OperadorAsync();
        try
        {
            // Sin configurar: no se abre ni con token.
            Assert.Equal(HttpStatusCode.NotFound, (await DesdeInternet(Token()).GetAsync("/api/estado")).StatusCode);

            op.DefaultRequestHeaders.Remove("X-Stat");
            op.DefaultRequestHeaders.Add("X-Stat", "1");
            Assert.Equal(HttpStatusCode.BadRequest, (await op.PutAsJsonAsync("/api/acceso-internet", new { equipo = Equipo, aud = "malo" })).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await op.PutAsJsonAsync("/api/acceso-internet",
                new { equipo = $"https://{Equipo}.cloudflareaccess.com/", aud = Aud })).StatusCode);
            var cfg = await op.GetFromJsonAsync<JsonElement>("/api/acceso-internet");
            Assert.Equal(Equipo, cfg.GetProperty("equipo").GetString());

            Assert.Equal(HttpStatusCode.OK, (await DesdeInternet(Token()).GetAsync("/api/estado")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await DesdeInternet(Token()).GetAsync("/")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await DesdeInternet(null).GetAsync("/api/estado")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await DesdeInternet(Token(aud: new string('f', 64))).GetAsync("/api/estado")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await DesdeInternet(Token(iss: "https://otro.cloudflareaccess.com")).GetAsync("/api/estado")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await DesdeInternet(Token(exp: DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeSeconds())).GetAsync("/api/estado")).StatusCode);
            using var otra = RSA.Create(2048);
            Assert.Equal(HttpStatusCode.NotFound, (await DesdeInternet(Token(firma: otra)).GetAsync("/api/estado")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await DesdeInternet("a.b.c").GetAsync("/api/estado")).StatusCode);

            // Con Access sigue pidiendo el usuario del panel, y la configuración no se cambia desde internet.
            var web = DesdeInternet(Token());
            Assert.Equal(HttpStatusCode.Unauthorized, (await web.GetAsync("/api/licencias")).StatusCode);
            var r = await web.PostAsJsonAsync("/api/sesion", new { usuario = ServidorFixture.Admin, clave = ServidorFixture.ClaveAdmin });
            Assert.True(r.IsSuccessStatusCode);
            web.DefaultRequestHeaders.Add("X-Stat", "1");
            Assert.Equal(HttpStatusCode.OK, (await web.GetAsync("/api/licencias")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await web.PutAsJsonAsync("/api/acceso-internet", new { equipo = "", aud = "" })).StatusCode);
        }
        finally
        {
            await op.PutAsJsonAsync("/api/acceso-internet", new { equipo = "", aud = "" });
            access.DescargarCerts = null;
        }
        Assert.Equal(HttpStatusCode.NotFound, (await DesdeInternet(Token()).GetAsync("/api/estado")).StatusCode);
    }
}
