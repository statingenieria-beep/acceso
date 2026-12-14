using ClosedXML.Excel;
using Microsoft.Data.Sqlite;
using StatPorteria.Core.Common;
using StatPorteria.Core.Datos;
using StatPorteria.Core.Directorio;
using StatPorteria.Core.Usuarios;
using StatPorteria.Core.Visitas;

namespace StatPorteria.Core.Reportes;

/// <summary>
/// Reporte mensual en Excel con dos hojas: Visitantes y Correspondencia.
/// Incluye visitas con ingreso o salida en el mes, y envíos con recepción, aviso o entrega en el mes
/// (hora local del PC). Los datos de cierre se muestran tal como estaban al final del mes.
/// </summary>
public sealed class ReporteMensual
{
    private readonly List<object?[]> _visitas = [];
    private readonly List<object?[]> _envios = [];

    public int Anio { get; }
    public int Mes { get; }
    public int Visitas => _visitas.Count;
    public int Envios => _envios.Count;

    private ReporteMensual(int anio, int mes)
    {
        Anio = anio;
        Mes = mes;
    }

    /// <summary>Solo un administrador puede generar (descargar) reportes.</summary>
    public static ReporteMensual Generar(BaseDeDatos db, Usuario usuario, int anio, int mes, bool incluirPruebas)
    {
        usuario.ExigirAdministrador();
        if (mes is < 1 or > 12 || anio is < 2000 or > 2100)
            throw new ValidationException("Elige un mes válido.");

        var r = new ReporteMensual(anio, mes);
        var inicioLocal = new DateTime(anio, mes, 1, 0, 0, 0, DateTimeKind.Local);
        var finLocal = inicioLocal.AddMonths(1);
        var desde = inicioLocal.ToUniversalTime().ToString("O");
        var hasta = finLocal.ToUniversalTime().ToString("O");
        var pruebas = incluirPruebas ? 1 : 0;

        using var c = db.Abrir();
        using (var cmd = Sql.Command(c, null,
            """
            SELECT v.id, v.given_names, v.family_names, v.doc_mask, p.kind, p.label, ct.full_name, v.authorized_by,
                   v.plate, v.entered_at, v.exited_at, v.is_test, ue.username, us.username
            FROM visits v
            JOIN places p ON p.id = v.place_id
            LEFT JOIN contacts ct ON ct.id = v.contact_id
            LEFT JOIN users ue ON ue.id = v.created_by
            LEFT JOIN users us ON us.id = v.exited_by
            WHERE (v.is_test = 0 OR $t = 1)
              AND ((v.entered_at >= $a AND v.entered_at < $b) OR (v.exited_at >= $a AND v.exited_at < $b))
            ORDER BY v.entered_at, v.id
            """, ("$a", desde), ("$b", hasta), ("$t", pruebas)))
        using (var rd = cmd.ExecuteReader())
        {
            while (rd.Read())
            {
                var ingreso = AlCorte(rd.GetString(9), finLocal);
                var salida = rd.IsDBNull(10) ? null : AlCorte(rd.GetString(10), finLocal);
                r._visitas.Add(
                [
                    rd.GetInt64(0),
                    (rd.GetString(1) + " " + rd.GetString(2)).Trim(),
                    rd.NullableString(3) ?? "",
                    $"{(PlaceKind)rd.GetInt32(4)} {rd.GetString(5)}",
                    rd.NullableString(6),
                    rd.GetString(7),
                    rd.NullableString(8),
                    ingreso,
                    salida,
                    salida is null ? "Dentro" : "Salió",
                    rd.NullableString(12),
                    salida is null ? null : rd.NullableString(13),
                    rd.GetBoolean(11) ? "Prueba" : "Operación",
                ]);
            }
        }

        using (var cmd = Sql.Command(c, null,
            """
            SELECT e.id, p.kind, p.label, e.addressee, e.sender, e.description, e.guide, e.received_at,
                   (SELECT n.notified_at FROM parcel_notices n WHERE n.parcel_id = e.id AND n.notified_at < $b ORDER BY n.id DESC LIMIT 1),
                   (SELECT n.channel     FROM parcel_notices n WHERE n.parcel_id = e.id AND n.notified_at < $b ORDER BY n.id DESC LIMIT 1),
                   e.delivered_at, e.delivered_to, e.is_test, ur.username, ud.username
            FROM parcels e
            JOIN places p ON p.id = e.place_id
            LEFT JOIN users ur ON ur.id = e.received_by
            LEFT JOIN users ud ON ud.id = e.delivered_by
            WHERE (e.is_test = 0 OR $t = 1)
              AND ((e.received_at >= $a AND e.received_at < $b)
                   OR (e.delivered_at >= $a AND e.delivered_at < $b)
                   OR EXISTS (SELECT 1 FROM parcel_notices n WHERE n.parcel_id = e.id AND n.notified_at >= $a AND n.notified_at < $b))
            ORDER BY e.received_at, e.id
            """, ("$a", desde), ("$b", hasta), ("$t", pruebas)))
        using (var rd = cmd.ExecuteReader())
        {
            while (rd.Read())
            {
                var aviso = rd.IsDBNull(8) ? null : AlCorte(rd.GetString(8), finLocal);
                var entrega = rd.IsDBNull(10) ? null : AlCorte(rd.GetString(10), finLocal);
                r._envios.Add(
                [
                    rd.GetInt64(0),
                    $"{(PlaceKind)rd.GetInt32(1)} {rd.GetString(2)}",
                    rd.GetString(3),
                    rd.NullableString(4),
                    rd.GetString(5),
                    rd.NullableString(6),
                    AlCorte(rd.GetString(7), finLocal),
                    aviso,
                    aviso is null ? null : rd.GetString(9),
                    entrega,
                    entrega is null ? null : rd.NullableString(11),
                    entrega is null ? "Pendiente" : "Entregado",
                    rd.NullableString(13),
                    entrega is null ? null : rd.NullableString(14),
                    rd.GetBoolean(12) ? "Prueba" : "Operación",
                ]);
            }
        }
        UsuariosService.Auditar(c, null, usuario.Id, "Reporte mensual generado",
            $"{anio:0000}-{mes:00}{(incluirPruebas ? " con pruebas" : "")}");
        return r;
    }

    private static DateTime? AlCorte(string utcIso, DateTime finLocal)
    {
        var local = Sql.Utc(utcIso).ToLocalTime();
        return local < finLocal ? local : null;
    }

    public string NombreSugerido => $"STAT-Porteria-{Anio:0000}-{Mes:00}.xlsx";

    public void Guardar(string path)
    {
        if (!string.Equals(Path.GetExtension(path), ".xlsx", StringComparison.OrdinalIgnoreCase))
            throw new ValidationException("Guarda el reporte con la extensión .xlsx.");

        using var wb = new XLWorkbook();
        Hoja(wb, "Visitantes",
            ["N.º visita", "Visitante", "Cédula enmascarada", "Destino", "Persona visitada", "Autorizó", "Placa",
             "Ingreso", "Salida", "Estado al corte", "Usuario ingreso", "Usuario salida", "Clase de registro"],
            [12, 32, 22, 26, 28, 28, 14, 18, 18, 16, 18, 18, 18], _visitas);
        Hoja(wb, "Correspondencia",
            ["N.º envío", "Destino", "Destinatario", "Remitente", "Descripción", "Guía", "Recepción", "Último aviso",
             "Canal de aviso", "Entrega", "Recibió", "Estado al corte", "Usuario recepción", "Usuario entrega",
             "Clase de registro"],
            [12, 26, 28, 24, 34, 20, 18, 18, 15, 18, 28, 16, 18, 18, 18], _envios);

        // Se guarda primero en un archivo temporal para no dejar un Excel a medias.
        var full = Path.GetFullPath(path);
        var temp = Path.Combine(Path.GetDirectoryName(full)!, ".stat-excel-" + Guid.NewGuid().ToString("N") + ".tmp.xlsx");
        try
        {
            wb.SaveAs(temp);
            File.Move(temp, full, overwrite: true);
        }
        catch (IOException)
        {
            throw new ValidationException("No se pudo guardar el reporte. Si está abierto en Excel, ciérralo y vuelve a intentar.");
        }
        catch (UnauthorizedAccessException)
        {
            throw new ValidationException("No hay permiso para guardar en esa carpeta. Elige otra ubicación.");
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private static void Hoja(XLWorkbook wb, string nombre, string[] encabezados, int[] anchos, List<object?[]> filas)
    {
        var ws = wb.AddWorksheet(nombre);
        for (var i = 0; i < encabezados.Length; i++)
        {
            var cell = ws.Cell(1, i + 1);
            cell.Value = encabezados[i];
            cell.Style.Font.Bold = true;
            cell.Style.Font.FontColor = XLColor.White;
            cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#163C65");
            ws.Column(i + 1).Width = anchos[i];
        }

        for (var r = 0; r < filas.Count; r++)
        {
            for (var col = 0; col < filas[r].Length; col++)
            {
                var cell = ws.Cell(r + 2, col + 1);
                switch (filas[r][col])
                {
                    case null: break;
                    case long n: cell.Value = n; break;
                    case DateTime d:
                        cell.Value = d;
                        cell.Style.NumberFormat.Format = "dd/mm/yyyy hh:mm";
                        break;
                    // Todo texto se guarda como texto: no se interpreta como fórmula ni pierde ceros iniciales.
                    case string s: cell.SetValue(s); cell.Style.NumberFormat.Format = "@"; break;
                }
            }
        }

        ws.SheetView.FreezeRows(1);
        if (filas.Count > 0) ws.Range(1, 1, filas.Count + 1, encabezados.Length).SetAutoFilter();
    }
}
