using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using StatPorteria.Core.Common;
using StatPorteria.Core.Correspondencia;
using StatPorteria.Core.Datos;
using StatPorteria.Core.Directorio;
using StatPorteria.Core.Licencias;
using StatPorteria.Core.Visitas;

namespace StatPorteria.Core.Tests;

public class ControlLicenciaTests : IDisposable
{
    private readonly TestDb _t = new();
    private readonly RelojFijo _reloj = new(new DateTimeOffset(2027, 3, 10, 15, 0, 0, TimeSpan.Zero));
    private readonly ECDsa _clave = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly Place _apto;
    private readonly Contact _ana;

    public ControlLicenciaTests()
    {
        var dir = new DirectorioService(_t.Db, _t.Admin);
        _apto = dir.GuardarDestino(new Place { Kind = PlaceKind.Apartamento, Label = "101" });
        _ana = dir.GuardarContacto(new Contact { PlaceId = _apto.Id, Kind = ContactKind.Residente, FullName = "Ana Pérez", Phone = "3001234567" });
    }

    public void Dispose()
    {
        _clave.Dispose();
        _t.Dispose();
    }

    private ControlLicencia Control() => new(_t.Db) { Reloj = _reloj };

    private void Dias(int n) => _reloj.Ahora = _reloj.Ahora.AddDays(n);

    private DateOnly Hoy => DateOnly.FromDateTime(_reloj.Ahora.ToOffset(TimeSpan.FromHours(-5)).DateTime);

    /// <summary>Deja el PC activado con una licencia firmada (como lo hace la activación real).</summary>
    private void Activar(DateOnly vence, string estado = "activa", DateTime? validaHasta = null)
    {
        var ahora = _reloj.Ahora.UtcDateTime;
        var datos = new DatosLicencia(Guid.NewGuid(), Guid.NewGuid(), "Torre", Guid.NewGuid(), "Portería", 1, vence, estado, ahora,
            validaHasta ?? ahora.AddDays(15));
        var json = JsonSerializer.Serialize(datos, VerificadorLicencia.Json);
        var firma = Convert.ToBase64String(_clave.SignData(Encoding.UTF8.GetBytes(json), HashAlgorithmName.SHA256));
        foreach (var (k, v) in new[] { ("token", "x"), ("clave_publica", _clave.ExportSubjectPublicKeyInfoPem()), ("licencia_datos", json), ("licencia_firma", firma) })
            Ejecutar("INSERT OR REPLACE INTO sync_settings(key, value) VALUES ($k, $v)", ("$k", k), ("$v", v));
    }

    private void Ejecutar(string sql, params (string, object)[] p)
    {
        using var c = _t.Db.Abrir();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (k, v) in p) cmd.Parameters.AddWithValue(k, v);
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public void Sin_activar_hay_prueba_de_90_dias_y_luego_modo_consulta()
    {
        var s = Control().Evaluar();
        Assert.True(s.PermiteRegistrar);
        Assert.Equal(NivelAviso.Informativo, s.Nivel);
        Assert.Contains("quedan 90 días", s.Mensaje);

        Dias(89);
        Assert.Contains("queda 1 día", Control().Evaluar().Mensaje);
        Dias(1);
        s = Control().Evaluar();
        Assert.False(s.PermiteRegistrar);
        Assert.True(s.PermiteOperar);
        Assert.Contains("Modo consulta", s.Mensaje);
    }

    [Fact]
    public void Atrasar_el_reloj_no_devuelve_dias_de_prueba()
    {
        Control().Evaluar();
        Dias(91);
        Assert.False(Control().Evaluar().PermiteRegistrar);
        Dias(-20);
        Assert.False(Control().Evaluar().PermiteRegistrar);
    }

    [Fact]
    public void Licencia_vigente_no_avisa_y_por_vencer_avisa()
    {
        Activar(Hoy.AddYears(1));
        Assert.Equal(SituacionLicencia.Normal, Control().Evaluar());

        Activar(Hoy.AddDays(10));
        var s = Control().Evaluar();
        Assert.True(s.PermiteRegistrar);
        Assert.Equal(NivelAviso.Advertencia, s.Nivel);
        Assert.Contains("vence el", s.Mensaje);
    }

    [Fact]
    public void Licencia_vencida_tiene_7_dias_de_gracia_y_luego_modo_consulta()
    {
        Activar(Hoy.AddDays(-1));
        var s = Control().Evaluar();
        Assert.True(s.PermiteRegistrar);
        Assert.Equal(NivelAviso.Grave, s.Nivel);
        Assert.Contains("En 7 días", s.Mensaje);

        Activar(Hoy.AddDays(-8));
        s = Control().Evaluar();
        Assert.False(s.PermiteRegistrar);
        Assert.True(s.PermiteOperar);
        Assert.Contains("venció", s.Mensaje);
    }

    [Fact]
    public void Licencia_suspendida_cuenta_la_gracia_desde_que_el_pc_la_ve()
    {
        Activar(Hoy.AddYears(1), "suspendida");
        Assert.True(Control().Evaluar().PermiteRegistrar);
        Dias(7);
        Activar(Hoy.AddYears(1), "suspendida");
        Assert.False(Control().Evaluar().PermiteRegistrar);

        // Al reactivarla vuelve todo y la cuenta se reinicia.
        Activar(Hoy.AddYears(1));
        Assert.True(Control().Evaluar().PermiteRegistrar);
        Activar(Hoy.AddYears(1), "suspendida");
        Assert.True(Control().Evaluar().PermiteRegistrar);
    }

    [Fact]
    public void Sin_conexion_por_mucho_tiempo_pasa_a_modo_consulta()
    {
        Activar(Hoy.AddYears(1));
        Dias(12);
        Assert.Equal(NivelAviso.Advertencia, Control().Evaluar().Nivel);
        Dias(4);
        Assert.Equal(NivelAviso.Grave, Control().Evaluar().Nivel);
        Assert.True(Control().Evaluar().PermiteRegistrar);
        Dias(7);
        Assert.False(Control().Evaluar().PermiteRegistrar);
    }

    [Fact]
    public void En_modo_consulta_no_registra_pero_deja_dar_salidas_y_entregar()
    {
        var visitas = new VisitasService(_t.Db, _t.Vigilante);
        var correo = new CorrespondenciaService(_t.Db, _t.Vigilante);
        var v = visitas.RegistrarIngreso(new NuevoIngreso { AceptoDatos = true, Nombres = "Carlos", PlaceId = _apto.Id, ContactId = _ana.Id, AutorizoVisitado = true });
        var e = correo.Recibir(new NuevaCorrespondencia { PlaceId = _apto.Id, ContactId = _ana.Id, Descripcion = "Caja" });

        // La prueba empezó hace 100 días (con el reloj real del PC).
        Ejecutar("UPDATE license_state SET value = $v WHERE key = 'prueba_inicio'", ("$v", DateTime.UtcNow.AddDays(-100).ToString("O")));

        var ex = Assert.Throws<ValidationException>(() =>
            visitas.RegistrarIngreso(new NuevoIngreso { AceptoDatos = true, Nombres = "Otro", PlaceId = _apto.Id, ContactId = _ana.Id, AutorizoVisitado = true }));
        Assert.Contains("Modo consulta", ex.Message);
        Assert.Throws<ValidationException>(() => correo.Recibir(new NuevaCorrespondencia { PlaceId = _apto.Id, ContactId = _ana.Id, Descripcion = "Sobre" }));
        visitas.RegistrarSalida(v.Id);
        correo.Entregar(e.Id, "Ana");
    }

    [Fact]
    public void Con_politica_de_bloqueo_tampoco_deja_operar()
    {
        Activar(Hoy.AddDays(-30));
        var s = new ControlLicencia(_t.Db) { Reloj = _reloj, PoliticaActual = PoliticaVencida.Bloqueo }.Evaluar();
        Assert.False(s.PermiteRegistrar);
        Assert.False(s.PermiteOperar);
    }

    private sealed class RelojFijo(DateTimeOffset inicio) : TimeProvider
    {
        public DateTimeOffset Ahora { get; set; } = inicio;
        public override DateTimeOffset GetUtcNow() => Ahora;
        public override TimeZoneInfo LocalTimeZone { get; } = TimeZoneInfo.CreateCustomTimeZone("COT", TimeSpan.FromHours(-5), "COT", "COT");
    }
}
