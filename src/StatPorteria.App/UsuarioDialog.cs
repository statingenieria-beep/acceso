using StatPorteria.Core.Usuarios;

namespace StatPorteria.App;

/// <summary>Crear un usuario (con contraseña temporal) o cambiar su nombre y rol.</summary>
internal sealed class UsuarioDialog : Form
{
    private sealed record OpcionRol(Rol Rol, string Texto)
    {
        public override string ToString() => Texto;
    }

    private static readonly OpcionRol[] Roles =
    [
        new(Rol.Vigilante, "Vigilante / portería: visitantes y correspondencia"),
        new(Rol.Administrador, "Administrador: todo, incluido directorio, reportes y usuarios"),
    ];

    public UsuarioDialog(UsuariosService usuarios, Usuario actor, CuentaUsuario? cuenta)
    {
        Text = cuenta is null ? "Nuevo usuario" : "Editar usuario";
        Font = Ui.Base;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(16);

        var nombre = new TextBox { Width = 380, MaxLength = 80, Text = cuenta?.Nombre ?? "" };
        var usuario = new TextBox { Width = 380, MaxLength = 30, Text = cuenta?.NombreUsuario ?? "", ReadOnly = cuenta is not null, PlaceholderText = "Ej. jperez (sin espacios ni tildes)" };
        var rol = new ComboBox { Width = 380, DropDownStyle = ComboBoxStyle.DropDownList };
        rol.Items.AddRange(Roles);
        rol.SelectedItem = Roles.First(r => r.Rol == (cuenta?.Rol ?? Rol.Vigilante));
        var clave = new TextBox { Width = 380, MaxLength = 128, UseSystemPasswordChar = true };

        var layout = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
        layout.Controls.Add(Etiqueta("Nombre completo *", 0));
        layout.Controls.Add(nombre);
        layout.Controls.Add(Etiqueta("Usuario para entrar *"));
        layout.Controls.Add(usuario);
        layout.Controls.Add(Etiqueta("Rol *"));
        layout.Controls.Add(rol);
        if (cuenta is null)
        {
            layout.Controls.Add(Etiqueta("Contraseña temporal *"));
            layout.Controls.Add(clave);
            layout.Controls.Add(new Label
            {
                Text = "Entrégasela a la persona: al entrar por primera vez el programa le pedirá cambiarla.",
                AutoSize = true, MaximumSize = new Size(380, 0), ForeColor = Color.DimGray,
            });
        }

        var botones = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 14, 0, 0) };
        var guardar = Ui.Button("Guardar", (_, _) =>
        {
            var r = ((OpcionRol)rol.SelectedItem!).Rol;
            var ok = cuenta is null
                ? Ui.Try(this, () => usuarios.Crear(actor, usuario.Text, nombre.Text, r, clave.Text))
                : Ui.Try(this, () => usuarios.CambiarRolYNombre(actor, cuenta.Id, nombre.Text, r));
            if (ok) DialogResult = DialogResult.OK;
        }, primary: true);
        var cancelar = Ui.Button("Cancelar", (_, _) => DialogResult = DialogResult.Cancel);
        botones.Controls.Add(guardar);
        botones.Controls.Add(cancelar);
        layout.Controls.Add(botones);
        AcceptButton = guardar;
        CancelButton = cancelar;
        Controls.Add(layout);
        Ui.Escalar(this);
    }

    private static Label Etiqueta(string text, int top = 10) => new() { Text = text, AutoSize = true, Margin = new Padding(0, top, 0, 2) };
}
