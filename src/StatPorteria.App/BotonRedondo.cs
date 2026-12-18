using System.Drawing.Drawing2D;

namespace StatPorteria.App;

/// <summary>
/// Botón con esquinas redondeadas, dibujado a mano (los botones de Windows Forms son cuadrados). Cambia de color al
/// pasar el ratón y al presionarlo, y muestra un borde de foco al moverse con el teclado.
/// </summary>
internal sealed class BotonRedondo : Button
{
    private bool _encima;
    private bool _presionado;

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Color Relleno { get; set; } = Color.White;
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Color RellenoEncima { get; set; } = Ui.Pale;
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Color ColorBorde { get; set; } = Ui.Borde;
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public int GrosorBorde { get; set; }
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public int Radio { get; set; } = 10;

    public BotonRedondo()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint |
                 ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        UseVisualStyleBackColor = false;
        BackColor = Color.Transparent;
    }

    protected override void OnMouseEnter(EventArgs e) { _encima = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _encima = false; _presionado = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { _presionado = true; Invalidate(); base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { _presionado = false; Invalidate(); base.OnMouseUp(e); }
    protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(FondoDetras());
        g.SmoothingMode = SmoothingMode.AntiAlias;

        var fondo = !Enabled ? Color.FromArgb(0xE6, 0xEA, 0xEE)
            : _presionado ? ControlPaint.Dark(RellenoEncima, 0.04f)
            : _encima ? RellenoEncima
            : Relleno;
        var texto = !Enabled ? Color.FromArgb(0x8A, 0x96, 0xA3) : ForeColor;

        var r = Ui.Px(Radio);
        var rect = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        using (var camino = Redondeado(rect, r))
        {
            using var br = new SolidBrush(fondo);
            g.FillPath(br, camino);
            if (GrosorBorde > 0 && Enabled)
            {
                using var pen = new Pen(_encima ? ControlPaint.Dark(ColorBorde, 0.05f) : ColorBorde, Ui.Px(GrosorBorde));
                using var interior = Redondeado(RectangleF.Inflate(rect, -Ui.Px(GrosorBorde) / 2f, -Ui.Px(GrosorBorde) / 2f), r);
                g.DrawPath(pen, interior);
            }
        }
        if (Focused && ShowFocusCues)
        {
            using var pen = new Pen(Color.FromArgb(160, Ui.Blue), Ui.Px(2)) { DashStyle = DashStyle.Solid };
            using var foco = Redondeado(RectangleF.Inflate(rect, -Ui.Px(3), -Ui.Px(3)), Math.Max(2, r - Ui.Px(3)));
            g.DrawPath(pen, foco);
        }
        TextRenderer.DrawText(g, Text, Font, ClientRectangle, texto,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
    }

    /// <summary>Color del contenedor detrás del botón (para que las esquinas no se vean negras).</summary>
    private Color FondoDetras()
    {
        for (Control? c = Parent; c is not null; c = c.Parent)
            if (c.BackColor.A == 255) return c.BackColor;
        return Color.White;
    }

    public static GraphicsPath Redondeado(RectangleF r, float radio)
    {
        var d = Math.Min(radio * 2, Math.Min(r.Width, r.Height));
        var p = new GraphicsPath();
        if (d <= 0) { p.AddRectangle(r); return p; }
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
}
