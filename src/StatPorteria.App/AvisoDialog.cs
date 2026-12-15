using System.Diagnostics;
using StatPorteria.Core.Correspondencia;

namespace StatPorteria.App;

/// <summary>
/// Prepara un aviso manual: abre o copia el borrador y, cuando portería lo envía, registra la confirmación.
/// La app nunca envía mensajes por su cuenta.
/// </summary>
internal sealed class AvisoDialog : Form
{
    private readonly CorrespondenciaService _service;
    private readonly Envio _envio;
    private readonly ComboBox _canal = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 200 };
    private readonly TextBox _para = new() { ReadOnly = true, Width = 420 };
    private readonly TextBox _mensaje = new() { ReadOnly = true, Multiline = true, Width = 420, Height = 90, BackColor = Color.White };
    private readonly Label _estado = new() { AutoSize = true, MaximumSize = new Size(420, 0), ForeColor = Color.DimGray };
    private BorradorAviso? _borrador;

    public bool Confirmado { get; private set; }

    public AvisoDialog(CorrespondenciaService service, Envio envio)
    {
        _service = service;
        _envio = envio;
        Text = "Preparar aviso de correspondencia";
        Font = Ui.Base;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(16);

        var layout = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
        layout.Controls.Add(new Label
        {
            Text = $"{envio.Destinatario} · {envio.Destino}" +
                   (envio.Avisos > 0 ? $"\nYa se registraron {envio.Avisos} aviso(s). Este quedará como recordatorio." : ""),
            AutoSize = true, Font = Ui.Bold, MaximumSize = new Size(420, 0),
        });

        var canales = service.CanalesAutorizados(envio.Id);
        if (canales.Count == 0)
        {
            layout.Controls.Add(new Label
            {
                Text = "No hay canales autorizados para este paquete.\nRevisa el contacto en Directorio y registra su autorización antes de preparar un aviso.",
                AutoSize = true, MaximumSize = new Size(420, 0), Margin = new Padding(0, 12, 0, 0),
            });
            var cerrar = Ui.Button("Cerrar", (_, _) => Close());
            cerrar.Margin = new Padding(0, 16, 0, 0);
            layout.Controls.Add(cerrar);
            CancelButton = cerrar;
            Controls.Add(layout);
            return;
        }

        _canal.Items.AddRange(canales.Cast<object>().ToArray());
        layout.Controls.Add(Etiqueta("Canal autorizado"));
        layout.Controls.Add(_canal);
        layout.Controls.Add(Etiqueta("Para"));
        layout.Controls.Add(_para);
        layout.Controls.Add(Etiqueta("Mensaje"));
        layout.Controls.Add(_mensaje);
        layout.Controls.Add(new Label
        {
            Text = "El aviso no incluye remitente, guía ni descripción. Abrir el borrador no envía nada: envíalo tú y luego confirma aquí.",
            AutoSize = true, MaximumSize = new Size(420, 0), ForeColor = Color.DimGray, Margin = new Padding(0, 8, 0, 0),
        });

        var botones = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 14, 0, 0) };
        botones.Controls.Add(Ui.Button("Abrir borrador", (_, _) => Abrir(), primary: true));
        botones.Controls.Add(Ui.Button("Copiar mensaje", (_, _) => Copiar()));
        botones.Controls.Add(Ui.Button("Confirmar envío manual", (_, _) => Confirmar()));
        var cancelar = Ui.Button("Cerrar", (_, _) => Close());
        botones.Controls.Add(cancelar);
        layout.Controls.Add(botones);
        _estado.Margin = new Padding(0, 8, 0, 0);
        layout.Controls.Add(_estado);
        CancelButton = cancelar;
        Controls.Add(layout);

        _canal.SelectedIndexChanged += (_, _) => Cargar();
        _canal.SelectedIndex = 0;
        Ui.Escalar(this);
    }

    private static Label Etiqueta(string text) => new() { Text = text, AutoSize = true, Margin = new Padding(0, 10, 0, 2) };

    private void Cargar()
    {
        _borrador = null;
        if (_canal.SelectedItem is not CanalAviso canal) return;
        if (!Ui.Try(this, () => _borrador = _service.PrepararAviso(_envio.Id, canal)) || _borrador is null) return;
        _para.Text = _borrador.Direccion;
        _mensaje.Text = (_borrador.Asunto.Length > 0 ? $"Asunto: {_borrador.Asunto}\r\n\r\n" : "") + _borrador.Mensaje;
        _estado.Text = "";
    }

    private void Abrir()
    {
        if (_borrador is null) return;
        if (Ui.Try(this, () => Process.Start(new ProcessStartInfo(_borrador.Enlace) { UseShellExecute = true })))
            _estado.Text = "Borrador abierto. Revisa el destinatario, envíalo desde la otra aplicación y luego confirma el envío aquí.";
    }

    private void Copiar()
    {
        if (_borrador is null) return;
        if (Ui.Try(this, () => Clipboard.SetText(_borrador.Mensaje)))
            _estado.Text = $"Mensaje copiado. Pégalo y envíalo por {_borrador.Canal}; luego confirma el envío si lo realizaste.";
    }

    private void Confirmar()
    {
        if (_borrador is null) return;
        if (!Ui.Confirm(this,
                $"¿Ya enviaste el aviso a {_envio.Destinatario} por {_borrador.Canal}?\n\n" +
                "Esto registra tu confirmación manual, no la entrega del paquete.",
                "Confirmar un envío ya realizado"))
            return;
        if (!Ui.Try(this, () => _service.ConfirmarAviso(_envio.Id, _borrador.Canal))) return;
        Confirmado = true;
        MessageBox.Show(this, "Envío manual registrado. La correspondencia sigue pendiente de entrega.", "Aviso registrado",
            MessageBoxButtons.OK, MessageBoxIcon.Information);
        Close();
    }
}
