using StatPorteria.Core.Common;

namespace StatPorteria.Core.Usuarios;

public enum Rol
{
    Administrador = 1,
    Vigilante = 2,
}

/// <summary>Usuario con sesión iniciada. Lo reciben los servicios para aplicar permisos y registrar autoría.</summary>
public sealed record Usuario(long Id, string NombreUsuario, string Nombre, Rol Rol)
{
    public bool EsAdministrador => Rol == Rol.Administrador;

    public void ExigirAdministrador()
    {
        if (!EsAdministrador)
            throw new ValidationException("Esta acción solo la puede hacer un administrador.");
    }
}

public sealed record CuentaUsuario
{
    public long Id { get; init; }
    public string NombreUsuario { get; init; } = "";
    public string Nombre { get; init; } = "";
    public Rol Rol { get; init; }
    public bool Activo { get; init; }
    public bool DebeCambiarContrasena { get; init; }
    public DateTime? UltimoIngreso { get; init; }
    public DateTime? BloqueadoHasta { get; init; }
}
