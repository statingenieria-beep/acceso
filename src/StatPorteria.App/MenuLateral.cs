namespace StatPorteria.App;

/// <summary>Opción del menú lateral: ícono (Segoe MDL2 Assets, incluido en Windows 10/11) y texto.</summary>
internal sealed class OpcionMenu : Control
{
    private static readonly Font Iconos = new("Segoe MDL2 Assets", 13f);
    private static readonly Color Hover = Color.FromArgb(0x23, 0x4B, 0x78);
    private bool _seleccionada;
    private bool _encima;

    public string Icono { get; }

    public OpcionMenu(string icono, string texto)
    {
        Icono = icono;
        Text = texto;
        Height = 46;
        Dock = DockStyle.Top;
        Cursor = Cursors.Hand;
        Font = Ui.Base;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint |
                 ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
        TabStop = true;
        AccessibleRole = AccessibleRole.PushButton;
        AccessibleName = texto;
    }

    private bool _compacto;

    /// <summary>Menú recogido: solo el ícono, centrado (el nombre aparece al pasar el mouse).</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool Compacto
    {
        get => _compacto;
        set { _compacto = value; Invalidate(); }
    }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool Seleccionada
    {
        get => _seleccionada;
        set { _seleccionada = value; Invalidate(); }
    }

    protected override void OnMouseEnter(EventArgs e) { _encima = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _encima = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode is Keys.Enter or Keys.Space) OnClick(EventArgs.Empty);
        base.OnKeyDown(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.Clear(Ui.Navy);
        var fondo = _seleccionada ? Color.White : _encima ? Hover : Ui.Navy;
        var color = _seleccionada ? Ui.Navy : Color.White;
        var r = new Rectangle(0, 3, Width - 1, Height - 7);
        using (var path = Redondeado(r, Ui.Px(10)))
        using (var br = new SolidBrush(fondo))
            g.FillPath(br, path);
        if (Focused && !_seleccionada)
        {
            using var pen = new Pen(Ui.MenuTexto) { DashStyle = System.Drawing.Drawing2D.DashStyle.Dot };
            g.DrawRectangle(pen, 2, 4, Width - 5, Height - 10);
        }
        if (_compacto)
        {
            TextRenderer.DrawText(g, Icono, Iconos, new Rectangle(0, 3, Width, Height - 6), color,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            return;
        }
        TextRenderer.DrawText(g, Icono, Iconos, new Rectangle(Ui.Px(14), 3, Ui.Px(26), Height - 6), color,
            TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter);
        TextRenderer.DrawText(g, Text, _seleccionada ? Ui.Bold : Ui.Base, new Rectangle(Ui.Px(50), 3, Width - Ui.Px(54), Height - 6), color,
            TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
    }

    private static System.Drawing.Drawing2D.GraphicsPath Redondeado(Rectangle r, int radio)
    {
        var d = radio * 2;
        var p = new System.Drawing.Drawing2D.GraphicsPath();
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
}
