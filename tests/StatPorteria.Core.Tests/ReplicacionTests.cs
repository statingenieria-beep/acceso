using StatPorteria.Core.Correspondencia;
using StatPorteria.Core.Datos;
using StatPorteria.Core.Directorio;
using StatPorteria.Core.Sincronizacion;
using StatPorteria.Core.Visitas;

namespace StatPorteria.Core.Tests;

/// <summary>Dos porterías (cada una con su base y su clave) que comparten los datos a través de la base central.</summary>
public class ReplicacionTests : IDisposable
{
    private static readonly byte[] Jpg = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 0xFF, 0xD9];

    private readonly TestDb _central = new();
    private readonly TestDb _pc1 = new();
    private readonly TestDb _pc2 = new();
    private readonly Dictionary<BaseDeDatos, (long Subido, long Bajado)> _cursores = [];

    private int Recibidos { get; set; }

    public void Dispose()
    {
        _central.Dispose();
        _pc1.Dispose();
        _pc2.Dispose();
    }

    /// <summary>Lo que hace un PC al sincronizar: sube lo suyo, aplica los cambios de uid y baja lo de los demás.</summary>
    private void Sincronizar(BaseDeDatos pc)
    {
        var local = new Replicacion(pc);
        var central = new Replicacion(_central.Db);
        var (subido, bajado) = _cursores.GetValueOrDefault(pc);
        bool mas;
        do
        {
            (var hasta, var filas, mas) = local.Leer(subido, maxFilas: 3);
            local.CambiarUids(central.Aplicar(filas, servidor: true, origen: pc.Path));
            subido = hasta;
        } while (mas);
        local.Olvidar(subido);
        do
        {
            (var hasta, var filas, mas) = central.Leer(bajado, maxFilas: 3, excluirOrigen: pc.Path);
            local.Aplicar(filas, servidor: false);
            Recibidos += filas.Count;
            bajado = hasta;
        } while (mas);
        _cursores[pc] = (local.UltimoCambio(), bajado);
    }

    private static (Place Apto, Contact Ana) Directorio(TestDb t)
    {
        var dir = new DirectorioService(t.Db, t.Admin);
        var apto = dir.GuardarDestino(new Place { Kind = PlaceKind.Apartamento, Label = "Torre A - 0203" });
        var ana = dir.GuardarContacto(new Contact { PlaceId = apto.Id, Kind = ContactKind.Residente, FullName = "Ana Pérez", Phone = "3001234567", WhatsAppOptIn = true });
        return (apto, ana);
    }

    private static NuevoIngreso Ingreso(Place apto, Contact ana, string doc = "1.020.304.050") => new()
    {
        AceptoDatos = true, Documento = doc, Nombres = "Carlos", Apellidos = "Rojas", PlaceId = apto.Id, ContactId = ana.Id,
        AutorizoVisitado = true, FotoJpg = Jpg,
    };

    private static void Entrar(TestDb pc, Pase p) => new VisitasService(pc.Db, pc.Vigilante).RegistrarIngreso(new NuevoIngreso
        { Nombres = p.Nombres, Apellidos = p.Apellidos, PlaceId = p.PlaceId, PaseId = p.Id, Autorizador = PasesService.TextoAutorizacion(p), AceptoDatos = true });

    [Fact]
    public void Una_visita_y_un_paquete_no_se_pierden_si_otra_porteria_elimino_el_lugar()
    {
        var dir1 = new DirectorioService(_pc1.Db, _pc1.Admin);
        var place = dir1.GuardarDestino(new Place { Kind = PlaceKind.Oficina, Label = "902" });
        var contacto = dir1.GuardarContacto(new Contact { PlaceId = place.Id, Kind = ContactKind.Residente, FullName = "Rosa Díaz", Phone = "3001112233" });
        Sincronizar(_pc1.Db);
        Sincronizar(_pc2.Db);

        // El PC2 lo elimina y sincroniza; el PC1, sin conexión, alcanzó a registrar una visita y un paquete.
        var dir2 = new DirectorioService(_pc2.Db, _pc2.Admin);
        dir2.EliminarDestino(dir2.ListarDestinos().Single(p => p.Label == "902").Id);
        new VisitasService(_pc1.Db, _pc1.Vigilante).RegistrarIngreso(new NuevoIngreso { Nombres = "Carlos", PlaceId = place.Id, Autorizador = "Rosa", AceptoDatos = true });
        new CorrespondenciaService(_pc1.Db, _pc1.Vigilante).Recibir(new NuevaCorrespondencia { PlaceId = place.Id, ContactId = contacto.Id, Descripcion = "Caja" });
        Sincronizar(_pc2.Db);
        for (var i = 0; i < 2; i++) { Sincronizar(_pc1.Db); Sincronizar(_pc2.Db); }

        foreach (var pc in new[] { _central, _pc1, _pc2 })
        {
            Assert.Contains("902", new VisitasService(pc.Db, pc.Admin).Listar(new FiltroVisitas()).Single(v => v.Nombres == "Carlos").Destino);
            Assert.Equal("Rosa Díaz", new CorrespondenciaService(pc.Db, pc.Admin).Listar(new FiltroEnvios()).Single(e => e.Descripcion == "Caja").Destinatario);
            Assert.DoesNotContain(new DirectorioService(pc.Db, pc.Admin).ListarDestinos(), p => p.Label == "902");
        }
    }

    [Fact]
    public void Si_dos_porterias_registran_la_misma_salida_todas_quedan_con_la_primera()
    {
        var place = new DirectorioService(_pc1.Db, _pc1.Admin).GuardarDestino(new Place { Kind = PlaceKind.Apartamento, Label = "901" });
        var v1 = new VisitasService(_pc1.Db, _pc1.Vigilante) { Porteria = "PC1" };
        v1.RegistrarIngreso(new NuevoIngreso { Nombres = "Carlos", PlaceId = place.Id, Autorizador = "Ana", AceptoDatos = true });
        Sincronizar(_pc1.Db);
        Sincronizar(_pc2.Db);

        // Sin conexión, las dos registran la salida: primero el PC2 y luego el PC1, que sincroniza antes.
        var v2 = new VisitasService(_pc2.Db, _pc2.Vigilante) { Porteria = "PC2" };
        var primera = v2.RegistrarSalida(v2.Listar(new FiltroVisitas { SoloDentro = true }).Single().Id).Salida;
        Thread.Sleep(20);
        v1.RegistrarSalida(v1.Listar(new FiltroVisitas { SoloDentro = true }).Single().Id);
        for (var i = 0; i < 2; i++) { Sincronizar(_pc1.Db); Sincronizar(_pc2.Db); }

        foreach (var pc in new[] { _pc1, _pc2, _central })
        {
            var v = new VisitasService(pc.Db, pc.Admin).Listar(new FiltroVisitas()).Single(x => x.Nombres == "Carlos");
            Assert.Equal(primera, v.Salida);
            Assert.Equal("PC2", v.PorteriaSalida);
        }
    }

    [Fact]
    public void Entra_por_una_porteria_y_sale_por_otra()
    {
        var (apto, ana) = Directorio(_pc1);
        var visita = new VisitasService(_pc1.Db, _pc1.Vigilante) { Porteria = "Portería 1" }.RegistrarIngreso(Ingreso(apto, ana));
        Sincronizar(_pc1.Db);
        Sincronizar(_pc2.Db);

        // En la portería 2 la persona aparece adentro, con su cédula y su foto (cifradas con la clave de esa portería).
        var p2 = new VisitasService(_pc2.Db, _pc2.Vigilante) { Porteria = "Celular 2" };
        var consulta = p2.ConsultarCedula("1020304050");
        Assert.NotNull(consulta.IngresoActivo);
        Assert.Equal("Carlos", consulta.Nombres);
        Assert.Equal("Portería 1", consulta.IngresoActivo!.PorteriaIngreso);
        Assert.Equal(Jpg, p2.Fotos.Leer(consulta.IngresoActivo.Foto!));
        Assert.Single(new DirectorioService(_pc2.Db, _pc2.Admin).ListarDestinos());

        p2.RegistrarSalida(consulta.IngresoActivo.Id);
        Sincronizar(_pc2.Db);
        Sincronizar(_pc1.Db);

        var p1 = new VisitasService(_pc1.Db, _pc1.Vigilante);
        var enPc1 = p1.Listar(new FiltroVisitas()).Single(v => v.Id == visita.Id);
        Assert.False(enPc1.Dentro);
        Assert.Equal("Celular 2", enPc1.PorteriaSalida);
        Assert.Equal("vigilante", enPc1.RegistroSalida);
        Assert.Equal(0, p1.ContarDentro());
        Assert.Equal(0, new VisitasService(_central.Db, _central.Admin).ContarDentro());
    }

    [Fact]
    public void Lo_mismo_creado_en_dos_porterias_queda_una_sola_vez()
    {
        Directorio(_pc1);
        Directorio(_pc2);
        Sincronizar(_pc1.Db);
        Sincronizar(_pc2.Db);
        Sincronizar(_pc1.Db);

        foreach (var t in new[] { _central, _pc1, _pc2 })
        {
            var dir = new DirectorioService(t.Db, t.Admin);
            var destinos = dir.ListarDestinos();
            Assert.Single(destinos);
            Assert.Single(dir.ListarContactos());
            Assert.Equal(2, new Usuarios.UsuariosService(t.Db).Listar(t.Admin).Count);
        }
        // Los tres tienen los mismos uids.
        Assert.Equal(Uids(_central.Db), Uids(_pc1.Db));
        Assert.Equal(Uids(_central.Db), Uids(_pc2.Db));
    }

    [Fact]
    public void Lo_que_llega_del_servidor_no_se_vuelve_a_subir()
    {
        Directorio(_pc1);
        Sincronizar(_pc1.Db);
        Sincronizar(_pc2.Db);
        var (subido, _) = _cursores[_pc2.Db];
        Assert.Equal(0, new Replicacion(_pc2.Db).Pendientes(subido));

        // Al que envió no se le devuelve lo suyo (las fotos no viajan dos veces).
        Sincronizar(_pc1.Db);
        Recibidos = 0;
        new VisitasService(_pc1.Db, _pc1.Vigilante).RegistrarIngreso(Ingreso(
            new DirectorioService(_pc1.Db, _pc1.Admin).ListarDestinos()[0], new DirectorioService(_pc1.Db, _pc1.Admin).ListarContactos()[0]));
        Sincronizar(_pc1.Db);
        Assert.Equal(0, Recibidos);
        Sincronizar(_pc2.Db);
        Assert.Equal(2, Recibidos); // la visita y el visitante
    }

    [Fact]
    public void Gana_el_cambio_mas_reciente_del_directorio()
    {
        var (apto, _) = Directorio(_pc1);
        Sincronizar(_pc1.Db);
        Sincronizar(_pc2.Db);

        var dir2 = new DirectorioService(_pc2.Db, _pc2.Admin);
        var enPc2 = dir2.ListarDestinos().Single();
        Thread.Sleep(5);
        dir2.GuardarDestino(enPc2 with { Label = "Torre A - 0204" });
        Sincronizar(_pc2.Db);
        Sincronizar(_pc1.Db);

        Assert.Equal("Torre A - 0204", new DirectorioService(_pc1.Db, _pc1.Admin).ListarDestinos().Single(p => p.Id == apto.Id).Label);
    }

    [Fact]
    public void La_misma_cedula_adentro_en_dos_porterias_cierra_el_ingreso_mas_antiguo()
    {
        var (a1, c1) = Directorio(_pc1);
        var (a2, c2) = Directorio(_pc2);
        new VisitasService(_pc1.Db, _pc1.Vigilante).RegistrarIngreso(Ingreso(a1, c1));
        Thread.Sleep(5);
        new VisitasService(_pc2.Db, _pc2.Vigilante).RegistrarIngreso(Ingreso(a2, c2));
        Sincronizar(_pc1.Db);
        Sincronizar(_pc2.Db);
        Sincronizar(_pc1.Db);

        foreach (var t in new[] { _central, _pc1, _pc2 })
        {
            var visitas = new VisitasService(t.Db, t.Admin).Listar(new FiltroVisitas());
            Assert.Equal(2, visitas.Count);
            Assert.Single(visitas, v => v.Dentro);
            Assert.Single(visitas, v => v.PorteriaSalida == "Salida automática (nuevo ingreso)");
        }
    }

    [Fact]
    public void La_correspondencia_se_entrega_desde_otra_porteria()
    {
        var (apto, ana) = Directorio(_pc1);
        var correo = new CorrespondenciaService(_pc1.Db, _pc1.Vigilante);
        var envio = correo.Recibir(new NuevaCorrespondencia { PlaceId = apto.Id, ContactId = ana.Id, Descripcion = "Caja", Remitente = "Servientrega" });
        correo.ConfirmarAviso(envio.Id, CanalAviso.WhatsApp);
        Sincronizar(_pc1.Db);
        Sincronizar(_pc2.Db);

        var correo2 = new CorrespondenciaService(_pc2.Db, _pc2.Vigilante);
        var enPc2 = correo2.Listar(new FiltroEnvios()).Single();
        Assert.Equal(1, enPc2.Avisos);
        correo2.Entregar(enPc2.Id, "Ana");
        Sincronizar(_pc2.Db);
        Sincronizar(_pc1.Db);

        Assert.Equal(0, correo.ContarPendientes());
        Assert.Equal("Ana", correo.Listar(new FiltroEnvios()).Single().EntregadoA);
    }

    [Fact]
    public void Eliminar_borra_en_todas_las_porterias_y_lo_que_tiene_historial_se_oculta()
    {
        var (apto, ana) = Directorio(_pc1);
        var dir1 = new DirectorioService(_pc1.Db, _pc1.Admin);
        var otro = dir1.GuardarDestino(new Place { Kind = PlaceKind.Oficina, Label = "201" });
        new VisitasService(_pc1.Db, _pc1.Vigilante).RegistrarIngreso(Ingreso(apto, ana));
        Sincronizar(_pc1.Db);
        Sincronizar(_pc2.Db);
        Assert.Equal(2, new DirectorioService(_pc2.Db, _pc2.Admin).ListarDestinos().Count);

        Assert.True(dir1.EliminarDestino(otro.Id));
        Assert.False(dir1.EliminarDestino(apto.Id)); // tiene una visita: se oculta
        Sincronizar(_pc1.Db);
        Sincronizar(_pc2.Db);

        var dir2 = new DirectorioService(_pc2.Db, _pc2.Admin);
        Assert.Empty(dir2.ListarDestinos());
        Assert.Single(dir2.ListarDestinos(incluirDesactivados: true)); // el apartamento con historial
        Assert.Single(new VisitasService(_pc2.Db, _pc2.Admin).Listar(new FiltroVisitas()));
    }

    [Fact]
    public void Pase_del_residente_llega_a_las_porterias_y_se_usa_una_vez()
    {
        Directorio(_pc1);
        Sincronizar(_pc1.Db);
        var central = new PasesService(_central.Db);
        var aptoC = new DirectorioService(_central.Db, _central.Admin).ListarDestinos().Single();
        var hoy = PasesService.HoyColombia();
        var pase = central.Crear(new NuevoPase
        {
            PlaceId = aptoC.Id, Documento = "52.111.222", Nombres = "Lucía", Apellidos = "Gómez", Placa = "abc-123",
            Desde = hoy, Hasta = hoy.AddDays(1), AutorizadoPor = "Ana Pérez",
        });
        Assert.Equal(6, pase.Codigo.Length);
        Assert.Equal("Vigente", pase.Estado(hoy));

        Sincronizar(_pc1.Db);
        Sincronizar(_pc2.Db);
        var enPc1 = new PasesService(_pc1.Db).Buscar(pase.Codigo);
        Assert.Equal("52111222", enPc1.Documento);
        Assert.Equal("ABC123", enPc1.Placa);
        Assert.Equal("Torre A - 0203", enPc1.Destino);

        Entrar(_pc1, enPc1);
        Sincronizar(_pc1.Db);
        Sincronizar(_pc2.Db);
        Assert.Equal(1, central.PorUid(pase.Uid)!.Usos);
        var ex = Assert.Throws<StatPorteria.Core.Common.ValidationException>(() => new PasesService(_pc2.Db).Buscar(pase.Codigo));
        Assert.Contains("ya se usó", ex.Message);

        // Uno de varias veces cancelado por el residente deja de servir en todas las porterías.
        var varias = central.Crear(new NuevoPase
        {
            PlaceId = aptoC.Id, Nombres = "Rosa", Desde = hoy, Hasta = hoy.AddDays(60), VariasVeces = true, AutorizadoPor = "Ana Pérez",
        });
        Sincronizar(_pc2.Db);
        var p2 = new PasesService(_pc2.Db);
        Entrar(_pc2, p2.Buscar(varias.Codigo));
        Assert.NotNull(p2.Buscar(varias.Codigo)); // sirve otra vez
        central.Cancelar(aptoC.Id, varias.Uid);
        Sincronizar(_pc2.Db);
        Assert.Contains("canceló", Assert.Throws<StatPorteria.Core.Common.ValidationException>(() => p2.Buscar(varias.Codigo)).Message);
        Assert.Equal(1, central.PorUid(varias.Uid)!.Usos); // el uso de la portería también llegó
        Assert.True(central.PorUid(varias.Uid)!.Cancelado);
    }

    [Fact]
    public void Lista_de_no_autorizados_alerta_en_las_porterias_y_registra_el_intento()
    {
        var (apto, _) = Directorio(_pc1);
        Sincronizar(_pc1.Db);
        var aptoC = new DirectorioService(_central.Db, _central.Admin).ListarDestinos().Single();
        var lista = new NoAutorizadosService(_central.Db);
        lista.Agregar(new NuevoNoAutorizado { Tipo = TipoBloqueo.Cedula, Valor = "80.123.456", Nombre = "Pedro Ruiz", Motivo = "Exempleado", AgregadoPor = "Administración" });
        lista.Agregar(new NuevoNoAutorizado { Tipo = TipoBloqueo.Placa, Valor = "xyz 987", Motivo = "Debe parqueadero", PlaceId = aptoC.Id, AgregadoPor = "Ana Pérez" });
        Assert.Contains("ya está", Assert.Throws<StatPorteria.Core.Common.ValidationException>(() =>
            lista.Agregar(new NuevoNoAutorizado { Tipo = TipoBloqueo.Cedula, Valor = "80123456", Motivo = "Otra vez" })).Message);

        Sincronizar(_pc2.Db);
        var enPc2 = new NoAutorizadosService(_pc2.Db);
        var hallado = Assert.Single(enPc2.Revisar(TipoBloqueo.Cedula, "80123456", null, _pc2.Vigilante, "Portería 2"));
        Assert.Equal("Exempleado", hallado.Motivo);
        Assert.Contains("Todo el edificio", NoAutorizadosService.TextoAlerta([hallado]));
        Assert.Empty(enPc2.Revisar(TipoBloqueo.Cedula, "1111111", null, _pc2.Vigilante, null));
        // La placa solo está bloqueada para ese apartamento.
        var aptoPc2 = new DirectorioService(_pc2.Db, _pc2.Admin).ListarDestinos().Single();
        Assert.Empty(enPc2.Revisar(TipoBloqueo.Placa, "XYZ987", aptoPc2.Id + 1000, _pc2.Vigilante, null));
        Assert.Single(enPc2.Revisar(TipoBloqueo.Placa, "XYZ-987", aptoPc2.Id, _pc2.Vigilante, null));

        Sincronizar(_pc2.Db);
        var intentos = lista.Intentos();
        Assert.Equal(2, intentos.Count);
        Assert.Contains(intentos, i => i.Motivo == "Exempleado" && i.Porteria == "Portería 2");

        // Quitar de la lista en la web deja de alertar en las porterías.
        lista.Quitar(lista.Listar().Single(b => b.Tipo == TipoBloqueo.Cedula).Uid);
        Sincronizar(_pc2.Db);
        Assert.Empty(enPc2.Revisar(TipoBloqueo.Cedula, "80123456", null, _pc2.Vigilante, null));
        _ = apto;
    }

    private static List<string> Uids(BaseDeDatos db)
    {
        using var c = db.Abrir();
        using var q = c.CreateCommand();
        q.CommandText = "SELECT 'u' || uid FROM users UNION ALL SELECT 'p' || uid FROM places UNION ALL SELECT 'c' || uid FROM contacts ORDER BY 1";
        var l = new List<string>();
        using var r = q.ExecuteReader();
        while (r.Read()) l.Add(r.GetString(0));
        return l;
    }
}
