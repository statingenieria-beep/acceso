using ClosedXML.Excel;

namespace StatPorteria.Core.Excel;

/// <summary>Plantilla oficial para cargar el directorio desde Excel.</summary>
public static class PlantillaDirectorio
{
    public const string Hoja = "Directorio";

    public static readonly string[] Encabezados =
    [
        "Tipo de lugar",
        "Apartamento u oficina",
        "Tipo de persona",
        "Nombre completo",
        "Teléfono",
        "Correo",
        "Acepta WhatsApp",
        "Acepta correo",
    ];

    public static void Guardar(string path)
    {
        using var wb = Crear();
        wb.SaveAs(path);
    }

    /// <summary>La plantilla como archivo en memoria, para descargarla desde la web.</summary>
    public static byte[] Bytes()
    {
        using var wb = Crear();
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }

    private static XLWorkbook Crear()
    {
        var wb = new XLWorkbook();
        var ws = wb.AddWorksheet(Hoja);
        ws.SetTabColor(XLColor.FromHtml("#1767A0"));

        for (var i = 0; i < Encabezados.Length; i++)
        {
            var cell = ws.Cell(1, i + 1);
            cell.Value = Encabezados[i];
            cell.Style.Font.Bold = true;
            cell.Style.Font.FontColor = XLColor.White;
            cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#163C65");
            cell.Style.Alignment.WrapText = true;
        }
        ws.Row(1).Height = 30;
        ws.SheetView.FreezeRows(1);

        double[] widths = [15, 22, 16, 30, 18, 30, 16, 14];
        for (var i = 0; i < widths.Length; i++) ws.Column(i + 1).Width = widths[i];

        const int last = 5001;
        // Apartamento u oficina, teléfono y correo como texto para conservar ceros y el signo +.
        foreach (var col in new[] { 2, 5, 6 })
            ws.Range(2, col, last, col).Style.NumberFormat.Format = "@";

        AddList(ws.Range(2, 1, last, 1), "\"Apartamento,Oficina\"");
        AddList(ws.Range(2, 3, last, 3), "\"Residente,Empleado\"");
        AddList(ws.Range(2, 7, last, 7), "\"Sí,No\"");
        AddList(ws.Range(2, 8, last, 8), "\"Sí,No\"");

        var help = wb.AddWorksheet("Instrucciones");
        string[] lines =
        [
            "STAT PORTERÍA / DIRECTORIO EN EXCEL",
            "",
            "1. En la hoja Directorio completa una fila por persona desde la fila 2. No cambies los encabezados.",
            "2. Tipo de lugar: Apartamento u Oficina. Tipo de persona: Residente o Empleado.",
            "3. Escribe el nombre exacto del lugar, por ejemplo Torre A - 0203.",
            "4. Teléfono obligatorio. Para WhatsApp usa celular colombiano de 10 dígitos o número internacional con +.",
            "5. Acepta WhatsApp y Acepta correo: Sí solo si la persona autorizó recibir avisos por ese medio.",
            "   Si Acepta correo es Sí, el correo es obligatorio.",
            "6. No uses fórmulas. Guarda como .xlsx (máximo 5.000 personas por archivo).",
            "",
            "CÓMO SE ACTUALIZA EL DIRECTORIO",
            "Cada persona se identifica por lugar, tipo de persona y nombre completo.",
            "Si ya existe, se actualizan teléfono, correo y permisos. Si no existe, se agrega.",
            "Las personas que no estén en el Excel no se eliminan.",
            "Antes de aplicar, STAT Portería muestra un resumen para confirmar.",
        ];
        for (var i = 0; i < lines.Length; i++) help.Cell(i + 1, 1).Value = lines[i];
        help.Cell(1, 1).Style.Font.Bold = true;
        help.Cell(11, 1).Style.Font.Bold = true;
        help.Column(1).Width = 110;

        ws.SetTabActive();
        return wb;
    }

    private static void AddList(IXLRange range, string list)
    {
        var dv = range.CreateDataValidation();
        dv.List(list, true);
        dv.IgnoreBlanks = true;
    }
}
