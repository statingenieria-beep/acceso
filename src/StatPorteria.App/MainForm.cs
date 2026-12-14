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

        var tabs = new TabControl { Dock = DockStyle.Fill, Padding = new Point(16, 6) };
        tabs.TabPages.Add(Pendiente("Visitantes", "El registro de visitantes llega en la etapa 2."));
        tabs.TabPages.Add(Pendiente("Correspondencia", "La recepción y entrega de correspondencia llega en la etapa 3."));
        var directorio = new TabPage("Directorio");
        directorio.Controls.Add(new DirectorioPage(db) { Dock = DockStyle.Fill });
        tabs.TabPages.Add(directorio);
        tabs.TabPages.Add(Pendiente("Reportes", "Los reportes y copias de seguridad llegan en la etapa 4."));
        tabs.SelectedTab = directorio;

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
