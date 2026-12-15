using StatPorteria.Core.Usuarios;

namespace StatPorteria.App;

/// <summary>Cada usuario cambia su contraseña. Es obligatorio cuando el administrador le asignó una temporal.</summary>
internal sealed class CambiarContrasenaDialog : Form
{
    public CambiarContrasenaDialog(UsuariosService usuarios, Usuario usuario, bool obligatorio)
    {
        Text = "Cambiar mi contraseña";
        Font = Ui.Base;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(16);

        var actual = new TextBox { Width = 300, MaxLength = 128, UseSystemPasswordChar = true };
        var nueva = new TextBox { Width = 300, MaxLength = 128, UseSystemPasswordChar = true };
        var repetir = new TextBox { Width = 300, MaxLength = 128, UseSystemPasswordChar = true };
        var minimo = usuario.EsAdministrador ? UsuariosService.MinContrasenaAdministrador : UsuariosService.MinContrasenaVigilante;

        var layout = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
        layout.Controls.Add(new Label
        {
            Text = (obligatorio
                       ? $"Hola, {usuario.Nombre}. Tu contraseña es temporal: crea una nueva que solo tú conozcas. "
                       : "") + $"Usa al menos {minimo} caracteres.",
            AutoSize = true, MaximumSize = new Size(300, 0), ForeColor = Color.DimGray,
        });
        layout.Controls.Add(Etiqueta(obligatorio ? "Contraseña temporal" : "Contraseña actual"));
        layout.Controls.Add(actual);
        layout.Controls.Add(Etiqueta("Nueva contraseña"));
        layout.Controls.Add(nueva);
        layout.Controls.Add(Etiqueta("Repite la nueva contraseña"));
        layout.Controls.Add(repetir);

        var botones = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 14, 0, 0) };
        var guardar = Ui.Button("Guardar", (_, _) =>
        {
            if (nueva.Text != repetir.Text)
            {
                MessageBox.Show(this, "Las contraseñas nuevas no coinciden.", "Contraseña", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (Ui.Try(this, () => usuarios.CambiarMiContrasena(usuario, actual.Text, nueva.Text)))
            {
                MessageBox.Show(this, "Contraseña cambiada.", "STAT Portería", MessageBoxButtons.OK, MessageBoxIcon.Information);
                DialogResult = DialogResult.OK;
            }
        }, primary: true);
        var cancelar = Ui.Button(obligatorio ? "Salir" : "Cancelar", (_, _) => DialogResult = DialogResult.Cancel);
        botones.Controls.Add(guardar);
        botones.Controls.Add(cancelar);
        layout.Controls.Add(botones);
        AcceptButton = guardar;
        CancelButton = cancelar;
        Controls.Add(layout);
        Ui.Escalar(this);
    }

    private static Label Etiqueta(string text) => new() { Text = text, AutoSize = true, Margin = new Padding(0, 10, 0, 2) };
}
