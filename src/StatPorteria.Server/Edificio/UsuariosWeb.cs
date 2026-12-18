using StatPorteria.Core.Common;
using StatPorteria.Core.Usuarios;
using StatPorteria.Server.Nube;

namespace StatPorteria.Server.Edificio;

public sealed record SolicitudUsuarioWeb(string? Usuario, string? Nombre, string? Rol, string? Clave);

public sealed record SolicitudClaveWeb(string? Clave);

/// <summary>
/// Usuarios del edificio desde el panel web: el administrador crea, edita, desactiva, reactiva y restablece la
/// contraseña de los vigilantes y administradores. Se aplica en los datos del edificio (la base central) y cada PC
/// lo recibe en su siguiente sincronización.
/// </summary>
public static class UsuariosWeb
{
    public const string ProgramaAnterior =
        "Este edificio todavía usa el programa anterior en el PC de portería. Actualízalo a la versión 1.6.0 o superior para manejar los usuarios desde la web.";

    public static void Mapear(RouteGroupBuilder g)
    {
        g.MapGet("/usuarios", async (HttpContext ctx, PorteriasNube nube, CancellationToken ct) =>
            await ConUsuarios(ctx, nube, (s, a) => Results.Ok(s.Listar(a).Select(u => new
            {
                u.Id, usuario = u.NombreUsuario, u.Nombre, rol = u.Rol.ToString(), u.Activo, yo = u.Id == a.Id,
            })), ct, cambia: false));

        g.MapPost("/usuarios", async (SolicitudUsuarioWeb s, HttpContext ctx, PorteriasNube nube, CancellationToken ct) =>
            await ConUsuarios(ctx, nube, (u, a) => Results.Ok(new { u.Crear(a, s.Usuario, s.Nombre, Rol(s.Rol), s.Clave).Id }), ct));

        g.MapPut("/usuarios/{id:long}", async (long id, SolicitudUsuarioWeb s, HttpContext ctx, PorteriasNube nube, CancellationToken ct) =>
            await ConUsuarios(ctx, nube, (u, a) => { u.CambiarRolYNombre(a, id, s.Nombre, Rol(s.Rol)); return Results.NoContent(); }, ct));

        g.MapPost("/usuarios/{id:long}/clave", async (long id, SolicitudClaveWeb s, HttpContext ctx, PorteriasNube nube, CancellationToken ct) =>
            await ConUsuarios(ctx, nube, (u, a) => { u.RestablecerContrasena(a, id, s.Clave); return Results.NoContent(); }, ct));

        g.MapPost("/usuarios/{id:long}/desactivar", async (long id, HttpContext ctx, PorteriasNube nube, CancellationToken ct) =>
            await ConUsuarios(ctx, nube, (u, a) => { u.Desactivar(a, id); return Results.NoContent(); }, ct));

        g.MapPost("/usuarios/{id:long}/eliminar", async (long id, HttpContext ctx, PorteriasNube nube, CancellationToken ct) =>
            await ConUsuarios(ctx, nube, (u, a) => Results.Ok(new { borrado = u.Eliminar(a, id) }), ct));

        g.MapPost("/usuarios/{id:long}/reactivar", async (long id, HttpContext ctx, PorteriasNube nube, CancellationToken ct) =>
            await ConUsuarios(ctx, nube, (u, a) => { u.Reactivar(a, id); return Results.NoContent(); }, ct));
    }

    private static Rol Rol(string? r) => r switch
    {
        "Administrador" => Core.Usuarios.Rol.Administrador,
        "Vigilante" => Core.Usuarios.Rol.Vigilante,
        _ => throw new ValidationException("Elige un rol: Administrador o Vigilante."),
    };

    private static async Task<IResult> ConUsuarios(HttpContext ctx, PorteriasNube nube, Func<UsuariosService, Usuario, IResult> trabajo,
        CancellationToken ct, bool cambia = true)
    {
        var admin = ApiEdificio.Actual(ctx);
        if (await nube.PorteriaDePuestoAsync(admin.PuestoId, ct) is not { } central)
            return Results.Json(new { error = ProgramaAnterior }, statusCode: StatusCodes.Status409Conflict);
        var resultado = await nube.ConBaseAsync(central, b => trabajo(new UsuariosService(b) { Iteraciones = nube.Iteraciones }, admin.ComoUsuario), ct);
        // El panel y el inicio de sesión web leen la copia de la base central: se actualiza ya.
        if (cambia) await nube.SincronizarAsync(central, ct);
        return resultado;
    }
}
