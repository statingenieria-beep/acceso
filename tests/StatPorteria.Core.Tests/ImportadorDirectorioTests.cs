using ClosedXML.Excel;
using StatPorteria.Core.Common;
using StatPorteria.Core.Directorio;
using StatPorteria.Core.Excel;

namespace StatPorteria.Core.Tests;

public class ImportadorDirectorioTests : IDisposable
{
    private readonly TestDb _t = new();
    private readonly ImportadorDirectorio _imp;
    private readonly DirectorioService _dir;

    public ImportadorDirectorioTests()
    {
        _imp = new ImportadorDirectorio(_t.Db, _t.Admin);
        _dir = new DirectorioService(_t.Db, _t.Admin);
    }

    public void Dispose() => _t.Dispose();

    private string Excel(params object[][] rows)
    {
        var path = _t.File(Guid.NewGuid().ToString("N") + ".xlsx");
        PlantillaDirectorio.Guardar(path);
        using (var wb = new XLWorkbook(path))
        {
            var ws = wb.Worksheet(PlantillaDirectorio.Hoja);
            for (var r = 0; r < rows.Length; r++)
                for (var c = 0; c < rows[r].Length; c++)
                {
                    if (rows[r][c] is string s && s.StartsWith('='))
                        ws.Cell(r + 2, c + 1).FormulaA1 = s[1..];
                    else
                        ws.Cell(r + 2, c + 1).Value = XLCellValue.FromObject(rows[r][c]);
                }
            wb.Save();
        }
        return path;
    }

    [Fact]
    public void Plantilla_vacia_se_rechaza()
    {
        var path = Excel();
        var ex = Assert.Throws<ValidationException>(() => ImportadorDirectorio.Leer(path));
        Assert.Contains("vacía", ex.Message);
    }

    [Fact]
    public void Importa_destinos_y_contactos_nuevos()
    {
        var path = Excel(
            ["Apartamento", "Torre A - 0203", "Residente", "Ana Pérez", "3001234567", "ana@correo.com", "Sí", "Sí"],
            ["Apartamento", "torre a-0203", "Residente", "Luis Gómez", 3109998877, "", "No", ""],
            ["Oficina", "Oficina 005", "Empleado", "Carla Ruiz", "+57 601 555 0000", "", "", ""]);

        var (filas, errores) = ImportadorDirectorio.Leer(path);
        Assert.Empty(errores);
        Assert.Equal(3, filas.Count);

        var preview = _imp.VistaPrevia(filas);
        Assert.Equal(2, preview.DestinosNuevos.Count);
        Assert.Equal(3, preview.ContactosNuevos.Count);
        Assert.Empty(_dir.ListarDestinos()); // la vista previa no guarda

        var result = _imp.Aplicar(filas);
        Assert.Empty(result.Errores);
        Assert.Equal(2, _dir.ListarDestinos().Count);
        var contactos = _dir.ListarContactos();
        Assert.Equal(3, contactos.Count);
        Assert.Equal("3109998877", contactos.Single(c => c.FullName == "Luis Gómez").Phone);
    }

    [Fact]
    public void Segunda_carga_actualiza_y_no_borra()
    {
        _imp.Aplicar(ImportadorDirectorio.Leer(Excel(
            ["Apartamento", "101", "Residente", "Ana Pérez", "3001234567", "", "No", "No"],
            ["Apartamento", "102", "Residente", "Luis Gómez", "3109998877", "", "No", "No"])).Filas);

        var (filas, _) = ImportadorDirectorio.Leer(Excel(
            ["Apartamento", "101", "Residente", "ANA PEREZ", "3001234567", "", "Sí", "No"],
            ["Apartamento", "103", "Residente", "Marta Díaz", "3201112233", "", "No", "No"]));
        var preview = _imp.VistaPrevia(filas);
        Assert.Single(preview.ContactosActualizados);
        Assert.Single(preview.ContactosNuevos);
        Assert.Single(preview.DestinosNuevos);

        _imp.Aplicar(filas);
        var contactos = _dir.ListarContactos();
        Assert.Equal(3, contactos.Count); // Luis sigue
        var ana = contactos.Single(c => c.FullName == "Ana Pérez"); // conserva el nombre original
        Assert.True(ana.WhatsAppOptIn);

        var otraVez = _imp.VistaPrevia(filas);
        Assert.False(otraVez.TieneCambios);
        Assert.Equal(2, otraVez.SinCambios);
    }

    [Fact]
    public void Reporta_errores_por_fila()
    {
        var (filas, errores) = ImportadorDirectorio.Leer(Excel(
            ["Apartamento", "101", "Residente", "Ana Pérez", "3001234567", "", "No", "No"],
            ["Casa", "102", "Residente", "Luis Gómez", "3109998877", "", "No", "No"],
            ["Apartamento", "103", "Residente", "Marta Díaz", "3201112233", "", "Sí", "Sí"],
            ["Apartamento", "104", "Residente", "Pedro", "=1+1", "", "No", "No"]));

        Assert.Single(filas);
        Assert.Equal([3, 4, 5], errores.Select(e => e.Fila));
        Assert.Contains("Tipo de lugar", errores[0].Mensaje);
        Assert.Contains("correo", errores[1].Mensaje);
        Assert.Contains("fórmulas", errores[2].Mensaje);
    }

    [Fact]
    public void Detecta_persona_repetida_en_el_archivo()
    {
        var (filas, _) = ImportadorDirectorio.Leer(Excel(
            ["Apartamento", "101", "Residente", "Ana Pérez", "3001234567", "", "No", "No"],
            ["Apartamento", "101", "Residente", "ana perez", "3001234568", "", "No", "No"]));
        var result = _imp.Aplicar(filas);
        Assert.Single(result.Errores);
        Assert.Empty(_dir.ListarContactos()); // todo o nada
    }

    [Fact]
    public void Rechaza_encabezados_cambiados()
    {
        var path = Excel(["Apartamento", "101", "Residente", "Ana Pérez", "3001234567", "", "No", "No"]);
        using (var wb = new XLWorkbook(path))
        {
            wb.Worksheet(PlantillaDirectorio.Hoja).Cell(1, 4).Value = "Nombre";
            wb.Save();
        }
        var ex = Assert.Throws<ValidationException>(() => ImportadorDirectorio.Leer(path));
        Assert.Contains("columna 4", ex.Message);
    }
}
