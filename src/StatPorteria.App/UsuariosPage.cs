using System.Security.Cryptography;
using StatPorteria.Core.Usuarios;

namespace StatPorteria.App;

/// <summary>Pestaña solo para administradores: cuentas de usuario y registro de actividad.</summary>
internal sealed class UsuariosPage : UserControl
{
    private sealed record Fila(string Usuario, string Nombre, string Rol, string Estado, string UltimoIngreso, CuentaUsuario Cuenta);

    private sealed record FilaActividad(string Fecha, string Usuario, string Accion, string Detalle);

    private readonly UsuariosService _usuarios;
    private readonly Usuario _actor;
    private readonly DataGridView _grid = Ui.Grid();
    private readonly DataGridView _actividad = Ui.Grid();

    public UsuariosPage(UsuariosService usuarios, Usuario actor)
    {
        _usuarios = usuarios;
        _actor = actor;
        BackColor = Color.White;
        Padding = new Padding(24, 20, 24, 20);

        Ui.AddColumn(_grid, nameof(Fila.Usuario), "Usuario", 70);
        Ui.AddColumn(_grid, nameof(Fila.Nombre), "Nombre", 130);
        Ui.AddColumn(_grid, nameof(Fila.Rol), "Rol", 70);
        Ui.AddColumn(_grid, nameof(Fila.Estado), "Estado", 70);
        Ui.AddColumn(_grid, nameof(Fila.UltimoIngreso), "Último ingreso", 80);
        _grid.CellDoubleClick += (_, e) => { if (e.RowIndex >= 0) Editar(); };

        Ui.AddColumn(_actividad, nameof(FilaActividad.Fecha), "Fecha", 60);
        Ui.AddColumn(_actividad, nameof(FilaActividad.Usuario), "Usuario", 50);
        Ui.AddColumn(_actividad, nameof(FilaActividad.Accion), "Acción", 90);
        Ui.AddColumn(_actividad, nameof(FilaActividad.Detalle), "Detalle", 140);

        var acciones = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = false, Padding = new Padding(0, 0, 0, 8) };
        acciones.Controls.Add(Ui.Button("Nuevo usuario", (_, _) => Nuevo(), primary: true));
        acciones.Controls.Add(Ui.Button("Editar", (_, _) => Editar()));
        acciones.Controls.Add(Ui.Button("Restablecer contraseña", (_, _) => Restablecer()));
        acciones.Controls.Add(Ui.Button("Desactivar", (_, _) => Desactivar()));
        acciones.Controls.Add(Ui.Button("Reactivar", (_, _) => Reactivar()));
        acciones.Controls.Add(Ui.Button("Eliminar", (_, _) => Eliminar()));

        var arriba = new Panel { Dock = DockStyle.Fill };
        arriba.Controls.Add(_grid);
        arriba.Controls.Add(acciones);
        arriba.Controls.Add(new Label
        {
            Dock = DockStyle.Top, AutoSize = false, Height = 44, ForeColor = Color.DimGray,
            Text = "Vigilante / portería: registra visitantes, salidas, correspondencia, avisos y entregas. " +
                   "No ve el directorio, los reportes, las copias ni los usuarios. Administrador: todo.",
        });

        var abajo = new Panel { Dock = DockStyle.Fill };
        abajo.Controls.Add(_actividad);
        abajo.Controls.Add(new Label
        {
            Dock = DockStyle.Top, Height = 28, Font = Ui.Bold, ForeColor = Ui.Navy,
            Text = "REGISTRO DE ACTIVIDAD (ingresos, cambios al directorio, reportes, copias y usuarios)",
        });

        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal };
        split.Panel1.Controls.Add(arriba);
        split.Panel2.Controls.Add(abajo);
        Controls.Add(split);
        Load += (_, _) =>
        {
            // Después de acomodar la pantalla (al cargar todavía puede no tener su tamaño final).
            BeginInvoke(() => { if (split.Height > Ui.Px(300)) split.SplitterDistance = split.Height / 2; });
            Refrescar();
        };
    }

    public void Refrescar()
    {
        var cuentas = _usuarios.Listar(_actor);
        _grid.DataSource = cuentas.Select(c => new Fila(
            c.NombreUsuario + (c.Id == _actor.Id ? " (tú)" : ""), c.Nombre,
            c.Rol == Rol.Administrador ? "Administrador" : "Vigilante",
            !c.Activo ? "Desactivado"
                : c.BloqueadoHasta is { } b && b > DateTime.UtcNow ? "Bloqueado"
                : c.DebeCambiarContrasena ? "Debe cambiar contraseña" : "Activo",
            c.UltimoIngreso is { } u ? u.ToString("dd/MM/yyyy HH:mm") : "Nunca", c)).ToList();
        _actividad.DataSource = _usuarios.Auditoria(_actor, 300)
            .Select(a => new FilaActividad(a.Fecha.ToString("dd/MM/yyyy HH:mm"), a.Usuario, a.Accion, a.Detalle ?? ""))
            .ToList();
    }

    private CuentaUsuario? Seleccionada()
    {
        if (_grid.CurrentRow?.DataBoundItem is Fila f) return f.Cuenta;
        MessageBox.Show(this, "Selecciona un usuario de la lista.", "Usuarios", MessageBoxButtons.OK, MessageBoxIcon.Information);
        return null;
    }

    private void Nuevo()
    {
        using var dlg = new UsuarioDialog(_usuarios, _actor, null);
        if (dlg.ShowDialog(this) == DialogResult.OK) Refrescar();
    }

    private void Editar()
    {
        if (Seleccionada() is not { } c) return;
        using var dlg = new UsuarioDialog(_usuarios, _actor, c);
        if (dlg.ShowDialog(this) == DialogResult.OK) Refrescar();
    }

    private void Restablecer()
    {
        if (Seleccionada() is not { } c) return;
        if (!Ui.Confirm(this, $"¿Asignar una contraseña temporal nueva a {c.Nombre} ({c.NombreUsuario})? " +
                              "También se desbloquea si estaba bloqueado.", "Restablecer contraseña")) return;
        var temporal = ContrasenaTemporal();
        if (!Ui.Try(this, () => _usuarios.RestablecerContrasena(_actor, c.Id, temporal))) return;
        Refrescar();
        MessageBox.Show(this,
            $"Contraseña temporal de {c.NombreUsuario}:\n\n{temporal}\n\n" +
            "Entrégasela a la persona. Al entrar, el programa le pedirá cambiarla.",
            "Contraseña temporal", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private void Desactivar()
    {
        if (Seleccionada() is not { } c) return;
        if (!Ui.Confirm(this, $"¿Desactivar a {c.Nombre}? Ya no podrá entrar al programa. Sus registros se conservan.", "Desactivar usuario")) return;
        if (Ui.Try(this, () => _usuarios.Desactivar(_actor, c.Id))) Refrescar();
    }

    private void Eliminar()
    {
        if (Seleccionada() is not { } c) return;
        if (!Ui.Confirm(this, $"¿Eliminar a {c.Nombre} ({c.NombreUsuario})? Ya no podrá entrar al programa ni a la app.", "Eliminar usuario")) return;
        var borrado = false;
        if (!Ui.Try(this, () => borrado = _usuarios.Eliminar(_actor, c.Id))) return;
        if (!borrado)
            MessageBox.Show(this, "Listo. Como ya hizo registros, su nombre se conserva en el historial de visitas y correspondencia, " +
                                  "pero ya no aparece en la lista ni puede entrar.", "Eliminar usuario", MessageBoxButtons.OK, MessageBoxIcon.Information);
        Refrescar();
    }

    private void Reactivar()
    {
        if (Seleccionada() is not { } c) return;
        if (Ui.Try(this, () => _usuarios.Reactivar(_actor, c.Id))) Refrescar();
    }

    /// <summary>10 caracteres fáciles de dictar (sin 0/O ni 1/l/I).</summary>
    private static string ContrasenaTemporal()
    {
        const string letras = "abcdefghjkmnpqrstuvwxyzABCDEFGHJKMNPQRSTUVWXYZ23456789";
        return string.Concat(Enumerable.Range(0, 10).Select(_ => letras[RandomNumberGenerator.GetInt32(letras.Length)]));
    }
}
