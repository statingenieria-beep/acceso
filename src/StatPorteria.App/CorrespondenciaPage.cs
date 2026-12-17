using StatPorteria.Core.Correspondencia;
using StatPorteria.Core.Datos;
using StatPorteria.Core.Usuarios;
using StatPorteria.Core.Directorio;

namespace StatPorteria.App;

/// <summary>Pestaña Correspondencia: recepción a la izquierda, envíos a la derecha.</summary>
internal sealed class CorrespondenciaPage : UserControl
{
    private sealed record Fila(string Para, string Envio_, string Recibido, string Estado, Envio Envio);

    private readonly CorrespondenciaService _service;
    private readonly DirectorioService _directorio;

    private readonly ComboBox _destino = new()
    {
        Width = 360, DropDownStyle = ComboBoxStyle.DropDown,
        AutoCompleteMode = AutoCompleteMode.SuggestAppend, AutoCompleteSource = AutoCompleteSource.ListItems,
        DisplayMember = nameof(Place.DisplayName),
    };
    private readonly ComboBox _destinatario = new() { Width = 360, DropDownStyle = ComboBoxStyle.DropDownList, DisplayMember = nameof(Contact.FullName) };
    private readonly TextBox _remitente = new() { Width = 360, MaxLength = CorrespondenciaService.MaxRemitente, PlaceholderText = "Ej. Servientrega, Amazon, banco" };
    private readonly TextBox _descripcion = new() { Width = 360, MaxLength = CorrespondenciaService.MaxDescripcion, PlaceholderText = "Ej. sobre, caja pequeña" };
    private readonly TextBox _guia = new() { Width = 360, MaxLength = CorrespondenciaService.MaxGuia };
    private readonly CheckBox _prueba = new() { Text = "Registro de prueba", AutoSize = true, ForeColor = Ui.Gris };

    private readonly TextBox _buscar = new() { Width = 260, PlaceholderText = "Destino, destinatario, remitente o guía" };
    private readonly CheckBox _soloPendientes = new() { Text = "Solo por entregar", AutoSize = true, Checked = true, Margin = new Padding(12, 6, 0, 0) };
    private readonly Label _conteo = new() { AutoSize = true, ForeColor = Ui.Gris, Margin = new Padding(12, 6, 0, 0) };
    private readonly DataGridView _grid = Ui.Grid();
    private readonly System.Windows.Forms.Timer _debounce = new() { Interval = 250 };

    public event EventHandler? Cambio;

    private readonly Usuario _usuario;
    private readonly Panel _formulario;
    private readonly Label _resultado = new() { AutoSize = true, ForeColor = Ui.Verde, Font = Ui.Bold, Margin = new Padding(16, 10, 0, 0) };

    public CorrespondenciaPage(BaseDeDatos db, Usuario usuario)
    {
        _usuario = usuario;
        _service = new CorrespondenciaService(db, usuario);
        _directorio = new DirectorioService(db, usuario);
        BackColor = Ui.Fondo;
        Padding = new Padding(24, 20, 24, 20);

        // La lista ocupa todo el ancho. El formulario se abre a la izquierda solo cuando se va a registrar algo.
        _formulario = new Panel { Dock = DockStyle.Left, Width = AnchoTarjeta + 44, BackColor = Ui.Fondo, Padding = new Padding(0, 0, 12, 0), Visible = false };
        _formulario.Controls.Add(Formulario());
        var lista = new Panel { Dock = DockStyle.Fill, BackColor = Ui.Fondo };
        lista.Controls.Add(Lista());
        Controls.Add(lista);
        Controls.Add(_formulario);

        _destino.SelectedIndexChanged += (_, _) => CargarDestinatarios();
        _buscar.TextChanged += (_, _) => { _debounce.Stop(); _debounce.Start(); };
        _debounce.Tick += (_, _) => { _debounce.Stop(); Recargar(); };
        _soloPendientes.CheckedChanged += (_, _) => Recargar();
        _grid.CellDoubleClick += (_, e) => { if (e.RowIndex >= 0) Entregar(); };
        _grid.CellFormatting += (_, e) =>
        {
            if (e.RowIndex >= 0 && _grid.Rows[e.RowIndex].DataBoundItem is Fila { Envio.EsPrueba: true })
                e.CellStyle!.ForeColor = Ui.Ambar;
        };

        Load += (_, _) =>
        {
            Refrescar();
        };
    }

    private Control Formulario()
    {
        var p = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true,
            Padding = new Padding(0, 0, 12, 12), BackColor = Ui.Fondo,
        };
        p.Controls.Add(new Label { Text = "Recibir paquete", Font = Ui.H1, ForeColor = Ui.Navy, AutoSize = true, Margin = new Padding(0, 0, 0, 2) });
        p.Controls.Add(new Label
        {
            Text = "Registra lo que llegó y para quién. Después avisas y entregas.", AutoSize = true, ForeColor = Ui.Gris,
            Margin = new Padding(0, 0, 0, 12),
        });
        p.Controls.Add(Ui.Seccion(AnchoTarjeta,
            Ui.Paso(1, "¿Para quién es?"),
            Ui.Etiqueta("Apartamento u oficina * (escribe para buscar)", 0), _destino,
            Ui.Etiqueta("Destinatario *"), _destinatario));
        _prueba.Margin = new Padding(0, 10, 0, 0);
        p.Controls.Add(Ui.Seccion(AnchoTarjeta,
            Ui.Paso(2, "¿Qué llegó?"),
            Ui.Etiqueta("Descripción *", 0), _descripcion,
            Ui.Etiqueta("Remitente o transportadora"), _remitente,
            Ui.Etiqueta("N.° de guía"), _guia, _prueba));
        var acciones = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 2, 0, 0), BackColor = Ui.Fondo };
        acciones.Controls.Add(Ui.Boton("Guardar recepción", (_, _) => Guardar(), Ui.Estilo.Exito, 48));
        acciones.Controls.Add(Ui.Boton("Cancelar", (_, _) => Cerrar(), Ui.Estilo.Secundario, 48));
        p.Controls.Add(acciones);
        p.Controls.Add(new Label { Text = "Atajo: Ctrl + Enter guarda la recepción", AutoSize = true, ForeColor = Ui.Gris, Font = Ui.Pequena, Margin = new Padding(0, 6, 0, 0) });
        return p;
    }

    private const int AnchoTarjeta = 400;

    /// <summary>Deja el formulario listo para una recepción nueva (desde Inicio).</summary>
    public void NuevaRecepcion()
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

    private Control Lista()
    {
        var panel = Ui.Tarjeta(new Padding(16, 14, 16, 14));
        panel.Dock = DockStyle.Fill;
        Ui.DosLineas(_grid);
        Ui.AddColumn(_grid, nameof(Fila.Para), "Para", 120);
        Ui.AddColumn(_grid, nameof(Fila.Envio_), "Qué llegó", 120);
        Ui.AddColumn(_grid, nameof(Fila.Recibido), "Recibido", 80);
        Ui.AddColumn(_grid, nameof(Fila.Estado), "Estado", 120);

        var filtros = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = false, Padding = new Padding(0, 0, 0, 10), BackColor = Color.White };
        filtros.Controls.Add(new Label { Text = "Buscar:", AutoSize = true, Margin = new Padding(0, 6, 6, 0) });
        filtros.Controls.Add(_buscar);
        filtros.Controls.Add(_soloPendientes);
        filtros.Controls.Add(_conteo);

        var acciones = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = false, Padding = new Padding(0, 0, 0, 10), BackColor = Color.White };
        acciones.Controls.Add(new Label { Text = "Correspondencia", Font = Ui.H2, ForeColor = Ui.Navy, AutoSize = true, Margin = new Padding(0, 8, 16, 0) });
        acciones.Controls.Add(Ui.Boton("+  Recibir paquete", (_, _) => NuevaRecepcion(), Ui.Estilo.Exito));
        acciones.Controls.Add(Ui.Button("Avisar", (_, _) => Avisar()));
        acciones.Controls.Add(Ui.Button("Entregar", (_, _) => Entregar(), primary: true));
        if (_usuario.EsAdministrador)
            acciones.Controls.Add(Ui.Button("Eliminar prueba", (_, _) => EliminarPrueba()));
        acciones.Controls.Add(_resultado);

        panel.Controls.Add(_grid);
        panel.Controls.Add(filtros);
        panel.Controls.Add(acciones);
        return panel;
    }


    /// <summary>Llegaron datos de otra portería: con el formulario abierto solo se actualiza la lista, para no cambiarle nada al vigilante.</summary>
    public void RefrescarSinInterrumpir()
    {
        if (_formulario.Visible) Recargar();
        else Refrescar();
    }

    public void Refrescar()
    {
        var seleccionado = (_destino.SelectedItem as Place)?.Id;
        _destino.BeginUpdate();
        _destino.Items.Clear();
        _destino.Items.AddRange(_directorio.ListarDestinos().Cast<object>().ToArray());
        _destino.SelectedItem = _destino.Items.Cast<Place>().FirstOrDefault(p => p.Id == seleccionado);
        _destino.EndUpdate();
        CargarDestinatarios();
        Recargar();
    }

    public int ContarPendientes() => _service.ContarPendientes();

    private void CargarDestinatarios()
    {
        var previo = (_destinatario.SelectedItem as Contact)?.Id;
        _destinatario.Items.Clear();
        if (_destino.SelectedItem is Place p)
        {
            var contactos = _directorio.ContactosDe(p.Id);
            _destinatario.Items.AddRange(contactos.Cast<object>().ToArray());
            _destinatario.SelectedItem = contactos.FirstOrDefault(c => c.Id == previo)
                ?? (contactos.Count == 1 ? contactos[0] : null);
            _destinatario.Enabled = contactos.Count > 0;
        }
        else
        {
            _destinatario.Enabled = false;
        }
    }

    private void Recargar()
    {
        var envios = _service.Listar(new FiltroEnvios { Texto = _buscar.Text, SoloPendientes = _soloPendientes.Checked });
        _grid.DataSource = envios.Select(e => new Fila(
            $"{e.Destino}\n{e.Destinatario}",
            $"{e.Descripcion}{(e.EsPrueba ? " (prueba)" : "")}\n" +
                string.Join(" · ", new[] { e.Remitente, e.Guia is { Length: > 0 } g ? "guía " + g : null }.Where(x => !string.IsNullOrEmpty(x))),
            $"{Ui.Cuando(e.Recibido)}\n" + (e.RecibidoPor is { } rp ? "por " + rp : ""),
            e.Entregado is { } d
                ? $"Entregado {Ui.Cuando(d)}\na {e.EntregadoA}" + (e.EntregadoPor is { } ep ? $" · por {ep}" : "")
                : e.UltimoAviso is { } a
                    ? $"Avisado por {e.CanalUltimoAviso}\n{Ui.Cuando(a)}" + (e.Avisos > 1 ? $" · {e.Avisos} avisos" : "")
                    : "Pendiente\nsin aviso",
            e)).ToList();
        _conteo.Text = envios.Count == 0
            ? (_soloPendientes.Checked ? "Sin entregas pendientes" : "Sin coincidencias")
            : $"{envios.Count} envíos" + (envios.Count >= 300 ? " (los más recientes)" : "");
        Cambio?.Invoke(this, EventArgs.Empty);
    }

    private static string Hora(DateTime utc) => utc.ToLocalTime().ToString("dd/MM/yy HH:mm");

    private Envio? Seleccionado() => (_grid.CurrentRow?.DataBoundItem as Fila)?.Envio;

    private void Guardar()
    {
        if (_destino.SelectedItem is not Place destino)
        {
            Aviso("Selecciona un apartamento u oficina de la lista. Si no aparece, agrégalo en Directorio.");
            _destino.Focus();
            return;
        }
        if (_destinatario.SelectedItem is not Contact contacto)
        {
            Aviso(_destinatario.Enabled
                ? "Selecciona el destinatario."
                : "No hay residentes o empleados activos para ese destino. Agrega el destinatario en Directorio.");
            return;
        }
        Envio? e = null;
        if (!Ui.Try(this, () => e = _service.Recibir(new NuevaCorrespondencia
            {
                PlaceId = destino.Id,
                ContactId = contacto.Id,
                Remitente = _remitente.Text,
                Descripcion = _descripcion.Text,
                Guia = _guia.Text,
                EsPrueba = _prueba.Checked,
            })) || e is null)
            return;

        Cerrar();
        _buscar.Text = "";
        Recargar();
        _resultado.Text = $"✓ Recibido para {e.Destinatario} ({e.Destino})";
        SeleccionarEnvio(e.Id);
        // Siguiente paso natural: avisar al residente (si autorizó algún canal). Se puede cancelar.
        if (_service.CanalesAutorizados(e.Id).Count > 0) Avisar();
    }

    private void SeleccionarEnvio(long id)
    {
        foreach (DataGridViewRow row in _grid.Rows)
        {
            if (row.DataBoundItem is Fila f && f.Envio.Id == id)
            {
                _grid.CurrentCell = row.Cells[0];
                return;
            }
        }
    }

    private void Limpiar()
    {
        _destino.SelectedIndex = -1;
        _destino.Text = "";
        _remitente.Clear();
        _descripcion.Clear();
        _guia.Clear();
        _prueba.Checked = false;
        _destino.Focus();
    }

    private void Avisar()
    {
        if (Seleccionado() is not { } e) { Aviso("Selecciona un envío para avisar o registrar su entrega."); return; }
        if (!e.Pendiente) { Aviso("Esta correspondencia ya fue entregada."); return; }
        using var dlg = new AvisoDialog(_service, e);
        dlg.ShowDialog(this);
        if (dlg.Confirmado) { Recargar(); SeleccionarEnvio(e.Id); }
    }

    private void Entregar()
    {
        if (Seleccionado() is not { } e) { Aviso("Selecciona un envío para avisar o registrar su entrega."); return; }
        if (!e.Pendiente) { Aviso("Esta correspondencia ya fue entregada."); return; }
        using var dlg = new EntregaDialog(_service, e);
        if (dlg.ShowDialog(this) == DialogResult.OK) Recargar();
    }

    private void EliminarPrueba()
    {
        if (Seleccionado() is not { } e) return;
        if (!e.EsPrueba) { Aviso("Solo se pueden eliminar registros marcados como prueba."); return; }
        if (!Ui.Confirm(this, $"¿Eliminar el registro de prueba para {e.Destinatario} ({e.Descripcion})?", "Eliminar un registro de prueba")) return;
        if (Ui.Try(this, () => _service.EliminarPrueba(e.Id))) Recargar();
    }

    private void Aviso(string text) =>
        MessageBox.Show(this, text, "Correspondencia", MessageBoxButtons.OK, MessageBoxIcon.Information);

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == (Keys.Control | Keys.Enter) && _formulario.Visible) { Guardar(); return true; }
        if (keyData == (Keys.Control | Keys.N)) { NuevaRecepcion(); return true; }
        if (keyData == Keys.Escape && _formulario.Visible) { Cerrar(); return true; }
        if (keyData == (Keys.Control | Keys.F)) { _buscar.Focus(); _buscar.SelectAll(); return true; }
        return base.ProcessCmdKey(ref msg, keyData);
    }
}
