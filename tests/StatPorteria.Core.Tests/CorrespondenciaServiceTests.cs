using StatPorteria.Core.Common;
using StatPorteria.Core.Correspondencia;
using StatPorteria.Core.Directorio;

namespace StatPorteria.Core.Tests;

public class CorrespondenciaServiceTests : IDisposable
{
    private readonly TestDb _t = new();
    private readonly CorrespondenciaService _s;
    private readonly DirectorioService _dir;
    private readonly Place _apto;
    private readonly Contact _ana;

    public CorrespondenciaServiceTests()
    {
        _s = new CorrespondenciaService(_t.Db, _t.Admin);
        _dir = new DirectorioService(_t.Db, _t.Admin);
        _apto = _dir.GuardarDestino(new Place { Kind = PlaceKind.Apartamento, Label = "Torre B - 1102" });
        _ana = _dir.GuardarContacto(new Contact
        {
            PlaceId = _apto.Id, Kind = ContactKind.Residente, FullName = "Ana Pérez", Phone = "3001234567",
            WhatsAppOptIn = true, Email = "ana@correo.com", EmailOptIn = false,
        });
    }

    public void Dispose() => _t.Dispose();

    private Envio Recibir(string guia = "000123", bool prueba = false) => _s.Recibir(new NuevaCorrespondencia
    {
        PlaceId = _apto.Id, ContactId = _ana.Id, Remitente = "Servientrega", Descripcion = "Caja mediana", Guia = guia,
        EsPrueba = prueba,
    });

    [Fact]
    public void Recibe_avisa_y_entrega()
    {
        var e = Recibir();
        Assert.Equal("Pendiente", e.Estado);
        Assert.Equal("000123", e.Guia); // conserva ceros iniciales
        Assert.Equal(1, _s.ContarPendientes());

        var avisado = _s.ConfirmarAviso(e.Id, CanalAviso.WhatsApp);
        Assert.Equal("Avisado", avisado.Estado);
        Assert.Equal(CanalAviso.WhatsApp, avisado.CanalUltimoAviso);
        Assert.Equal(1, _s.ContarPendientes()); // avisar no es entregar

        var entregado = _s.Entregar(e.Id, "Luis Gómez (portero de turno lo vio)");
        Assert.Equal("Entregado", entregado.Estado);
        Assert.Equal(0, _s.ContarPendientes());
        Assert.Throws<ValidationException>(() => _s.Entregar(e.Id, "Ana"));
        Assert.Throws<ValidationException>(() => _s.PrepararAviso(e.Id, CanalAviso.WhatsApp));
    }

    [Fact]
    public void Requiere_descripcion_y_destinatario_del_destino()
    {
        Assert.Throws<ValidationException>(() => _s.Recibir(new NuevaCorrespondencia { PlaceId = _apto.Id, ContactId = _ana.Id }));
        var otro = _dir.GuardarDestino(new Place { Kind = PlaceKind.Oficina, Label = "201" });
        Assert.Throws<ValidationException>(() => _s.Recibir(new NuevaCorrespondencia
        {
            PlaceId = otro.Id, ContactId = _ana.Id, Descripcion = "Sobre",
        }));
    }

    [Fact]
    public void Aviso_solo_por_canales_autorizados()
    {
        var e = Recibir();
        Assert.Equal([CanalAviso.WhatsApp], _s.CanalesAutorizados(e.Id));
        Assert.Throws<ValidationException>(() => _s.PrepararAviso(e.Id, CanalAviso.Correo));
        Assert.Throws<ValidationException>(() => _s.ConfirmarAviso(e.Id, CanalAviso.Correo));

        _dir.GuardarContacto(_ana with { EmailOptIn = true });
        var correo = _s.PrepararAviso(e.Id, CanalAviso.Correo);
        Assert.Equal("ana@correo.com", correo.Direccion);
        Assert.StartsWith("mailto:ana@correo.com?subject=", correo.Enlace);
    }

    [Fact]
    public void Aviso_no_revela_detalles_del_paquete()
    {
        var e = Recibir();
        var b = _s.PrepararAviso(e.Id, CanalAviso.WhatsApp);
        Assert.StartsWith("https://wa.me/573001234567?text=", b.Enlace);
        Assert.DoesNotContain("Servientrega", b.Mensaje);
        Assert.DoesNotContain("000123", b.Enlace);
        Assert.DoesNotContain("Caja", b.Enlace);
    }

    [Fact]
    public void Aviso_se_bloquea_si_el_destinatario_cambio()
    {
        var e = Recibir();
        _dir.DesactivarContacto(_ana.Id);
        var ex = Assert.Throws<ValidationException>(() => _s.PrepararAviso(e.Id, CanalAviso.WhatsApp));
        Assert.Contains("cambió", ex.Message);
    }

    [Fact]
    public void Permite_recordatorios_y_los_cuenta()
    {
        var e = Recibir();
        _s.ConfirmarAviso(e.Id, CanalAviso.WhatsApp);
        var dos = _s.ConfirmarAviso(e.Id, CanalAviso.WhatsApp);
        Assert.Equal(2, dos.Avisos);
    }

    [Fact]
    public void Busca_por_guia_destino_destinatario_y_remitente()
    {
        Recibir("ABC-999");
        var otro = _s.Recibir(new NuevaCorrespondencia { PlaceId = _apto.Id, ContactId = _ana.Id, Descripcion = "Sobre" });
        _s.Entregar(otro.Id, "Ana Pérez");

        Assert.Equal(2, _s.Listar(new FiltroEnvios()).Count);
        Assert.Single(_s.Listar(new FiltroEnvios { SoloPendientes = true }));
        Assert.Single(_s.Listar(new FiltroEnvios { Texto = "abc-999" }));
        Assert.Single(_s.Listar(new FiltroEnvios { Texto = "servientrega" }));
        Assert.Equal(2, _s.Listar(new FiltroEnvios { Texto = "ana perez 1102" }).Count);
    }

    [Fact]
    public void Solo_elimina_pruebas()
    {
        var real = Recibir();
        var prueba = Recibir(prueba: true);
        _s.ConfirmarAviso(prueba.Id, CanalAviso.WhatsApp);
        Assert.Throws<ValidationException>(() => _s.EliminarPrueba(real.Id));
        _s.EliminarPrueba(prueba.Id);
        Assert.Single(_s.Listar(new FiltroEnvios()));
    }

    [Fact]
    public void Entrega_requiere_nombre()
    {
        var e = Recibir();
        Assert.Throws<ValidationException>(() => _s.Entregar(e.Id, "  "));
        Assert.Throws<ValidationException>(() => _s.Entregar(e.Id, "123"));
    }
}
