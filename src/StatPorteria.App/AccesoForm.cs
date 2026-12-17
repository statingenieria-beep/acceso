using StatPorteria.Core.Usuarios;

namespace StatPorteria.App;

/// <summary>
/// Pantalla de entrada. En el primer uso pide crear el administrador; después pide usuario y contraseña.
/// </summary>
internal sealed class AccesoForm : Form
{
    private readonly UsuariosService _usuarios;
    private readonly bool _primerUso;
    private readonly TextBox _usuario = new() { Width = 320, MaxLength = 30 };
    private readonly TextBox _nombre = new() { Width = 320, MaxLength = 80 };
    private readonly TextBox _clave = new() { Width = 320, MaxLength = 128, UseSystemPasswordChar = true };
    private readonly TextBox _repetir = new() { Width = 320, MaxLength = 128, UseSystemPasswordChar = true };

    public Usuario? Usuario { get; private set; }

    public AccesoForm(UsuariosService usuarios)
    {
        _usuarios = usuarios;
        _primerUso = !usuarios.HayUsuarios();

        Text = _primerUso ? "Portería STAT · Crear administrador" : "Portería STAT · Iniciar sesión";
        Icon = Ui.IconoApp;
        Font = Ui.Base;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        BackColor = Color.White;

        var header = new Panel { Dock = DockStyle.Top, Height = 118, BackColor = Ui.Navy };
        header.Controls.Add(new PictureBox
        {
            Image = Ui.Marca("menu-icono.png"), SizeMode = PictureBoxSizeMode.Zoom, Size = new Size(58, 58), Location = new Point(18, 14), BackColor = Ui.Navy,
        });
        header.Controls.Add(new PictureBox
        {
            Image = Ui.Marca("acceso-nombre.png"), SizeMode = PictureBoxSizeMode.Zoom, Size = new Size(168, 54), Location = new Point(86, 12), BackColor = Ui.Navy,
        });
        header.Controls.Add(new Label
        {
            Text = _primerUso ? "Primer uso: crea la cuenta del administrador" : "Control de visitantes y correspondencia",
            ForeColor = Color.FromArgb(0xC8, 0xD6, 0xE5), AutoSize = true, Location = new Point(22, 86),
        });

        var layout = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false,
            Padding = new Padding(24, 16, 24, 20), Dock = DockStyle.Fill,
        };
        if (_primerUso)
        {
            layout.Controls.Add(Nota(
                "El administrador puede hacer todo: crear usuarios para los vigilantes, editar el directorio, " +
                "descargar reportes y manejar las copias de seguridad. Guarda bien esta contraseña."));
            layout.Controls.Add(Etiqueta("Nombre completo"));
            layout.Controls.Add(_nombre);
        }
        layout.Controls.Add(Etiqueta("Usuario"));
        if (_primerUso) _usuario.PlaceholderText = "Ej. admin o daniel.perez";
        layout.Controls.Add(_usuario);
        layout.Controls.Add(Etiqueta("Contraseña"));
        if (_primerUso) _clave.PlaceholderText = $"Mínimo {UsuariosService.MinContrasenaAdministrador} caracteres";
        layout.Controls.Add(_clave);
        if (_primerUso)
        {
            layout.Controls.Add(Etiqueta("Repite la contraseña"));
            layout.Controls.Add(_repetir);
        }

        var botones = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 16, 0, 0) };
        var entrar = Ui.Button(_primerUso ? "Crear administrador y entrar" : "Entrar", (_, _) => Entrar(), primary: true);
        var salir = Ui.Button("Salir", (_, _) => DialogResult = DialogResult.Cancel);
        botones.Controls.Add(entrar);
        botones.Controls.Add(salir);
        layout.Controls.Add(botones);

        AcceptButton = entrar;
        CancelButton = salir;
        Controls.Add(layout);
        Controls.Add(header);
        Shown += (_, _) => (_primerUso ? _nombre : _usuario).Focus();
        Ui.Escalar(this);
    }

    private static Label Etiqueta(string text) => new() { Text = text, AutoSize = true, Margin = new Padding(0, 10, 0, 2) };

    private static Label Nota(string text) =>
        new() { Text = text, AutoSize = true, MaximumSize = new Size(320, 0), ForeColor = Color.DimGray, Margin = new Padding(0, 0, 0, 4) };

    private void Entrar()
    {
        if (_primerUso && _clave.Text != _repetir.Text)
        {
            MessageBox.Show(this, "Las contraseñas no coinciden.", "Contraseña", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        UseWaitCursor = true;
        Application.DoEvents();
        try
        {
            var ok = Ui.Try(this, () => Usuario = _primerUso
                ? _usuarios.CrearPrimerAdministrador(_usuario.Text, _nombre.Text, _clave.Text)
                : _usuarios.IniciarSesion(_usuario.Text, _clave.Text));
            if (ok)
            {
                DialogResult = DialogResult.OK;
                return;
            }
            _clave.Clear();
            _repetir.Clear();
            _clave.Focus();
        }
        finally { UseWaitCursor = false; }
    }
}
