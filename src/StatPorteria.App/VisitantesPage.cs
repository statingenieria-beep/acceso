using StatPorteria.Core.Sincronizacion;
using System.Diagnostics;
using StatPorteria.Core.Common;
using StatPorteria.Core.Datos;
using StatPorteria.Core.Usuarios;
using StatPorteria.Core.Directorio;
using StatPorteria.Core.Visitas;

namespace StatPorteria.App;

/// <summary>Pestaña Visitantes: formulario de ingreso a la izquierda, lista de visitas a la derecha.</summary>
internal sealed class VisitantesPage : UserControl
{
    private sealed record Fila(string Visitante, string Destino, string Horario, string Autorizacion, Visita Visita);

    private readonly VisitasService _visitas;
    private readonly DirectorioService _directorio;

    // Formulario
    private readonly TextBox _cedula = new() { Width = 200, MaxLength = 20, PlaceholderText = "Escribe o escanea" };
    private readonly Label _cedulaInfo = new() { AutoSize = true, MaximumSize = new Size(360, 0), ForeColor = Ui.Gris };
    private readonly TextBox _nombres = new() { Width = 360, MaxLength = ReglasVisita.MaxNames };
    private readonly TextBox _apellidos = new() { Width = 360, MaxLength = ReglasVisita.MaxNames };
    private readonly ComboBox _destino = new()
    {
        Width = 360, DropDownStyle = ComboBoxStyle.DropDown,
        AutoCompleteMode = AutoCompleteMode.SuggestAppend, AutoCompleteSource = AutoCompleteSource.ListItems,
        DisplayMember = nameof(Place.DisplayName),
    };
    private readonly ComboBox _visitado = new() { Width = 360, DropDownStyle = ComboBoxStyle.DropDownList, DisplayMember = nameof(Contact.FullName) };
    private readonly CheckBox _autorizoVisitado = new() { Text = "Autorizó la persona visitada", AutoSize = true };
    private readonly TextBox _autorizador = new() { Width = 360, MaxLength = ReglasVisita.MaxAuthorizer, PlaceholderText = "Nombre de quien autorizó el ingreso" };
    private readonly CheckBox _vehiculo = new() { Text = "Llega con vehículo", AutoSize = true };
    private readonly TextBox _placa = new() { Width = 140, MaxLength = 10, CharacterCasing = CharacterCasing.Upper, Enabled = false, PlaceholderText = "Placa" };
    private readonly PictureBox _foto = new() { Size = new Size(120, 90), SizeMode = PictureBoxSizeMode.Zoom, BorderStyle = BorderStyle.FixedSingle, BackColor = Ui.Pale };
    private readonly CheckBox _prueba = new() { Text = "Registro de prueba", AutoSize = true, ForeColor = Ui.Gris };
    private readonly CheckBox _aceptoDatos = new() { Text = AvisoPrivacidad.Casilla, AutoSize = true, MaximumSize = new Size(360, 0) };
    private readonly TextBox _codigoPase = new() { Width = 160, MaxLength = 12, PlaceholderText = "6 números o QR" };
    private readonly BaseDeDatos _db;
    private readonly PasesService _pases;
    private readonly NoAutorizadosService _noAutorizados;
    private Pase? _pase;
    private byte[]? _fotoJpg;

    // Lista
    private readonly TextBox _buscar = new() { Width = 220, PlaceholderText = "Nombre, destino o placa" };
    private readonly TextBox _buscarCedula = new() { Width = 130, PlaceholderText = "Cédula exacta" };
    private readonly CheckBox _soloDentro = new() { Text = "Solo visitantes dentro", AutoSize = true, Checked = true, Margin = new Padding(12, 6, 0, 0) };
    private readonly DataGridView _grid = Ui.Grid();
    private readonly Label _conteo = new() { AutoSize = true, ForeColor = Ui.Gris, Margin = new Padding(12, 6, 0, 0) };
    private readonly System.Windows.Forms.Timer _debounce = new() { Interval = 250 };

    public event EventHandler? Cambio;

    private readonly Usuario _usuario;
    private readonly Panel _formulario;
    private readonly Label _resultado = new() { AutoSize = true, ForeColor = Ui.Verde, Font = Ui.Bold, Margin = new Padding(16, 10, 0, 0) };

    public VisitantesPage(BaseDeDatos db, Usuario usuario)
    {
        _usuario = usuario;
        _db = db;
        // Cada visita queda con la portería por la que entró y salió (el nombre de este puesto en el servidor).
        _visitas = new VisitasService(db, usuario) { Porteria = new SincronizacionService(db).ObtenerEstado().Licencia?.Puesto };
        _directorio = new DirectorioService(db, usuario);
        _pases = new PasesService(db);
        _noAutorizados = new NoAutorizadosService(db);
        BackColor = Ui.Fondo;
        Padding = new Padding(24, 20, 24, 20);

        // La lista ocupa todo el ancho. El formulario se abre a la izquierda solo cuando se va a registrar algo.
        _formulario = new Panel { Dock = DockStyle.Left, Width = AnchoTarjeta + 44, BackColor = Ui.Fondo, Padding = new Padding(0, 0, 12, 0), Visible = false };
        _formulario.Controls.Add(Formulario());
        var lista = new Panel { Dock = DockStyle.Fill, BackColor = Ui.Fondo };
        lista.Controls.Add(Lista());
        Controls.Add(lista);
        Controls.Add(_formulario);

        // Lector de QR USB: escribe el código y Enter, como un teclado.
        _codigoPase.KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.Enter) return;
            e.SuppressKeyPress = true;
            UsarPase();
        };
        _cedula.KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.Enter) return;
            e.SuppressKeyPress = true;
            ConsultarCedula();
        };
        _destino.SelectedIndexChanged += (_, _) => CargarVisitados();
        _autorizoVisitado.CheckedChanged += (_, _) => _autorizador.Enabled = !_autorizoVisitado.Checked;
        _vehiculo.CheckedChanged += (_, _) => { _placa.Enabled = _vehiculo.Checked; if (_vehiculo.Checked) _placa.Focus(); };

        _buscar.TextChanged += (_, _) => { _debounce.Stop(); _debounce.Start(); };
        _buscarCedula.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; Recargar(); } };
        _buscarCedula.TextChanged += (_, _) => { if (_buscarCedula.Text.Length == 0) Recargar(); };
        _debounce.Tick += (_, _) => { _debounce.Stop(); Recargar(); };
        _soloDentro.CheckedChanged += (_, _) => Recargar();
        _grid.CellDoubleClick += (_, e) => { if (e.RowIndex >= 0) VerFoto(); };
        _grid.CellFormatting += (_, e) =>
        {
            if (e.RowIndex >= 0 && _grid.Rows[e.RowIndex].DataBoundItem is Fila { Visita.EsPrueba: true })
                e.CellStyle!.ForeColor = Ui.Ambar;
        };

        Load += (_, _) => Refrescar();
    }

    private Control Formulario()
    {
        var p = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true,
            Padding = new Padding(0, 0, 12, 12), BackColor = Ui.Fondo,
        };
        p.Controls.Add(new Label { Text = "Registrar ingreso", Font = Ui.H1, ForeColor = Ui.Navy, AutoSize = true, Margin = new Padding(0, 0, 0, 2) });
        p.Controls.Add(new Label
        {
            Text = "Tres pasos: quién es, a dónde va y quién autoriza.", AutoSize = true, ForeColor = Ui.Gris,
            Margin = new Padding(0, 0, 0, 12),
        });

        var filaPase = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty, BackColor = Color.White };
        _codigoPase.Margin = new Padding(0, 6, 8, 0);
        filaPase.Controls.Add(_codigoPase);
        var usar = Ui.Button("Usar pase", (_, _) => UsarPase());
        usar.Margin = Padding.Empty;
        filaPase.Controls.Add(usar);
        p.Controls.Add(Ui.Seccion(AnchoTarjeta,
            Ui.Etiqueta("¿Trae pase del residente? Código · Enter", 0), filaPase));

        var fila = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty, BackColor = Color.White };
        _cedula.Width = 250;
        _cedula.Margin = new Padding(0, 6, 8, 0);
        fila.Controls.Add(_cedula);
        var consultar = Ui.Button("Consultar", (_, _) => ConsultarCedula());
        consultar.Margin = Padding.Empty;
        fila.Controls.Add(consultar);
        p.Controls.Add(Ui.Seccion(AnchoTarjeta,
            Ui.Paso(1, "¿Quién es?"),
            Ui.Etiqueta("Cédula (opcional) · Enter para consultar", 0), fila, _cedulaInfo,
            Ui.Etiqueta("Nombres *"), _nombres,
            Ui.Etiqueta("Apellidos (obligatorio con cédula)"), _apellidos, Privacidad()));

        p.Controls.Add(Ui.Seccion(AnchoTarjeta,
            Ui.Paso(2, "¿A dónde va?"),
            Ui.Etiqueta("Apartamento u oficina * (escribe para buscar)", 0), _destino,
            Ui.Etiqueta("Persona que visita"), _visitado));

        var wa = Ui.Boton("Pedir autorización por WhatsApp", (_, _) => PedirAutorizacion());
        wa.ForeColor = Ui.Verde;
        wa.Margin = new Padding(0, 0, 0, 8);
        _autorizoVisitado.Margin = new Padding(0, 0, 0, 4);
        p.Controls.Add(Ui.Seccion(AnchoTarjeta,
            Ui.Paso(3, "¿Quién autoriza?"),
            wa, _autorizoVisitado,
            Ui.Etiqueta("Si no fue la persona visitada, ¿quién autorizó?", 4), _autorizador));

        var veh = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty, BackColor = Color.White };
        _vehiculo.Margin = new Padding(0, 6, 8, 0);
        veh.Controls.Add(_vehiculo);
        veh.Controls.Add(_placa);
        var foto = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 4, 0, 0), BackColor = Color.White };
        foto.Controls.Add(_foto);
        var fotoBtns = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, Margin = new Padding(10, 0, 0, 0), BackColor = Color.White };
        var tomar = Ui.Boton("Tomar foto", (_, _) => TomarFoto(), Ui.Estilo.Primario);
        tomar.Margin = new Padding(0, 0, 0, 6);
        fotoBtns.Controls.Add(tomar);
        var cargar = Ui.Button("Cargar archivo", (_, _) => CargarFoto());
        cargar.Margin = new Padding(0, 0, 0, 6);
        fotoBtns.Controls.Add(cargar);
        var quitar = Ui.Button("Quitar foto", (_, _) => QuitarFoto());
        quitar.Margin = Padding.Empty;
        fotoBtns.Controls.Add(quitar);
        foto.Controls.Add(fotoBtns);
        _prueba.Margin = new Padding(0, 10, 0, 0);
        p.Controls.Add(Ui.Seccion(AnchoTarjeta,
            new Label { Text = "Opcional", Font = Ui.H2, ForeColor = Ui.Navy, AutoSize = true, Margin = new Padding(0, 0, 0, 6) },
            veh, Ui.Etiqueta("Foto"), foto, _prueba));

        var acciones = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 2, 0, 0), BackColor = Ui.Fondo };
        acciones.Controls.Add(Ui.Boton("Registrar ingreso", (_, _) => Registrar(), Ui.Estilo.Exito, 48));
        acciones.Controls.Add(Ui.Boton("Cancelar", (_, _) => Cerrar(), Ui.Estilo.Secundario, 48));
        p.Controls.Add(acciones);
        p.Controls.Add(new Label { Text = "Atajo: Ctrl + Enter registra el ingreso", AutoSize = true, ForeColor = Ui.Gris, Font = Ui.Pequena, Margin = new Padding(0, 6, 0, 0) });
        return p;
    }

    private const int AnchoTarjeta = 400;

    /// <summary>Ley 1581: casilla de autorización y botón para mostrarle el aviso al visitante.</summary>
    private Control Privacidad()
    {
        var caja = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Margin = new Padding(0, 10, 0, 0), BackColor = Color.White };
        _aceptoDatos.Margin = new Padding(0, 0, 0, 2);
        caja.Controls.Add(_aceptoDatos);
        var ver = new LinkLabel { Text = "Ver aviso de privacidad", AutoSize = true, Margin = new Padding(18, 0, 0, 0), LinkColor = Ui.Blue };
        ver.LinkClicked += (_, _) => MostrarAviso();
        caja.Controls.Add(ver);
        return caja;
    }

    private void MostrarAviso()
    {
        string? edificio = null;
        try { edificio = new StatPorteria.Core.Sincronizacion.SincronizacionService(_db).ObtenerEstado().Licencia?.Edificio; }
        catch (Exception) { /* sin activar: aviso genérico */ }
        if (MessageBox.Show(this, AvisoPrivacidad.Texto(edificio) + "\n\n¿El visitante autoriza el uso de sus datos?", "Aviso de privacidad",
                MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
            _aceptoDatos.Checked = true;
    }

    /// <summary>Abre un ingreso nuevo desde Inicio, consultando la cédula si viene escaneada.</summary>
    public void NuevoIngreso(string? cedula)
    {
        Abrir();
        if (string.IsNullOrWhiteSpace(cedula)) return;
        // Un QR de pase leído en Inicio llega como 6 números: si es un pase vigente, se usa como pase.
        if (cedula.Trim().Length == 6 && cedula.Trim().All(char.IsAsciiDigit))
        {
            try
            {
                _pases.Buscar(cedula);
                _codigoPase.Text = cedula.Trim();
                UsarPase();
                return;
            }
            catch (StatPorteria.Core.Common.ValidationException) { /* no es un pase: se toma como cédula */ }
        }
        _cedula.Text = cedula;
        ConsultarCedula();
    }

    private Control Lista()
    {
        var tarjeta = Ui.Tarjeta(new Padding(16, 14, 16, 14));
        tarjeta.Dock = DockStyle.Fill;
        var panel = tarjeta;

        Ui.DosLineas(_grid);
        Ui.AddColumn(_grid, nameof(Fila.Visitante), "Visitante", 120);
        Ui.AddColumn(_grid, nameof(Fila.Destino), "Destino", 120);
        Ui.AddColumn(_grid, nameof(Fila.Horario), "Ingreso y salida", 90);
        Ui.AddColumn(_grid, nameof(Fila.Autorizacion), "Autorización", 110);

        var filtros = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = false, Padding = new Padding(0, 0, 0, 10), BackColor = Color.White };
        filtros.Controls.Add(new Label { Text = "Buscar:", AutoSize = true, Margin = new Padding(0, 6, 6, 0) });
        filtros.Controls.Add(_buscar);
        filtros.Controls.Add(_buscarCedula);
        filtros.Controls.Add(_soloDentro);
        filtros.Controls.Add(_conteo);

        var acciones = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = false, Padding = new Padding(0, 0, 0, 10), BackColor = Color.White };
        acciones.Controls.Add(new Label { Text = "Visitantes", Font = Ui.H2, ForeColor = Ui.Navy, AutoSize = true, Margin = new Padding(0, 8, 16, 0) });
        acciones.Controls.Add(Ui.Boton("+  Nuevo ingreso", (_, _) => Abrir(), Ui.Estilo.Exito));
        acciones.Controls.Add(Ui.Button("Entrar con pase", (_, _) => { Abrir(); _codigoPase.Focus(); }));
        acciones.Controls.Add(Ui.Button("Registrar salida", (_, _) => RegistrarSalida(), primary: true));
        acciones.Controls.Add(Ui.Button("Ver foto", (_, _) => VerFoto()));
        acciones.Controls.Add(Ui.Button("Enlace de visitas", (_, _) => { using var d = new EnlaceResidenteDialog(_db, _usuario); d.ShowDialog(FindForm()); }));
        if (_usuario.EsAdministrador)
            acciones.Controls.Add(Ui.Button("Eliminar prueba", (_, _) => EliminarPrueba()));
        acciones.Controls.Add(_resultado);

        panel.Controls.Add(_grid);
        panel.Controls.Add(filtros);
        panel.Controls.Add(acciones);
        return panel;
    }


    // ---------- Datos ----------

    /// <summary>Recarga destinos (pueden cambiar en Directorio) y la lista de visitas.</summary>
    /// <summary>Llegaron datos de otra portería: con el formulario abierto solo se actualiza la lista, para no cambiarle nada al vigilante.</summary>
    public void RefrescarSinInterrumpir()
    {
        if (_formulario.Visible) Recargar();
        else Refrescar();
    }

    /// <summary>Por qué portería, si se registró en otra distinta a esta.</summary>
    private string Por(string? porteria) =>
        porteria is { Length: > 0 } && porteria != _visitas.Porteria ? " por " + porteria : "";

    public void Refrescar()
    {
        var seleccionado = (_destino.SelectedItem as Place)?.Id;
        _destino.BeginUpdate();
        _destino.Items.Clear();
        _destino.Items.AddRange(_directorio.ListarDestinos().Cast<object>().ToArray());
        _destino.SelectedItem = _destino.Items.Cast<Place>().FirstOrDefault(p => p.Id == seleccionado);
        _destino.EndUpdate();
        CargarVisitados();
        Recargar();
    }

    private void CargarVisitados()
    {
        var previo = (_visitado.SelectedItem as Contact)?.Id;
        _visitado.Items.Clear();
        if (_destino.SelectedItem is Place p)
        {
            var contactos = _directorio.ContactosDe(p.Id);
            _visitado.Items.AddRange(contactos.Cast<object>().ToArray());
            _visitado.SelectedItem = contactos.FirstOrDefault(c => c.Id == previo);
            _visitado.Enabled = contactos.Count > 0;
        }
        else
        {
            _visitado.Enabled = false;
        }
    }

    private void Recargar()
    {
        IReadOnlyList<Visita> visitas = [];
        if (!Ui.Try(this, () => visitas = _visitas.Listar(new FiltroVisitas
            {
                Texto = _buscar.Text,
                Documento = _buscarCedula.Text,
                SoloDentro = _soloDentro.Checked,
            })))
            return;

        _grid.DataSource = visitas.Select(v => new Fila(
            $"{v.NombreCompleto}{(v.EsPrueba ? " (prueba)" : "")}\n" +
                string.Join(" · ", new[] { v.DocumentoEnmascarado, v.Placa is { Length: > 0 } pl ? "placa " + pl : null }.Where(x => !string.IsNullOrEmpty(x))),
            $"{v.Destino}\n" + (v.Visitado is { Length: > 0 } vis ? "Visita a " + vis : "Sin persona indicada"),
            (v.Dentro ? "Dentro" : $"Salió {Ui.Cuando(v.Salida!.Value)}{Por(v.PorteriaSalida)}") + $"\nentró {Ui.Cuando(v.Ingreso)}{Por(v.PorteriaIngreso)}",
            $"{v.Autorizo}\n" + (v.RegistroIngreso is { } ri ? "registró " + ri + (v.RegistroSalida is { } rs && rs != ri ? ", salida " + rs : "") : ""),
            v)).ToList();

        _conteo.Text = visitas.Count == 0
            ? (_soloDentro.Checked ? "Nadie dentro" : "Sin coincidencias")
            : $"{visitas.Count} visitas" + (visitas.Count >= 300 ? " (las más recientes)" : "");
        Cambio?.Invoke(this, EventArgs.Empty);
    }

    public int ContarDentro() => _visitas.ContarDentro();

    private static string Hora(DateTime utc) => utc.ToLocalTime().ToString("dd/MM/yy HH:mm");

    private Visita? Seleccionada() => (_grid.CurrentRow?.DataBoundItem as Fila)?.Visita;

    // ---------- Acciones ----------

    private void ConsultarCedula()
    {
        ConsultaCedula? c = null;
        if (!Ui.Try(this, () => c = _visitas.ConsultarCedula(_cedula.Text)) || c is null) return;

        _cedula.Text = c.Documento;
        if (AlertaNoAutorizado(_noAutorizados.Revisar(TipoBloqueo.Cedula, c.Documento, null, _usuario, _visitas.Porteria, registrar: false), preguntar: false))
            return;
        if (c.IngresoActivo is { } activo)
        {
            _cedulaInfo.ForeColor = Color.FromArgb(0xB4, 0x23, 0x18);
            _cedulaInfo.Text = $"{activo.NombreCompleto} ya está dentro desde {Hora(activo.Ingreso)} ({activo.Destino}). Registra su salida antes de un nuevo ingreso.";
            _soloDentro.Checked = true;
            _buscarCedula.Text = c.Documento;
            Recargar();
            return;
        }
        if (c.Conocida)
        {
            _nombres.Text = c.Nombres;
            _apellidos.Text = c.Apellidos;
            _cedulaInfo.ForeColor = Ui.Verde;
            _cedulaInfo.Text = "Visitante conocido. Confirma el destino y quién autorizó.";
            _destino.Focus();
        }
        else
        {
            _cedulaInfo.ForeColor = Ui.Gris;
            _cedulaInfo.Text = "Cédula sin registro previo. Escribe los nombres y apellidos.";
            _nombres.Focus();
        }
    }

    /// <summary>Busca el pase por su código y llena el ingreso con lo que escribió el residente.</summary>
    private void UsarPase()
    {
        Pase? p = null;
        if (!Ui.Try(this, () => p = _pases.Buscar(_codigoPase.Text)) || p is null) return;
        _pase = p;
        _codigoPase.Text = p.Codigo;
        _cedula.Text = p.Documento ?? "";
        _nombres.Text = p.Nombres;
        _apellidos.Text = p.Apellidos;
        _destino.SelectedItem = _destino.Items.Cast<Place>().FirstOrDefault(x => x.Id == p.PlaceId);
        CargarVisitados();
        if (p.ContactId is { } ct) _visitado.SelectedItem = _visitado.Items.Cast<Contact>().FirstOrDefault(x => x.Id == ct);
        _autorizoVisitado.Checked = false;
        _autorizador.Text = PasesService.TextoAutorizacion(p);
        _vehiculo.Checked = p.Placa is not null;
        _placa.Text = p.Placa ?? "";
        _cedulaInfo.ForeColor = Ui.Verde;
        _cedulaInfo.Text = $"Pase válido de {p.AutorizadoPor} ({p.Destino})" +
            (p.VariasVeces ? $", varias entradas hasta el {p.Hasta:dd/MM}." : ", una sola entrada.") +
            " Confirma la cédula con el documento, toma la foto y marca la autorización de datos.";
        if (p.Documento is not null &&
            AlertaNoAutorizado(_noAutorizados.Revisar(TipoBloqueo.Cedula, p.Documento, p.PlaceId, _usuario, _visitas.Porteria, registrar: false), preguntar: false))
            return;
        ((Control)(p.Documento is null ? _cedula : _aceptoDatos)).Focus();
    }

    /// <summary>
    /// Alerta roja de la lista de no autorizados. Con <paramref name="preguntar"/> pide confirmar si de todas formas se
    /// registra (devuelve true solo si el vigilante confirma); sin preguntar, devuelve true si hubo alerta.
    /// </summary>
    private bool AlertaNoAutorizado(IReadOnlyList<NoAutorizado> hallados, bool preguntar)
    {
        if (hallados.Count == 0) return false;
        var texto = "NO AUTORIZADO\n\n" + NoAutorizadosService.TextoAlerta(hallados);
        _cedulaInfo.ForeColor = Color.FromArgb(0xB4, 0x23, 0x18);
        _cedulaInfo.Text = "⚠ Persona o vehículo en la lista de NO AUTORIZADOS. " + hallados[0].Motivo;
        if (!preguntar)
        {
            MessageBox.Show(this, texto + "\n\nNo permitas el ingreso sin consultar a la administración.", "No autorizado",
                MessageBoxButtons.OK, MessageBoxIcon.Stop);
            return true;
        }
        return MessageBox.Show(this, texto + "\n\nEl intento quedó registrado. ¿Registrar el ingreso de todas formas (con autorización de la administración)?",
            "No autorizado", MessageBoxButtons.YesNo, MessageBoxIcon.Stop, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
    }

    private void PedirAutorizacion()
    {
        if (_destino.SelectedItem is null)
        {
            MessageBox.Show(this, "Selecciona el apartamento u oficina antes de pedir autorización.", "Destino requerido", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (_visitado.SelectedItem is not Contact contacto)
        {
            MessageBox.Show(this, "Selecciona la persona visitada que recibirá la solicitud por WhatsApp.", "Persona visitada", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var nombre = $"{_nombres.Text} {_apellidos.Text}".Trim();
        if (nombre.Length == 0)
        {
            MessageBox.Show(this, "Escribe el nombre del visitante antes de abrir WhatsApp.", "Identifica al visitante", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        string? url = null;
        if (!Ui.Try(this, () => url = ReglasVisita.EnlaceAutorizacionWhatsApp(contacto, nombre)) || url is null) return;
        if (Ui.Try(this, () => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })))
            MessageBox.Show(this, "Se abrió el borrador en WhatsApp. Revísalo y pulsa Enviar allí.\n\nCuando la persona responda, marca \"Autorizó la persona visitada\".",
                "WhatsApp", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private void TomarFoto()
    {
        using var dlg = new CamaraDialog();
        if (dlg.ShowDialog(this) == DialogResult.OK && dlg.FotoJpg is { } jpg) MostrarFoto(jpg);
    }

    private void MostrarFoto(byte[] jpg)
    {
        _fotoJpg = jpg;
        _foto.Image?.Dispose();
        using var ms = new MemoryStream(jpg);
        using var temporal = new Bitmap(ms);
        _foto.Image = new Bitmap(temporal); // copia independiente del flujo
    }

    private void CargarFoto()
    {
        using var dlg = new OpenFileDialog { Title = "Seleccionar foto del visitante", Filter = "Fotos JPG o PNG|*.jpg;*.jpeg;*.png" };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        byte[]? jpg = null;
        if (!Ui.Try(this, () => jpg = FotoPreparada.Desde(dlg.FileName)) || jpg is null) return;
        MostrarFoto(jpg);
    }

    private void QuitarFoto()
    {
        _fotoJpg = null;
        _foto.Image?.Dispose();
        _foto.Image = null;
    }

    private void Registrar()
    {
        if (_destino.SelectedItem is not Place destino)
        {
            MessageBox.Show(this, "Selecciona un apartamento u oficina de la lista. Si no aparece, agrégalo en Directorio.", "Destino requerido", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            _destino.Focus();
            return;
        }
        var ingreso = new NuevoIngreso
        {
            Documento = _cedula.Text,
            Nombres = _nombres.Text,
            Apellidos = _apellidos.Text,
            PlaceId = destino.Id,
            ContactId = (_visitado.SelectedItem as Contact)?.Id,
            AutorizoVisitado = _autorizoVisitado.Checked,
            AceptoDatos = _aceptoDatos.Checked,
            Autorizador = _autorizador.Text,
            ConVehiculo = _vehiculo.Checked,
            Placa = _placa.Text,
            FotoJpg = _fotoJpg,
            EsPrueba = _prueba.Checked,
        };
        // El pase se revisa otra vez (pudo usarse o cancelarse en otra portería mientras tanto).
        if (_pase is not null && !Ui.Try(this, () => _pase = _pases.Buscar(_pase.Codigo))) return;
        IReadOnlyList<NoAutorizado> alertas = [];
        if (!Ui.Try(this, () => alertas = _noAutorizados.RevisarIngreso(_cedula.Text, _vehiculo.Checked ? _placa.Text : null, destino.Id,
                _usuario, _visitas.Porteria, registrar: true))) return;
        if (alertas.Count > 0 && !AlertaNoAutorizado(alertas, preguntar: true)) return;
        if (_pase is { } pase) ingreso = ingreso with { AutorizoVisitado = false, Autorizador = PasesService.TextoAutorizacion(pase) };
        Visita? v = null;
        if (!Ui.Try(this, () => v = _visitas.RegistrarIngreso(ingreso)) || v is null) return;
        if (_pase is { } usado) Ui.Try(this, () => _pases.MarcarUso(usado.Id));

        Cerrar();
        _buscarCedula.Text = "";
        Recargar();
        _resultado.Text = $"✓ Ingreso registrado: {v.NombreCompleto} a {v.Destino}";
    }

    /// <summary>Muestra el formulario vacío para un ingreso nuevo.</summary>
    private void Abrir()
    {
        _resultado.Text = "";
        _formulario.Visible = true;
        Limpiar();
    }

    private void Cerrar()
    {
        Limpiar();
        _formulario.Visible = false;
    }

    private void Limpiar()
    {
        _pase = null;
        _codigoPase.Clear();
        _cedula.Clear();
        _cedulaInfo.Text = "";
        _nombres.Clear();
        _apellidos.Clear();
        _destino.SelectedIndex = -1;
        _destino.Text = "";
        _autorizoVisitado.Checked = false;
        _aceptoDatos.Checked = false;
        _autorizador.Clear();
        _vehiculo.Checked = false;
        _placa.Clear();
        _prueba.Checked = false;
        QuitarFoto();
        _cedula.Focus();
    }

    private void RegistrarSalida()
    {
        if (Seleccionada() is not { } v) { Aviso("Selecciona una visita para registrar su salida."); return; }
        if (!v.Dentro) { Aviso("Esa visita ya tiene salida registrada."); return; }
        if (!Ui.Confirm(this, $"¿Registrar la salida de {v.NombreCompleto}?\n\nDestino: {v.Destino}", "Confirmar salida")) return;
        if (Ui.Try(this, () => _visitas.RegistrarSalida(v.Id))) Recargar();
    }

    private void VerFoto()
    {
        if (Seleccionada() is not { } v) return;
        if (v.Foto is null) { Aviso("Esta visita no tiene foto."); return; }
        byte[]? jpg = null;
        if (!Ui.Try(this, () => jpg = _visitas.Fotos.Leer(v.Foto)) || jpg is null) return;
        using var ms = new MemoryStream(jpg);
        using var temporal = Image.FromStream(ms);
        using var img = new Bitmap(temporal);

        using var form = new Form
        {
            Text = "Foto de " + v.NombreCompleto, Size = new Size(720, 600), StartPosition = FormStartPosition.CenterParent,
            MinimizeBox = false, Font = Ui.Base,
        };
        form.Controls.Add(new PictureBox { Dock = DockStyle.Fill, Image = img, SizeMode = PictureBoxSizeMode.Zoom, BackColor = Color.Black });
        form.ShowDialog(this);
    }

    private void EliminarPrueba()
    {
        if (Seleccionada() is not { } v) return;
        if (!v.EsPrueba) { Aviso("Solo se pueden eliminar registros marcados como prueba."); return; }
        if (!Ui.Confirm(this, $"¿Eliminar el registro de prueba de {v.NombreCompleto}?", "Eliminar un registro de prueba")) return;
        if (Ui.Try(this, () => _visitas.EliminarPrueba(v.Id))) Recargar();
    }

    private void Aviso(string text) =>
        MessageBox.Show(this, text, "Visitantes", MessageBoxButtons.OK, MessageBoxIcon.Information);

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == (Keys.Control | Keys.Enter) && _formulario.Visible) { Registrar(); return true; }
        if (keyData == (Keys.Control | Keys.N)) { Abrir(); return true; }
        if (keyData == Keys.Escape && _formulario.Visible) { Cerrar(); return true; }
        return base.ProcessCmdKey(ref msg, keyData);
    }
}
