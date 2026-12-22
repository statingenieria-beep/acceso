using System.Diagnostics;
using StatPorteria.Core.Common;
using StatPorteria.Core.Datos;
using StatPorteria.Core.Directorio;
using StatPorteria.Core.Sincronizacion;
using StatPorteria.Core.Usuarios;

namespace StatPorteria.App;

/// <summary>
/// Reenvía a un residente su enlace personal de visitas por WhatsApp. Lo puede hacer el vigilante: es el mismo enlace
/// que el residente ya tenía (no se cambia). Necesita internet porque el enlace lo entrega el servidor.
/// </summary>
internal sealed class EnlaceResidenteDialog : Form
{
    private readonly BaseDeDatos _db;
    private readonly DirectorioService _directorio;
    private readonly ComboBox _destino = new()
    {
        Width = 380, DropDownStyle = ComboBoxStyle.DropDown,
        AutoCompleteMode = AutoCompleteMode.SuggestAppend, AutoCompleteSource = AutoCompleteSource.ListItems,
        DisplayMember = nameof(Place.DisplayName),
    };
    private readonly ComboBox _contacto = new() { Width = 380, DropDownStyle = ComboBoxStyle.DropDownList, DisplayMember = nameof(Contact.FullName) };
    private readonly TextBox _mensaje = new() { Width = 380, Height = 130, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Visible = false };
    private readonly Button _preparar;
    private readonly Button _whatsapp;
    private readonly Button _copiar;
    private EnlaceResidente? _enlace;

    public EnlaceResidenteDialog(BaseDeDatos db, Usuario usuario)
    {
        _db = db;
        _directorio = new DirectorioService(db, usuario);
        Text = "Enviar enlace de visitas";
        Font = Ui.Base;
        BackColor = Color.White;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(Ui.Px(20), Ui.Px(16), Ui.Px(20), Ui.Px(16));

        var layout = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
        layout.Controls.Add(new Label { Text = "Enlace de visitas del residente", Font = Ui.H2, ForeColor = Ui.Navy, AutoSize = true });
        layout.Controls.Add(new Label
        {
            Text = "Si un residente perdió su enlace para autorizar visitas, envíaselo otra vez a su WhatsApp.\nEs el mismo enlace que ya tenía: no se cambia.",
            AutoSize = true, ForeColor = Color.DimGray, Margin = new Padding(0, 4, 0, 10),
        });
        layout.Controls.Add(new Label { Text = "Apartamento u oficina", AutoSize = true });
        layout.Controls.Add(_destino);
        layout.Controls.Add(new Label { Text = "Residente", AutoSize = true, Margin = new Padding(0, 8, 0, 0) });
        layout.Controls.Add(_contacto);
        _mensaje.Margin = new Padding(0, 10, 0, 0);
        layout.Controls.Add(_mensaje);

        var botones = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 14, 0, 0) };
        _preparar = Ui.Boton("Preparar mensaje", async (_, _) => await PrepararAsync(), Ui.Estilo.Primario, 44);
        _whatsapp = Ui.Boton("Enviar por WhatsApp", (_, _) => AbrirWhatsApp(), Ui.Estilo.Exito, 44);
        _copiar = Ui.Boton("Copiar mensaje", (_, _) => { if (_enlace is not null && Ui.Try(this, () => Clipboard.SetText(_enlace.Mensaje))) _copiar!.Text = "Copiado"; }, Ui.Estilo.Secundario, 44);
        var cerrar = Ui.Boton("Cerrar", (_, _) => Close(), Ui.Estilo.Secundario, 44);
        _whatsapp.Visible = _copiar.Visible = false;
        botones.Controls.AddRange([_preparar, _whatsapp, _copiar, cerrar]);
        layout.Controls.Add(botones);
        Controls.Add(layout);
        CancelButton = cerrar;

        _destino.Items.AddRange(_directorio.ListarDestinos().Cast<object>().ToArray());
        _destino.SelectedIndexChanged += (_, _) => { CargarContactos(); Reiniciar(); };
        _contacto.SelectedIndexChanged += (_, _) => Reiniciar();
    }

    private void CargarContactos()
    {
        _contacto.Items.Clear();
        if (_destino.SelectedItem is Place p)
            _contacto.Items.AddRange(_directorio.ContactosDe(p.Id).Cast<object>().ToArray());
        if (_contacto.Items.Count > 0) _contacto.SelectedIndex = 0;
    }

    private void Reiniciar()
    {
        _enlace = null;
        _mensaje.Visible = _whatsapp.Visible = _copiar.Visible = false;
        _preparar.Visible = true;
    }

    private async Task PrepararAsync()
    {
        if (_contacto.SelectedItem is not Contact c)
        {
            MessageBox.Show(this, "Elige el apartamento y el residente.", "Revisa los datos", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        var sync = new SincronizacionService(_db);
        if (sync.Servidor() is not { } servidor)
        {
            MessageBox.Show(this, "Este PC no está conectado al servidor. El administrador lo conecta en Servidor y nube.", "Portería STAT",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        _preparar.Enabled = false;
        UseWaitCursor = true;
        try
        {
            _enlace = await sync.EnlaceResidenteAsync(servidor, c.Id);
            _mensaje.Text = _enlace.Mensaje;
            _whatsapp.Text = _enlace.WhatsApp is null ? "Elegir chat de WhatsApp" : "Enviar por WhatsApp";
            _mensaje.Visible = _whatsapp.Visible = _copiar.Visible = true;
            _copiar.Text = "Copiar mensaje";
            _preparar.Visible = false;
            AcceptButton = _whatsapp;
        }
        catch (ValidationException ex)
        {
            MessageBox.Show(this, ex.Message, "Portería STAT", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            _preparar.Enabled = true;
            UseWaitCursor = false;
        }
    }

    private void AbrirWhatsApp()
    {
        if (_enlace is null) return;
        var url = _enlace.WhatsApp ?? "https://wa.me/?text=" + Uri.EscapeDataString(_enlace.Mensaje);
        Ui.Try(this, () => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }));
    }
}
