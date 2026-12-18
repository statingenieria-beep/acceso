using StatPorteria.Core.Common;
using StatPorteria.Core.Datos;
using StatPorteria.Core.Respaldo;
using StatPorteria.Core.Sincronizacion;
using StatPorteria.Core.Usuarios;

namespace StatPorteria.App;

/// <summary>
/// Solo administradores: conecta este PC con el servidor de STAT (el NAS) usando el código de la licencia,
/// y muestra el estado de la sincronización.
/// </summary>
internal sealed class ServidorPage : UserControl
{
    private readonly SincronizacionService _sync;
    private readonly Usuario _usuario;
    private readonly Func<Task> _sincronizarAhora;
    private readonly Func<Task<string>>? _buscarActualizacion;
    private readonly BaseDeDatos _db;
    private readonly Func<byte[]?> _clave;
    private readonly Panel _tarjetaBorrar;
    private readonly Label _datosDe = new() { AutoSize = true, ForeColor = Ui.Texto, MaximumSize = new Size(640, 0) };

    private readonly Label _estado = new() { AutoSize = true, Font = Ui.H2, Margin = new Padding(0, 0, 0, 6) };
    private readonly Label _detalle = new() { AutoSize = true, ForeColor = Ui.Texto, MaximumSize = new Size(640, 0) };
    private readonly Label _error = new() { AutoSize = true, ForeColor = Ui.Ambar, MaximumSize = new Size(640, 0), Margin = new Padding(0, 8, 0, 0) };
    private readonly Panel _tarjetaEstado;
    private readonly Panel _tarjetaActivar;
    private readonly Button _botonSync;
    private readonly Button _botonActivar;

    private readonly TextBox _url = new() { Width = 420, Font = Ui.Grande, PlaceholderText = "https://porteria.mystatapp.com" };
    private readonly TextBox _codigo = new() { Width = 420, Font = Ui.Grande, CharacterCasing = CharacterCasing.Upper, PlaceholderText = "XXXX-XXXX-XXXX-XXXX" };
    private readonly TextBox _puesto = new() { Width = 420, Font = Ui.Grande, Text = "Portería principal", MaxLength = 60 };

    public ServidorPage(SincronizacionService sync, BaseDeDatos db, Usuario usuario, Func<Task> sincronizarAhora, Func<byte[]?> clave,
        Func<Task<string>>? buscarActualizacion = null)
    {
        _buscarActualizacion = buscarActualizacion;
        _sync = sync;
        _db = db;
        _clave = clave;
        _usuario = usuario;
        _sincronizarAhora = sincronizarAhora;
        BackColor = Ui.Fondo;
        Padding = new Padding(28, 22, 28, 22);

        var layout = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, BackColor = Ui.Fondo,
        };
        layout.Controls.Add(new Label { Text = "Servidor y nube", Font = Ui.H1, ForeColor = Ui.Navy, AutoSize = true, Margin = new Padding(0, 0, 0, 2) });
        layout.Controls.Add(new Label
        {
            Text = "Comparte el directorio, los usuarios, las visitas y la correspondencia con las demás porterías del edificio " +
                   "(otros PC y celulares) y con el panel web. Si no hay internet, el programa sigue funcionando y envía todo después. " +
                   "Las cédulas y las fotos viajan por conexión segura y se guardan cifradas.",
            AutoSize = true, MaximumSize = new Size(700, 0), ForeColor = Ui.Gris, Margin = new Padding(0, 0, 0, 16),
        });

        _botonSync = Ui.Boton("Sincronizar ahora", async (_, _) => await Sincronizar(), Ui.Estilo.Primario);
        var acciones = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 14, 0, 0), BackColor = Color.White };
        acciones.Controls.Add(_botonSync);
        acciones.Controls.Add(Ui.Boton("Desvincular este PC", (_, _) => Desvincular()));
        if (_buscarActualizacion is not null)
            acciones.Controls.Add(Ui.Boton($"Buscar actualización (tienes la {ServidorHttp.VersionPrograma})", async (s, _) =>
            {
                var b = (Control)s!;
                b.Enabled = false;
                try
                {
                    var mensaje = await _buscarActualizacion();
                    if (!IsDisposed) MessageBox.Show(this, mensaje, "Actualización del programa", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                finally { if (!b.IsDisposed) b.Enabled = true; }
            }));
        _tarjetaEstado = Ui.Seccion(680, _estado, _detalle, _error, acciones);
        layout.Controls.Add(_tarjetaEstado);

        _botonActivar = Ui.Boton("Activar este PC", async (_, _) => await Activar(), Ui.Estilo.Exito, 44);
        _botonActivar.Margin = new Padding(0, 16, 0, 0);
        _tarjetaActivar = Ui.Seccion(680,
            Ui.Paso(1, "Dirección del servidor"),
            Ui.Etiqueta("Usa la dirección segura (https), por ejemplo https://porteria.mystatapp.com.", 0),
            _url,
            Espacio(),
            Ui.Paso(2, "Código de activación"),
            Ui.Etiqueta("Lo genera STAT en el panel al crear la licencia del edificio.", 0),
            _codigo,
            Espacio(),
            Ui.Paso(3, "Nombre de este puesto"),
            Ui.Etiqueta("Para reconocer este PC en el panel, por ejemplo Portería principal.", 0),
            _puesto,
            _botonActivar);
        layout.Controls.Add(_tarjetaActivar);

        // Un PC que pasa a otro edificio empieza sin datos: nunca lleva el directorio ni los usuarios de un edificio a otro.
        var borrar = Ui.Boton("Borrar los datos de este PC", (_, _) => BorrarDatos());
        borrar.Margin = new Padding(0, 12, 0, 0);
        _tarjetaBorrar = Ui.Seccion(680, new Label { Text = "¿Vas a usar este PC en otro edificio?", Font = Ui.H2, AutoSize = true }, _datosDe, borrar);
        _tarjetaBorrar.Margin = new Padding(0, 16, 0, 0);
        layout.Controls.Add(_tarjetaBorrar);

        Controls.Add(layout);
    }

    private static Control Espacio() => new Panel { Height = 10, Width = 1, Margin = Padding.Empty };

    public void Refrescar()
    {
        var e = _sync.ObtenerEstado();
        _tarjetaActivar.Visible = !e.Activado;
        _tarjetaEstado.Visible = e.Activado;
        var anterior = e.Activado ? null : _sync.EdificioDeLosDatos();
        _tarjetaBorrar.Visible = anterior is not null;
        if (anterior is { } a)
            _datosDe.Text = $"Este PC tiene los datos del edificio «{a.Nombre}». Puedes activarlo de nuevo en ese mismo edificio. " +
                            "Para usarlo en otro, primero borra sus datos: se guarda una copia de seguridad y el programa vuelve a empezar desde cero.";
        if (!e.Activado) return;

        var l = e.Licencia;
        (_estado.Text, _estado.ForeColor) = e.EstadoLicencia switch
        {
            EstadoLicencia.Vigente => ("Conectado · licencia vigente", Ui.Verde),
            EstadoLicencia.PorVencer => ("Conectado · la licencia vence pronto", Ui.Ambar),
            EstadoLicencia.Vencida => ("Licencia vencida", Ui.Ambar),
            EstadoLicencia.Suspendida => ("Licencia suspendida", Ui.Ambar),
            EstadoLicencia.SinRenovar => ("Hace días que no se conecta con el servidor", Ui.Ambar),
            _ => ("Sin licencia", Ui.Ambar),
        };
        var lineas = new List<string>();
        if (l is not null)
        {
            lineas.Add($"Edificio: {l.Edificio}");
            lineas.Add($"Este puesto: {l.Puesto}");
            lineas.Add($"Licencia: vence el {l.Vence:dd/MM/yyyy} · {l.Puestos} puesto(s)");
        }
        lineas.Add($"Servidor: {e.Url}");
        lineas.Add("Última sincronización: " + (e.UltimaSync is { } u ? u.ToLocalTime().ToString("dd/MM/yyyy HH:mm") : "todavía no"));
        lineas.Add(e.Pendientes == 0 ? "Todo enviado." : $"Cambios por enviar: {e.Pendientes}");
        _detalle.Text = string.Join(Environment.NewLine, lineas);
        _error.Text = e.UltimoError ?? "";
        _error.Visible = e.UltimoError is not null;
    }

    private async Task Activar()
    {
        _botonActivar.Enabled = false;
        UseWaitCursor = true;
        try
        {
            var datos = await _sync.ActivarAsync(_usuario, _url.Text, _codigo.Text, _puesto.Text, ServidorHttp.Para);
            _codigo.Clear();
            MessageBox.Show(this, $"Listo. Este PC quedó activado para {datos.Edificio} como \"{datos.Puesto}\".\n\n" +
                                  "Ahora se enviarán los datos existentes; puede tardar un poco la primera vez.",
                "Portería STAT", MessageBoxButtons.OK, MessageBoxIcon.Information);
            Refrescar();
            await _sincronizarAhora();
        }
        catch (OtroEdificioException)
        {
            await CambiarDeEdificio();
        }
        catch (ValidationException ex)
        {
            MessageBox.Show(this, ex.Message, "No se pudo activar", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "No se pudo activar.\n\n" + ex.Message, "Portería STAT", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            UseWaitCursor = false;
            _botonActivar.Enabled = true;
            Refrescar();
        }
    }

    /// <summary>
    /// El código es de otro edificio: este PC empieza de cero con los datos de ese edificio, que se descargan del servidor.
    /// Los datos del edificio anterior quedan en una copia de seguridad y nunca se suben al nuevo.
    /// </summary>
    private async Task CambiarDeEdificio()
    {
        if (_sync.EdificioDeLosDatos() is not { } a) return;
        if (!Ui.Confirm(this, $"Este PC tiene los datos del edificio «{a.Nombre}» y el código es de otro edificio.\n\n" +
                              "Para no mezclarlos, se guarda una copia de seguridad, se borran de este PC los datos de «" + a.Nombre + "» " +
                              "(siguen en el servidor) y se descargan del servidor los datos del nuevo edificio: directorio, usuarios y registros.\n\n" +
                              "Al terminar, el programa se reinicia y se entra con los usuarios del nuevo edificio.\n\n¿Continuar?",
                "Cambiar este PC de edificio")) return;
        if (CopiarYBorrar() is not { } copia) return;
        try
        {
            var datos = await _sync.ActivarAsync(_usuario, _url.Text, _codigo.Text, _puesto.Text, ServidorHttp.Para);
            await _sincronizarAhora();
            var error = _sync.ObtenerEstado().UltimoError;
            MessageBox.Show(this, $"Listo. Este PC quedó activado para {datos.Edificio} como \"{datos.Puesto}\".\n\n" +
                                  (error is null ? "Se descargaron los datos del edificio. " : $"Aún no se pudieron descargar los datos ({error}); se descargarán al volver la conexión. ") +
                                  $"La copia del edificio anterior quedó en:\n{copia}\n\nEl programa se reinicia.",
                "Portería STAT", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (ValidationException ex)
        {
            MessageBox.Show(this, $"Los datos anteriores se borraron (la copia quedó en {copia}), pero no se pudo activar: {ex.Message}\n\n" +
                                  "El programa se reinicia; vuelve a activarlo en Servidor y nube.", "Portería STAT", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        Application.Restart();
        Environment.Exit(0);
    }

    /// <summary>Guarda la copia de seguridad y borra los datos de este PC. Devuelve la ruta de la copia, o null si no se pudo.</summary>
    private string? CopiarYBorrar()
    {
        if (_clave() is not { } clave)
        {
            MessageBox.Show(this, "No se pudo leer la clave de este PC para guardar la copia de seguridad. No se borró nada.", "Portería STAT",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return null;
        }
        string? copia = null;
        return Ui.Try(this, () =>
        {
            copia = new Respaldos(_db, _usuario).CopiaAntesDeBorrar(clave);
            _sync.BorrarDatosLocales(_usuario);
        }) ? copia : null;
    }

    private async Task Sincronizar()
    {
        _botonSync.Enabled = false;
        try { await _sincronizarAhora(); }
        finally
        {
            _botonSync.Enabled = true;
            Refrescar();
        }
    }

    private void Desvincular()
    {
        if (!Ui.Confirm(this, "¿Desvincular este PC del servidor? Los datos de este PC no se borran, pero dejarán de compartirse " +
                              "hasta que lo actives de nuevo con un código. Pide a STAT liberar el puesto en el panel.", "Desvincular")) return;
        if (Ui.Try(this, () => _sync.Desvincular(_usuario))) Refrescar();
    }

    private void BorrarDatos()
    {
        if (_sync.EdificioDeLosDatos() is not { } a) return;
        var pendientes = new Replicacion(_db).Pendientes(0);
        if (!Ui.Confirm(this, $"Se borrarán de este PC el directorio, los usuarios, las visitas, la correspondencia y las fotos de «{a.Nombre}». " +
                              "Los datos del edificio siguen en el servidor." +
                              (pendientes > 0 ? $"\n\nOjo: hay {pendientes} cambio(s) que no alcanzaron a enviarse; solo quedarán en la copia." : "") +
                              "\n\nAntes se guarda una copia de seguridad en este PC. Después el programa se reinicia y pide crear el primer administrador.\n\n¿Continuar?",
                "Borrar los datos de este PC")) return;
        if (CopiarYBorrar() is not { } copia) return;
        MessageBox.Show(this, $"Listo. La copia quedó en:\n{copia}\n\nEl programa se reinicia para empezar desde cero.", "Portería STAT",
            MessageBoxButtons.OK, MessageBoxIcon.Information);
        Application.Restart();
        Environment.Exit(0);
    }
}
