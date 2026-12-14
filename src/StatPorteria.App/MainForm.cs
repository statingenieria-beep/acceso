using StatPorteria.Core.Datos;

namespace StatPorteria.App;

internal sealed class MainForm : Form
{
    public MainForm(BaseDeDatos db)
    {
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
        void Ubicar() => contadores.Location = new Point(header.Width - contadores.Width - 24, 22);
        header.Resize += (_, _) => Ubicar();

        var tabs = new TabControl { Dock = DockStyle.Fill, Padding = new Point(16, 6) };
        var visitantesPage = new VisitantesPage(db) { Dock = DockStyle.Fill };
        var correspondenciaPage = new CorrespondenciaPage(db) { Dock = DockStyle.Fill };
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
        var directorio = new TabPage("Directorio");
        directorio.Controls.Add(new DirectorioPage(db) { Dock = DockStyle.Fill });
        tabs.TabPages.Add(directorio);
        tabs.TabPages.Add(Pendiente("Reportes", "Los reportes y copias de seguridad llegan en la etapa 4."));
        tabs.SelectedIndexChanged += (_, _) =>
        {
            if (tabs.SelectedTab == visitantes) visitantesPage.Refrescar();
            else if (tabs.SelectedTab == correspondencia) correspondenciaPage.Refrescar();
        };

        var status = new StatusStrip();
        status.Items.Add(new ToolStripStatusLabel("Modo local · Datos en " + db.Path));

        Controls.Add(tabs);
        Controls.Add(header);
        Controls.Add(status);
    }

    private static TabPage Pendiente(string title, string text)
    {
        var page = new TabPage(title);
        page.Controls.Add(new Label
        {
            Text = text,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleCenter,
            ForeColor = Color.DimGray,
        });
        return page;
    }
}
