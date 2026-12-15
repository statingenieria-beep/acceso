using StatPorteria.Core.Correspondencia;

namespace StatPorteria.App;

internal sealed class EntregaDialog : Form
{
    public EntregaDialog(CorrespondenciaService service, Envio envio)
    {
        Text = "Registrar entrega";
        Font = Ui.Base;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(16);

        // Se propone el destinatario; si recoge otra persona, portería escribe su nombre.
        var recibe = new TextBox { Width = 360, MaxLength = CorrespondenciaService.MaxRecibe, Text = envio.Destinatario };

        var layout = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
        layout.Controls.Add(new Label
        {
            Text = $"{envio.Descripcion}" + (envio.Guia is null ? "" : $" · Guía {envio.Guia}") +
                   $"\nDestino: {envio.Destino}\nDestinatario: {envio.Destinatario}",
            AutoSize = true, MaximumSize = new Size(360, 0),
        });
        layout.Controls.Add(new Label { Text = "Nombre de quien recibe *", AutoSize = true, Margin = new Padding(0, 12, 0, 2) });
        layout.Controls.Add(recibe);

        var botones = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 14, 0, 0) };
        var confirmar = Ui.Button("Confirmar entrega", (_, _) =>
        {
            if (Ui.Try(this, () => service.Entregar(envio.Id, recibe.Text))) DialogResult = DialogResult.OK;
        }, primary: true);
        var cancelar = Ui.Button("Cancelar", (_, _) => DialogResult = DialogResult.Cancel);
        botones.Controls.Add(confirmar);
        botones.Controls.Add(cancelar);
        layout.Controls.Add(botones);

        AcceptButton = confirmar;
        CancelButton = cancelar;
        Controls.Add(layout);
        Shown += (_, _) => { recibe.Focus(); recibe.SelectAll(); };
        Ui.Escalar(this);
    }
}
