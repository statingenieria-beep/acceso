using StatPorteria.Core.Licencias;
using StatPorteria.Core.Datos;
using StatPorteria.Core.Respaldo;
using StatPorteria.Core.Sincronizacion;
using StatPorteria.Core.Usuarios;

namespace StatPorteria.App;

/// <summary>Ventana principal: menú lateral a la izquierda y la pantalla elegida a la derecha.</summary>
internal sealed class MainForm : Form
{
    private readonly BaseDeDatos _db;
    private readonly SincronizacionService _sync;
    private readonly ToolStripStatusLabel _estadoNube = new() { ForeColor = Ui.Gris };

    // Aviso de licencia arriba del contenido (prueba, por vencer, gracia o modo consulta).
    private readonly Label _avisoLicencia = new()
    {
        Dock = DockStyle.Top, Height = 46, Visible = false, AutoEllipsis = true,
        TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(16, 0, 16, 0),
    };
    // Cada 15 segundos: lo que entra por una portería aparece pronto en las demás.
    private readonly System.Windows.Forms.Timer _relojSync = new() { Interval = 15_000 };
    private (string Url, IServidorRemoto Servidor)? _remoto;
    // Actualización automática: versión nueva ya descargada y verificada, lista para instalar.
    private readonly ToolStripButton _botonActualizar = new() { Visible = false, ForeColor = Color.White, BackColor = Color.FromArgb(0x15, 0x80, 0x3D) };
    private (string Version, string Instalador)? _actualizacion;
    private DateTime _ultimaRevision = DateTime.MinValue;
    private bool _revisando;
    private readonly Panel _contenido = new() { Dock = DockStyle.Fill, BackColor = Ui.Fondo };
    private readonly Panel _opciones = new() { Dock = DockStyle.Fill, BackColor = Ui.Navy };
    private readonly List<(OpcionMenu Opcion, Control Pagina, Action Refrescar)> _paginas = [];

    /// <summary>true cuando el usuario pidió cerrar sesión (volver a la pantalla de entrada).</summary>
    public bool CerrarSesion { get; private set; }

    public MainForm(BaseDeDatos db, UsuariosService usuarios, Usuario usuario, SincronizacionService? sync = null)
    {
        _db = db;
        _sync = sync ?? new SincronizacionService(db); // la misma instancia del inicio de sesión: nunca dos sincronizaciones a la vez
        Text = "Portería STAT";
        Icon = Ui.IconoApp;
        Font = Ui.Base;
        MinimumSize = new Size(1100, 680);
        Size = new Size(1366, 800);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Ui.Fondo;
        KeyPreview = true;

        // ---------- Pantallas ----------
        var inicio = new InicioPage(db, usuario) { Dock = DockStyle.Fill };
        var visitantes = new VisitantesPage(db, usuario) { Dock = DockStyle.Fill };
        var correspondencia = new CorrespondenciaPage(db, usuario) { Dock = DockStyle.Fill };

        // Glifos de Segoe MDL2 Assets.
        var opInicio = Agregar("", "Inicio", inicio, inicio.Refrescar);
        var opVisitantes = Agregar("", "Visitantes", visitantes, visitantes.Refrescar);
        var opCorrespondencia = Agregar("", "Correspondencia", correspondencia, correspondencia.Refrescar);
        // El vigilante no ve el directorio, los reportes/copias ni los usuarios; el núcleo también lo impide.
        if (usuario.EsAdministrador)
        {
            var directorio = new DirectorioPage(db, usuario) { Dock = DockStyle.Fill };
            Agregar("", "Directorio", directorio, directorio.Refrescar);
            var reportes = new ReportesPage(db, usuario, ObtenerClave) { Dock = DockStyle.Fill };
            Agregar("", "Reportes y copias", reportes, reportes.Refrescar);
            var cuentas = new UsuariosPage(usuarios, usuario) { Dock = DockStyle.Fill };
            Agregar("", "Usuarios", cuentas, cuentas.Refrescar);
            var servidor = new ServidorPage(_sync, db, usuario, SincronizarAhora, ObtenerClave, BuscarActualizacionAhora) { Dock = DockStyle.Fill };
            Agregar("", "Servidor y nube", servidor, servidor.Refrescar);
        }

        inicio.NuevoIngreso += cedula => { Mostrar(opVisitantes); visitantes.NuevoIngreso(cedula); };
        inicio.NuevaRecepcion += () => { Mostrar(opCorrespondencia); correspondencia.NuevaRecepcion(); };

        // ---------- Menú lateral ----------
        var menu = new Panel { Dock = DockStyle.Left, Width = 236, BackColor = Ui.Navy, Padding = new Padding(14, 12, 14, 16) };

        // Botón para recoger o desplegar el menú (recogido: solo íconos, con el nombre al pasar el mouse).
        var alternar = new OpcionMenu("\uE700", "Recoger menú");

        var marca = new Panel { Dock = DockStyle.Top, Height = 58, BackColor = Ui.Navy };
        // Marca: ícono propio (órbita y puerta) y "PORTERÍA · un producto de STAT". Imágenes a 2x para pantallas con escala.
        var logo = new PictureBox
        {
            Image = Ui.Marca("menu-icono.png"), SizeMode = PictureBoxSizeMode.Zoom, Size = new Size(42, 42), Location = new Point(2, 2),
            BackColor = Ui.Navy,
        };
        var nombreApp = new PictureBox
        {
            Image = Ui.Marca("menu-nombre.png"), SizeMode = PictureBoxSizeMode.Zoom, Size = new Size(130, 41), Location = new Point(50, 4),
            BackColor = Ui.Navy,
        };
        marca.Controls.Add(logo);
        marca.Controls.Add(nombreApp);

        var pie = new Panel { Dock = DockStyle.Bottom, Height = 158, BackColor = Ui.Navy, Padding = new Padding(6, 12, 0, 0) };
        pie.Paint += (_, e) =>
        {
            using var pen = new Pen(Color.FromArgb(0x24, 0x39, 0x5E));
            e.Graphics.DrawLine(pen, 0, 0, pie.Width, 0);
        };
        void CambiarClave()
        {
            using var dlg = new CambiarContrasenaDialog(usuarios, usuario, obligatorio: false);
            dlg.ShowDialog(this);
        }
        void Salir()
        {
            usuarios.Auditar(usuario, "Cierre de sesión");
            CerrarSesion = true;
            Close();
        }
        var rol = usuario.EsAdministrador ? "Administrador" : "Vigilante / portería";
        var datos = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, BackColor = Ui.Navy };
        datos.Controls.Add(new Label { Text = usuario.Nombre, AutoSize = true, MaximumSize = new Size(200, 0), Font = Ui.Bold, ForeColor = Color.White, Margin = Padding.Empty });
        datos.Controls.Add(new Label { Text = rol, AutoSize = true, Font = Ui.Pequena, ForeColor = Ui.MenuTexto, Margin = new Padding(0, 2, 0, 8) });
        datos.Controls.Add(Enlace("Ver tutorial", () => Ui.VerTutorial(this)));
        datos.Controls.Add(Enlace("Cambiar mi contraseña", CambiarClave));
        datos.Controls.Add(Enlace("Cerrar sesión", Salir));
        pie.Controls.Add(datos);

        // Con el menú recogido, la cuenta es un ícono que abre sus opciones.
        var cuenta = new OpcionMenu("\uE77B", usuario.Nombre) { Visible = false };
        var opcionesCuenta = new ContextMenuStrip { Font = Ui.Base };
        opcionesCuenta.Items.Add(new ToolStripLabel($"{usuario.Nombre} · {rol}") { Font = Ui.Bold });
        opcionesCuenta.Items.Add(new ToolStripSeparator());
        opcionesCuenta.Items.Add("Ver tutorial", null, (_, _) => Ui.VerTutorial(this));
        opcionesCuenta.Items.Add("Cambiar mi contraseña", null, (_, _) => CambiarClave());
        opcionesCuenta.Items.Add("Cerrar sesión", null, (_, _) => Salir());
        cuenta.Click += (_, _) => opcionesCuenta.Show(cuenta, new Point(cuenta.Width, 0));
        pie.Controls.Add(cuenta);

        // Dock=Top apila al revés: se agregan del último al primero.
        for (var i = _paginas.Count - 1; i >= 0; i--) _opciones.Controls.Add(_paginas[i].Opcion);
        menu.Controls.Add(_opciones);
        menu.Controls.Add(pie);
        menu.Controls.Add(marca);
        menu.Controls.Add(alternar);

        var nombres = new ToolTip { InitialDelay = 200, ShowAlways = true };
        foreach (var (op, _, _) in _paginas) nombres.SetToolTip(op, op.Text);
        nombres.SetToolTip(cuenta, "Mi cuenta");
        nombres.SetToolTip(alternar, "Desplegar menú");

        void Compactar(bool compacto)
        {
            menu.Width = Ui.Px(compacto ? 76 : 236);
            menu.Padding = compacto
                ? new Padding(Ui.Px(10), Ui.Px(12), Ui.Px(10), Ui.Px(16))
                : new Padding(Ui.Px(14), Ui.Px(12), Ui.Px(14), Ui.Px(16));
            nombreApp.Visible = !compacto;
            logo.Left = compacto ? (menu.ClientSize.Width - menu.Padding.Horizontal - logo.Width) / 2 : Ui.Px(4);
            datos.Visible = !compacto;
            cuenta.Visible = compacto;
            pie.Padding = compacto ? new Padding(0, Ui.Px(12), 0, 0) : new Padding(Ui.Px(6), Ui.Px(12), 0, 0);
            pie.Height = Ui.Px(compacto ? 70 : 158);
            alternar.Text = compacto ? "Desplegar menú" : "Recoger menú";
            alternar.Compacto = compacto;
            foreach (var (op, _, _) in _paginas) op.Compacto = compacto;
            cuenta.Compacto = compacto;
            nombres.Active = compacto;
        }
        var recogido = false;
        alternar.Click += (_, _) => { recogido = !recogido; Compactar(recogido); };
        // En pantallas angostas empieza recogido para dar espacio a las listas.
        Load += (_, _) =>
        {
            recogido = Screen.FromControl(this).WorkingArea.Width < Ui.Px(1600);
            Compactar(recogido);
        };

        // ---------- Barra de estado ----------
        var status = new StatusStrip { BackColor = Color.White, SizingGrip = false };
        status.Items.Add(_estadoNube);
        MostrarEstadoNube();
        var estadoCopia = new ToolStripStatusLabel { Spring = true, TextAlign = ContentAlignment.MiddleRight, ForeColor = Ui.Gris };
        status.Items.Add(estadoCopia);
        _botonActualizar.Font = Ui.Bold;
        _botonActualizar.Click += (_, _) => InstalarActualizacion(preguntar: true);
        status.Items.Add(_botonActualizar);

        _avisoLicencia.Font = Ui.Bold;
        _contenido.Controls.Add(_avisoLicencia);
        Controls.Add(_contenido);
        Controls.Add(menu);
        Controls.Add(status);

        // Atajos: F1 Inicio, F2 Visitantes, F3 Correspondencia.
        KeyDown += (_, e) =>
        {
            var destino = e.KeyCode switch { Keys.F1 => opInicio, Keys.F2 => opVisitantes, Keys.F3 => opCorrespondencia, _ => null };
            if (destino is null) return;
            e.Handled = true;
            Mostrar(destino);
        };

        Load += (_, _) => Mostrar(opInicio);

        // Sincronización con el servidor cada minuto, en segundo plano (si este PC está activado).
        _relojSync.Tick += async (_, _) => await SincronizarAhora();
        FormClosed += (_, _) => _relojSync.Dispose();

        // Copia automática del día, en segundo plano para no demorar. También al cambiar de día con el programa abierto:
        // en una portería el PC puede pasar semanas sin cerrarse.
        DateTime? diaDeLaCopia = null;
        async Task CopiaDelDia()
        {
            if (diaDeLaCopia == DateTime.Today) return;
            diaDeLaCopia = DateTime.Today;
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
        }
        _relojSync.Tick += async (_, _) => await CopiaDelDia();
        Shown += async (_, _) =>
        {
            _relojSync.Start();
            _ = SincronizarAhora();
            await CopiaDelDia();
        };
        Ui.Escalar(this);
        // Que quepa en la pantalla: en portátiles o con escalado alto se abre maximizada.
        var area = Screen.FromPoint(Cursor.Position).WorkingArea;
        MinimumSize = new Size(Math.Min(MinimumSize.Width, area.Width), Math.Min(MinimumSize.Height, area.Height));
        if (Width > area.Width || Height > area.Height)
        {
            Size = new Size(Math.Min(Width, area.Width), Math.Min(Height, area.Height));
            WindowState = FormWindowState.Maximized;
        }
    }

    /// <summary>Envía lo pendiente al servidor sin bloquear la pantalla. Los errores quedan en el estado.</summary>
    private async Task SincronizarAhora()
    {
        try
        {
            if (!_sync.Activado) return;
            var url = _sync.ObtenerEstado().Url!;
            if (_remoto is not { } r || r.Url != url) _remoto = r = (url, ServidorHttp.Para(url));
            var resultado = await Task.Run(() => _sync.SincronizarAsync(r.Servidor));
            // Llegaron cambios de otras porterías o del panel web: la pantalla abierta vuelve a leer los datos.
            if (resultado.Aplicados > 0 && !IsDisposed) RefrescarVisible(desdeServidor: true);
            if (resultado.Error is null) _ = RevisarActualizacion(r.Servidor);
        }
        catch (Exception)
        {
            // Nunca interrumpir la portería por la sincronización.
        }
        finally
        {
            if (!IsDisposed) MostrarEstadoNube();
        }
    }

    /// <summary>
    /// Cada 6 horas pregunta al servidor si hay una versión nueva; si la hay, la descarga y verifica en segundo plano y
    /// muestra el botón para instalarla. De madrugada, con el PC sin uso, se instala sola.
    /// </summary>
    private async Task RevisarActualizacion(IServidorRemoto servidor)
    {
        if (_actualizacion is not null)
        {
            var hora = DateTime.Now.Hour;
            if (hora is >= 1 and < 5 && Inactividad.Minutos() >= 15) InstalarActualizacion(preguntar: false);
            return;
        }
        if (_revisando || DateTime.UtcNow - _ultimaRevision < TimeSpan.FromHours(6)) return;
        _revisando = true;
        _ultimaRevision = DateTime.UtcNow;
        try
        {
            var carpeta = Path.Combine(Path.GetDirectoryName(_db.Path)!, "Actualizaciones");
            var lista = await Task.Run(() => _sync.PrepararActualizacionAsync(servidor, ServidorHttp.VersionPrograma, carpeta));
            if (lista is { } a && !IsDisposed)
            {
                _actualizacion = a;
                _botonActualizar.Text = $"  Actualizar a la versión {a.Version}  ";
                _botonActualizar.Visible = true;
            }
        }
        catch (Exception)
        {
            // Nunca interrumpir la portería por la actualización.
        }
        finally { _revisando = false; }
    }

    /// <summary>Revisión pedida a mano desde «Servidor y nube»: sin esperar las 6 horas; devuelve qué pasó.</summary>
    private async Task<string> BuscarActualizacionAhora()
    {
        var url = _sync.ObtenerEstado().Url;
        if (string.IsNullOrWhiteSpace(url)) return "Este PC no está activado en el servidor.";
        if (_remoto is not { } r || r.Url != url) _remoto = r = (url, ServidorHttp.Para(url));
        if (_actualizacion is null) _ultimaRevision = DateTime.MinValue;
        await RevisarActualizacion(r.Servidor);
        if (_actualizacion is { } a) return $"La versión {a.Version} está lista. Toca el botón verde de la barra de abajo para instalarla.";
        return _sync.MotivoActualizacion ?? "No hay una versión nueva.";
    }

    /// <summary>Cierra el programa y ejecuta el instalador en silencio; al terminar abre la versión nueva.</summary>
    private void InstalarActualizacion(bool preguntar)
    {
        if (_actualizacion is not { } a || !File.Exists(a.Instalador)) return;
        if (preguntar && !Ui.Confirm(this, $"Se instalará la versión {a.Version}. El programa se cierra y vuelve a abrir solo en un momento; " +
                                           "los datos no se tocan.\n\n¿Actualizar ahora?", "Actualizar Portería STAT")) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(a.Instalador,
                "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            if (preguntar) MessageBox.Show(this, "No se pudo iniciar la actualización: " + ex.Message, "Portería STAT", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        Application.Exit();
    }

    private void MostrarLicencia()
    {
        var s = new ControlLicencia(_db).Evaluar();
        _avisoLicencia.Visible = s.Nivel != NivelAviso.Ninguno;
        _avisoLicencia.Text = s.Mensaje ?? "";
        (_avisoLicencia.BackColor, _avisoLicencia.ForeColor) = s.Nivel switch
        {
            NivelAviso.Grave => (Color.FromArgb(0xFD, 0xE2, 0xE2), Color.FromArgb(0xA1, 0x1A, 0x1A)),
            NivelAviso.Advertencia => (Color.FromArgb(0xFD, 0xEF, 0xD9), Color.FromArgb(0x8A, 0x4B, 0x08)),
            _ => (Ui.Seleccion, Ui.Navy),
        };
    }

    private void RefrescarVisible(bool desdeServidor = false)
    {
        foreach (var (_, pagina, refrescar) in _paginas)
            if (pagina.Visible)
                Ui.Try(this, (desdeServidor, pagina) switch
                {
                    (true, VisitantesPage v) => v.RefrescarSinInterrumpir,
                    (true, CorrespondenciaPage k) => k.RefrescarSinInterrumpir,
                    _ => refrescar,
                });
    }

    private void MostrarEstadoNube()
    {
        try
        {
            var e = _sync.ObtenerEstado();
            _estadoNube.Text = !e.Activado ? "Modo local · Datos en " + _db.Path
                : e.UltimoError is not null ? $"Servidor: {e.UltimoError}" + (e.Pendientes > 0 ? $" ({e.Pendientes} por enviar)" : "")
                : e.Pendientes > 0 ? $"Servidor: {e.Pendientes} cambio(s) por enviar"
                : "Servidor: todo enviado" + (e.UltimaSync is { } u ? $" · {u.ToLocalTime():HH:mm}" : "");
            _estadoNube.Text += " · v" + ServidorHttp.VersionPrograma;
            _estadoNube.ForeColor = e.Activado && e.UltimoError is not null ? Ui.Ambar : Ui.Gris;
            MostrarLicencia();
        }
        catch (Exception)
        {
            _estadoNube.Text = "Modo local";
        }
    }

    private OpcionMenu Agregar(string icono, string texto, Control pagina, Action refrescar)
    {
        var op = new OpcionMenu(icono, texto);
        op.Click += (_, _) => Mostrar(op);
        pagina.Visible = false;
        _contenido.Controls.Add(pagina);
        _paginas.Add((op, pagina, refrescar));
        return op;
    }

    private void Mostrar(OpcionMenu opcion)
    {
        foreach (var (op, pagina, refrescar) in _paginas)
        {
            var activa = op == opcion;
            op.Seleccionada = activa;
            if (activa)
            {
                pagina.Visible = true;
                pagina.BringToFront();
                Ui.Try(this, refrescar);
            }
            else
            {
                pagina.Visible = false;
            }
        }
    }

    private static LinkLabel Enlace(string texto, Action accion)
    {
        var l = new LinkLabel
        {
            Text = texto, AutoSize = true, LinkColor = Ui.MenuTexto, ActiveLinkColor = Color.White,
            VisitedLinkColor = Ui.MenuTexto, LinkBehavior = LinkBehavior.HoverUnderline, Margin = new Padding(0, 0, 0, 6),
        };
        l.LinkClicked += (_, _) => accion();
        return l;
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
