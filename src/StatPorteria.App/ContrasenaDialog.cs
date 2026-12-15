using StatPorteria.Core.Respaldo;

namespace StatPorteria.App;

/// <summary>Pide una contraseña; con confirmación al crear copias.</summary>
internal sealed class ContrasenaDialog : Form
{
    private readonly TextBox _clave = new() { Width = 300, UseSystemPasswordChar = true };
    private readonly TextBox _confirmar = new() { Width = 300, UseSystemPasswordChar = true };

    public string Contrasena => _clave.Text;

    public ContrasenaDialog(bool nueva)
    {
        Text = nueva ? "Contraseña de la copia" : "Contraseña de la copia";
        Font = Ui.Base;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(16);

        var layout = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
        if (nueva)
        {
            layout.Controls.Add(new Label
            {
                Text = $"Escribe una contraseña de al menos {Respaldos.MinContrasena} caracteres. Guárdala en un lugar seguro: " +
                       "sin ella la copia no se puede restaurar.",
                AutoSize = true, MaximumSize = new Size(300, 0), ForeColor = Color.DimGray,
            });
        }
        layout.Controls.Add(new Label { Text = "Contraseña", AutoSize = true, Margin = new Padding(0, 10, 0, 2) });
        layout.Controls.Add(_clave);
        if (nueva)
        {
            layout.Controls.Add(new Label { Text = "Repite la contraseña", AutoSize = true, Margin = new Padding(0, 10, 0, 2) });
            layout.Controls.Add(_confirmar);
        }

        var botones = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 14, 0, 0) };
        var aceptar = Ui.Button("Aceptar", (_, _) =>
        {
            if (nueva)
            {
                if (!Ui.Try(this, () => Respaldos.ValidarContrasena(_clave.Text))) return;
                if (_clave.Text != _confirmar.Text)
                {
                    MessageBox.Show(this, "Las contraseñas no coinciden.", "Contraseña", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
            }
            DialogResult = DialogResult.OK;
        }, primary: true);
        var cancelar = Ui.Button("Cancelar", (_, _) => DialogResult = DialogResult.Cancel);
        botones.Controls.Add(aceptar);
        botones.Controls.Add(cancelar);
        layout.Controls.Add(botones);
        AcceptButton = aceptar;
        CancelButton = cancelar;
        Controls.Add(layout);
        Ui.Escalar(this);
    }
}
