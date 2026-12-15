using StatPorteria.Core.Directorio;

namespace StatPorteria.App;

internal sealed class DestinoDialog : Form
{
    public DestinoDialog(DirectorioService service, Place? place)
    {
        Text = place is null ? "Nuevo destino" : "Editar destino";
        Font = Ui.Base;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(16);

        var tipo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 300 };
        tipo.Items.AddRange([PlaceKind.Apartamento, PlaceKind.Oficina]);
        tipo.SelectedItem = place?.Kind ?? PlaceKind.Apartamento;
        var nombre = new TextBox { Width = 300, MaxLength = Reglas.MaxLabel, Text = place?.Label ?? "" };

        var layout = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, Dock = DockStyle.Fill };
        layout.Controls.Add(new Label { Text = "Tipo de destino *", AutoSize = true });
        layout.Controls.Add(tipo);
        layout.Controls.Add(new Label { Text = "Identificación (ej. Torre 2 - 401) *", AutoSize = true, Margin = new Padding(0, 10, 0, 0) });
        layout.Controls.Add(nombre);

        var botones = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Fill, Margin = new Padding(0, 16, 0, 0) };
        var guardar = Ui.Button("Guardar", (_, _) =>
        {
            var editado = (place ?? new Place()) with { Kind = (PlaceKind)tipo.SelectedItem!, Label = nombre.Text };
            if (Ui.Try(this, () => service.GuardarDestino(editado))) DialogResult = DialogResult.OK;
        }, primary: true);
        var cancelar = Ui.Button("Cancelar", (_, _) => DialogResult = DialogResult.Cancel);
        botones.Controls.Add(cancelar);
        botones.Controls.Add(guardar);
        layout.Controls.Add(botones);

        AcceptButton = guardar;
        CancelButton = cancelar;
        Controls.Add(layout);
        Ui.Escalar(this);
    }
}
