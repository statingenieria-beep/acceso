using StatPorteria.Core.Common;
using StatPorteria.Core.Directorio;
using StatPorteria.Core.Visitas;

namespace StatPorteria.Core.Tests;

public class VisitasServiceTests : IDisposable
{
    private static readonly byte[] Jpg = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 0xFF, 0xD9];

    private readonly TestDb _t = new();
    private readonly VisitasService _v;
    private readonly Place _apto;
    private readonly Contact _ana;

    public VisitasServiceTests()
    {
        var dir = new DirectorioService(_t.Db, _t.Admin);
        _v = new VisitasService(_t.Db, _t.Admin);
        _apto = dir.GuardarDestino(new Place { Kind = PlaceKind.Apartamento, Label = "Torre A - 0203" });
        _ana = dir.GuardarContacto(new Contact
        {
            PlaceId = _apto.Id, Kind = ContactKind.Residente, FullName = "Ana Pérez", Phone = "3001234567", WhatsAppOptIn = true,
        });
    }

    public void Dispose() => _t.Dispose();

    private NuevoIngreso Ingreso(string? doc = "1.020.304.050") => new()
    {
        AceptoDatos = true,
        Documento = doc,
        Nombres = "Carlos",
        Apellidos = "Rojas",
        PlaceId = _apto.Id,
        ContactId = _ana.Id,
        AutorizoVisitado = true,
    };

    [Fact]
    public void Registra_ingreso_y_salida()
    {
        var v = _v.RegistrarIngreso(Ingreso());
        Assert.True(v.Dentro);
        Assert.Equal("••••••4050", v.DocumentoEnmascarado);
        Assert.Equal("Ana Pérez", v.Autorizo);
        Assert.Equal("Apartamento Torre A - 0203", v.Destino);
        Assert.Equal(1, _v.ContarDentro());

        var salida = _v.RegistrarSalida(v.Id);
        Assert.False(salida.Dentro);
        Assert.Equal(0, _v.ContarDentro());
        Assert.Throws<ValidationException>(() => _v.RegistrarSalida(v.Id));
    }

    [Fact]
    public void Sin_autorizacion_de_datos_no_registra_y_con_ella_queda_guardada()
    {
        var ex = Assert.Throws<ValidationException>(() => _v.RegistrarIngreso(Ingreso() with { AceptoDatos = false }));
        Assert.Contains("aviso de privacidad", ex.Message);
        Assert.Equal(0, _v.ContarDentro());

        var v = _v.RegistrarIngreso(Ingreso());
        using var c = _t.Db.Abrir();
        using var q = c.CreateCommand();
        q.CommandText = "SELECT data_consent FROM visits WHERE id = $id";
        q.Parameters.AddWithValue("$id", v.Id);
        Assert.Equal(1L, q.ExecuteScalar());
        Assert.Contains("Ley", AvisoPrivacidad.FaltaAutorizacion);
        Assert.Contains("Torres del Parque", AvisoPrivacidad.Texto("Torres del Parque"));
    }

    [Fact]
    public void Cuenta_ingresos_del_dia_sin_pruebas()
    {
        _v.RegistrarIngreso(Ingreso());
        _v.RegistrarIngreso(Ingreso(null) with { EsPrueba = true });
        Assert.Equal(1, _v.ContarIngresosDesde(DateTime.Today));
        Assert.Equal(0, _v.ContarIngresosDesde(DateTime.Today.AddDays(1)));
    }

    [Fact]
    public void Cedula_no_puede_tener_dos_ingresos_activos()
    {
        var v = _v.RegistrarIngreso(Ingreso());
        Assert.Throws<ValidationException>(() => _v.RegistrarIngreso(Ingreso("1020304050")));
        _v.RegistrarSalida(v.Id);
        _v.RegistrarIngreso(Ingreso());
    }

    [Fact]
    public void Consulta_cedula_recupera_nombres_e_ingreso_activo()
    {
        var nueva = _v.ConsultarCedula("123456");
        Assert.False(nueva.Conocida);

        var v = _v.RegistrarIngreso(Ingreso());
        var c = _v.ConsultarCedula("1020304050");
        Assert.Equal("Carlos", c.Nombres);
        Assert.Equal("Rojas", c.Apellidos);
        Assert.Equal(v.Id, c.IngresoActivo?.Id);
    }

    [Fact]
    public void Cedula_con_otro_nombre_se_rechaza()
    {
        _v.RegistrarSalida(_v.RegistrarIngreso(Ingreso()).Id);
        var ex = Assert.Throws<ValidationException>(() => _v.RegistrarIngreso(Ingreso() with { Nombres = "Pedro" }));
        Assert.Contains("otra persona", ex.Message);
        // Mismo nombre con otras tildes o mayúsculas sí coincide.
        _v.RegistrarIngreso(Ingreso() with { Nombres = "CARLOS", Apellidos = "rojas" });
    }

    [Fact]
    public void Sin_cedula_basta_el_nombre()
    {
        var v = _v.RegistrarIngreso(Ingreso(null) with { Apellidos = "" });
        Assert.Equal("", v.DocumentoEnmascarado);
        Assert.Equal("Carlos", v.NombreCompleto);
    }

    [Theory]
    [InlineData("12")]
    [InlineData("0000")]
    [InlineData("12AB34")]
    public void Cedula_invalida(string doc) =>
        Assert.Throws<ValidationException>(() => _v.RegistrarIngreso(Ingreso(doc)));

    [Fact]
    public void Requiere_autorizacion()
    {
        var sinAutorizar = Ingreso() with { AutorizoVisitado = false, Autorizador = " " };
        Assert.Throws<ValidationException>(() => _v.RegistrarIngreso(sinAutorizar));
        var v = _v.RegistrarIngreso(sinAutorizar with { Autorizador = "Administración" });
        Assert.Equal("Administración", v.Autorizo);
    }

    [Fact]
    public void Vehiculo_requiere_placa_valida()
    {
        Assert.Throws<ValidationException>(() => _v.RegistrarIngreso(Ingreso() with { ConVehiculo = true }));
        var v = _v.RegistrarIngreso(Ingreso() with { ConVehiculo = true, Placa = "abc-123" });
        Assert.Equal("ABC123", v.Placa);
    }

    [Fact]
    public void Contacto_debe_ser_del_destino()
    {
        var otro = new DirectorioService(_t.Db, _t.Admin).GuardarDestino(new Place { Kind = PlaceKind.Oficina, Label = "101" });
        Assert.Throws<ValidationException>(() => _v.RegistrarIngreso(Ingreso() with { PlaceId = otro.Id }));
    }

    [Fact]
    public void Foto_se_guarda_fuera_de_la_base()
    {
        var v = _v.RegistrarIngreso(Ingreso() with { FotoJpg = Jpg });
        Assert.NotNull(v.Foto);
        Assert.StartsWith("Fotos/", v.Foto);
        Assert.EndsWith(".stf", v.Foto);
        Assert.NotEqual(Jpg, File.ReadAllBytes(_v.Fotos.Ruta(v.Foto!))); // cifrada en disco
        Assert.Equal(Jpg, _v.Fotos.Leer(v.Foto!));
    }

    [Fact]
    public void Foto_no_queda_huerfana_si_falla_el_ingreso()
    {
        _v.RegistrarIngreso(Ingreso());
        Assert.Throws<ValidationException>(() => _v.RegistrarIngreso(Ingreso() with { FotoJpg = Jpg }));
        var fotos = Path.Combine(Path.GetDirectoryName(_t.Db.Path)!, "Fotos");
        Assert.False(Directory.Exists(fotos) && Directory.EnumerateFiles(fotos, "*", SearchOption.AllDirectories).Any());
    }

    [Fact]
    public void Ruta_de_foto_no_sale_de_la_carpeta() =>
        Assert.Throws<InvalidOperationException>(() => _v.Fotos.Ruta("../../secreto.txt"));

    [Fact]
    public void Busca_por_texto_cedula_y_dentro()
    {
        var a = _v.RegistrarIngreso(Ingreso());
        _v.RegistrarIngreso(Ingreso("998877") with { Nombres = "María", Apellidos = "López", ConVehiculo = true, Placa = "XYZ987" });
        _v.RegistrarSalida(a.Id);

        Assert.Equal(2, _v.Listar(new FiltroVisitas()).Count);
        Assert.Equal("María", Assert.Single(_v.Listar(new FiltroVisitas { SoloDentro = true })).Nombres);
        Assert.Single(_v.Listar(new FiltroVisitas { Texto = "maria lopez" }));
        Assert.Single(_v.Listar(new FiltroVisitas { Texto = "xyz" }));
        Assert.Equal(2, _v.Listar(new FiltroVisitas { Texto = "torre a" }).Count);
        Assert.Equal(a.Id, Assert.Single(_v.Listar(new FiltroVisitas { Documento = "1020304050" })).Id);
        Assert.Empty(_v.Listar(new FiltroVisitas { Texto = "100%" }));
    }

    [Fact]
    public void Solo_elimina_registros_de_prueba()
    {
        var real = _v.RegistrarIngreso(Ingreso());
        Assert.Throws<ValidationException>(() => _v.EliminarPrueba(real.Id));
        var prueba = _v.RegistrarIngreso(Ingreso("555555") with { EsPrueba = true, FotoJpg = Jpg });
        _v.EliminarPrueba(prueba.Id);
        Assert.Single(_v.Listar(new FiltroVisitas()));
        Assert.False(File.Exists(_v.Fotos.Ruta(prueba.Foto!)));
    }

    [Fact]
    public void Cedula_no_queda_en_claro_en_la_base()
    {
        _v.RegistrarIngreso(Ingreso("1.020.304.050"));
        var bytes = File.ReadAllBytes(_t.Db.Path);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        var texto = System.Text.Encoding.ASCII.GetString(bytes) +
                    (File.Exists(_t.Db.Path + "-wal") ? System.Text.Encoding.ASCII.GetString(File.ReadAllBytes(_t.Db.Path + "-wal")) : "");
        Assert.DoesNotContain("1020304050", texto);
        Assert.Single(_v.Listar(new FiltroVisitas { Documento = "1020304050" }));
    }

    [Fact]
    public void Con_otra_clave_la_cedula_no_coincide()
    {
        _v.RegistrarIngreso(Ingreso());
        var otra = new VisitasService(_t.Reabrir(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)), _t.Admin);
        Assert.Empty(otra.Listar(new FiltroVisitas { Documento = "1020304050" }));
    }

    [Fact]
    public void Datos_en_claro_de_versiones_anteriores_se_protegen_al_abrir()
    {
        var v = _v.RegistrarIngreso(Ingreso());
        // Simula un registro y una foto guardados en claro por una versión anterior.
        var fotos = Path.Combine(Path.GetDirectoryName(_t.Db.Path)!, "Fotos", "2026", "12");
        Directory.CreateDirectory(fotos);
        File.WriteAllBytes(Path.Combine(fotos, "vieja.jpg"), Jpg);
        using (var c = _t.Db.Abrir())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = """
                UPDATE visits SET document = '1020304050', doc_mask = NULL, doc_enc = NULL, photo = 'Fotos/2026/12/vieja.jpg';
                UPDATE visitors SET document = '1020304050', doc_mask = NULL, doc_enc = NULL;
                """;
            cmd.ExecuteNonQuery();
        }

        var vis = new VisitasService(_t.Reabrir(), _t.Admin);
        var lista = vis.Listar(new FiltroVisitas { Documento = "1020304050" });
        Assert.Equal(v.Id, Assert.Single(lista).Id);
        Assert.Equal("••••••4050", lista[0].DocumentoEnmascarado);
        Assert.EndsWith(".stf", lista[0].Foto);
        Assert.Equal(Jpg, vis.Fotos.Leer(lista[0].Foto!));
        Assert.False(File.Exists(Path.Combine(fotos, "vieja.jpg")));
        Assert.Equal("Carlos", vis.ConsultarCedula("1020304050").Nombres);
    }

    [Fact]
    public void Enlace_whatsapp_para_autorizacion()
    {
        var url = ReglasVisita.EnlaceAutorizacionWhatsApp(_ana, "Carlos  Rojas");
        Assert.StartsWith("https://wa.me/573001234567?text=", url);
        Assert.Contains(Uri.EscapeDataString("Carlos Rojas está en portería"), url);
        Assert.Throws<ValidationException>(() =>
            ReglasVisita.EnlaceAutorizacionWhatsApp(_ana with { WhatsAppOptIn = false }, "Carlos"));
    }
}
