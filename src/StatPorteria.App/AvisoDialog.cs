using System.Diagnostics;
using StatPorteria.Core.Correspondencia;

namespace StatPorteria.App;

/// <summary>
/// Aviso de correspondencia en dos clics: 1) abrir WhatsApp o el correo con el mensaje listo; 2) confirmar que se
/// envió. La app nunca envía mensajes por su cuenta y solo ofrece los canales que el residente autorizó.
/// </summary>
internal sealed class AvisoDialog : Form
{
    private readonly CorrespondenciaService _service;
    private readonly Envio _envio;
    private readonly FlowLayoutPanel _layout = new() { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
    private BorradorAviso? _borrador;

    public bool Confirmado { get; private set; }

    public AvisoDialog(CorrespondenciaService service, Envio envio)
    {
        _service = service;
        _envio = envio;
        Text = "Avisar correspondencia";
        Font = Ui.Base;
        BackColor = Color.White;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(Ui.Px(20), Ui.Px(16), Ui.Px(20), Ui.Px(16));
        Controls.Add(_layout);
        Elegir();
    }

    /// <summary>Paso 1: un botón por cada canal autorizado.</summary>
    private void Elegir()
    {
        Limpiar();
        Titulo($"{_envio.Destinatario}", $"{_envio.Destino}" + (_envio.Avisos > 0 ? $" · ya avisado {_envio.Avisos} vez/veces" : ""));

        var canales = _service.CanalesAutorizados(_envio.Id);
        if (canales.Count == 0)
        {
            Texto("Esta persona no autorizó avisos por WhatsApp ni por correo. Revisa su contacto en Directorio.");
            var cerrar = Ui.Boton("Cerrar", (_, _) => Close());
            cerrar.Margin = new Padding(0, 14, 0, 0);
            Agregar(cerrar);
            CancelButton = cerrar;
            return;
        }

        Texto("Se abre el mensaje listo para enviar. No incluye remitente, guía ni descripción.");
        var botones = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 14, 0, 0) };
        foreach (var canal in canales)
        {
            var b = Ui.Boton(canal == CanalAviso.WhatsApp ? "Avisar por WhatsApp" : "Avisar por correo", (_, _) => Abrir(canal),
                canal == canales[0] ? Ui.Estilo.Exito : Ui.Estilo.Secundario, 48);
            botones.Controls.Add(b);
        }
        var cancelar = Ui.Boton("Cancelar", (_, _) => Close(), Ui.Estilo.Secundario, 48);
        botones.Controls.Add(cancelar);
        Agregar(botones);
        CancelButton = cancelar;
        AcceptButton = (IButtonControl)botones.Controls[0];
    }

    private void Abrir(CanalAviso canal)
    {
        if (!Ui.Try(this, () => _borrador = _service.PrepararAviso(_envio.Id, canal)) || _borrador is null) return;
        var abierto = Ui.Try(this, () => Process.Start(new ProcessStartInfo(_borrador.Enlace) { UseShellExecute = true }));
        Confirmar(abierto);
    }

    /// <summary>Paso 2: confirmar que se envió (registra el aviso, no la entrega).</summary>
    private void Confirmar(bool abierto)
    {
        var b = _borrador!;
        Limpiar();
        Titulo($"¿Enviaste el mensaje a {_envio.Destinatario}?",
            abierto ? $"Se abrió {b.Canal} con el mensaje listo. Pulsa Enviar allí y vuelve aquí."
                    : $"No se pudo abrir {b.Canal}. Copia el mensaje y envíalo tú.");

        var botones = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 14, 0, 0) };
        var si = Ui.Boton("Sí, quedó avisado", (_, _) => Registrar(), Ui.Estilo.Exito, 48);
        var no = Ui.Boton("No lo envié", (_, _) => Close(), Ui.Estilo.Secundario, 48);
        botones.Controls.Add(si);
        botones.Controls.Add(no);
        Agregar(botones);

        var copiar = new LinkLabel { Text = "Copiar el mensaje", AutoSize = true, Margin = new Padding(0, 12, 0, 0) };
        copiar.LinkClicked += (_, _) =>
        {
            if (Ui.Try(this, () => Clipboard.SetText(b.Mensaje))) copiar.Text = "Mensaje copiado";
        };
        Agregar(copiar);
        AcceptButton = si;
        CancelButton = no;
    }

    private void Registrar()
    {
        if (_borrador is null) return;
        if (!Ui.Try(this, () => _service.ConfirmarAviso(_envio.Id, _borrador.Canal))) return;
        Confirmado = true;
        Close();
    }

    private void Limpiar()
    {
        foreach (Control c in _layout.Controls) c.Dispose();
        _layout.Controls.Clear();
        AcceptButton = null;
        CancelButton = null;
    }

    /// <summary>Agrega al contenido ya escalado según Windows (los controles se arman en píxeles de 96 ppp).</summary>
    private void Agregar(Control c)
    {
        Ui.Escalar(c);
        _layout.Controls.Add(c);
    }

    private void Titulo(string titulo, string detalle)
    {
        Agregar(new Label { Text = titulo, AutoSize = true, Font = Ui.H2, ForeColor = Ui.Navy, MaximumSize = new Size(460, 0) });
        Agregar(new Label { Text = detalle, AutoSize = true, ForeColor = Ui.Gris, MaximumSize = new Size(460, 0), Margin = new Padding(0, 4, 0, 0) });
    }

    private void Texto(string texto) =>
        Agregar(new Label { Text = texto, AutoSize = true, MaximumSize = new Size(460, 0), Margin = new Padding(0, 12, 0, 0) });
}
