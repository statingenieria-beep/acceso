using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using StatPorteria.Core.Common;
using StatPorteria.Core.Correspondencia;
using StatPorteria.Core.Directorio;
using StatPorteria.Core.Licencias;
using StatPorteria.Core.Sincronizacion;
using StatPorteria.Core.Visitas;

namespace StatPorteria.Core.Tests;

public class SincronizacionTests : IDisposable
{
    private readonly TestDb _t = new();
    private readonly SincronizacionService _sync;
    private readonly ServidorFalso _servidor = new();
    private readonly Place _apto;
    private readonly Contact _ana;

    public SincronizacionTests()
    {
        _sync = new SincronizacionService(_t.Db);
        var dir = new DirectorioService(_t.Db, _t.Admin);
        _apto = dir.GuardarDestino(new Place { Kind = PlaceKind.Apartamento, Label = "Torre A - 501" });
        _ana = dir.GuardarContacto(new Contact
        {
            PlaceId = _apto.Id, Kind = ContactKind.Residente, FullName = "Ana Pérez", Phone = "3001234567", WhatsAppOptIn = true,
        });
    }

    public void Dispose()
    {
        _servidor.Dispose();
        _t.Dispose();
    }

    private Task Activar() => _sync.ActivarAsync(_t.Admin, "192.168.1.50:8090", "ABCD-EFGH-JKLM-NPQR", "Portería principal", _ => _servidor);

    private Visita Ingreso() => new VisitasService(_t.Db, _t.Vigilante).RegistrarIngreso(new NuevoIngreso
    { AceptoDatos = true,
        Documento = "1.020.304.050", Nombres = "Carlos", Apellidos = "Rojas", PlaceId = _apto.Id, ContactId = _ana.Id,
        AutorizoVisitado = true, FotoJpg = [0xFF, 0xD8, 0xFF, 0xD9],
    });

    [Fact]
    public void Borrar_los_datos_del_PC_incluye_pases_y_no_autorizados()
    {
        using var t = new TestDb();
        var dir = new StatPorteria.Core.Directorio.DirectorioService(t.Db, t.Admin);
        var destino = dir.GuardarDestino(new StatPorteria.Core.Directorio.Place { Kind = StatPorteria.Core.Directorio.PlaceKind.Apartamento, Label = "501" });
        var hoy = StatPorteria.Core.Visitas.PasesService.HoyColombia();
        new StatPorteria.Core.Visitas.PasesService(t.Db).Crear(new StatPorteria.Core.Visitas.NuevoPase
            { PlaceId = destino.Id, Nombres = "Pedro", Desde = hoy, Hasta = hoy, AutorizadoPor = "Rosa" });
        var lista = new StatPorteria.Core.Visitas.NoAutorizadosService(t.Db);
        lista.Agregar(new StatPorteria.Core.Visitas.NuevoNoAutorizado { Tipo = StatPorteria.Core.Visitas.TipoBloqueo.Placa, Valor = "ABC123", Motivo = "Prueba" });
        lista.Revisar(StatPorteria.Core.Visitas.TipoBloqueo.Placa, "ABC123", null, t.Admin, "PC");

        new SincronizacionService(t.Db).BorrarDatosLocales(t.Admin);

        Assert.Empty(lista.Listar());
        Assert.False(t.Usuarios.HayUsuarios());
    }

    [Fact]
    public async Task Activa_y_encola_todo_lo_existente()
    {
        Assert.False(_sync.Activado);
        Assert.Equal(EstadoLicencia.SinActivar, _sync.ObtenerEstado().EstadoLicencia);
        Ingreso();

        await Activar();

        var estado = _sync.ObtenerEstado();
        Assert.True(estado.Activado);
        Assert.Equal("http://192.168.1.50:8090", estado.Url);
        Assert.Equal("Torre Prueba", estado.Licencia!.Edificio);
        Assert.Equal(EstadoLicencia.Vigente, estado.EstadoLicencia);
        // destino + contacto + visita + 2 usuarios
        Assert.Equal(5, estado.Pendientes);
        await Assert.ThrowsAsync<ValidationException>(Activar);
    }

    [Fact]
    public async Task Solo_el_administrador_activa()
    {
        await Assert.ThrowsAsync<ValidationException>(() =>
            _sync.ActivarAsync(_t.Vigilante, "http://nas:8090", "X", "Portería", _ => _servidor));
        Assert.Throws<ValidationException>(() => _sync.Desvincular(_t.Vigilante));
    }

    [Fact]
    public async Task Rechaza_licencia_con_firma_falsa()
    {
        _servidor.FirmaFalsa = true;
        await Assert.ThrowsAsync<ValidationException>(Activar);
        Assert.False(_sync.Activado);
    }

    [Fact]
    public async Task Envia_sin_cedula_completa_ni_foto_y_confirma()
    {
        await Activar();
        var v = Ingreso();

        var r = await _sync.SincronizarAsync(_servidor);

        Assert.Null(r.Error);
        Assert.Equal(0, r.Pendientes);
        var visita = _servidor.Recibidos.Last(c => c.Tabla == "visits" && c.Id == v.Id).Datos!;
        Assert.Equal("••••••4050", visita["doc_mask"]);
        Assert.Equal(1L, visita["has_photo"]);
        Assert.False(visita.ContainsKey("document"));
        Assert.False(visita.ContainsKey("doc_enc"));
        Assert.False(visita.ContainsKey("photo"));
        var texto = JsonSerializer.Serialize(_servidor.Recibidos);
        Assert.DoesNotContain("1020304050", texto);
        Assert.NotNull(_sync.ObtenerEstado().UltimaSync);
    }

    [Fact]
    public async Task Borrados_viajan_sin_datos_y_cada_registro_una_vez_por_lote()
    {
        await Activar();
        await _sync.SincronizarAsync(_servidor);
        var corr = new CorrespondenciaService(_t.Db, _t.Admin);
        var e = corr.Recibir(new NuevaCorrespondencia
        {
            PlaceId = _apto.Id, ContactId = _ana.Id, Descripcion = "Sobre", EsPrueba = true,
        });
        corr.ConfirmarAviso(e.Id, CanalAviso.WhatsApp);
        corr.Entregar(e.Id, "Ana");
        corr.EliminarPrueba(e.Id);

        var (_, cambios) = _sync.LeerLote();
        Assert.Single(cambios, c => c.Tabla == "parcels");
        Assert.Null(cambios.Single(c => c.Tabla == "parcels").Datos);
        Assert.Null(cambios.Single(c => c.Tabla == "parcel_notices").Datos); // borrado en cascada también se anota
    }

    [Fact]
    public async Task Iniciar_sesion_no_genera_cambios_pero_cambiar_cuenta_si()
    {
        await Activar();
        await _sync.SincronizarAsync(_servidor);
        _t.Usuarios.IniciarSesion("admin", "Clave-Admin-1");
        Assert.Throws<ValidationException>(() => _t.Usuarios.IniciarSesion("admin", "mala"));
        Assert.Equal(0, _sync.ObtenerEstado().Pendientes);

        _t.Usuarios.CambiarMiContrasena(_t.Admin, "Clave-Admin-1", "Clave-Admin-2");
        var (_, cambios) = _sync.LeerLote();
        var u = Assert.Single(cambios);
        Assert.Equal("users", u.Tabla);
        Assert.StartsWith("pbkdf2-sha256$", (string)u.Datos!["pass_hash"]!);
    }

    [Fact]
    public async Task Sin_conexion_guarda_el_error_y_conserva_pendientes()
    {
        await Activar();
        _servidor.SinRed = true;

        var r = await _sync.SincronizarAsync(_servidor);

        Assert.NotNull(r.Error);
        Assert.Equal(4, r.Pendientes);
        Assert.Equal(r.Error, _sync.ObtenerEstado().UltimoError);

        _servidor.SinRed = false;
        var ok = await _sync.SincronizarAsync(_servidor);
        Assert.Null(ok.Error);
        Assert.Equal(0, ok.Pendientes);
        Assert.Null(_sync.ObtenerEstado().UltimoError);
    }

    [Fact]
    public async Task Licencia_suspendida_se_guarda_y_se_informa()
    {
        await Activar();
        _servidor.Estado = "suspendida";

        var r = await _sync.SincronizarAsync(_servidor);

        Assert.Contains("suspendida", r.Error);
        Assert.Equal(EstadoLicencia.Suspendida, _sync.ObtenerEstado().EstadoLicencia);
    }

    [Fact]
    public async Task Desvincular_borra_ajustes_y_cola()
    {
        await Activar();
        _sync.Desvincular(_t.Admin);
        var estado = _sync.ObtenerEstado();
        Assert.False(estado.Activado);
        Assert.Equal(0, estado.Pendientes);
    }

    [Fact]
    public async Task El_token_queda_cifrado()
    {
        await Activar();
        using var c = _t.Db.Abrir();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT value FROM sync_settings WHERE key = 'token'";
        var guardado = (string)cmd.ExecuteScalar()!;
        Assert.NotEqual(ServidorFalso.Token, guardado);
        Assert.Equal(ServidorFalso.Token, _t.Db.Cifrador.DescifrarTexto(guardado));
    }

    [Fact]
    public async Task Aplica_cambios_del_panel_web_una_sola_vez_y_los_envia_de_vuelta()
    {
        await Activar();
        await _sync.SincronizarAsync(_servidor);
        _servidor.Recibidos.Clear();
        _servidor.Encolar(1, "destino.guardar", _t.Admin.Id, new { tipo = 1, nombre = "Torre B - 202" });
        _servidor.Encolar(2, "contacto.guardar", _t.Admin.Id, new
        {
            id = _ana.Id, destinoId = _apto.Id, tipo = 1, nombre = "Ana Pérez Ruiz", telefono = "3009998877", whatsapp = true,
        });

        var r = await _sync.SincronizarAsync(_servidor);

        Assert.Null(r.Error);
        Assert.Equal(2, r.Aplicados); // el programa refresca la pantalla abierta
        var dir = new DirectorioService(_t.Db, _t.Admin);
        Assert.Contains(dir.ListarDestinos(), p => p.Label == "Torre B - 202");
        Assert.Equal("Ana Pérez Ruiz", dir.ListarContactos().Single(c => c.Id == _ana.Id).FullName);
        Assert.Equal([1L, 2L], _servidor.Informados.Select(x => x.Id).Order());
        Assert.All(_servidor.Informados, x => Assert.Null(x.Error));
        // Lo aplicado vuelve al servidor como datos normales.
        Assert.Contains(_servidor.Recibidos, c => c.Tabla == "places" && (string?)c.Datos?["label"] == "Torre B - 202");

        // Si el servidor lo reenvía (no recibió el resultado), no se duplica: solo se vuelve a informar.
        _servidor.PorEnviarIds.Add(1);
        _servidor.Informados.Clear();
        Assert.Equal(0, (await _sync.SincronizarAsync(_servidor)).Aplicados);
        Assert.Single(dir.ListarDestinos(), p => p.Label == "Torre B - 202");
        Assert.Contains(_servidor.Informados, x => x.Id == 1);
    }

    [Fact]
    public async Task Cambio_invalido_o_de_quien_no_es_administrador_se_informa_con_error()
    {
        await Activar();
        _servidor.Encolar(10, "destino.guardar", _t.Vigilante.Id, new { tipo = 1, nombre = "Torre C - 1" });
        _servidor.Encolar(11, "destino.guardar", _t.Admin.Id, new { tipo = 1, nombre = "Torre A - 501" }); // ya existe
        _servidor.Encolar(12, "algo.raro", _t.Admin.Id, new { });

        await _sync.SincronizarAsync(_servidor);

        var porId = _servidor.Informados.ToDictionary(x => x.Id, x => x.Error);
        Assert.Contains("administrador", porId[10]);
        Assert.NotNull(porId[11]);
        Assert.Contains("Actualiza", porId[12]);
        Assert.DoesNotContain(new DirectorioService(_t.Db, _t.Admin).ListarDestinos(), p => p.Label == "Torre C - 1");
    }

    [Theory]
    [InlineData("192.168.1.50:8090", "http://192.168.1.50:8090")]
    [InlineData(" https://porteria.stat.co/ ", "https://porteria.stat.co")]
    [InlineData("http://nas.local:8090", "http://nas.local:8090")]
    [InlineData("porteria.mystatapp.com", "https://porteria.mystatapp.com")]
    [InlineData("nas.local:8090", "http://nas.local:8090")]
    [InlineData("nas:8090", "http://nas:8090")]
    public void Normaliza_direcciones(string entrada, string esperada) =>
        Assert.Equal(esperada, SincronizacionService.NormalizarUrl(entrada));

    [Theory]
    [InlineData("")]
    [InlineData("ftp://nas")]
    [InlineData("http://usuario:clave@nas")]
    [InlineData("http://nas/?x=1")]
    public void Rechaza_direcciones_no_validas(string entrada) =>
        Assert.Throws<ValidationException>(() => SincronizacionService.NormalizarUrl(entrada));

    /// <summary>Servidor en memoria que firma licencias con su propia clave.</summary>
    private sealed class ServidorFalso : IServidorRemoto, IDisposable
    {
        public const string Token = "token-secreto-del-puesto";
        private readonly ECDsa _clave = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        private readonly Guid _puesto = Guid.NewGuid();

        public List<CambioSync> Recibidos { get; } = [];
        public bool SinRed { get; set; }
        public bool FirmaFalsa { get; set; }
        public string Estado { get; set; } = "activa";
        public DateOnly? Vence { get; set; }

        public Task<string> ClavePublicaAsync(CancellationToken ct = default) =>
            Task.FromResult(_clave.ExportSubjectPublicKeyInfoPem());

        public Task<RespuestaActivacion> ActivarAsync(string codigo, string nombrePuesto, CancellationToken ct = default) =>
            Task.FromResult(new RespuestaActivacion(Token, Licencia()));

        public Queue<ComandoRemoto> PorEnviar { get; } = new();
        public List<ResultadoComando> Informados { get; } = [];

        public Task<RespuestaSubida> SubirAsync(string token, IReadOnlyList<CambioSync> cambios, IReadOnlyList<ResultadoComando> aplicados,
            CancellationToken ct = default)
        {
            var r = Subir(token, cambios);
            Informados.AddRange(aplicados);
            foreach (var a in aplicados) PorEnviarIds.Remove(a.Id);
            var comandos = PorEnviar.Where(x => PorEnviarIds.Contains(x.Id)).ToList();
            return Task.FromResult(new RespuestaSubida(r, comandos));
        }

        /// <summary>Comandos que el servidor sigue enviando hasta recibir su resultado.</summary>
        public HashSet<long> PorEnviarIds { get; } = [];

        public void Encolar(long id, string tipo, long usuario, object datos)
        {
            PorEnviar.Enqueue(new ComandoRemoto(id, tipo, usuario, JsonSerializer.SerializeToElement(datos)));
            PorEnviarIds.Add(id);
        }

        private LicenciaFirmada Subir(string token, IReadOnlyList<CambioSync> cambios)
        {
            if (SinRed) throw new HttpRequestException("sin red");
            Assert.Equal(Token, token);
            if (Estado != "activa")
                throw new RechazoServidorException("La licencia está suspendida.", HttpStatusCode.Forbidden, Licencia());
            // Simula el viaje por la red (JSON) para revisar lo que realmente sale del PC.
            var json = JsonSerializer.Serialize(cambios, VerificadorLicencia.Json);
            foreach (var c in JsonSerializer.Deserialize<List<JsonElement>>(json)!)
            {
                Dictionary<string, object?>? datos = null;
                if (c.GetProperty("datos").ValueKind == JsonValueKind.Object)
                {
                    datos = [];
                    foreach (var p in c.GetProperty("datos").EnumerateObject())
                        datos[p.Name] = p.Value.ValueKind switch
                        {
                            JsonValueKind.Number => p.Value.GetInt64(),
                            JsonValueKind.String => p.Value.GetString(),
                            _ => null,
                        };
                }
                Recibidos.Add(new CambioSync(c.GetProperty("tabla").GetString()!, c.GetProperty("id").GetInt64(), datos));
            }
            return Licencia();
        }

        private LicenciaFirmada Licencia()
        {
            var ahora = DateTime.UtcNow;
            var datos = new DatosLicencia(Guid.NewGuid(), Guid.NewGuid(), "Torre Prueba", _puesto, "Portería principal", 1,
                Vence ?? DateOnly.FromDateTime(ahora.AddYears(1)), Estado, ahora, ahora.AddDays(15));
            var json = JsonSerializer.Serialize(datos, VerificadorLicencia.Json);
            var firma = Convert.ToBase64String(_clave.SignData(Encoding.UTF8.GetBytes(json + (FirmaFalsa ? "x" : "")), HashAlgorithmName.SHA256));
            return new LicenciaFirmada(json, firma);
        }

        public void Dispose() => _clave.Dispose();
    }
}
