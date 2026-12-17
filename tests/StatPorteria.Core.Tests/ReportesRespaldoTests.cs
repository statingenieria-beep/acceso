using System.Security.Cryptography;
using ClosedXML.Excel;
using StatPorteria.Core.Common;
using StatPorteria.Core.Correspondencia;
using StatPorteria.Core.Directorio;
using StatPorteria.Core.Reportes;
using StatPorteria.Core.Respaldo;
using StatPorteria.Core.Visitas;

namespace StatPorteria.Core.Tests;

public class ReportesRespaldoTests : IDisposable
{
    private static readonly byte[] Jpg = [0xFF, 0xD8, 0xFF, 0xE0, 9, 9, 9, 0xFF, 0xD9];

    private readonly TestDb _t = new();
    private readonly DirectorioService _dir;
    private readonly VisitasService _vis;
    private readonly CorrespondenciaService _cor;
    private readonly Respaldos _resp;
    private readonly Place _apto;
    private readonly Contact _ana;

    public ReportesRespaldoTests()
    {
        _dir = new DirectorioService(_t.Db, _t.Admin);
        _vis = new VisitasService(_t.Db, _t.Admin);
        _cor = new CorrespondenciaService(_t.Db, _t.Admin);
        _resp = new Respaldos(_t.Db, _t.Admin);
        _apto = _dir.GuardarDestino(new Place { Kind = PlaceKind.Apartamento, Label = "301" });
        _ana = _dir.GuardarContacto(new Contact
        {
            PlaceId = _apto.Id, Kind = ContactKind.Residente, FullName = "Ana Pérez", Phone = "3001234567", WhatsAppOptIn = true,
        });
    }

    public void Dispose() => _t.Dispose();

    private Visita Visita(bool prueba = false, string doc = "1020304050") => _vis.RegistrarIngreso(new NuevoIngreso
    { AceptoDatos = true,
        Documento = doc, Nombres = "Carlos", Apellidos = "Rojas", PlaceId = _apto.Id, ContactId = _ana.Id,
        AutorizoVisitado = true, FotoJpg = Jpg, EsPrueba = prueba,
    });

    private Envio Envio(string guia = "000777") => _cor.Recibir(new NuevaCorrespondencia
    {
        PlaceId = _apto.Id, ContactId = _ana.Id, Descripcion = "=HYPERLINK(\"x\")", Guia = guia,
    });

    // ---------- Reporte ----------

    [Fact]
    public void Reporte_del_mes_incluye_registros_y_excluye_pruebas()
    {
        Visita();
        Visita(prueba: true, doc: "999888");
        var e = Envio();
        _cor.ConfirmarAviso(e.Id, CanalAviso.WhatsApp);

        var hoy = DateTime.Now;
        var r = ReporteMensual.Generar(_t.Db, _t.Admin, hoy.Year, hoy.Month, incluirPruebas: false);
        Assert.Equal(1, r.Visitas);
        Assert.Equal(1, r.Envios);
        Assert.Equal(2, ReporteMensual.Generar(_t.Db, _t.Admin, hoy.Year, hoy.Month, incluirPruebas: true).Visitas);

        var mesPasado = hoy.AddMonths(-1);
        Assert.Equal(0, ReporteMensual.Generar(_t.Db, _t.Admin, mesPasado.Year, mesPasado.Month, false).Visitas);
    }

    [Fact]
    public void Excel_enmascara_cedula_conserva_ceros_y_no_crea_formulas()
    {
        Visita();
        Envio();
        var hoy = DateTime.Now;
        var path = _t.File("reporte.xlsx");
        ReporteMensual.Generar(_t.Db, _t.Admin, hoy.Year, hoy.Month, false).Guardar(path);

        using var wb = new XLWorkbook(path);
        var vis = wb.Worksheet("Visitantes");
        Assert.Equal("Cédula enmascarada", vis.Cell(1, 3).GetString());
        Assert.Equal("••••••4050", vis.Cell(2, 3).GetString());
        Assert.Equal("Dentro", vis.Cell(2, 10).GetString());

        var cor = wb.Worksheet("Correspondencia");
        Assert.Equal("000777", cor.Cell(2, 6).GetString());
        Assert.False(cor.Cell(2, 5).HasFormula);
        Assert.Equal("=HYPERLINK(\"x\")", cor.Cell(2, 5).GetString());
    }

    [Fact]
    public void Reporte_requiere_xlsx() =>
        Assert.Throws<ValidationException>(() => ReporteMensual.Generar(_t.Db, _t.Admin, 2026, 1, false).Guardar(_t.File("x.csv")));

    // ---------- Cifrado ----------

    [Fact]
    public void Cifrado_ida_y_vuelta_y_contrasena_incorrecta()
    {
        var src = _t.File("datos.bin");
        var data = RandomNumberGenerator.GetBytes(2_500_000); // más de dos bloques
        File.WriteAllBytes(src, data);
        var enc = _t.File("datos.statbk");
        ArchivoCifrado.CifrarConContrasena(src, enc, "clave-segura-1");
        Assert.Equal(ArchivoCifrado.Tipo.Contrasena, ArchivoCifrado.LeerTipo(enc));

        var dec = _t.File("salida.bin");
        ArchivoCifrado.Descifrar(enc, dec, "clave-segura-1", null);
        Assert.Equal(data, File.ReadAllBytes(dec));

        var ex = Assert.Throws<ValidationException>(() => ArchivoCifrado.Descifrar(enc, _t.File("x.bin"), "otra-clave-22", null));
        Assert.Contains("contraseña", ex.Message);
    }

    [Fact]
    public void Cifrado_detecta_archivo_recortado_o_alterado()
    {
        var src = _t.File("d.bin");
        File.WriteAllBytes(src, RandomNumberGenerator.GetBytes(2_200_000));
        var key = RandomNumberGenerator.GetBytes(32);
        var enc = _t.File("d.statbk");
        ArchivoCifrado.CifrarConClave(src, enc, key);
        var bytes = File.ReadAllBytes(enc);

        var cortado = _t.File("cortado.statbk");
        File.WriteAllBytes(cortado, bytes[..(1024 * 1024 + 100)]);
        Assert.Throws<ValidationException>(() => ArchivoCifrado.Descifrar(cortado, _t.File("o1"), null, key));

        var alterado = _t.File("alterado.statbk");
        bytes[^40] ^= 1;
        File.WriteAllBytes(alterado, bytes);
        Assert.Throws<ValidationException>(() => ArchivoCifrado.Descifrar(alterado, _t.File("o2"), null, key));
    }

    // ---------- Copias ----------

    [Fact]
    public void Copia_con_contrasena_se_revisa_y_restaura_con_fotos()
    {
        var v = Visita();
        Envio();
        var copia = _t.File("respaldo.statbk");
        _resp.CrearConContrasena(copia, "porteria2026");

        var resumen = _resp.Revisar(copia, "porteria2026", null);
        Assert.Equal((1, 1, 1, 1, 1), (resumen.Destinos, resumen.Contactos, resumen.Visitas, resumen.Envios, resumen.Fotos));

        // Cambios posteriores que la restauración debe deshacer.
        _vis.RegistrarSalida(v.Id);
        Visita(doc: "555444");
        File.Delete(_vis.Fotos.Ruta(v.Foto!));

        var clave = RandomNumberGenerator.GetBytes(32);
        var claveDatos = _resp.Restaurar(copia, "porteria2026", clave);
        Assert.Equal(_t.Clave, claveDatos); // la clave de datos viaja en la copia

        var vis = new VisitasService(_t.Reabrir(claveDatos), _t.Admin);
        var lista = vis.Listar(new FiltroVisitas());
        Assert.Equal(v.Id, Assert.Single(lista).Id);
        Assert.True(lista[0].Dentro);
        Assert.Equal(Jpg, vis.Fotos.Leer(v.Foto!));
        Assert.Single(vis.Listar(new FiltroVisitas { Documento = "1020304050" }));
        Assert.Empty(_resp.ListarAutomaticas()); // la copia previa no cuenta como automática diaria
        Assert.Single(Directory.GetFiles(_resp.CarpetaAutomaticas, "antes-de-restaurar-*"));
    }

    [Fact]
    public void Contrasena_corta_se_rechaza() =>
        Assert.Throws<ValidationException>(() => _resp.CrearConContrasena(_t.File("a.statbk"), "1234"));

    [Fact]
    public void Copia_automatica_una_por_dia_y_rota()
    {
        var clave = RandomNumberGenerator.GetBytes(32);
        var inicio = new DateTime(2026, 1, 1);
        for (var i = 0; i < 16; i++)
            Assert.NotNull(_resp.CopiaAutomaticaDiaria(clave, inicio.AddDays(i)));
        Assert.Null(_resp.CopiaAutomaticaDiaria(clave, inicio.AddDays(15))); // ya existe la de ese día

        var copias = _resp.ListarAutomaticas();
        Assert.Equal(Respaldos.CopiasAutomaticasConservadas, copias.Count);
        Assert.EndsWith("auto-20260116.statbk", copias[0].Ruta);

        Assert.Equal(1, _resp.Revisar(copias[0].Ruta, null, clave).Destinos);
        var ex = Assert.Throws<ValidationException>(() => _resp.Revisar(copias[0].Ruta, null, null));
        Assert.Contains("PC", ex.Message);
    }

    [Fact]
    public void Archivo_que_no_es_copia_se_rechaza()
    {
        var falso = _t.File("falso.statbk");
        File.WriteAllText(falso, "hola");
        Assert.Throws<ValidationException>(() => _resp.Revisar(falso, "porteria2026", null));
    }
}
