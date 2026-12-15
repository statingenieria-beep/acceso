using StatPorteria.Core.Datos;
using StatPorteria.Core.Usuarios;

namespace StatPorteria.App;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();
        Ui.IniciarEscala();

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

        var usuarios = new UsuariosService(db);
        while (true)
        {
            Usuario usuario;
            using (var acceso = new AccesoForm(usuarios))
            {
                if (acceso.ShowDialog() != DialogResult.OK || acceso.Usuario is null) return;
                usuario = acceso.Usuario;
            }

            if (usuarios.DebeCambiarContrasena(usuario))
            {
                using var cambio = new CambiarContrasenaDialog(usuarios, usuario, obligatorio: true);
                if (cambio.ShowDialog() != DialogResult.OK) continue;
            }

            using var main = new MainForm(db, usuarios, usuario);
            Application.Run(main);
            if (!main.CerrarSesion) return;
        }
    }
}
