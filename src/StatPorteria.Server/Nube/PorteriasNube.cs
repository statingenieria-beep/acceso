using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Npgsql;
using StatPorteria.Core.Common;
using StatPorteria.Core.Datos;
using StatPorteria.Core.Directorio;
using StatPorteria.Core.Licencias;
using StatPorteria.Core.Sincronizacion;
using StatPorteria.Core.Usuarios;
using StatPorteria.Server.Datos;
using StatPorteria.Server.Licencias;
using StatPorteria.Server.Seguridad;
using StatPorteria.Server.Sincronizacion;

namespace StatPorteria.Server.Nube;

/// <summary>Celular activado (puesto tipo celular) y la portería en la nube que usa.</summary>
public sealed record Celular(Guid PuestoId, string Nombre, Guid PorteriaId, Guid EdificioId, string Edificio);

/// <summary>Primer administrador de una portería en la nube (se pide al activar el primer celular).</summary>
public sealed record PrimerAdministrador(string? Usuario, string? Nombre, string? Clave);


/// <summary>
/// Porterías sin PC. El servidor guarda la base SQLite de la portería (la misma del programa, con las mismas reglas,
/// licencia y cifrado) y la sincroniza consigo mismo como un puesto "nube", así el panel web y el directorio editado
/// desde la web funcionan igual que con un PC. Cada celular activado es un puesto "celular" que cuenta en la licencia.
/// </summary>
public sealed class PorteriasNube(BaseServidor db, LicenciasService licencias, SyncService sync, FirmaLicencias firma, Cofre cofre, IConfiguration config,
    Edificio.PorteriaVirtual virtuales, ILogger<PorteriasNube> log) : IDisposable
{
    public const string NombrePuestoNube = "Portería en la nube";

    /// <summary>Mensaje cuando falta crear el administrador: el celular lo pide y vuelve a intentar.</summary>
    public const string FaltaAdministrador = "Esta portería es nueva: crea el usuario administrador.";
    private readonly string _carpeta = Path.Combine(config["STAT_DATOS"] ?? Path.Combine(Path.GetTempPath(), "stat-datos"), "nube");
    private readonly ConcurrentDictionary<Guid, BaseDeDatos> _bases = new();
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _sync = new();
    private readonly SemaphoreSlim _creando = new(1, 1);
    // Puesto → base central (no cambia mientras exista la licencia): evita una consulta en cada pantalla del panel web.
    private readonly ConcurrentDictionary<Guid, Guid> _centralDePuesto = new();

    /// <summary>Iteraciones del hash de contraseñas en las porterías nuevas; las pruebas las bajan.</summary>
    public int Iteraciones { get; init; } = Contrasenas.Iteraciones;

    // ---------- Activación de celulares ----------

    /// <summary>
    /// Activa un celular con el código de la licencia. Si el edificio aún no tiene portería en la nube, la crea con el
    /// primer administrador (si no viene, falla con <see cref="FaltaAdministrador"/>). Devuelve el token del celular.
    /// </summary>
    public async Task<(string Token, Celular Celular)> ActivarCelularAsync(string? codigo, string? nombre, PrimerAdministrador? admin,
        CancellationToken ct = default)
    {
        var normal = Tokens.NormalizarCodigo(codigo);
        if (normal.Length != 16) throw new ValidationException("El código de activación no es válido.");
        var nombreCelular = TextKeys.Clean(nombre);
        if (nombreCelular.Length is < 2 or > 60) throw new ValidationException("Escribe un nombre para este celular (por ejemplo, Celular portería 1).");

        Guid licenciaId; int puestos;
        await using (var c = await db.AbrirAsync(ct))
        await using (var q = new NpgsqlCommand(
            """
            SELECT l.id, l.puestos,
                   (SELECT count(*) FROM puestos p WHERE p.licencia_id = l.id AND p.activo AND p.tipo = 'pc')::int,
                   (SELECT count(*) FROM puestos p WHERE p.licencia_id = l.id AND p.activo AND p.tipo <> 'nube')::int
            FROM licencias l WHERE l.codigo_hash = $1
            """, c))
        {
            q.Parameters.AddWithValue(Tokens.Hash(normal));
            await using var r = await q.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) throw new ValidationException("El código de activación no es válido.");
            licenciaId = r.GetGuid(0); puestos = r.GetInt32(1);
            if (r.GetInt32(3) >= puestos)
                throw new ValidationException($"Esta licencia ya tiene {puestos} puesto(s) activado(s). Pide a STAT ampliarla o desactivar uno.");
        }

        Guid? porteria;
        await _creando.WaitAsync(ct);
        try
        {
            porteria = await PorteriaDeLicenciaAsync(licenciaId, ct);
            if (porteria is null)
            {
                if (admin is null || string.IsNullOrWhiteSpace(admin.Usuario)) throw new ValidationException(FaltaAdministrador);
                porteria = await CrearAsync(licenciaId, admin, ct);
            }
        }
        finally { _creando.Release(); }
        // La base central se creó desde un PC sin administrador todavía: el celular no puede entrar hasta que llegue uno.
        if (!await ActivarSiFaltaAsync(porteria.Value, ct))
            throw new ValidationException("Los datos del edificio aún no tienen un administrador. Sincroniza primero el PC de portería.");

        var (token, firmada) = await licencias.ActivarPuestoAsync(normal, nombreCelular, "celular", ct);
        var datos = JsonSerializer.Deserialize<DatosLicencia>(firmada.Datos, LicenciasService.Json)!;
        var celular = await CelularAsync(token, ct) ?? throw new InvalidOperationException("El celular no quedó activado.");
        await AuditarAsync(datos.EdificioId, "Celular activado", nombreCelular, ct);
        return (token, celular);
    }

    /// <summary>Celular dueño del token, si sigue activo (STAT puede desactivarlo desde su panel).</summary>
    public async Task<Celular?> CelularAsync(string? token, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 100) return null;
        await using var c = await db.AbrirAsync(ct);
        await using var q = new NpgsqlCommand(
            """
            UPDATE puestos p SET ultimo_contacto = now()
            FROM porterias_nube n, licencias l, edificios e
            WHERE p.token_hash = $1 AND p.activo AND p.tipo = 'celular'
              AND n.licencia_id = p.licencia_id AND l.id = p.licencia_id AND e.id = l.edificio_id
            RETURNING p.id, p.nombre, n.id, e.id, e.nombre
            """, c);
        q.Parameters.AddWithValue(Tokens.Hash(token));
        await using var r = await q.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? new Celular(r.GetGuid(0), r.GetString(1), r.GetGuid(2), r.GetGuid(3), r.GetString(4)) : null;
    }

    // ---------- Base de cada portería ----------

    public async Task<BaseDeDatos> BaseAsync(Guid porteriaId, CancellationToken ct = default)
    {
        if (_bases.TryGetValue(porteriaId, out var b)) return b;
        byte[] cifrada;
        await using (var c = await db.AbrirAsync(ct))
        await using (var q = new NpgsqlCommand("SELECT clave FROM porterias_nube WHERE id = $1", c))
        {
            q.Parameters.AddWithValue(porteriaId);
            cifrada = await q.ExecuteScalarAsync(ct) as byte[] ?? throw new ValidationException("La portería ya no existe.");
        }
        return _bases.GetOrAdd(porteriaId, id => new BaseDeDatos(RutaBase(id), cofre.Descifrar(cifrada)));
    }

    private string RutaBase(Guid porteriaId) => Path.Combine(_carpeta, porteriaId.ToString("N"), BaseDeDatos.NombreArchivo);

    /// <summary>
    /// Crea la base central del edificio. Desde un celular llega con el primer administrador (y copia el directorio de
    /// un PC que aún use la sincronización anterior); desde un PC llega vacía y se llena con lo que el PC sube.
    /// Se llama con <see cref="_creando"/> tomado.
    /// </summary>
    private async Task<Guid> CrearAsync(Guid licenciaId, PrimerAdministrador? admin, CancellationToken ct)
    {
        var id = Guid.NewGuid();
        var clave = RandomNumberGenerator.GetBytes(32);
        var ruta = RutaBase(id);
        var base_ = new BaseDeDatos(ruta, clave);
        try
        {
            if (admin is not null)
            {
                var primero = new UsuariosService(base_) { Iteraciones = Iteraciones }.CrearPrimerAdministrador(admin.Usuario, admin.Nombre, admin.Clave);
                await CopiarDirectorioDelPcAsync(licenciaId, base_, primero, ct);
            }
            await using var c = await db.AbrirAsync(ct);
            await using var ins = new NpgsqlCommand("INSERT INTO porterias_nube(id, licencia_id, clave) VALUES ($1, $2, $3)", c);
            ins.Parameters.AddWithValue(id);
            ins.Parameters.AddWithValue(licenciaId);
            ins.Parameters.AddWithValue(cofre.Cifrar(clave));
            await ins.ExecuteNonQueryAsync(ct);
        }
        catch
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(Path.GetDirectoryName(ruta)!, recursive: true); } catch (IOException) { }
            throw;
        }
        _bases[id] = base_;
        return id;
    }

    /// <summary>Base central de la licencia; si aún no existe (primer PC con datos compartidos), la crea vacía.</summary>
    public async Task<Guid> CentralAsync(Guid licenciaId, CancellationToken ct = default)
    {
        if (await PorteriaDeLicenciaAsync(licenciaId, ct) is { } id) return id;
        await _creando.WaitAsync(ct);
        try { return await PorteriaDeLicenciaAsync(licenciaId, ct) ?? await CrearAsync(licenciaId, null, ct); }
        finally { _creando.Release(); }
    }

    /// <summary>
    /// La base central se activa a sí misma como puesto "nube" (no cuenta en la licencia), a nombre de su primer
    /// administrador, y hace la primera subida para el panel web. Devuelve false si todavía no tiene administrador.
    /// </summary>
    public async Task<bool> ActivarSiFaltaAsync(Guid porteriaId, CancellationToken ct = default)
    {
        var base_ = await BaseAsync(porteriaId, ct);
        if (new SincronizacionService(base_).Activado) return true;
        await _creando.WaitAsync(ct);
        try
        {
            var servicio = new SincronizacionService(base_);
            if (servicio.Activado) return true;
            if (PrimerAdministradorActivo(base_) is not { } admin) return false;
            Guid licenciaId;
            await using (var c = await db.AbrirAsync(ct))
            await using (var q = new NpgsqlCommand("SELECT licencia_id FROM porterias_nube WHERE id = $1", c))
            {
                q.Parameters.AddWithValue(porteriaId);
                licenciaId = await q.ExecuteScalarAsync(ct) as Guid? ?? throw new ValidationException("La portería ya no existe.");
            }
            await servicio.ActivarAsync(admin, "http://localhost", "interno", NombrePuestoNube,
                _ => new ServidorInterno(licencias, sync, firma, licenciaId), ct);
            await using (var c = await db.AbrirAsync(ct))
            await using (var u = new NpgsqlCommand("UPDATE porterias_nube SET puesto_id = $2 WHERE id = $1", c))
            {
                u.Parameters.AddWithValue(porteriaId);
                u.Parameters.AddWithValue(Guid.Parse(Ajuste(base_, "puesto_id")!));
                await u.ExecuteNonQueryAsync(ct);
            }
        }
        finally { _creando.Release(); }
        await SincronizarAsync(porteriaId, ct);
        return true;
    }

    private static Usuario? PrimerAdministradorActivo(BaseDeDatos base_)
    {
        using var c = base_.Abrir();
        using var q = c.CreateCommand();
        q.CommandText = "SELECT id, username, full_name FROM users WHERE active = 1 AND role = 1 ORDER BY id LIMIT 1";
        using var r = q.ExecuteReader();
        return r.Read() ? new Usuario(r.GetInt64(0), r.GetString(1), r.GetString(2), Rol.Administrador) : null;
    }

    /// <summary>Trabaja sobre la base central sin cruzarse con su sincronización.</summary>
    public async Task<T> ConBaseAsync<T>(Guid porteriaId, Func<BaseDeDatos, T> trabajo, CancellationToken ct = default)
    {
        var base_ = await BaseAsync(porteriaId, ct);
        var candado = _sync.GetOrAdd(porteriaId, _ => new SemaphoreSlim(1, 1));
        await candado.WaitAsync(ct);
        try { return trabajo(base_); }
        finally { candado.Release(); }
    }

    /// <summary>
    /// Si el edificio ya usa el programa en un PC, la portería del celular arranca con el mismo directorio (destinos y
    /// contactos activos). Después cada portería lleva sus propios registros.
    /// </summary>
    private async Task CopiarDirectorioDelPcAsync(Guid licenciaId, BaseDeDatos destino, Usuario autor, CancellationToken ct)
    {
        Guid? pc;
        await using (var c = await db.AbrirAsync(ct))
        await using (var q = new NpgsqlCommand(
            """
            SELECT p.id FROM puestos p JOIN licencias l ON l.id = p.licencia_id
            WHERE l.edificio_id = (SELECT edificio_id FROM licencias WHERE id = $1) AND p.tipo = 'pc' AND p.ultima_sync IS NOT NULL
            ORDER BY p.activo DESC, p.ultima_sync DESC LIMIT 1
            """, c))
        {
            q.Parameters.AddWithValue(licenciaId);
            pc = await q.ExecuteScalarAsync(ct) as Guid?;
        }
        if (pc is null) return;
        var origen = new DirectorioService(await virtuales.ObtenerAsync(pc.Value, ct), autor);
        var nuevo = new DirectorioService(destino, autor);
        var ids = new Dictionary<long, long>();
        foreach (var p in origen.ListarDestinos())
            ids[p.Id] = nuevo.GuardarDestino(p with { Id = 0 }).Id;
        foreach (var k in origen.ListarContactos())
            if (ids.TryGetValue(k.PlaceId, out var placeId))
                nuevo.GuardarContacto(k with { Id = 0, PlaceId = placeId });
    }

    /// <summary>Después de eliminar la licencia: suelta la base de la portería en la nube y borra su carpeta.</summary>
    public void Olvidar(Guid porteriaId)
    {
        _bases.TryRemove(porteriaId, out _);
        foreach (var (puesto, central) in _centralDePuesto)
            if (central == porteriaId) _centralDePuesto.TryRemove(puesto, out _);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(Path.Combine(_carpeta, porteriaId.ToString("N")), recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log.LogWarning(e, "No se pudo borrar la carpeta de la portería en la nube {Id}", porteriaId);
        }
    }

    /// <summary>Base central cuyo puesto es este (la sesión web de un edificio con datos compartidos).</summary>
    public async Task<Guid?> PorteriaDePuestoAsync(Guid puestoId, CancellationToken ct = default)
    {
        if (_centralDePuesto.TryGetValue(puestoId, out var conocida)) return conocida;
        await using var c = await db.AbrirAsync(ct);
        await using var q = new NpgsqlCommand("SELECT id FROM porterias_nube WHERE puesto_id = $1", c);
        q.Parameters.AddWithValue(puestoId);
        var id = await q.ExecuteScalarAsync(ct) as Guid?;
        if (id is { } central) _centralDePuesto[puestoId] = central;
        return id;
    }

    // ---------- Copias de seguridad de las bases de los edificios ----------

    /// <summary>Carpeta de las copias diarias (dentro del volumen de datos del servidor).</summary>
    public string CarpetaCopias => Path.Combine(Path.GetDirectoryName(_carpeta)!, "copias-nube");

    public const int DiasDeCopias = 30;

    /// <summary>
    /// Copia consistente de la base de cada edificio (VACUUM INTO, sin detener la sincronización) empaquetada en
    /// copias-nube/nube-AAAAMMDD.tar.gz. Las cédulas siguen cifradas; la clave de cada base va en la copia de PostgreSQL.
    /// Conserva los últimos 30 días. Devuelve la ruta del archivo.
    /// </summary>
    public async Task<string> CopiarBasesAsync(DateTime fecha, CancellationToken ct = default)
    {
        Directory.CreateDirectory(CarpetaCopias);
        var temporal = Path.Combine(CarpetaCopias, $"tmp-{Guid.NewGuid():N}");
        Directory.CreateDirectory(temporal);
        var destino = Path.Combine(CarpetaCopias, $"nube-{fecha:yyyyMMdd}.tar.gz");
        try
        {
            foreach (var id in await TodasAsync(ct))
            {
                var archivo = Path.Combine(temporal, $"{id:N}.db");
                await ConBaseAsync(id, b =>
                {
                    using var c = b.Abrir();
                    using var cmd = c.CreateCommand();
                    cmd.CommandText = "VACUUM INTO $f";
                    cmd.Parameters.AddWithValue("$f", archivo);
                    cmd.ExecuteNonQuery();
                    return 0;
                }, ct);
            }
            var parcial = destino + ".parcial";
            await using (var salida = File.Create(parcial))
            await using (var gz = new System.IO.Compression.GZipStream(salida, System.IO.Compression.CompressionLevel.Optimal))
                await System.Formats.Tar.TarFile.CreateFromDirectoryAsync(temporal, gz, includeBaseDirectory: false, ct);
            File.Move(parcial, destino, overwrite: true);
        }
        finally
        {
            try { Directory.Delete(temporal, recursive: true); } catch (IOException) { }
        }
        foreach (var vieja in Directory.GetFiles(CarpetaCopias, "nube-*.tar.gz").OrderDescending().Skip(DiasDeCopias))
            try { File.Delete(vieja); } catch (IOException) { }
        return destino;
    }

    public async Task<Guid?> PorteriaDeLicenciaAsync(Guid licenciaId, CancellationToken ct = default)
    {
        await using var c = await db.AbrirAsync(ct);
        await using var q = new NpgsqlCommand("SELECT id FROM porterias_nube WHERE licencia_id = $1", c);
        q.Parameters.AddWithValue(licenciaId);
        return await q.ExecuteScalarAsync(ct) as Guid?;
    }

    // ---------- Sincronización consigo mismo ----------

    /// <summary>Sube los cambios de la portería, renueva su licencia y aplica los cambios pedidos desde el panel web.</summary>
    public async Task<ResultadoSync> SincronizarAsync(Guid porteriaId, CancellationToken ct = default)
    {
        var candado = _sync.GetOrAdd(porteriaId, _ => new SemaphoreSlim(1, 1));
        await candado.WaitAsync(ct);
        try
        {
            var base_ = await BaseAsync(porteriaId, ct);
            var servicio = new SincronizacionService(base_) { CompartirDatos = false };
            if (!servicio.Activado) return new ResultadoSync(0, 0, null);
            ResultadoSync r;
            do r = await servicio.SincronizarAsync(new ServidorInterno(licencias, sync, firma), ct);
            while (r.Error is null && r.Pendientes > 0 && r.Enviados > 0);
            return r;
        }
        finally { candado.Release(); }
    }

    /// <summary>Sincroniza sin esperar (después de registrar algo en el celular).</summary>
    public void SincronizarLuego(Guid porteriaId) => _ = Task.Run(async () =>
    {
        try { await SincronizarAsync(porteriaId); }
        catch (Exception e) { log.LogWarning(e, "No se pudo sincronizar la portería en la nube {Id}", porteriaId); }
    });

    /// <summary>
    /// Si el puesto es la base central del edificio, la sincroniza ya: un cambio hecho en el panel web queda aplicado
    /// de una vez para los celulares y los PCs. Con un PC de la sincronización anterior no hace nada: el PC lo recibe
    /// en su próxima sincronización.
    /// </summary>
    public async Task SincronizarPuestoAsync(Guid puestoId, CancellationToken ct = default)
    {
        try
        {
            Guid? id;
            await using (var c = await db.AbrirAsync(ct))
            await using (var q = new NpgsqlCommand("SELECT id FROM porterias_nube WHERE puesto_id = $1", c))
            {
                q.Parameters.AddWithValue(puestoId);
                id = await q.ExecuteScalarAsync(ct) as Guid?;
            }
            if (id is { } porteria) await SincronizarAsync(porteria, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException) { log.LogWarning(e, "No se pudo sincronizar el puesto {Id}", puestoId); }
    }

    public async Task<IReadOnlyList<Guid>> TodasAsync(CancellationToken ct = default)
    {
        await using var c = await db.AbrirAsync(ct);
        await using var q = new NpgsqlCommand("SELECT id FROM porterias_nube ORDER BY creada", c);
        await using var r = await q.ExecuteReaderAsync(ct);
        var lista = new List<Guid>();
        while (await r.ReadAsync(ct)) lista.Add(r.GetGuid(0));
        return lista;
    }

    // ---------- Usuarios de la portería ----------

    /// <summary>Usuario de la portería por id, si sigue activo, y si debe cambiar su contraseña.</summary>
    public static (Usuario Usuario, bool DebeCambiar)? UsuarioActivo(BaseDeDatos base_, long id)
    {
        using var c = base_.Abrir();
        using var q = c.CreateCommand();
        q.CommandText = "SELECT username, full_name, role, must_change FROM users WHERE id = $id AND active = 1";
        q.Parameters.AddWithValue("$id", id);
        using var r = q.ExecuteReader();
        return r.Read() ? (new Usuario(id, r.GetString(0), r.GetString(1), (Rol)r.GetInt32(2)), r.GetInt64(3) == 1) : null;
    }

    private static string? Ajuste(BaseDeDatos base_, string clave)
    {
        using var c = base_.Abrir();
        using var q = c.CreateCommand();
        q.CommandText = "SELECT value FROM sync_settings WHERE key = $k";
        q.Parameters.AddWithValue("$k", clave);
        return q.ExecuteScalar() as string;
    }

    private async Task AuditarAsync(Guid edificioId, string accion, string detalle, CancellationToken ct)
    {
        await using var c = await db.AbrirAsync(ct);
        await db.AuditarAsync(c, null, null, edificioId, accion, detalle, ct);
    }

    public void Dispose()
    {
        _bases.Clear();
        SqliteConnection.ClearAllPools();
    }
}

/// <summary>La "conexión" de una portería en la nube con el mismo servidor: llama a los servicios directamente.</summary>
internal sealed class ServidorInterno(LicenciasService licencias, SyncService sync, FirmaLicencias firma, Guid? licenciaId = null) : IServidorRemoto
{
    public Task<string> ClavePublicaAsync(CancellationToken ct = default) => Task.FromResult(firma.ClavePublicaPem);

    public async Task<RespuestaActivacion> ActivarAsync(string codigo, string nombrePuesto, CancellationToken ct = default)
    {
        try
        {
            var (token, licencia) = licenciaId is { } id
                ? await licencias.ActivarPuestoNubeAsync(id, nombrePuesto, ct)
                : await licencias.ActivarPuestoAsync(codigo, nombrePuesto, "nube", ct);
            return new RespuestaActivacion(token, licencia);
        }
        catch (ValidationException e) { throw new RechazoServidorException(e.Message, System.Net.HttpStatusCode.BadRequest); }
    }

    public async Task<RespuestaSubida> SubirAsync(string token, IReadOnlyList<CambioSync> cambios, IReadOnlyList<ResultadoComando> aplicados,
        CancellationToken ct = default)
    {
        var entrantes = cambios.Select(x => new CambioEntrante(x.Tabla, x.Id,
            x.Datos is null ? null : JsonSerializer.SerializeToElement(x.Datos, VerificadorLicencia.Json))).ToList();
        var resultados = aplicados.Select(a => new ResultadoEntrante(a.Id, a.Error)).ToList();
        var (resultado, _, licencia, mensaje, comandos) = await sync.SubirAsync(token, entrantes, resultados, Api.Api.Version, ct);
        return resultado switch
        {
            ResultadoSubida.Aceptada => new RespuestaSubida(licencia!,
                comandos.Select(k => new ComandoRemoto(k.Id, k.Tipo, k.UsuarioLocal, k.Datos)).ToList()),
            ResultadoSubida.LicenciaNoVigente => throw new RechazoServidorException(mensaje!, System.Net.HttpStatusCode.Forbidden, licencia),
            _ => throw new RechazoServidorException(mensaje!, System.Net.HttpStatusCode.Unauthorized),
        };
    }
}

/// <summary>Cada minuto sincroniza las porterías en la nube (renovar licencia y recibir cambios del panel web).</summary>
public sealed class SincronizacionNube(PorteriasNube nube, ILogger<SincronizacionNube> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var reloj = new PeriodicTimer(TimeSpan.FromSeconds(60));
        var vuelta = 0;
        DateTime? ultimaCopia = null;
        while (await reloj.WaitForNextTickAsync(ct))
        {
            // Una copia de seguridad diaria de los datos de todos los edificios (en la primera vuelta del día).
            var hoy = DateTime.Today;
            if (ultimaCopia != hoy)
            {
                ultimaCopia = hoy;
                try
                {
                    if (!File.Exists(Path.Combine(nube.CarpetaCopias, $"nube-{hoy:yyyyMMdd}.tar.gz")))
                        log.LogInformation("Copia de los edificios: {Archivo}", await nube.CopiarBasesAsync(hoy, ct));
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                catch (Exception e) { log.LogWarning(e, "No se pudo hacer la copia de los edificios"); }
            }
            try
            {
                var compactar = vuelta++ % 60 == 0;
                foreach (var id in await nube.TodasAsync(ct))
                {
                    var r = await nube.SincronizarAsync(id, ct);
                    if (r.Error is not null) log.LogInformation("Portería en la nube {Id}: {Error}", id, r.Error);
                    // Cada hora: una sola anotación por registro en la lista de cambios compartidos.
                    if (compactar) await nube.ConBaseAsync(id, b => { new Replicacion(b).Compactar(); return 0; }, ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception e) { log.LogWarning(e, "Error sincronizando porterías en la nube"); }
        }
    }
}
