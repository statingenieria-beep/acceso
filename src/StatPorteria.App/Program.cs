using StatPorteria.Core.Datos;

namespace StatPorteria.App;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();

        var ruta = BaseDeDatos.RutaPorDefecto();
        byte[] clave;
        try
        {
            clave = ClaveLocal.ObtenerDatos(Path.GetDirectoryName(ruta)!);
        }
        catch (Exception)
        {
            MessageBox.Show(
                "No se pudo abrir la clave de los datos de STAT Portería con este usuario de Windows.\n\n" +
                "Abre la aplicación con el usuario de Windows que la instaló, o restaura una copia de seguridad con contraseña.",
                "STAT Portería", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        BaseDeDatos db;
        try
        {
            db = new BaseDeDatos(ruta, clave);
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
