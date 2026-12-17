using StatPorteria.Core.Common;
using StatPorteria.Core.Datos;
using StatPorteria.Core.Usuarios;
using StatPorteria.Core.Directorio;
using StatPorteria.Core.Excel;

namespace StatPorteria.App;

/// <summary>Pestaña Directorio: destinos (apartamentos u oficinas) y contactos (residentes o empleados).</summary>
internal sealed class DirectorioPage : UserControl
{
    private sealed record FilaDestino(long Id, string Tipo, string Nombre, int Contactos, string Estado, bool Activo, string Busqueda);

    private sealed record FilaContacto(long Id, string Nombre, string Tipo, string Destino, string Telefono, string Correo,
        string Avisos, string Estado, bool Activo, string Busqueda);

    private readonly DirectorioService _service;
    private readonly ImportadorDirectorio _importador;

    private readonly TabControl _tabs = new() { Dock = DockStyle.Fill };
    private readonly DataGridView _gridDestinos = Ui.Grid();
    private readonly DataGridView _gridContactos = Ui.Grid();
    private readonly TextBox _buscar = new() { Width = 280, PlaceholderText = "Buscar por nombre, destino o teléfono" };
    private readonly CheckBox _desactivados = new() { Text = "Incluir desactivados", AutoSize = true, Margin = new Padding(16, 6, 0, 0) };
    private readonly Label _conteo = new() { AutoSize = true, ForeColor = Color.DimGray, Margin = new Padding(16, 6, 0, 0) };
    private readonly System.Windows.Forms.Timer _debounce = new() { Interval = 200 };

    private List<Place> _destinos = [];
    private List<FilaDestino> _filasDestinos = [];
    private List<FilaContacto> _filasContactos = [];

    public DirectorioPage(BaseDeDatos db, Usuario usuario)
    {
        _service = new DirectorioService(db, usuario);
        _importador = new ImportadorDirectorio(db, usuario);
        Padding = new Padding(24, 20, 24, 20);
        BackColor = Color.White;

        Ui.AddColumn(_gridDestinos, nameof(FilaDestino.Tipo), "Tipo", 60);
        Ui.AddColumn(_gridDestinos, nameof(FilaDestino.Nombre), "Identificación", 160);
        Ui.AddColumn(_gridDestinos, nameof(FilaDestino.Contactos), "Contactos activos", 60);
        Ui.AddColumn(_gridDestinos, nameof(FilaDestino.Estado), "Estado", 60);

        Ui.AddColumn(_gridContactos, nameof(FilaContacto.Nombre), "Nombre", 150);
        Ui.AddColumn(_gridContactos, nameof(FilaContacto.Tipo), "Tipo", 60);
        Ui.AddColumn(_gridContactos, nameof(FilaContacto.Destino), "Destino", 120);
        Ui.AddColumn(_gridContactos, nameof(FilaContacto.Telefono), "Teléfono", 80);
        Ui.AddColumn(_gridContactos, nameof(FilaContacto.Correo), "Correo", 120);
        Ui.AddColumn(_gridContactos, nameof(FilaContacto.Avisos), "Avisos autorizados", 80);
        Ui.AddColumn(_gridContactos, nameof(FilaContacto.Estado), "Estado", 60);

        var tabContactos = new TabPage("Contactos");
        tabContactos.Controls.Add(_gridContactos);
        var tabDestinos = new TabPage("Destinos");
        tabDestinos.Controls.Add(_gridDestinos);
        _tabs.TabPages.Add(tabContactos);
        _tabs.TabPages.Add(tabDestinos);

        var acciones = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(0, 0, 0, 8), WrapContents = false };
        acciones.Controls.Add(Ui.Button("Nuevo", (_, _) => Nuevo(), primary: true));
        acciones.Controls.Add(Ui.Button("Editar", (_, _) => Editar()));
        acciones.Controls.Add(Ui.Button("Desactivar", (_, _) => Desactivar()));
        acciones.Controls.Add(Ui.Button("Eliminar", (_, _) => Eliminar()));
        acciones.Controls.Add(new Label { Width = 24 });
        acciones.Controls.Add(Ui.Button("Importar Excel", (_, _) => Importar()));
        acciones.Controls.Add(Ui.Button("Guardar plantilla", (_, _) => GuardarPlantilla()));

        var filtros = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(0, 0, 0, 8), WrapContents = false };
        filtros.Controls.Add(new Label { Text = "Buscar:", AutoSize = true, Margin = new Padding(0, 6, 6, 0) });
        filtros.Controls.Add(_buscar);
        filtros.Controls.Add(_desactivados);
        filtros.Controls.Add(_conteo);

        Controls.Add(_tabs);
        Controls.Add(filtros);
        Controls.Add(acciones);

        _buscar.TextChanged += (_, _) => { _debounce.Stop(); _debounce.Start(); };
        _debounce.Tick += (_, _) => { _debounce.Stop(); Filtrar(); };
        _desactivados.CheckedChanged += (_, _) => Recargar();
        _tabs.SelectedIndexChanged += (_, _) => Filtrar();
        _gridDestinos.CellDoubleClick += (_, e) => { if (e.RowIndex >= 0) Editar(); };
        _gridContactos.CellDoubleClick += (_, e) => { if (e.RowIndex >= 0) Editar(); };

        Load += (_, _) => Recargar();
    }

    private bool EnContactos => _tabs.SelectedIndex == 0;

    /// <summary>Vuelve a leer el directorio (al entrar a la pantalla o cuando llegan cambios del panel web).</summary>
    public void Refrescar() => Recargar();

    private void Recargar()
    {
        var incluir = _desactivados.Checked;
        _destinos = _service.ListarDestinos(incluirDesactivados: true).ToList();
        var porId = _destinos.ToDictionary(p => p.Id);
        var contactos = _service.ListarContactos(incluir);
        var activosPorDestino = contactos.Where(c => c.Active).GroupBy(c => c.PlaceId).ToDictionary(g => g.Key, g => g.Count());

        _filasDestinos = _destinos
            .Where(p => incluir || p.Active)
            .Select(p => new FilaDestino(p.Id, p.Kind.ToString(), p.Label, activosPorDestino.GetValueOrDefault(p.Id),
                p.Active ? "Activo" : "Desactivado", p.Active, TextKeys.Key(p.DisplayName)))
            .ToList();

        _filasContactos = contactos
            .Select(c =>
            {
                var destino = porId.TryGetValue(c.PlaceId, out var p) ? p.DisplayName : "(sin destino)";
                var avisos = string.Join(", ", new[] { c.WhatsAppOptIn ? "WhatsApp" : null, c.EmailOptIn ? "Correo" : null }
                    .Where(x => x is not null));
                return new FilaContacto(c.Id, c.FullName, c.Kind.ToString(), destino, c.Phone, c.Email ?? "",
                    avisos.Length == 0 ? "Ninguno" : avisos, c.Active ? "Activo" : "Desactivado", c.Active,
                    TextKeys.Key($"{c.FullName} {destino} {c.Phone} {c.Email}"));
            })
            .ToList();

        Filtrar();
    }

    private void Filtrar()
    {
        var q = TextKeys.Key(_buscar.Text);
        if (EnContactos)
        {
            var rows = q.Length == 0 ? _filasContactos : _filasContactos.Where(r => r.Busqueda.Contains(q)).ToList();
            _gridContactos.DataSource = rows;
            _conteo.Text = rows.Count == 0 ? "Sin resultados" : $"{rows.Count} contactos";
        }
        else
        {
            var rows = q.Length == 0 ? _filasDestinos : _filasDestinos.Where(r => r.Busqueda.Contains(q)).ToList();
            _gridDestinos.DataSource = rows;
            _conteo.Text = rows.Count == 0 ? "Sin resultados" : $"{rows.Count} destinos";
        }
    }

    private void Nuevo()
    {
        if (EnContactos)
        {
            var activos = _destinos.Where(p => p.Active).ToList();
            if (activos.Count == 0)
            {
                MessageBox.Show(this, "Primero agrega un apartamento u oficina en la pestaña Destinos.", "Falta un destino",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                _tabs.SelectedIndex = 1;
                return;
            }
            using var dlg = new ContactoDialog(_service, activos, null);
            if (dlg.ShowDialog(this) == DialogResult.OK) Recargar();
        }
        else
        {
            using var dlg = new DestinoDialog(_service, null);
            if (dlg.ShowDialog(this) == DialogResult.OK) Recargar();
        }
    }

    private void Editar()
    {
        if (EnContactos)
        {
            if (_gridContactos.CurrentRow?.DataBoundItem is not FilaContacto fila) return;
            if (!fila.Activo) { AvisoDesactivado(); return; }
            var contacto = _service.ListarContactos().FirstOrDefault(c => c.Id == fila.Id);
            if (contacto is null) { Recargar(); return; }
            using var dlg = new ContactoDialog(_service, _destinos.Where(p => p.Active).ToList(), contacto);
            if (dlg.ShowDialog(this) == DialogResult.OK) Recargar();
        }
        else
        {
            if (_gridDestinos.CurrentRow?.DataBoundItem is not FilaDestino fila) return;
            if (!fila.Activo) { AvisoDesactivado(); return; }
            var destino = _destinos.First(p => p.Id == fila.Id);
            using var dlg = new DestinoDialog(_service, destino);
            if (dlg.ShowDialog(this) == DialogResult.OK) Recargar();
        }
    }

    private void AvisoDesactivado() =>
        MessageBox.Show(this, "Este registro está desactivado. Su historial se conserva, pero no se puede editar.",
            "Registro desactivado", MessageBoxButtons.OK, MessageBoxIcon.Information);

    /// <summary>Borra el contacto o destino; si ya tiene visitas o correspondencia, se desactiva y su historial se conserva.</summary>
    private void Eliminar()
    {
        const string Nota = "\n\nSi ya tiene visitas o correspondencia registradas, se oculta y su historial se conserva para los reportes.";
        bool borrado = false;
        if (EnContactos)
        {
            if (_gridContactos.CurrentRow?.DataBoundItem is not FilaContacto fila) return;
            if (!Ui.Confirm(this, $"¿Eliminar a {fila.Nombre}?" + Nota, "Confirmar eliminación")) return;
            if (!Ui.Try(this, () => borrado = _service.EliminarContacto(fila.Id))) return;
        }
        else
        {
            if (_gridDestinos.CurrentRow?.DataBoundItem is not FilaDestino fila) return;
            if (!Ui.Confirm(this, $"¿Eliminar {fila.Tipo} {fila.Nombre} con sus contactos?" + Nota, "Confirmar eliminación")) return;
            if (!Ui.Try(this, () => borrado = _service.EliminarDestino(fila.Id))) return;
        }
        if (!borrado)
            MessageBox.Show(this, "Tenía registros, así que se ocultó y su historial se conserva.", "Portería STAT", MessageBoxButtons.OK, MessageBoxIcon.Information);
        Recargar();
    }

    private void Desactivar()
    {
        if (EnContactos)
        {
            if (_gridContactos.CurrentRow?.DataBoundItem is not FilaContacto fila || !fila.Activo) return;
            if (!Ui.Confirm(this, $"¿Desactivar a {fila.Nombre}?\n\nYa no aparecerá al registrar visitas ni correspondencia. El historial se conserva.",
                    "Confirmar desactivación")) return;
            if (Ui.Try(this, () => _service.DesactivarContacto(fila.Id))) Recargar();
        }
        else
        {
            if (_gridDestinos.CurrentRow?.DataBoundItem is not FilaDestino fila || !fila.Activo) return;
            if (!Ui.Confirm(this, $"¿Desactivar {fila.Tipo} {fila.Nombre}?\n\nYa no aparecerá al registrar visitas ni correspondencia. El historial se conserva.",
                    "Confirmar desactivación")) return;
            if (Ui.Try(this, () => _service.DesactivarDestino(fila.Id))) Recargar();
        }
    }

    private void GuardarPlantilla()
    {
        using var dlg = new SaveFileDialog
        {
            Title = "Guardar plantilla del directorio",
            Filter = "Libro de Excel (*.xlsx)|*.xlsx",
            FileName = "Plantilla Directorio STAT.xlsx",
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        if (Ui.Try(this, () => PlantillaDirectorio.Guardar(dlg.FileName)))
            MessageBox.Show(this, "Plantilla lista: " + dlg.FileName, "Plantilla del directorio",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private void Importar()
    {
        using var open = new OpenFileDialog
        {
            Title = "Elegir la plantilla Excel con destinos y contactos",
            Filter = "Libro de Excel (*.xlsx)|*.xlsx",
        };
        if (open.ShowDialog(this) != DialogResult.OK) return;

        List<FilaDirectorio> filas = [];
        List<ErrorFila> errores = [];
        ResumenImportacion? resumen = null;
        var ok = Ui.Try(this, () =>
        {
            Cursor = Cursors.WaitCursor;
            try
            {
                (filas, errores) = ImportadorDirectorio.Leer(open.FileName);
                resumen = _importador.VistaPrevia(filas);
                resumen.Errores.InsertRange(0, errores);
            }
            finally { Cursor = Cursors.Default; }
        });
        if (!ok || resumen is null) return;

        using var dlg = new ImportacionDialog(resumen);
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        ResumenImportacion? final = null;
        if (!Ui.Try(this, () => final = _importador.Aplicar(filas)) || final is null) return;
        if (final.Errores.Count > 0)
        {
            MessageBox.Show(this, "El directorio cambió mientras revisabas. No se aplicó nada; vuelve a importar.\n\n" +
                string.Join("\n", final.Errores.Take(5)), "Importación cancelada", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        else
        {
            MessageBox.Show(this, "Importación del directorio completada.", "Importación completada",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        Recargar();
    }
}
