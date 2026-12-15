using StatPorteria.Core.Excel;

namespace StatPorteria.App;

/// <summary>Vista previa de la importación: el usuario confirma antes de cambiar el directorio.</summary>
internal sealed class ImportacionDialog : Form
{
    public ImportacionDialog(ResumenImportacion r)
    {
        Text = "Vista previa de la importación";
        Font = Ui.Base;
        StartPosition = FormStartPosition.CenterParent;
        Size = new Size(640, 520);
        MinimizeBox = false;
        Padding = new Padding(16);

        var resumen = new Label
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            Text = $"Destinos nuevos: {r.DestinosNuevos.Count}\n" +
                   $"Contactos nuevos: {r.ContactosNuevos.Count}\n" +
                   $"Contactos actualizados: {r.ContactosActualizados.Count}\n" +
                   $"Filas sin cambios: {r.SinCambios}\n\n" +
                   "No se eliminará ningún registro.",
        };

        var detalle = new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            BackColor = Color.White,
        };
        var lineas = new List<string>();
        if (r.Errores.Count > 0)
        {
            lineas.Add($"Corrige estos {r.Errores.Count} errores en el Excel y vuelve a importar:");
            lineas.AddRange(r.Errores.Select(e => "  • " + e));
            lineas.Add("");
        }
        if (r.DestinosNuevos.Count > 0)
        {
            lineas.Add("Destinos nuevos:");
            lineas.AddRange(r.DestinosNuevos.Select(d => "  + " + d));
            lineas.Add("");
        }
        if (r.ContactosNuevos.Count > 0)
        {
            lineas.Add("Contactos nuevos:");
            lineas.AddRange(r.ContactosNuevos.Select(c => $"  + {c.Nombre} ({c.TipoPersona}, {c.TipoLugar} {c.Lugar})"));
            lineas.Add("");
        }
        if (r.ContactosActualizados.Count > 0)
        {
            lineas.Add("Contactos que se actualizan:");
            lineas.AddRange(r.ContactosActualizados.Select(c => $"  ~ {c.Nombre} ({c.TipoLugar} {c.Lugar})"));
        }
        detalle.Text = string.Join(Environment.NewLine, lineas);

        var botones = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(0, 12, 0, 0) };
        var cancelar = Ui.Button("Cancelar", (_, _) => DialogResult = DialogResult.Cancel);
        var aplicar = Ui.Button("Aplicar cambios", (_, _) => DialogResult = DialogResult.OK, primary: true);
        aplicar.Enabled = r.Errores.Count == 0 && r.TieneCambios;
        botones.Controls.Add(cancelar);
        botones.Controls.Add(aplicar);

        if (r.Errores.Count == 0 && !r.TieneCambios)
            resumen.Text += "\n\nEl archivo no propone cambios en el directorio.";

        Controls.Add(detalle);
        Controls.Add(new Panel { Dock = DockStyle.Top, Height = 8 });
        Controls.Add(resumen);
        Controls.Add(botones);
        CancelButton = cancelar;
        Ui.Escalar(this);
    }
}
