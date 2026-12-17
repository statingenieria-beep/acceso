using StatPorteria.Core.Common;
using StatPorteria.Core.Correspondencia;
using StatPorteria.Core.Directorio;
using StatPorteria.Core.Excel;
using StatPorteria.Core.Reportes;
using StatPorteria.Core.Respaldo;
using StatPorteria.Core.Usuarios;
using StatPorteria.Core.Visitas;

namespace StatPorteria.Core.Tests;

public sealed class UsuariosServiceTests : IDisposable
{
    private readonly TestDb _t = new();
    private UsuariosService U => _t.Usuarios;

    public void Dispose() => _t.Dispose();

    [Fact]
    public void Primer_administrador_solo_se_puede_crear_una_vez()
    {
        Assert.True(U.HayUsuarios());
        Assert.Throws<ValidationException>(() => U.CrearPrimerAdministrador("otro", "Otro Admin", "Clave-Otra-1"));
    }

    [Fact]
    public void Inicia_sesion_con_contrasena_correcta_y_rechaza_la_incorrecta()
    {
        var u = U.IniciarSesion("ADMIN", "Clave-Admin-1");
        Assert.Equal(Rol.Administrador, u.Rol);
        var ex = Assert.Throws<ValidationException>(() => U.IniciarSesion("admin", "mala-clave"));
        Assert.Equal("Usuario o contraseña incorrectos.", ex.Message);
        var ex2 = Assert.Throws<ValidationException>(() => U.IniciarSesion("nadie", "Clave-Admin-1"));
        Assert.Equal(ex.Message, ex2.Message);
    }

    [Fact]
    public void Las_contrasenas_no_se_guardan_en_texto_plano()
    {
        var hash = Contrasenas.Hash("Clave-Admin-1", 10_000);
        Assert.DoesNotContain("Clave-Admin-1", hash);
        Assert.True(Contrasenas.Verificar("Clave-Admin-1", hash));
        Assert.False(Contrasenas.Verificar("clave-admin-1", hash));
        Assert.NotEqual(hash, Contrasenas.Hash("Clave-Admin-1", 10_000)); // sal distinta
    }

    [Fact]
    public void Bloquea_tras_cinco_intentos_fallidos_y_el_admin_desbloquea()
    {
        for (var i = 0; i < UsuariosService.IntentosAntesDeBloquear; i++)
            Assert.Throws<ValidationException>(() => U.IniciarSesion("vigilante", "equivocada"));
        var ex = Assert.Throws<ValidationException>(() => U.IniciarSesion("vigilante", "temporal1"));
        Assert.Contains("bloqueado", ex.Message);

        U.RestablecerContrasena(_t.Admin, _t.Vigilante.Id, "nueva-temporal");
        var v = U.IniciarSesion("vigilante", "nueva-temporal");
        Assert.True(U.DebeCambiarContrasena(v));
    }

    [Fact]
    public void Usuario_nuevo_debe_cambiar_contrasena_al_entrar()
    {
        var v = U.IniciarSesion("vigilante", "temporal1");
        Assert.True(U.DebeCambiarContrasena(v));
        Assert.Throws<ValidationException>(() => U.CambiarMiContrasena(v, "mala", "otra-clave"));
        Assert.Throws<ValidationException>(() => U.CambiarMiContrasena(v, "temporal1", "temporal1"));
        U.CambiarMiContrasena(v, "temporal1", "mi-clave-9");
        Assert.False(U.DebeCambiarContrasena(v));
        U.IniciarSesion("vigilante", "mi-clave-9");
    }

    [Fact]
    public void Valida_usuario_y_contrasena()
    {
        Assert.Throws<ValidationException>(() => U.Crear(_t.Admin, "a b", "Persona Uno", Rol.Vigilante, "temporal1"));
        Assert.Throws<ValidationException>(() => U.Crear(_t.Admin, "pepe", "Persona Uno", Rol.Vigilante, "123"));
        Assert.Throws<ValidationException>(() => U.Crear(_t.Admin, "pepe", "Persona Uno", Rol.Vigilante, "aaaaaaaa"));
        Assert.Throws<ValidationException>(() => U.Crear(_t.Admin, "pepe", "Persona Uno", Rol.Administrador, "corta1"));
        Assert.Throws<ValidationException>(() => U.Crear(_t.Admin, "VIGILANTE", "Persona Uno", Rol.Vigilante, "temporal1"));
    }

    [Fact]
    public void Vigilante_no_administra_usuarios()
    {
        Assert.Throws<ValidationException>(() => U.Listar(_t.Vigilante));
        Assert.Throws<ValidationException>(() => U.Crear(_t.Vigilante, "pepe", "Persona Uno", Rol.Administrador, "temporal-1"));
        Assert.Throws<ValidationException>(() => U.RestablecerContrasena(_t.Vigilante, _t.Admin.Id, "temporal-1"));
        Assert.Throws<ValidationException>(() => U.Auditoria(_t.Vigilante));
    }

    [Fact]
    public void Siempre_queda_un_administrador_activo()
    {
        Assert.Throws<ValidationException>(() => U.Desactivar(_t.Admin, _t.Admin.Id));
        Assert.Throws<ValidationException>(() => U.CambiarRolYNombre(_t.Admin, _t.Admin.Id, "Admin", Rol.Vigilante));

        var otro = U.Crear(_t.Admin, "admin2", "Segundo Admin", Rol.Administrador, "temporal-12");
        U.CambiarRolYNombre(_t.Admin, _t.Admin.Id, "Administrador Pruebas", Rol.Vigilante);
        Assert.Throws<ValidationException>(() => U.Desactivar(_t.Admin, otro.Id)); // ya es vigilante: no puede
    }

    [Fact]
    public void Usuario_desactivado_no_puede_entrar()
    {
        U.Desactivar(_t.Admin, _t.Vigilante.Id);
        Assert.Throws<ValidationException>(() => U.IniciarSesion("vigilante", "temporal1"));
        U.Reactivar(_t.Admin, _t.Vigilante.Id);
        U.IniciarSesion("vigilante", "temporal1");
    }

    [Fact]
    public void Vigilante_no_edita_directorio_ni_importa()
    {
        var dir = new DirectorioService(_t.Db, _t.Vigilante);
        Assert.Throws<ValidationException>(() => dir.GuardarDestino(new Place { Kind = PlaceKind.Apartamento, Label = "101" }));
        Assert.Throws<ValidationException>(() => dir.DesactivarContacto(1));
        Assert.Empty(dir.ListarDestinos()); // consultar sí puede
        var imp = new ImportadorDirectorio(_t.Db, _t.Vigilante);
        Assert.Throws<ValidationException>(() => imp.Aplicar([]));
    }

    [Fact]
    public void Vigilante_no_descarga_reportes_ni_maneja_copias()
    {
        Assert.Throws<ValidationException>(() => ReporteMensual.Generar(_t.Db, _t.Vigilante, 2026, 12, false));
        var resp = new Respaldos(_t.Db, _t.Vigilante);
        Assert.Throws<ValidationException>(() => resp.CrearConContrasena(_t.File("x.statbk"), "contrasena-larga"));
        Assert.Throws<ValidationException>(() => resp.Restaurar(_t.File("x.statbk"), "contrasena-larga", null));
        Assert.NotNull(resp.CopiaAutomaticaDiaria(new byte[32])); // la copia automática sí corre
    }

    [Fact]
    public void Registra_que_usuario_hizo_cada_movimiento()
    {
        var dir = new DirectorioService(_t.Db, _t.Admin);
        var apto = dir.GuardarDestino(new Place { Kind = PlaceKind.Apartamento, Label = "101" });
        var ana = dir.GuardarContacto(new Contact
        {
            PlaceId = apto.Id, Kind = ContactKind.Residente, FullName = "Ana Gómez", Phone = "3001234567",
            WhatsAppOptIn = true,
        });

        var vis = new VisitasService(_t.Db, _t.Vigilante);
        var v = vis.RegistrarIngreso(new NuevoIngreso
        { AceptoDatos = true,
            Nombres = "Luis", PlaceId = apto.Id, AutorizoVisitado = false, Autorizador = "Administración",
        });
        Assert.Equal("vigilante", v.RegistroIngreso);
        v = new VisitasService(_t.Db, _t.Admin).RegistrarSalida(v.Id);
        Assert.Equal("admin", v.RegistroSalida);

        var cor = new CorrespondenciaService(_t.Db, _t.Vigilante);
        var e = cor.Recibir(new NuevaCorrespondencia { PlaceId = apto.Id, ContactId = ana.Id, Descripcion = "Caja" });
        Assert.Equal("vigilante", e.RecibidoPor);
        e = cor.Entregar(e.Id, "Ana Gómez");
        Assert.Equal("vigilante", e.EntregadoPor);

        var prueba = vis.RegistrarIngreso(new NuevoIngreso
        { AceptoDatos = true,
            Nombres = "Prueba", PlaceId = apto.Id, Autorizador = "Administración", EsPrueba = true,
        });
        Assert.Throws<ValidationException>(() => vis.EliminarPrueba(prueba.Id));
        new VisitasService(_t.Db, _t.Admin).EliminarPrueba(prueba.Id);

        var acciones = U.Auditoria(_t.Admin).Select(a => a.Accion).ToList();
        Assert.Contains("Destino creado", acciones);
        Assert.Contains("Contacto creado", acciones);
        Assert.Contains("Visita de prueba eliminada", acciones);
    }
}
