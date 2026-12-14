using StatPorteria.Core.Datos;
using StatPorteria.Core.Respaldo;
using StatPorteria.Core.Usuarios;

namespace StatPorteria.App;

internal sealed class MainForm : Form
{
    private readonly BaseDeDatos _db;

    /// <summary>true cuando el usuario pidió cerrar sesión (volver a la pantalla de entrada).</summary>
    public bool CerrarSesion { get; private set; }

    public MainForm(BaseDeDatos db, UsuariosService usuarios, Usuario usuario)
    {
        _db = db;
        Text = "STAT Portería";
        Font = Ui.Base;
        MinimumSize = new Size(1000, 640);
        Size = new Size(1200, 760);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.White;

        var header = new Panel { Dock = DockStyle.Top, Height = 64, BackColor = Ui.Navy, Padding = new Padding(20, 0, 20, 0) };
        header.Controls.Add(new Label
        {
            Text = "STAT Portería",
            Font = Ui.Title,
            ForeColor = Color.White,
            AutoSize = true,
            Location = new Point(20, 8),
        });
        header.Controls.Add(new Label
        {
            Text = "Control de visitantes y correspondencia",
            ForeColor = Color.FromArgb(0xC8, 0xD6, 0xE5),
            AutoSize = true,
            Location = new Point(22, 38),
        });

        var contadores = new Label
        {
            AutoSize = true,
            Font = Ui.Bold,
            ForeColor = Color.White,
        };
        header.Controls.Add(contadores);

        var sesion = new FlowLayoutPanel { AutoSize = true, WrapContents = false, BackColor = Ui.Navy };
        sesion.Controls.Add(new Label
        {
            Text = $"{usuario.Nombre} · {(usuario.EsAdministrador ? "Administrador" : "Vigilante")}",
            AutoSize = true, ForeColor = Color.White, Margin = new Padding(0, 0, 12, 0),
        });
        LinkLabel Enlace(string texto, Action accion)
        {
            var l = new LinkLabel
            {
                Text = texto, AutoSize = true, LinkColor = Color.FromArgb(0xC8, 0xD6, 0xE5),
                ActiveLinkColor = Color.White, Margin = new Padding(0, 0, 12, 0),
            };
            l.LinkClicked += (_, _) => accion();
            return l;
        }
        sesion.Controls.Add(Enlace("Cambiar mi contraseña", () =>
        {
            using var dlg = new CambiarContrasenaDialog(usuarios, usuario, obligatorio: false);
            dlg.ShowDialog(this);
        }));
        sesion.Controls.Add(Enlace("Cerrar sesión", () =>
        {
            usuarios.Auditar(usuario, "Cierre de sesión");
            CerrarSesion = true;
            Close();
        }));
        header.Controls.Add(sesion);

        void Ubicar()
        {
            sesion.Location = new Point(header.Width - sesion.Width - 12, 8);
            contadores.Location = new Point(header.Width - contadores.Width - 24, 36);
        }
        sesion.Resize += (_, _) => Ubicar();
        header.Resize += (_, _) => Ubicar();

        var tabs = new TabControl { Dock = DockStyle.Fill, Padding = new Point(16, 6) };
        var visitantesPage = new VisitantesPage(db, usuario) { Dock = DockStyle.Fill };
        var correspondenciaPage = new CorrespondenciaPage(db, usuario) { Dock = DockStyle.Fill };
        void Contar()
        {
            contadores.Text = $"VISITANTES DENTRO: {visitantesPage.ContarDentro()}     " +
                              $"ENTREGAS PENDIENTES: {correspondenciaPage.ContarPendientes()}";
            Ubicar();
        }
        visitantesPage.Cambio += (_, _) => Contar();
        correspondenciaPage.Cambio += (_, _) => Contar();
        Load += (_, _) => Contar();

        var visitantes = new TabPage("Visitantes");
        visitantes.Controls.Add(visitantesPage);
        tabs.TabPages.Add(visitantes);
        var correspondencia = new TabPage("Correspondencia");
        correspondencia.Controls.Add(correspondenciaPage);
        tabs.TabPages.Add(correspondencia);
        // El vigilante no ve el directorio, los reportes/copias ni los usuarios; el núcleo también lo impide.
        TabPage? reportes = null, usuariosTab = null;
        ReportesPage? reportesPage = null;
        UsuariosPage? usuariosPage = null;
        if (usuario.EsAdministrador)
        {
            var directorio = new TabPage("Directorio");
            directorio.Controls.Add(new DirectorioPage(db, usuario) { Dock = DockStyle.Fill });
            tabs.TabPages.Add(directorio);
            reportesPage = new ReportesPage(db, usuario, ObtenerClave) { Dock = DockStyle.Fill };
            reportes = new TabPage("Reportes y copias");
            reportes.Controls.Add(reportesPage);
            tabs.TabPages.Add(reportes);
            usuariosPage = new UsuariosPage(usuarios, usuario) { Dock = DockStyle.Fill };
            usuariosTab = new TabPage("Usuarios");
            usuariosTab.Controls.Add(usuariosPage);
            tabs.TabPages.Add(usuariosTab);
        }
        tabs.SelectedIndexChanged += (_, _) =>
        {
            if (tabs.SelectedTab == visitantes) visitantesPage.Refrescar();
            else if (tabs.SelectedTab == correspondencia) correspondenciaPage.Refrescar();
            else if (tabs.SelectedTab == reportes) reportesPage!.Refrescar();
            else if (tabs.SelectedTab == usuariosTab) usuariosPage!.Refrescar();
        };

        var status = new StatusStrip();
        status.Items.Add(new ToolStripStatusLabel("Modo local · Datos en " + db.Path));
        var estadoCopia = new ToolStripStatusLabel { Spring = true, TextAlign = ContentAlignment.MiddleRight };
        status.Items.Add(estadoCopia);

        // Copia automática del día, en segundo plano para no demorar el inicio.
        Shown += async (_, _) =>
        {
            var clave = ObtenerClave();
            if (clave is null) { estadoCopia.Text = "Copia automática no disponible en este PC."; return; }
            try
            {
                var creada = await Task.Run(() => new Respaldos(db, usuario).CopiaAutomaticaDiaria(clave));
                estadoCopia.Text = creada is null ? "Copia automática de hoy: lista." : "Copia automática de hoy creada.";
            }
            catch (Exception ex)
            {
                estadoCopia.Text = "No se pudo crear la copia automática: " + ex.Message;
            }
        };

        Controls.Add(tabs);
        Controls.Add(header);
        Controls.Add(status);
    }

    private byte[]? _clave;

    private byte[]? ObtenerClave()
    {
        if (_clave is not null) return _clave;
        try { _clave = ClaveLocal.Obtener(Path.GetDirectoryName(_db.Path)!); }
        catch (Exception) { _clave = null; }
        return _clave;
    }
}
