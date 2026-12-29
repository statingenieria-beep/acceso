using StatPorteria.Core.Common;
using StatPorteria.Core.Sincronizacion;
using StatPorteria.Core.Usuarios;

namespace StatPorteria.App;

/// <summary>
/// Pantalla de entrada. En el primer uso pide crear el administrador; después pide usuario y contraseña.
/// </summary>
internal sealed class AccesoForm : Form
{
    private readonly UsuariosService _usuarios;
    private readonly SincronizacionService? _sync;
    private readonly bool _primerUso;
    private readonly System.Windows.Forms.Timer _relojSync = new() { Interval = 60_000 };
    private bool _entrando;
    private readonly TextBox _usuario = new() { Width = 320, MaxLength = 160 };
    private readonly TextBox _nombre = new() { Width = 320, MaxLength = 80 };
    private readonly TextBox _clave = new() { Width = 320, MaxLength = 128, UseSystemPasswordChar = true };
    private readonly TextBox _repetir = new() { Width = 320, MaxLength = 128, UseSystemPasswordChar = true };

    public Usuario? Usuario { get; private set; }

    public AccesoForm(UsuariosService usuarios, SincronizacionService? sync = null)
    {
        _usuarios = usuarios;
        _sync = sync;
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
        layout.Controls.Add(Etiqueta(_primerUso ? "Usuario" : "Usuario o correo de la cuenta"));
        if (_primerUso) _usuario.MaxLength = 30;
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
        var tutorial = new LinkLabel { Text = "Ver tutorial (2 min)", AutoSize = true, LinkColor = Ui.Blue, VisitedLinkColor = Ui.Blue, Margin = new Padding(0, 14, 0, 0) };
        tutorial.LinkClicked += (_, _) => Ui.VerTutorial(this);
        layout.Controls.Add(tutorial);

        AcceptButton = entrar;
        CancelButton = salir;
        Controls.Add(layout);
        Controls.Add(header);
        Shown += (_, _) =>
        {
            (_primerUso ? _nombre : _usuario).Focus();
            // Mientras espera, baja del servidor los usuarios creados o cambiados en la web (si el PC está activado).
            _ = Sincronizar();
            _relojSync.Tick += async (_, _) => await Sincronizar();
            _relojSync.Start();
        };
        FormClosed += (_, _) => _relojSync.Dispose();
        Ui.Escalar(this);
    }

    private static Label Etiqueta(string text) => new() { Text = text, AutoSize = true, Margin = new Padding(0, 10, 0, 2) };

    private static Label Nota(string text) =>
        new() { Text = text, AutoSize = true, MaximumSize = new Size(320, 0), ForeColor = Color.DimGray, Margin = new Padding(0, 0, 0, 4) };

    /// <summary>Sincroniza con el servidor sin bloquear la pantalla; los errores se ignoran (se reintenta luego).</summary>
    private async Task Sincronizar()
    {
        if (_sync is null || !_sync.Activado || _primerUso) return;
        try
        {
            if (_sync.ObtenerEstado().Url is not { } url) return;
            var servidor = ServidorHttp.Para(url);
            await Task.Run(() => _sync.SincronizarAsync(servidor));
        }
        catch (Exception) { /* sin conexión: se entra con lo que ya hay en el PC */ }
    }

    private async void Entrar()
    {
        if (_entrando) return;
        if (_primerUso && _clave.Text != _repetir.Text)
        {
            MessageBox.Show(this, "Las contraseñas no coinciden.", "Contraseña", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        _entrando = true;
        UseWaitCursor = true;
        Enabled = false;
        try
        {
            var usuario = _usuario.Text;
            var clave = _clave.Text;
            var activado = !_primerUso && _sync is { Activado: true };
            // Un usuario que aún no está en este PC (creado en la web hace poco): primero se baja del servidor.
            if (activado && !_usuarios.Existe(usuario)) await Sincronizar();

            Exception? error = null;
            try
            {
                Usuario = _primerUso
                    ? _usuarios.CrearPrimerAdministrador(usuario, _nombre.Text, clave)
                    : _usuarios.IniciarSesion(usuario, clave);
            }
            catch (Exception ex) { error = ex; }

            // El dueño de la cuenta entra con el correo y la clave de la web (el servidor los confirma).
            if (Usuario is null && activado && UsuariosService.EsCorreo(usuario))
            {
                try
                {
                    var servidor = ServidorHttp.Para(_sync!.ObtenerEstado().Url!);
                    Usuario = await _sync.EntrarConCuentaAsync(servidor, usuario, clave);
                    error = null;
                }
                catch (Exception ex) { error = ex; }
            }

            if (Usuario is not null)
            {
                DialogResult = DialogResult.OK;
                return;
            }
            Enabled = true;
            UseWaitCursor = false;
            if (error is ValidationException)
                MessageBox.Show(this, error.Message, "Revisa los datos", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            else if (error is not null)
                MessageBox.Show(this, "No se completó la operación.\n\n" + error.Message, "Portería STAT", MessageBoxButtons.OK, MessageBoxIcon.Error);
            _clave.Clear();
            _repetir.Clear();
            _clave.Focus();
        }
        finally
        {
            _entrando = false;
            if (!IsDisposed) { Enabled = true; UseWaitCursor = false; }
        }
    }
}
