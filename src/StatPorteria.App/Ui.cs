using StatPorteria.Core.Common;

namespace StatPorteria.App;

/// <summary>Colores, fuentes y ayudas comunes de la interfaz.</summary>
internal static class Ui
{
    public static readonly Color Navy = Color.FromArgb(0x0B, 0x1A, 0x33);   // Noche (marca Portería STAT)
    public static readonly Color Blue = Color.FromArgb(0x00, 0x50, 0xFD);   // Azul STAT
    /// <summary>Abre el video tutorial en el navegador (la dirección lleva al video vigente).</summary>
    public static void VerTutorial(IWin32Window owner) => Try(owner, () => System.Diagnostics.Process.Start(
        new System.Diagnostics.ProcessStartInfo("https://porteria.mystatapp.com/tutorial") { UseShellExecute = true }));

    public static readonly Color Pale = Color.FromArgb(0xF4, 0xF7, 0xFA);
    public static readonly Color Fondo = Color.FromArgb(0xF3, 0xF6, 0xF9);
    public static readonly Color Borde = Color.FromArgb(0xD5, 0xDE, 0xE7);
    public static readonly Color Linea = Color.FromArgb(0xED, 0xF1, 0xF5);
    public static readonly Color Texto = Color.FromArgb(0x14, 0x20, 0x2B);
    public static readonly Color Gris = Color.FromArgb(0x52, 0x60, 0x6D);
    public static readonly Color Verde = Color.FromArgb(0x1E, 0x7A, 0x45);
    public static readonly Color Ambar = Color.FromArgb(0xB4, 0x53, 0x09);
    public static readonly Color Seleccion = Color.FromArgb(0xDC, 0xE7, 0xF2);
    public static readonly Color MenuTexto = Color.FromArgb(0xC8, 0xD6, 0xE5);

    public static readonly Font Base = new("Segoe UI", 10.5f);
    public static readonly Font Title = new("Segoe UI Semibold", 16f);
    public static readonly Font Bold = new("Segoe UI Semibold", 10.5f);
    public static readonly Font H1 = new("Segoe UI Semibold", 19f);
    public static readonly Font H2 = new("Segoe UI Semibold", 12.5f);
    public static readonly Font Grande = new("Segoe UI", 13f);
    public static readonly Font Numero = new("Segoe UI Semibold", 24f);
    public static readonly Font Pequena = new("Segoe UI", 9.5f);

    /// <summary>
    /// Escalado de Windows (1 = 100 %, 1,25 = 125 %…). Las pantallas se arman en píxeles de 96 ppp y luego se
    /// escalan con <see cref="Escalar"/>; las letras ya crecen solas con el escalado.
    /// </summary>
    public static float Escala { get; private set; } = 1f;

    public static void IniciarEscala()
    {
        using var g = Graphics.FromHwnd(IntPtr.Zero);
        Escala = Math.Clamp(g.DpiX / 96f, 1f, 4f);
    }

    /// <summary>Convierte píxeles de diseño (96 ppp) a píxeles reales de la pantalla.</summary>
    /// <summary>Imagen de la marca incluida en el programa (carpeta Marca).</summary>
    public static Image Marca(string archivo)
    {
        using var s = typeof(Ui).Assembly.GetManifestResourceStream("Marca." + archivo)
            ?? throw new InvalidOperationException("Falta la imagen de marca " + archivo);
        return new Bitmap(s);
    }

    private static Icon? _icono;

    /// <summary>Ícono del programa (ventanas y barra de tareas).</summary>
    public static Icon IconoApp
    {
        get
        {
            if (_icono is null)
            {
                using var s = typeof(Ui).Assembly.GetManifestResourceStream("Marca.porteria.ico")!;
                _icono = new Icon(s);
            }
            return _icono;
        }
    }

    public static int Px(int valor) => (int)Math.Round(valor * Escala);

    /// <summary>Escala tamaños, posiciones, márgenes y rellenos de un control y sus hijos.</summary>
    public static void Escalar(Control control)
    {
        if (Math.Abs(Escala - 1f) > 0.01f) control.Scale(new SizeF(Escala, Escala));
    }

    public enum Estilo { Secundario, Primario, Exito, Oscuro }

    public static Button Button(string text, EventHandler onClick, bool primary = false) =>
        Boton(text, onClick, primary ? Estilo.Primario : Estilo.Secundario);

    /// <summary>Botón grande (mínimo 40 px de alto) con esquinas redondeadas y el estilo de la interfaz.</summary>
    public static Button Boton(string text, EventHandler onClick, Estilo estilo = Estilo.Secundario, int alto = 40)
    {
        var b = new BotonRedondo
        {
            Text = text,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowOnly,
            MinimumSize = new Size(0, alto),
            Padding = new Padding(14, 0, 14, 0),
            Margin = new Padding(0, 0, 8, 0),
            Cursor = Cursors.Hand,
            Font = estilo == Estilo.Secundario ? Base : Bold,
        };
        var color = estilo switch
        {
            Estilo.Primario => Blue,
            Estilo.Exito => Verde,
            Estilo.Oscuro => Navy,
            _ => Color.White,
        };
        b.Relleno = color;
        b.ForeColor = estilo == Estilo.Secundario ? Navy : Color.White;
        b.RellenoEncima = estilo == Estilo.Secundario ? Pale : ControlPaint.Light(color, 0.15f);
        b.GrosorBorde = estilo == Estilo.Secundario ? 1 : 0;
        b.ColorBorde = Borde;
        b.Click += onClick;
        return b;
    }

    /// <summary>Tarjeta blanca con esquinas redondeadas y borde suave, sobre el fondo gris claro.</summary>
    public static Panel Tarjeta(Padding? padding = null)
    {
        var p = new Panel { BackColor = Color.White, Padding = padding ?? new Padding(16) };
        typeof(Panel).GetProperty("DoubleBuffered", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(p, true);
        p.Paint += (_, e) =>
        {
            var g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            var radio = Px(12);
            // Las esquinas toman el color del fondo de atrás; la tarjeta se dibuja encima con su borde.
            g.Clear(FondoVisible(p.Parent));
            using var camino = BotonRedondo.Redondeado(new RectangleF(0.5f, 0.5f, p.Width - 1.5f, p.Height - 1.5f), radio);
            using var br = new SolidBrush(p.BackColor);
            g.FillPath(br, camino);
            using var pen = new Pen(Borde);
            g.DrawPath(pen, camino);
        };
        p.Resize += (_, _) => p.Invalidate();
        return p;
    }

    /// <summary>Tarjeta de ancho fijo que crece hacia abajo según su contenido (apilado vertical).</summary>
    public static Panel Seccion(int ancho, params Control[] hijos)
    {
        var t = Tarjeta(new Padding(16, 14, 16, 16));
        t.AutoSize = true;
        t.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        t.MinimumSize = new Size(ancho, 0);
        t.Margin = new Padding(0, 0, 0, 12);
        var f = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink, BackColor = Color.White, Location = new Point(16, 14), Margin = Padding.Empty,
        };
        f.Controls.AddRange(hijos);
        t.Controls.Add(f);
        return t;
    }

    /// <summary>Título de sección con número de paso en un círculo azul.</summary>
    public static Control Paso(int numero, string titulo)
    {
        var f = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 0, 0, 8), BackColor = Color.Transparent };
        var circulo = new Label
        {
            Text = numero.ToString(), Size = new Size(28, 28), TextAlign = ContentAlignment.MiddleCenter,
            ForeColor = Color.White, Font = Bold, Margin = new Padding(0, 0, 8, 0),
        };
        circulo.Paint += (_, e) =>
        {
            e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            e.Graphics.Clear(FondoVisible(circulo.Parent));
            using var br = new SolidBrush(Blue);
            e.Graphics.FillEllipse(br, 0, 0, circulo.Width - 1, circulo.Height - 1);
            TextRenderer.DrawText(e.Graphics, circulo.Text, Bold, circulo.ClientRectangle, Color.White,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        };
        f.Controls.Add(circulo);
        f.Controls.Add(new Label { Text = titulo, Font = H2, ForeColor = Navy, AutoSize = true, Margin = new Padding(0, 3, 0, 0) });
        return f;
    }

    /// <summary>Color del primer contenedor que no sea transparente (borrar con Transparent pinta negro).</summary>
    internal static Color FondoVisible(Control? c)
    {
        for (; c is not null; c = c.Parent)
            if (c.BackColor.A == 255) return c.BackColor;
        return Color.White;
    }

    public static Label Etiqueta(string text, int top = 8) =>
        new() { Text = text, AutoSize = true, ForeColor = Gris, Margin = new Padding(0, top, 0, 3) };

    public static DataGridView Grid()
    {
        var g = new DataGridView
        {
            Dock = DockStyle.Fill,
            ReadOnly = true,
            AllowUserToAddRows = false,
            AllowUserToDeleteRows = false,
            AllowUserToResizeRows = false,
            AutoGenerateColumns = false,
            MultiSelect = false,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            RowHeadersVisible = false,
            BackgroundColor = Color.White,
            BorderStyle = BorderStyle.None,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
            EnableHeadersVisualStyles = false,
            CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal,
            ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None,
            ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing,
            ColumnHeadersHeight = Px(38),
            GridColor = Linea,
        };
        g.RowTemplate.Height = Px(38);
        g.ColumnHeadersDefaultCellStyle.BackColor = Fondo;
        g.ColumnHeadersDefaultCellStyle.ForeColor = Gris;
        g.ColumnHeadersDefaultCellStyle.Font = Bold;
        g.ColumnHeadersDefaultCellStyle.SelectionBackColor = Fondo;
        g.ColumnHeadersDefaultCellStyle.Padding = new Padding(6, 0, 0, 0);
        g.DefaultCellStyle.Padding = new Padding(6, 0, 0, 0);
        g.DefaultCellStyle.ForeColor = Texto;
        g.DefaultCellStyle.SelectionBackColor = Seleccion;
        g.DefaultCellStyle.SelectionForeColor = Texto;
        // Doble búfer: evita parpadeo al desplazar listas largas.
        typeof(DataGridView).GetProperty("DoubleBuffered",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(g, true);
        return g;
    }

    public static void AddColumn(DataGridView g, string property, string header, float weight = 100)
    {
        g.Columns.Add(new DataGridViewTextBoxColumn
        {
            DataPropertyName = property,
            HeaderText = header,
            FillWeight = weight,
            SortMode = DataGridViewColumnSortMode.NotSortable,
            // El título siempre se lee completo; si no caben, aparece la barra para desplazarse a los lados.
            MinimumWidth = TextRenderer.MeasureText(header, Bold).Width + Px(24),
        });
    }

    /// <summary>
    /// Tabla de dos líneas por fila: pocas columnas que agrupan la información, para leerlo todo sin desplazarse
    /// a los lados. La primera línea va en negrita y la segunda en gris.
    /// </summary>
    public static void DosLineas(DataGridView g)
    {
        g.RowTemplate.Height = Px(58);
        g.DefaultCellStyle.WrapMode = DataGridViewTriState.True;
        g.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleLeft;
        g.ScrollBars = ScrollBars.Vertical;
        g.CellPainting += (_, e) =>
        {
            if (e.RowIndex < 0 || e.Value is not string texto || e.Graphics is null) return;
            e.PaintBackground(e.CellBounds, (e.State & DataGridViewElementStates.Selected) != 0);
            var partes = texto.Split('\n', 2);
            var x = e.CellBounds.X + Px(8);
            var ancho = e.CellBounds.Width - Px(12);
            var alto = e.CellBounds.Height;
            var color = e.CellStyle?.ForeColor ?? Texto;
            const TextFormatFlags f = TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
            if (partes.Length == 1)
            {
                TextRenderer.DrawText(e.Graphics, partes[0], Base, new Rectangle(x, e.CellBounds.Y, ancho, alto), color, f | TextFormatFlags.VerticalCenter);
            }
            else
            {
                var mitad = e.CellBounds.Y + alto / 2;
                TextRenderer.DrawText(e.Graphics, partes[0], Bold, new Rectangle(x, mitad - Px(22), ancho, Px(22)), color, f | TextFormatFlags.Bottom);
                TextRenderer.DrawText(e.Graphics, partes[1], Pequena, new Rectangle(x, mitad + Px(1), ancho, Px(20)),
                    color == Texto ? Gris : color, f | TextFormatFlags.Top);
            }
            e.Handled = true;
        };
    }

    /// <summary>Hora corta: solo la hora si es de hoy; si no, día y mes.</summary>
    public static string Cuando(DateTime utc)
    {
        var l = utc.ToLocalTime();
        return l.Date == DateTime.Today ? l.ToString("HH:mm") : l.Date == DateTime.Today.AddDays(-1) ? "ayer " + l.ToString("HH:mm") : l.ToString("dd/MM HH:mm");
    }

    /// <summary>Ejecuta una acción y muestra los errores de validación sin cerrar la app.</summary>
    public static bool Try(IWin32Window owner, Action action)
    {
        try
        {
            action();
            return true;
        }
        catch (ValidationException ex)
        {
            MessageBox.Show(owner, ex.Message, "Revisa los datos", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        catch (Exception ex)
        {
            MessageBox.Show(owner, "No se completó la operación.\n\n" + ex.Message, "Portería STAT",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        return false;
    }

    public static bool Confirm(IWin32Window owner, string text, string caption) =>
        MessageBox.Show(owner, text, caption, MessageBoxButtons.YesNo, MessageBoxIcon.Question,
            MessageBoxDefaultButton.Button2) == DialogResult.Yes;
}
