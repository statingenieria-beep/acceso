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
    private sealed record Fila(long Id, string Visitante, string Cedula, string Destino, string Visitado, string Autorizo,
        string Placa, string Ingreso, string Salida, string Estado, string Usuario, Visita Visita);

    private readonly VisitasService _visitas;
    private readonly DirectorioService _directorio;

    // Formulario
    private readonly TextBox _cedula = new() { Width = 200, MaxLength = 20, PlaceholderText = "Escribe o escanea" };
    private readonly Label _cedulaInfo = new() { AutoSize = true, MaximumSize = new Size(360, 0), ForeColor = Color.DimGray };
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
    private readonly CheckBox _prueba = new() { Text = "Registro de prueba", AutoSize = true, ForeColor = Color.DimGray };
    private byte[]? _fotoJpg;

    // Lista
    private readonly TextBox _buscar = new() { Width = 220, PlaceholderText = "Nombre, destino o placa" };
    private readonly TextBox _buscarCedula = new() { Width = 130, PlaceholderText = "Cédula exacta" };
    private readonly CheckBox _soloDentro = new() { Text = "Solo visitantes dentro", AutoSize = true, Checked = true, Margin = new Padding(12, 6, 0, 0) };
    private readonly DataGridView _grid = Ui.Grid();
    private readonly Label _conteo = new() { AutoSize = true, ForeColor = Color.DimGray, Margin = new Padding(12, 6, 0, 0) };
    private readonly System.Windows.Forms.Timer _debounce = new() { Interval = 250 };

    public event EventHandler? Cambio;

    private readonly Usuario _usuario;

    public VisitantesPage(BaseDeDatos db, Usuario usuario)
    {
        _usuario = usuario;
        _visitas = new VisitasService(db, usuario);
        _directorio = new DirectorioService(db, usuario);
        BackColor = Color.White;
        Padding = new Padding(12);

        var split = new SplitContainer { Dock = DockStyle.Fill, FixedPanel = FixedPanel.Panel1 };
        split.Panel1.Controls.Add(Formulario());
        split.Panel2.Controls.Add(Lista());
        Controls.Add(split);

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
                e.CellStyle!.ForeColor = Color.DarkGoldenrod;
        };

        Load += (_, _) =>
        {
            // Se fija aquí porque antes de mostrarse el control aún no tiene su tamaño final.
            split.SplitterDistance = Math.Min(420, Math.Max(split.Width / 3, 380));
            Refrescar();
            _cedula.Focus();
        };
    }

    private Control Formulario()
    {
        var p = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true,
            Padding = new Padding(4, 0, 12, 12),
        };
        p.Controls.Add(new Label { Text = "NUEVO INGRESO", Font = Ui.Bold, ForeColor = Ui.Navy, AutoSize = true, Margin = new Padding(0, 0, 0, 8) });

        p.Controls.Add(Etiqueta("Cédula (opcional) · Enter para consultar"));
        var fila = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        fila.Controls.Add(_cedula);
        fila.Controls.Add(Ui.Button("Consultar", (_, _) => ConsultarCedula()));
        p.Controls.Add(fila);
        p.Controls.Add(_cedulaInfo);

        p.Controls.Add(Etiqueta("Nombres *"));
        p.Controls.Add(_nombres);
        p.Controls.Add(Etiqueta("Apellidos (obligatorio con cédula)"));
        p.Controls.Add(_apellidos);
        p.Controls.Add(Etiqueta("Destino *"));
        p.Controls.Add(_destino);
        p.Controls.Add(Etiqueta("Persona visitada"));
        p.Controls.Add(_visitado);
        var wa = Ui.Button("Pedir autorización por WhatsApp", (_, _) => PedirAutorizacion());
        wa.Margin = new Padding(0, 6, 0, 0);
        p.Controls.Add(wa);

        p.Controls.Add(Etiqueta("Autorización *"));
        p.Controls.Add(_autorizoVisitado);
        p.Controls.Add(_autorizador);

        p.Controls.Add(Etiqueta("Vehículo"));
        var veh = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        veh.Controls.Add(_vehiculo);
        veh.Controls.Add(_placa);
        p.Controls.Add(veh);

        p.Controls.Add(Etiqueta("Foto (opcional)"));
        var foto = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        foto.Controls.Add(_foto);
        var fotoBtns = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, Margin = new Padding(8, 0, 0, 0) };
        fotoBtns.Controls.Add(Ui.Button("Tomar foto", (_, _) => TomarFoto(), primary: true));
        var cargar = Ui.Button("Cargar archivo", (_, _) => CargarFoto());
        cargar.Margin = new Padding(0, 6, 0, 0);
        fotoBtns.Controls.Add(cargar);
        var quitar = Ui.Button("Quitar foto", (_, _) => QuitarFoto());
        quitar.Margin = new Padding(0, 6, 0, 0);
        fotoBtns.Controls.Add(quitar);
        foto.Controls.Add(fotoBtns);
        p.Controls.Add(foto);

        _prueba.Margin = new Padding(0, 10, 0, 0);
        p.Controls.Add(_prueba);

        var acciones = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 14, 0, 0) };
        acciones.Controls.Add(Ui.Button("Registrar ingreso (Ctrl+Enter)", (_, _) => Registrar(), primary: true));
        acciones.Controls.Add(Ui.Button("Limpiar", (_, _) => Limpiar()));
        p.Controls.Add(acciones);
        return p;
    }

    private Control Lista()
    {
        var panel = new Panel { Dock = DockStyle.Fill, Padding = new Padding(12, 0, 0, 0) };

        Ui.AddColumn(_grid, nameof(Fila.Visitante), "Visitante", 130);
        Ui.AddColumn(_grid, nameof(Fila.Cedula), "Cédula", 70);
        Ui.AddColumn(_grid, nameof(Fila.Destino), "Destino", 110);
        Ui.AddColumn(_grid, nameof(Fila.Visitado), "Persona visitada", 100);
        Ui.AddColumn(_grid, nameof(Fila.Autorizo), "Autorizó", 90);
        Ui.AddColumn(_grid, nameof(Fila.Placa), "Placa", 55);
        Ui.AddColumn(_grid, nameof(Fila.Ingreso), "Ingreso", 75);
        Ui.AddColumn(_grid, nameof(Fila.Salida), "Salida", 75);
        Ui.AddColumn(_grid, nameof(Fila.Estado), "Estado", 55);
        Ui.AddColumn(_grid, nameof(Fila.Usuario), "Registró", 70);

        var filtros = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = false, Padding = new Padding(0, 0, 0, 8) };
        filtros.Controls.Add(new Label { Text = "Buscar:", AutoSize = true, Margin = new Padding(0, 6, 6, 0) });
        filtros.Controls.Add(_buscar);
        filtros.Controls.Add(_buscarCedula);
        filtros.Controls.Add(_soloDentro);
        filtros.Controls.Add(_conteo);

        var acciones = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = false, Padding = new Padding(0, 0, 0, 8) };
        acciones.Controls.Add(Ui.Button("Registrar salida", (_, _) => RegistrarSalida(), primary: true));
        acciones.Controls.Add(Ui.Button("Ver foto", (_, _) => VerFoto()));
        if (_usuario.EsAdministrador)
            acciones.Controls.Add(Ui.Button("Eliminar prueba", (_, _) => EliminarPrueba()));

        panel.Controls.Add(_grid);
        panel.Controls.Add(filtros);
        panel.Controls.Add(acciones);
        return panel;
    }

    private static Label Etiqueta(string text) => new() { Text = text, AutoSize = true, Margin = new Padding(0, 10, 0, 2) };

    // ---------- Datos ----------

    /// <summary>Recarga destinos (pueden cambiar en Directorio) y la lista de visitas.</summary>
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
            v.Id, v.NombreCompleto + (v.EsPrueba ? " (prueba)" : ""), v.DocumentoEnmascarado, v.Destino, v.Visitado ?? "",
            v.Autorizo, v.Placa ?? "", Hora(v.Ingreso), v.Salida is { } s ? Hora(s) : "",
            v.Dentro ? "Dentro" : "Salió",
            v.RegistroSalida is { } us && us != v.RegistroIngreso ? $"{v.RegistroIngreso} / {us}" : v.RegistroIngreso ?? "", v)).ToList();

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
        if (c.IngresoActivo is { } activo)
        {
            _cedulaInfo.ForeColor = Color.Firebrick;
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
            _cedulaInfo.ForeColor = Color.SeaGreen;
            _cedulaInfo.Text = "Visitante conocido. Confirma el destino y quién autorizó.";
            _destino.Focus();
        }
        else
        {
            _cedulaInfo.ForeColor = Color.DimGray;
            _cedulaInfo.Text = "Cédula sin registro previo. Escribe los nombres y apellidos.";
            _nombres.Focus();
        }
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
            Autorizador = _autorizador.Text,
            ConVehiculo = _vehiculo.Checked,
            Placa = _placa.Text,
            FotoJpg = _fotoJpg,
            EsPrueba = _prueba.Checked,
        };
        Visita? v = null;
        if (!Ui.Try(this, () => v = _visitas.RegistrarIngreso(ingreso)) || v is null) return;

        Limpiar();
        _buscarCedula.Text = "";
        Recargar();
        _cedulaInfo.ForeColor = Color.SeaGreen;
        _cedulaInfo.Text = $"Ingreso registrado: {v.NombreCompleto} a {v.Destino}, {Hora(v.Ingreso)}.";
    }

    private void Limpiar()
    {
        _cedula.Clear();
        _cedulaInfo.Text = "";
        _nombres.Clear();
        _apellidos.Clear();
        _destino.SelectedIndex = -1;
        _destino.Text = "";
        _autorizoVisitado.Checked = false;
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
        if (keyData == (Keys.Control | Keys.Enter)) { Registrar(); return true; }
        if (keyData == Keys.F2) { Limpiar(); return true; }
        return base.ProcessCmdKey(ref msg, keyData);
    }
}
