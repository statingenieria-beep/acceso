using StatPorteria.Core.Common;

namespace StatPorteria.App;

/// <summary>Colores, fuentes y ayudas comunes de la interfaz.</summary>
internal static class Ui
{
    public static readonly Color Navy = Color.FromArgb(0x16, 0x3C, 0x65);
    public static readonly Color Blue = Color.FromArgb(0x17, 0x67, 0xA0);
    public static readonly Color Pale = Color.FromArgb(0xF4, 0xF7, 0xFA);
    public static readonly Font Base = new("Segoe UI", 10f);
    public static readonly Font Title = new("Segoe UI Semibold", 16f);
    public static readonly Font Bold = new("Segoe UI Semibold", 10f);

    public static Button Button(string text, EventHandler onClick, bool primary = false)
    {
        var b = new Button
        {
            Text = text,
            AutoSize = true,
            Padding = new Padding(8, 3, 8, 3),
            Margin = new Padding(0, 0, 8, 0),
            FlatStyle = FlatStyle.System,
        };
        if (primary) b.Font = Bold;
        b.Click += onClick;
        return b;
    }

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
        };
        g.ColumnHeadersDefaultCellStyle.BackColor = Navy;
        g.ColumnHeadersDefaultCellStyle.ForeColor = Color.White;
        g.ColumnHeadersDefaultCellStyle.Font = Bold;
        g.AlternatingRowsDefaultCellStyle.BackColor = Pale;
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
        });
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
            MessageBox.Show(owner, "No se completó la operación.\n\n" + ex.Message, "STAT Portería",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        return false;
    }

    public static bool Confirm(IWin32Window owner, string text, string caption) =>
        MessageBox.Show(owner, text, caption, MessageBoxButtons.YesNo, MessageBoxIcon.Question,
            MessageBoxDefaultButton.Button2) == DialogResult.Yes;
}
