using StatPorteria.Core.Datos;

namespace StatPorteria.App;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();

        BaseDeDatos db;
        try
        {
            db = new BaseDeDatos(BaseDeDatos.RutaPorDefecto());
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                "No se pudo abrir la base de datos de STAT Portería.\n\n" + ex.Message,
                "STAT Portería", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        Application.Run(new MainForm(db));
    }
}
