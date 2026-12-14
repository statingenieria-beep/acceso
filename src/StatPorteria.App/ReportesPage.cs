using System.Diagnostics;
using System.Globalization;
using StatPorteria.Core.Datos;
using StatPorteria.Core.Usuarios;
using StatPorteria.Core.Reportes;
using StatPorteria.Core.Respaldo;

namespace StatPorteria.App;

/// <summary>Pestaña Reportes: reporte mensual en Excel y copias de seguridad.</summary>
internal sealed class ReportesPage : UserControl
{
    private static readonly CultureInfo Es = CultureInfo.GetCultureInfo("es-CO");

    private readonly BaseDeDatos _db;
    private readonly Respaldos _respaldos;
    private readonly Func<byte[]?> _claveLocal;

    private readonly ComboBox _mes = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 140 };
    private readonly NumericUpDown _anio = new() { Minimum = 2020, Maximum = 2100, Width = 80 };
    private readonly CheckBox _pruebas = new() { Text = "Incluir registros marcados como prueba", AutoSize = true, Margin = new Padding(16, 6, 0, 0) };
    private readonly Label _resultado = new() { AutoSize = true, ForeColor = Color.DimGray, MaximumSize = new Size(700, 0) };
    private readonly ListBox _automaticas = new() { Width = 420, Height = 160 };
    private readonly Label _estadoCopias = new() { AutoSize = true, ForeColor = Color.DimGray, MaximumSize = new Size(700, 0) };

    private readonly Usuario _usuario;

    public ReportesPage(BaseDeDatos db, Usuario usuario, Func<byte[]?> claveLocal)
    {
        _db = db;
        _usuario = usuario;
        _respaldos = new Respaldos(db, usuario);
        _claveLocal = claveLocal;
        BackColor = Color.White;
        Padding = new Padding(20);
        AutoScroll = true;

        for (var m = 1; m <= 12; m++) _mes.Items.Add(Es.TextInfo.ToTitleCase(Es.DateTimeFormat.GetMonthName(m)));
        var hoy = DateTime.Today;
        _mes.SelectedIndex = hoy.Month - 1;
        _anio.Value = hoy.Year;

        var layout = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true };

        layout.Controls.Add(Titulo("REPORTE MENSUAL"));
        layout.Controls.Add(Nota("Incluye las visitas con ingreso o salida en el mes y los envíos con recepción, aviso o entrega en el mes. " +
                                 "Las cédulas se exportan enmascaradas."));
        var fila = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 8, 0, 0) };
        fila.Controls.Add(new Label { Text = "Mes:", AutoSize = true, Margin = new Padding(0, 6, 6, 0) });
        fila.Controls.Add(_mes);
        fila.Controls.Add(_anio);
        fila.Controls.Add(_pruebas);
        layout.Controls.Add(fila);
        var exportar = Ui.Button("Exportar a Excel", (_, _) => Exportar(), primary: true);
        exportar.Margin = new Padding(0, 10, 0, 0);
        layout.Controls.Add(exportar);
        _resultado.Margin = new Padding(0, 8, 0, 0);
        layout.Controls.Add(_resultado);

        layout.Controls.Add(Titulo("COPIAS DE SEGURIDAD", top: 32));
        layout.Controls.Add(Nota("Las copias incluyen el directorio, las visitas, la correspondencia y las fotos, y van cifradas. " +
                                 "Guarda una copia con contraseña fuera de este PC (USB o nube): es la que sirve si el PC falla."));
        var copias = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 10, 0, 0) };
        copias.Controls.Add(Ui.Button("Crear copia con contraseña…", (_, _) => CrearCopia(), primary: true));
        copias.Controls.Add(Ui.Button("Restaurar desde archivo…", (_, _) => RestaurarArchivo()));
        layout.Controls.Add(copias);

        layout.Controls.Add(new Label { Text = "Copias automáticas de este PC (una por día, se conservan 14):", AutoSize = true, Margin = new Padding(0, 16, 0, 4) });
        layout.Controls.Add(_automaticas);
        var auto = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 6, 0, 0) };
        auto.Controls.Add(Ui.Button("Restaurar la seleccionada", (_, _) => RestaurarAutomatica()));
        auto.Controls.Add(Ui.Button("Abrir carpeta", (_, _) => AbrirCarpeta()));
        layout.Controls.Add(auto);
        _estadoCopias.Margin = new Padding(0, 8, 0, 0);
        layout.Controls.Add(_estadoCopias);

        Controls.Add(layout);
        Load += (_, _) => Refrescar();
    }

    private static Label Titulo(string text, int top = 0) =>
        new() { Text = text, Font = Ui.Bold, ForeColor = Ui.Navy, AutoSize = true, Margin = new Padding(0, top, 0, 4) };

    private static Label Nota(string text) =>
        new() { Text = text, AutoSize = true, MaximumSize = new Size(700, 0), ForeColor = Color.DimGray };

    public void Refrescar()
    {
        _automaticas.Items.Clear();
        foreach (var c in _respaldos.ListarAutomaticas())
            _automaticas.Items.Add(new Item(c, $"{c.Fecha:dd/MM/yyyy HH:mm} · {c.Bytes / 1024.0 / 1024.0:0.0} MB"));
        if (_automaticas.Items.Count == 0) _estadoCopias.Text = "Aún no hay copias automáticas.";
    }

    private sealed record Item(CopiaAutomatica Copia, string Texto)
    {
        public override string ToString() => Texto;
    }

    private void Exportar()
    {
        var mes = _mes.SelectedIndex + 1;
        var anio = (int)_anio.Value;
        ReporteMensual? r = null;
        if (!Ui.Try(this, () => r = ReporteMensual.Generar(_db, _usuario, anio, mes, _pruebas.Checked)) || r is null) return;
        if (r.Visitas + r.Envios == 0)
        {
            _resultado.Text = "Sin movimientos para exportar en ese mes.";
            return;
        }
        using var dlg = new SaveFileDialog { Filter = "Libro de Excel (*.xlsx)|*.xlsx", FileName = r.NombreSugerido, Title = "Guardar reporte mensual" };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        if (Ui.Try(this, () => r.Guardar(dlg.FileName)))
            _resultado.Text = $"{r.Visitas} visitas y {r.Envios} envíos. Excel guardado en {dlg.FileName}";
    }

    private void CrearCopia()
    {
        using var pass = new ContrasenaDialog(nueva: true);
        if (pass.ShowDialog(this) != DialogResult.OK) return;
        using var dlg = new SaveFileDialog
        {
            Title = "Guardar copia de seguridad de STAT Portería",
            Filter = $"Copia de STAT Portería (*{Respaldos.Extension})|*{Respaldos.Extension}",
            FileName = $"STAT-Porteria-copia-{DateTime.Now:yyyyMMdd-HHmm}{Respaldos.Extension}",
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        Cursor = Cursors.WaitCursor;
        try
        {
            if (Ui.Try(this, () => _respaldos.CrearConContrasena(dlg.FileName, pass.Contrasena)))
                _estadoCopias.Text = "Se guardó la copia: " + dlg.FileName;
        }
        finally { Cursor = Cursors.Default; }
    }

    private void RestaurarArchivo()
    {
        using var dlg = new OpenFileDialog
        {
            Title = "Elegir copia de seguridad",
            Filter = $"Copia de STAT Portería (*{Respaldos.Extension})|*{Respaldos.Extension}",
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        ArchivoCifrado.Tipo tipo = default;
        if (!Ui.Try(this, () => tipo = ArchivoCifrado.LeerTipo(dlg.FileName))) return;
        string? contrasena = null;
        if (tipo == ArchivoCifrado.Tipo.Contrasena)
        {
            using var pass = new ContrasenaDialog(nueva: false);
            if (pass.ShowDialog(this) != DialogResult.OK) return;
            contrasena = pass.Contrasena;
        }
        Restaurar(dlg.FileName, contrasena);
    }

    private void RestaurarAutomatica()
    {
        if (_automaticas.SelectedItem is not Item item)
        {
            MessageBox.Show(this, "Selecciona una copia de la lista.", "Copias automáticas", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        Restaurar(item.Copia.Ruta, null);
    }

    private void Restaurar(string ruta, string? contrasena)
    {
        var clave = _claveLocal();
        ResumenCopia? resumen = null;
        Cursor = Cursors.WaitCursor;
        try
        {
            if (!Ui.Try(this, () => resumen = _respaldos.Revisar(ruta, contrasena, clave)) || resumen is null) return;
        }
        finally { Cursor = Cursors.Default; }

        var texto =
            "La copia contiene:\n" +
            $"  • {resumen.Destinos} destinos y {resumen.Contactos} contactos\n" +
            $"  • {resumen.Visitas} visitas y {resumen.Envios} envíos\n" +
            $"  • {resumen.Fotos} fotos\n" +
            (resumen.Fecha is { } f ? $"  • Último movimiento: {f:dd/MM/yyyy HH:mm}\n" : "") +
            "\nSe reemplazarán TODOS los datos actuales por los de la copia. Antes se guarda una copia del estado actual " +
            "en Copias (\"antes-de-restaurar\").\n\nAl terminar, STAT Portería se reiniciará.\n\n¿Restaurar?";
        if (!Ui.Confirm(this, texto, "Restaurar copia de seguridad")) return;

        Cursor = Cursors.WaitCursor;
        try
        {
            byte[]? claveDatos = null;
            if (!Ui.Try(this, () => claveDatos = _respaldos.Restaurar(ruta, contrasena, clave))) return;
            if (claveDatos is not null)
                ClaveLocal.GuardarDatos(Path.GetDirectoryName(_db.Path)!, claveDatos);
        }
        finally { Cursor = Cursors.Default; }

        MessageBox.Show(this, "Copia restaurada. STAT Portería se reiniciará.", "Restauración completada",
            MessageBoxButtons.OK, MessageBoxIcon.Information);
        Application.Restart();
    }

    private void AbrirCarpeta()
    {
        Directory.CreateDirectory(_respaldos.CarpetaAutomaticas);
        Ui.Try(this, () => Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_respaldos.CarpetaAutomaticas}\"") { UseShellExecute = true }));
    }
}
