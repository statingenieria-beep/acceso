using System.Globalization;
using StatPorteria.Core.Correspondencia;
using StatPorteria.Core.Datos;
using StatPorteria.Core.Usuarios;
using StatPorteria.Core.Visitas;

namespace StatPorteria.App;

/// <summary>
/// Pantalla principal del turno: un campo para escanear la cédula, accesos rápidos, contadores del día y las
/// listas de visitantes dentro y paquetes por entregar, cada uno con su botón de acción.
/// </summary>
internal sealed class InicioPage : UserControl
{
    private const int MaxFilas = 40;
    private static readonly CultureInfo Es = CultureInfo.GetCultureInfo("es-CO");

    private readonly VisitasService _visitas;
    private readonly CorrespondenciaService _correspondencia;
    private readonly Usuario _usuario;

    private readonly Label _saludo = new() { AutoSize = true, Font = Ui.H1, ForeColor = Ui.Navy, Margin = Padding.Empty };
    private readonly Label _fecha = new() { AutoSize = true, ForeColor = Ui.Gris, Margin = new Padding(2, 0, 0, 0) };
    private readonly TextBox _cedula = new()
    {
        Font = Ui.Grande, MaxLength = 20, Dock = DockStyle.Fill,
        PlaceholderText = "Escanea o escribe la cédula del visitante y presiona Enter",
    };
    private readonly Label _dentro = Numero(Ui.Navy);
    private readonly Label _pendientes = Numero(Ui.Ambar);
    private readonly Label _hoy = Numero(Ui.Navy);
    private readonly Panel _listaVisitas = new() { Dock = DockStyle.Fill, AutoScroll = true, BackColor = Color.White };
    private readonly Panel _listaPaquetes = new() { Dock = DockStyle.Fill, AutoScroll = true, BackColor = Color.White };
    private readonly System.Windows.Forms.Timer _reloj = new() { Interval = 30_000 };

    /// <summary>Pide abrir el formulario de ingreso, con la cédula escaneada si la hay.</summary>
    public event Action<string?>? NuevoIngreso;
    public event Action? NuevaRecepcion;
    public event EventHandler? Cambio;

    public InicioPage(BaseDeDatos db, Usuario usuario)
    {
        _usuario = usuario;
        _visitas = new VisitasService(db, usuario);
        _correspondencia = new CorrespondenciaService(db, usuario);
        BackColor = Ui.Fondo;
        Padding = new Padding(24, 20, 24, 20);

        var raiz = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, BackColor = Ui.Fondo };
        raiz.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        raiz.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        raiz.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        raiz.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var encabezado = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Margin = new Padding(0, 0, 0, 14) };
        encabezado.Controls.Add(_saludo);
        encabezado.Controls.Add(_fecha);
        raiz.Controls.Add(encabezado);

        // Escanear cédula + accesos rápidos
        var busqueda = Ui.Tarjeta(new Padding(16, 14, 16, 14));
        busqueda.Dock = DockStyle.Top;
        busqueda.Height = 76;
        busqueda.Margin = new Padding(0, 0, 0, 14);
        var filaBusqueda = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, BackColor = Color.White };
        filaBusqueda.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        filaBusqueda.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        filaBusqueda.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _cedula.Margin = new Padding(0, 8, 12, 0);
        filaBusqueda.Controls.Add(_cedula, 0, 0);
        var ingreso = Ui.Boton("Registrar ingreso", (_, _) => PedirIngreso(), Ui.Estilo.Primario, 46);
        var paquete = Ui.Boton("Recibir paquete", (_, _) => NuevaRecepcion?.Invoke(), Ui.Estilo.Secundario, 46);
        paquete.Margin = Padding.Empty;
        filaBusqueda.Controls.Add(ingreso, 1, 0);
        filaBusqueda.Controls.Add(paquete, 2, 0);
        busqueda.Controls.Add(filaBusqueda);
        raiz.Controls.Add(busqueda);

        // Contadores
        var contadores = new TableLayoutPanel { Dock = DockStyle.Top, ColumnCount = 3, RowCount = 1, Height = 92, Margin = new Padding(0, 0, 0, 14), BackColor = Ui.Fondo };
        for (var i = 0; i < 3; i++) contadores.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33f));
        contadores.Controls.Add(Contador("Visitantes dentro", _dentro, new Padding(0, 0, 7, 0)), 0, 0);
        contadores.Controls.Add(Contador("Paquetes por entregar", _pendientes, new Padding(7, 0, 7, 0)), 1, 0);
        contadores.Controls.Add(Contador("Ingresos hoy", _hoy, new Padding(7, 0, 0, 0)), 2, 0);
        raiz.Controls.Add(contadores);

        // Listas
        var listas = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = Ui.Fondo, Margin = Padding.Empty };
        listas.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        listas.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        listas.Controls.Add(Seccion("Visitantes dentro ahora", _listaVisitas, new Padding(0, 0, 7, 0)), 0, 0);
        listas.Controls.Add(Seccion("Paquetes por entregar", _listaPaquetes, new Padding(7, 0, 0, 0)), 1, 0);
        raiz.Controls.Add(listas);

        Controls.Add(raiz);

        _cedula.KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.Enter) return;
            e.SuppressKeyPress = true;
            PedirIngreso();
        };
        _reloj.Tick += (_, _) => ActualizarFecha();
        VisibleChanged += (_, _) => { _reloj.Enabled = Visible; if (Visible) _cedula.Focus(); };
        Disposed += (_, _) => _reloj.Dispose();
    }

    private static Label Numero(Color color) =>
        new() { AutoSize = true, Font = Ui.Numero, ForeColor = color, Text = "0", Margin = Padding.Empty };

    private static Control Contador(string titulo, Label numero, Padding margen)
    {
        var t = Ui.Tarjeta(new Padding(18, 12, 18, 12));
        t.Dock = DockStyle.Fill;
        t.Margin = margen;
        var f = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, BackColor = Color.White };
        f.Controls.Add(new Label { Text = titulo, AutoSize = true, ForeColor = Ui.Gris, Margin = Padding.Empty });
        f.Controls.Add(numero);
        t.Controls.Add(f);
        return t;
    }

    private static Control Seccion(string titulo, Panel lista, Padding margen)
    {
        var t = Ui.Tarjeta(new Padding(18, 14, 18, 14));
        t.Dock = DockStyle.Fill;
        t.Margin = margen;
        t.Controls.Add(lista);
        t.Controls.Add(new Label { Text = titulo, Dock = DockStyle.Top, Height = 34, Font = Ui.H2, ForeColor = Ui.Navy });
        return t;
    }

    private void PedirIngreso()
    {
        var cedula = _cedula.Text.Trim();
        _cedula.Clear();
        NuevoIngreso?.Invoke(cedula.Length == 0 ? null : cedula);
    }

    private void ActualizarFecha()
    {
        var ahora = DateTime.Now;
        var saludo = ahora.Hour < 12 ? "Buenos días" : ahora.Hour < 19 ? "Buenas tardes" : "Buenas noches";
        var nombre = _usuario.Nombre.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        _saludo.Text = $"{saludo}, {Es.TextInfo.ToTitleCase(nombre.ToLower(Es))}";
        _fecha.Text = Es.TextInfo.ToTitleCase(ahora.ToString("dddd d 'de' MMMM", Es)) + " · " + ahora.ToString("h:mm tt", Es);
    }

    public void Refrescar()
    {
        ActualizarFecha();
        IReadOnlyList<Visita> dentro = [];
        IReadOnlyList<Envio> pendientes = [];
        var hoy = 0;
        if (!Ui.Try(this, () =>
            {
                dentro = _visitas.Listar(new FiltroVisitas { SoloDentro = true, Limite = 500 });
                pendientes = _correspondencia.Listar(new FiltroEnvios { SoloPendientes = true, Limite = 500 });
                hoy = _visitas.ContarIngresosDesde(DateTime.Today);
            }))
            return;

        _dentro.Text = dentro.Count.ToString(Es);
        _pendientes.Text = pendientes.Count.ToString(Es);
        _hoy.Text = hoy.ToString(Es);

        Llenar(_listaVisitas, dentro.Count, "Nadie dentro en este momento.", dentro.Take(MaxFilas).Select(v => Fila(
            Iniciales(v.NombreCompleto), Ui.Seleccion, Ui.Navy,
            v.NombreCompleto + (v.EsPrueba ? " (prueba)" : ""),
            $"{v.Destino} · entró {Hora(v.Ingreso)}" + (v.Placa is { } p ? $" · placa {p}" : ""),
            Ui.Boton("Salida", (_, _) => Salida(v), Ui.Estilo.Secundario))));

        Llenar(_listaPaquetes, pendientes.Count, "No hay paquetes por entregar.", pendientes.Take(MaxFilas).Select(e => Fila(
            "▣", Color.FromArgb(0xFD, 0xEF, 0xD9), Color.FromArgb(0x8A, 0x4B, 0x08),
            $"{e.Destino} · {e.Destinatario}",
            $"{e.Descripcion}" + (e.Remitente is { } r ? $" · {r}" : "") +
            (e.UltimoAviso is { } a ? $" · avisado {Hora(a)}" : " · sin aviso"),
            Ui.Boton("Avisar", (_, _) => Avisar(e), Ui.Estilo.Secundario),
            Ui.Boton("Entregar", (_, _) => Entregar(e), Ui.Estilo.Oscuro))));
        Cambio?.Invoke(this, EventArgs.Empty);
    }

    public int ContarDentro() => int.TryParse(_dentro.Text, out var n) ? n : 0;

    private static void Llenar(Panel lista, int total, string vacio, IEnumerable<Control> filas)
    {
        lista.SuspendLayout();
        foreach (Control c in lista.Controls) c.Dispose();
        lista.Controls.Clear();
        var todas = filas.ToList();
        if (todas.Count == 0)
            lista.Controls.Add(new Label { Text = vacio, Dock = DockStyle.Top, Height = 40, ForeColor = Ui.Gris });
        if (total > todas.Count)
            lista.Controls.Add(new Label { Text = $"Y {total - todas.Count} más: búscalos en su pestaña.", Dock = DockStyle.Top, Height = 32, ForeColor = Ui.Gris });
        // Dock=Top apila al revés del orden en que se agregan.
        for (var i = todas.Count - 1; i >= 0; i--) lista.Controls.Add(todas[i]);
        foreach (Control c in lista.Controls) Ui.Escalar(c); // se crean después de escalar la ventana
        lista.ResumeLayout();
    }

    private static Control Fila(string icono, Color fondoIcono, Color colorIcono, string titulo, string detalle, params Button[] botones)
    {
        var fila = new TableLayoutPanel
        {
            Dock = DockStyle.Top, Height = 62, ColumnCount = 3, RowCount = 1, BackColor = Color.White,
            Padding = new Padding(0, 8, 0, 8),
        };
        fila.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 52));
        fila.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        fila.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        fila.Paint += (_, e) =>
        {
            using var pen = new Pen(Ui.Linea);
            e.Graphics.DrawLine(pen, 0, 0, fila.Width, 0);
        };
        fila.Resize += (_, _) => fila.Invalidate();

        var circulo = new Label { Text = icono, Size = new Size(40, 40), Margin = new Padding(0, 3, 0, 0), Font = Ui.Bold, ForeColor = colorIcono };
        circulo.Paint += (_, e) =>
        {
            e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            e.Graphics.Clear(Color.White);
            using var br = new SolidBrush(fondoIcono);
            e.Graphics.FillEllipse(br, 0, 0, circulo.Width - 1, circulo.Height - 1);
            TextRenderer.DrawText(e.Graphics, circulo.Text, Ui.Bold, circulo.ClientRectangle, colorIcono,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        };
        fila.Controls.Add(circulo, 0, 0);

        var textos = new Panel { Dock = DockStyle.Fill, BackColor = Color.White, Margin = new Padding(0, 0, 8, 0) };
        textos.Controls.Add(new Label { Text = detalle, Dock = DockStyle.Top, Height = 20, ForeColor = Ui.Gris, Font = Ui.Pequena, AutoEllipsis = true });
        textos.Controls.Add(new Label { Text = titulo, Dock = DockStyle.Top, Height = 24, Font = Ui.Bold, ForeColor = Ui.Texto, AutoEllipsis = true });
        fila.Controls.Add(textos, 1, 0);

        var acciones = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty, BackColor = Color.White };
        foreach (var b in botones) acciones.Controls.Add(b);
        if (botones.Length > 0) botones[^1].Margin = Padding.Empty;
        fila.Controls.Add(acciones, 2, 0);
        return fila;
    }

    private static string Iniciales(string nombre) =>
        string.Concat(nombre.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(2).Select(p => char.ToUpperInvariant(p[0])));

    private static string Hora(DateTime utc)
    {
        var local = utc.ToLocalTime();
        return local.Date == DateTime.Today ? local.ToString("h:mm tt", Es) : local.ToString("dd/MM h:mm tt", Es);
    }

    private void Salida(Visita v)
    {
        if (!Ui.Confirm(this, $"¿Registrar la salida de {v.NombreCompleto}?", "Registrar salida")) return;
        if (Ui.Try(this, () => _visitas.RegistrarSalida(v.Id))) Refrescar();
    }

    private void Avisar(Envio e)
    {
        using var dlg = new AvisoDialog(_correspondencia, e);
        dlg.ShowDialog(this);
        Refrescar();
    }

    private void Entregar(Envio e)
    {
        using var dlg = new EntregaDialog(_correspondencia, e);
        if (dlg.ShowDialog(this) == DialogResult.OK) Refrescar();
    }
}
