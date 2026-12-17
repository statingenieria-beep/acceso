using StatPorteria.Core.Directorio;

namespace StatPorteria.App;

internal sealed class ContactoDialog : Form
{
    public ContactoDialog(DirectorioService service, IReadOnlyList<Place> destinos, Contact? contact)
    {
        Text = contact is null ? "Nuevo contacto" : "Editar contacto";
        Font = Ui.Base;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(16);

        var tipo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 340 };
        tipo.Items.AddRange([ContactKind.Residente, ContactKind.Empleado]);
        tipo.SelectedItem = contact?.Kind ?? ContactKind.Residente;

        var destino = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDown,
            AutoCompleteMode = AutoCompleteMode.SuggestAppend,
            AutoCompleteSource = AutoCompleteSource.ListItems,
            Width = 340,
            DisplayMember = nameof(Place.DisplayName),
        };
        destino.Items.AddRange(destinos.Cast<object>().ToArray());
        destino.SelectedItem = destinos.FirstOrDefault(p => p.Id == contact?.PlaceId);

        var nombre = new TextBox { Width = 340, MaxLength = Reglas.MaxName, Text = contact?.FullName ?? "" };
        var telefono = new TextBox { Width = 340, MaxLength = Reglas.MaxPhone, Text = contact?.Phone ?? "" };
        var correo = new TextBox { Width = 340, MaxLength = Reglas.MaxEmail, Text = contact?.Email ?? "" };
        var whatsapp = new CheckBox { Text = "Acepta avisos por WhatsApp", AutoSize = true, Checked = contact?.WhatsAppOptIn ?? false };
        var email = new CheckBox { Text = "Acepta avisos por correo", AutoSize = true, Checked = contact?.EmailOptIn ?? false };

        var layout = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, Dock = DockStyle.Fill };
        void Field(string label, Control control, bool first = false)
        {
            layout.Controls.Add(new Label { Text = label, AutoSize = true, Margin = new Padding(0, first ? 0 : 10, 0, 0) });
            layout.Controls.Add(control);
        }
        Field("Apartamento u oficina *", destino, first: true);
        Field("Tipo de contacto *", tipo);
        Field("Nombre completo *", nombre);
        Field("Teléfono *", telefono);
        Field("Correo (opcional)", correo);
        layout.Controls.Add(new Label
        {
            Text = "Marca solo los canales que la persona autorizó. Portería STAT no envía avisos automáticos.",
            AutoSize = true,
            MaximumSize = new Size(340, 0),
            ForeColor = Color.DimGray,
            Margin = new Padding(0, 12, 0, 4),
        });
        layout.Controls.Add(whatsapp);
        layout.Controls.Add(email);

        var botones = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Fill, Margin = new Padding(0, 16, 0, 0) };
        var guardar = Ui.Button("Guardar", (_, _) =>
        {
            if (destino.SelectedItem is not Place p)
            {
                MessageBox.Show(this, "Elige un apartamento u oficina de la lista.", "Destino requerido",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            var editado = (contact ?? new Contact()) with
            {
                PlaceId = p.Id,
                Kind = (ContactKind)tipo.SelectedItem!,
                FullName = nombre.Text,
                Phone = telefono.Text,
                Email = correo.Text,
                WhatsAppOptIn = whatsapp.Checked,
                EmailOptIn = email.Checked,
            };
            if (Ui.Try(this, () => service.GuardarContacto(editado))) DialogResult = DialogResult.OK;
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
