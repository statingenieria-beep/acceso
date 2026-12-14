using StatPorteria.Core.Common;
using StatPorteria.Core.Directorio;

namespace StatPorteria.Core.Tests;

public class DirectorioServiceTests : IDisposable
{
    private readonly TestDb _t = new();
    private readonly DirectorioService _s;

    public DirectorioServiceTests() => _s = new DirectorioService(_t.Db);

    public void Dispose() => _t.Dispose();

    private Place Apto(string label = "Torre A - 0203") =>
        _s.GuardarDestino(new Place { Kind = PlaceKind.Apartamento, Label = label });

    private Contact Ana(long placeId) => _s.GuardarContacto(new Contact
    {
        PlaceId = placeId, Kind = ContactKind.Residente, FullName = "Ana Pérez", Phone = "3001234567",
        WhatsAppOptIn = true,
    });

    [Fact]
    public void Crea_y_lista_destinos_y_contactos()
    {
        var p = Apto();
        var c = Ana(p.Id);
        Assert.Single(_s.ListarDestinos());
        Assert.Equal(c, Assert.Single(_s.ContactosDe(p.Id)));
    }

    [Fact]
    public void No_permite_destino_activo_duplicado()
    {
        Apto("Torre A - 0203");
        Assert.Throws<ValidationException>(() => Apto("torre a-0203"));
        // Otro tipo con el mismo nombre sí se permite.
        _s.GuardarDestino(new Place { Kind = PlaceKind.Oficina, Label = "Torre A - 0203" });
    }

    [Fact]
    public void No_desactiva_destino_con_contactos_activos()
    {
        var p = Apto();
        var c = Ana(p.Id);
        Assert.Throws<ValidationException>(() => _s.DesactivarDestino(p.Id));
        _s.DesactivarContacto(c.Id);
        _s.DesactivarDestino(p.Id);
        Assert.Empty(_s.ListarDestinos());
        Assert.Single(_s.ListarDestinos(incluirDesactivados: true));
    }

    [Fact]
    public void Destino_desactivado_libera_el_nombre()
    {
        var p = Apto();
        _s.DesactivarDestino(p.Id);
        Apto();
        Assert.Equal(2, _s.ListarDestinos(incluirDesactivados: true).Count);
    }

    [Fact]
    public void No_permite_contacto_duplicado_en_el_mismo_destino()
    {
        var p = Apto();
        Ana(p.Id);
        Assert.Throws<ValidationException>(() => Ana(p.Id));
    }

    [Fact]
    public void No_permite_contacto_en_destino_desactivado()
    {
        var p = Apto();
        _s.DesactivarDestino(p.Id);
        Assert.Throws<ValidationException>(() => Ana(p.Id));
    }

    [Fact]
    public void WhatsApp_requiere_movil_valido()
    {
        var p = Apto();
        Assert.Throws<ValidationException>(() => _s.GuardarContacto(new Contact
        {
            PlaceId = p.Id, Kind = ContactKind.Residente, FullName = "Luis Gómez", Phone = "6011234567",
            WhatsAppOptIn = true,
        }));
    }

    [Fact]
    public void Edita_contacto()
    {
        var p = Apto();
        var c = Ana(p.Id);
        _s.GuardarContacto(c with { Phone = "3109998877", Email = "ana@correo.com", EmailOptIn = true });
        var saved = Assert.Single(_s.ListarContactos());
        Assert.Equal("3109998877", saved.Phone);
        Assert.True(saved.EmailOptIn);
    }

    [Fact]
    public void Reabrir_la_base_conserva_los_datos()
    {
        var p = Apto();
        Ana(p.Id);
        var otra = new DirectorioService(new Datos.BaseDeDatos(_t.Db.Path));
        Assert.Single(otra.ListarContactos());
    }
}
