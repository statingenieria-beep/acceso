using System.Net;
using Microsoft.Data.Sqlite;
using StatPorteria.Core.Common;
using StatPorteria.Core.Datos;
using StatPorteria.Core.Licencias;
using StatPorteria.Core.Usuarios;

namespace StatPorteria.Core.Sincronizacion;

public enum EstadoLicencia { SinActivar, Vigente, PorVencer, Vencida, Suspendida, SinRenovar }

public sealed record EstadoSync(
    bool Activado, string? Url, DatosLicencia? Licencia, EstadoLicencia EstadoLicencia,
    DateTime? UltimaSync, string? UltimoError, int Pendientes);

/// <param name="Aplicados">Cambios del panel web que se aplicaron en este PC (para refrescar la pantalla).</param>
public sealed record ResultadoSync(int Enviados, int Pendientes, string? Error, int Aplicados = 0);

/// <summary>
/// Envía al servidor los cambios hechos en este PC (directorio, visitas, correspondencia y usuarios).
/// Funciona sin conexión: los disparadores de SQLite anotan cada cambio en sync_changes y se envían cuando haya red.
/// Nunca salen del PC las cédulas completas ni las fotos: solo la cédula enmascarada y si hay foto o no.
/// </summary>
public sealed class SincronizacionService(BaseDeDatos db)
{
    public const int TamanoLote = 300;

    /// <summary>Columnas que viajan por tabla. Lo que no esté aquí no sale del PC.</summary>
    private static readonly Dictionary<string, string> Consultas = new()
    {
        ["places"] = "SELECT id, kind, label, active, created_at, updated_at FROM places",
        ["contacts"] = "SELECT id, place_id, kind, full_name, phone, email, whatsapp_opt_in, email_opt_in, active, created_at, updated_at FROM contacts",
        ["visits"] = """
            SELECT id, doc_mask, given_names, family_names, place_id, contact_id, authorized_by, host_authorized, plate,
                   CASE WHEN photo IS NULL THEN 0 ELSE 1 END AS has_photo, is_test, entered_at, exited_at, created_by, exited_by,
                   entry_gate, exit_gate
            FROM visits
            """,
        ["parcels"] = """
            SELECT id, place_id, contact_id, addressee, sender, description, guide, is_test, received_at, delivered_at,
                   delivered_to, received_by, delivered_by
            FROM parcels
            """,
        ["parcel_notices"] = "SELECT id, parcel_id, contact_id, channel, notified_at, user_id FROM parcel_notices",
        // La contraseña viaja como huella PBKDF2 (nunca en claro) para que el administrador entre al panel web.
        ["users"] = "SELECT id, username, full_name, role, pass_hash, must_change, active, created_at, updated_at FROM users",
    };

    public static IReadOnlyCollection<string> Tablas => Consultas.Keys;

    private readonly SemaphoreSlim _enCurso = new(1, 1);

    public TimeProvider Reloj { get; init; } = TimeProvider.System;

    // ---------- Estado ----------

    public bool Activado => Ajuste("token") is not null;

    /// <summary>
    /// false en la base central del servidor: ella ES los datos compartidos, solo envía su copia para el panel web.
    /// (Si intentara compartir, volvería a anotar todos sus registros y se perderían los borrados que deben llegar a los PC.)
    /// </summary>
    public bool CompartirDatos { get; init; } = true;

    public EstadoSync ObtenerEstado()
    {
        using var c = db.Abrir();
        var ajustes = Ajustes(c);
        var licencia = LicenciaGuardada(ajustes);
        var pendientes = Convert.ToInt32(Sql.Scalar(c, null, ajustes.ContainsKey("rep_bajado")
            ? "SELECT count(DISTINCT tbl || uid) FROM rep_log" : "SELECT count(*) FROM sync_changes"));
        DateTime? ultima = ajustes.TryGetValue("ultima_sync", out var u) && u is not null ? Sql.Utc(u) : null;
        var activado = ajustes.ContainsKey("token");
        return new EstadoSync(activado, ajustes.GetValueOrDefault("url"), licencia,
            activado ? Evaluar(licencia) : EstadoLicencia.SinActivar, ultima, ajustes.GetValueOrDefault("ultimo_error"),
            activado ? pendientes : 0);
    }

    public EstadoLicencia Evaluar(DatosLicencia? l)
    {
        if (l is null) return EstadoLicencia.SinActivar;
        var ahora = Reloj.GetUtcNow().UtcDateTime;
        var hoy = DateOnly.FromDateTime(Reloj.GetLocalNow().DateTime);
        if (l.Estado != "activa") return EstadoLicencia.Suspendida;
        if (l.Vence < hoy) return EstadoLicencia.Vencida;
        if (ahora > l.ValidaSinConexionHasta) return EstadoLicencia.SinRenovar;
        return l.Vence <= hoy.AddDays(15) ? EstadoLicencia.PorVencer : EstadoLicencia.Vigente;
    }

    // ---------- Activación ----------

    /// <summary>
    /// Activa este PC con el código de la licencia. Guarda el token (cifrado) y la clave pública del servidor, y
    /// deja en cola todos los registros existentes para la primera subida.
    /// </summary>
    public async Task<DatosLicencia> ActivarAsync(Usuario actor, string? url, string? codigo, string? nombrePuesto,
        Func<string, IServidorRemoto> conectar, CancellationToken ct = default)
    {
        actor.ExigirAdministrador();
        if (Activado) throw new ValidationException("Este PC ya está activado. Desvincúlalo primero si quieres cambiar de servidor.");
        var direccion = NormalizarUrl(url);
        if (string.IsNullOrWhiteSpace(codigo)) throw new ValidationException("Escribe el código de activación.");
        var nombre = TextKeys.Clean(nombrePuesto);
        if (nombre.Length is < 2 or > 60) throw new ValidationException("Escribe el nombre de este puesto (por ejemplo, Portería principal).");

        var servidor = conectar(direccion);
        string pem;
        RespuestaActivacion respuesta;
        try
        {
            pem = await servidor.ClavePublicaAsync(ct);
            respuesta = await servidor.ActivarAsync(codigo.Trim(), nombre, EdificioDeLosDatos()?.Id, ct);
        }
        catch (RechazoServidorException e) when (e.Message == MensajeOtroEdificio)
        {
            throw new OtroEdificioException(OtroEdificio(EdificioDeLosDatos()?.Nombre ?? ""));
        }
        catch (RechazoServidorException e) { throw new ValidationException(e.Message); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            throw new ValidationException("No se pudo conectar con el servidor. Revisa la dirección y la conexión a internet o a la red.");
        }

        var datos = VerificadorLicencia.Leer(pem, respuesta.Licencia)
            ?? throw new ValidationException("La licencia recibida no tiene una firma válida.");
        // Un servidor anterior no revisa el edificio: se revisa aquí también.
        if (EdificioDeLosDatos() is { } anterior && anterior.Id != datos.EdificioId)
            throw new OtroEdificioException(OtroEdificio(anterior.Nombre));

        using var c = db.Abrir();
        using var tx = c.BeginTransaction();
        Guardar(c, tx, "url", direccion);
        Guardar(c, tx, "token", db.Cifrador.CifrarTexto(respuesta.Token));
        Guardar(c, tx, "clave_publica", pem);
        Guardar(c, tx, "puesto_id", datos.PuestoId.ToString());
        Guardar(c, tx, "licencia_datos", respuesta.Licencia.Datos);
        Guardar(c, tx, "licencia_firma", respuesta.Licencia.Firma);
        Guardar(c, tx, "ultimo_error", null);
        // Primera subida: todo lo que ya existe.
        Sql.Exec(c, tx, "DELETE FROM sync_changes");
        foreach (var tabla in Consultas.Keys)
            Sql.Exec(c, tx, $"INSERT INTO sync_changes(tbl, row_id) SELECT '{tabla}', id FROM {tabla} ORDER BY id");
        MarcarEdificio(c, tx, datos);
        Auditar(c, tx, actor, "PC activado en el servidor", $"{datos.Edificio} · {datos.Puesto}");
        tx.Commit();
        return datos;
    }

    /// <summary>Quita la vinculación con el servidor (los datos del PC no se tocan).</summary>
    public void Desvincular(Usuario actor)
    {
        actor.ExigirAdministrador();
        using var c = db.Abrir();
        using var tx = c.BeginTransaction();
        Sql.Exec(c, tx, "DELETE FROM sync_settings");
        Sql.Exec(c, tx, "DELETE FROM sync_changes");
        Sql.Exec(c, tx, "DELETE FROM sync_applied");
        Auditar(c, tx, actor, "PC desvinculado del servidor", null);
        tx.Commit();
    }

    // ---------- Envío ----------

    /// <summary>Lee el siguiente lote: cada registro una vez, con sus datos actuales (o borrado).</summary>
    public (long HastaSeq, IReadOnlyList<CambioSync> Cambios) LeerLote(int maximo = TamanoLote)
    {
        using var c = db.Abrir();
        var marcas = new List<(long Seq, string Tabla, long Id)>();
        using (var cmd = Sql.Command(c, null, "SELECT seq, tbl, row_id FROM sync_changes ORDER BY seq LIMIT $n", ("$n", maximo)))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) marcas.Add((r.GetInt64(0), r.GetString(1), r.GetInt64(2)));
        if (marcas.Count == 0) return (0, []);

        var cambios = new List<CambioSync>();
        var vistos = new HashSet<(string, long)>();
        foreach (var (_, tabla, id) in marcas)
        {
            if (!Consultas.TryGetValue(tabla, out var consulta) || !vistos.Add((tabla, id))) continue;
            using var cmd = Sql.Command(c, null, consulta + " WHERE id = $id", ("$id", id));
            using var r = cmd.ExecuteReader();
            Dictionary<string, object?>? fila = null;
            if (r.Read())
            {
                fila = new Dictionary<string, object?>(r.FieldCount);
                for (var i = 0; i < r.FieldCount; i++) fila[r.GetName(i)] = r.IsDBNull(i) ? null : r.GetValue(i);
            }
            cambios.Add(new CambioSync(tabla, id, fila));
        }
        return (marcas[^1].Seq, cambios);
    }

    public void Confirmar(long hastaSeq)
    {
        using var c = db.Abrir();
        Sql.Exec(c, null, "DELETE FROM sync_changes WHERE seq <= $s", ("$s", hastaSeq));
    }

    /// <summary>Envía todo lo pendiente. No lanza excepciones por fallas de red: las deja en el estado.</summary>
    public async Task<ResultadoSync> SincronizarAsync(IServidorRemoto servidor, CancellationToken ct = default)
    {
        if (!await _enCurso.WaitAsync(0, ct)) return new ResultadoSync(0, ObtenerEstado().Pendientes, null);
        var enviados = 0;
        var nuevos = 0;
        try
        {
            var token = Ajuste("token") is { } t ? db.Cifrador.DescifrarTexto(t) : null;
            if (token is null) return new ResultadoSync(0, 0, "Este PC no está activado en el servidor.");

            // Servidor con datos compartidos: todas las porterías del edificio trabajan sobre los mismos datos.
            if (CompartirDatos) try
            {
                var (subidos, recibidos) = await CompartirAsync(servidor, token, ct);
                Guardar("ultima_sync", Reloj.GetUtcNow().UtcDateTime.ToString("O"));
                Guardar("ultimo_error", null);
                return new ResultadoSync(subidos, ObtenerEstado().Pendientes, null, recibidos);
            }
            catch (NotSupportedException) { }
            catch (RechazoServidorException e) when (e.Codigo == HttpStatusCode.NotFound) { }

            // Servidor anterior: solo se envía una copia de los datos de este PC.
            // Al menos una llamada aunque no haya cambios, para renovar la licencia y recibir cambios del panel web.
            for (var vuelta = 0; vuelta < 200; vuelta++)
            {
                var (hasta, cambios) = LeerLote();
                var informar = ResultadosPorInformar();
                var respuesta = await servidor.SubirAsync(token, cambios, informar, ct);
                GuardarLicencia(respuesta.Licencia);
                MarcarInformados(informar);
                if (cambios.Count > 0) Confirmar(hasta);
                enviados += cambios.Count;
                var (aplicados, primeraVez) = AplicarComandos(respuesta.Comandos);
                nuevos += primeraVez;
                // Seguir mientras haya algo que enviar: cambios, resultados o lo que generaron los comandos.
                if (cambios.Count == 0 && informar.Count == 0 && aplicados == 0) break;
            }
            Guardar("ultima_sync", Reloj.GetUtcNow().UtcDateTime.ToString("O"));
            Guardar("ultimo_error", null);
            return new ResultadoSync(enviados, ObtenerEstado().Pendientes, null, nuevos);
        }
        catch (RechazoServidorException e)
        {
            if (e.Licencia is not null) GuardarLicencia(e.Licencia);
            var mensaje = e.Codigo == HttpStatusCode.Unauthorized
                ? "El servidor no reconoce este PC (puesto desactivado). Pide a STAT que lo revise."
                : e.Message;
            return Fallo(enviados, mensaje);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return Fallo(enviados, "No se pudo leer la activación de este PC (¿se restauró una copia de otro PC?). Desvincúlalo y actívalo de nuevo.");
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException)
        {
            return Fallo(enviados, "Sin conexión con el servidor. Los datos quedan guardados y se enviarán después.");
        }
        finally
        {
            _enCurso.Release();
        }
    }

    /// <summary>
    /// Sube los registros de este PC y baja los de las demás porterías. La primera vez sube todo lo que existe.
    /// Devuelve cuántos registros subió y cuántos llegaron.
    /// </summary>
    private async Task<(int Subidos, int Recibidos)> CompartirAsync(IServidorRemoto servidor, string token, CancellationToken ct)
    {
        var rep = new Replicacion(db);
        var primeraVez = Ajuste("rep_bajado") is null;
        var bajado = long.TryParse(Ajuste("rep_bajado"), out var b) ? b : 0;
        if (primeraVez) rep.AnotarTodo();
        int subidos = 0, recibidos = 0;
        for (var vuelta = 0; vuelta < 500; vuelta++)
        {
            var (hasta, filas, hayMas) = rep.Leer(0);
            var respuesta = await servidor.CompartirAsync(token, filas, bajado, ct);
            GuardarLicencia(respuesta.Licencia);
            // Lo enviado ya está en el servidor; los registros que allá ya existían toman el uid del servidor.
            rep.Olvidar(hasta);
            rep.CambiarUids(respuesta.Remaps);
            rep.Aplicar(respuesta.Cambios, servidor: false);
            bajado = respuesta.Hasta;
            Guardar("rep_bajado", bajado.ToString(System.Globalization.CultureInfo.InvariantCulture));
            subidos += filas.Count;
            recibidos += respuesta.Cambios.Count;
            if (!hayMas && !respuesta.HayMas) break;
        }
        // La cola de la sincronización anterior (copia por PC) ya no se usa con este servidor.
        using (var c = db.Abrir()) Sql.Exec(c, null, "DELETE FROM sync_changes");
        return (subidos, recibidos);
    }

    private ResultadoSync Fallo(int enviados, string mensaje)
    {
        Guardar("ultimo_error", mensaje);
        return new ResultadoSync(enviados, ObtenerEstado().Pendientes, mensaje);
    }

    /// <summary>Guarda la licencia solo si la firma es válida y corresponde a este puesto.</summary>
    private void GuardarLicencia(LicenciaFirmada licencia)
    {
        var pem = Ajuste("clave_publica");
        if (pem is null || VerificadorLicencia.Leer(pem, licencia) is not { } datos) return;
        if (datos.PuestoId.ToString() != Ajuste("puesto_id")) return;
        using var c = db.Abrir();
        using var tx = c.BeginTransaction();
        Guardar(c, tx, "licencia_datos", licencia.Datos);
        Guardar(c, tx, "licencia_firma", licencia.Firma);
        MarcarEdificio(c, tx, datos);
        tx.Commit();
    }

    // ---------- Actualización automática del programa ----------

    /// <summary>Texto que firma el servidor para una versión (igual que en el servidor).</summary>
    public static string TextoActualizacion(string version, string sha256) => $"porteria-stat|{version}|{sha256}";

    /// <summary>
    /// Si el servidor tiene una versión más nueva que <paramref name="versionActual"/>, la descarga a
    /// <paramref name="carpeta"/> y comprueba que la versión y la huella estén firmadas por el servidor con el que se
    /// activó este PC. Devuelve la versión y la ruta del instalador listo, o null si no hay nada nuevo.
    /// No lanza por fallas de red ni por un servidor anterior.
    /// </summary>
    /// <summary>Por qué la última revisión de actualizaciones no dejó una versión lista (para mostrarlo al pedirla a mano).</summary>
    public string? MotivoActualizacion { get; private set; }

    public async Task<(string Version, string Instalador)?> PrepararActualizacionAsync(IServidorRemoto servidor, string versionActual,
        string carpeta, CancellationToken ct = default)
    {
        (string, string)? No(string motivo) { MotivoActualizacion = motivo; return null; }
        try
        {
            var token = Ajuste("token") is { } t ? db.Cifrador.DescifrarTexto(t) : null;
            var pem = Ajuste("clave_publica");
            if (token is null || pem is null) return No("Este PC no está activado en el servidor.");
            var info = await servidor.ActualizacionAsync(token, ct);
            if (info.Version is not { } v || info.Sha256 is not { Length: 64 } sha || info.Firma is null)
                return No("El servidor no tiene una versión del programa para instalar.");
            if (!Version.TryParse(v, out var nueva) || !Version.TryParse(versionActual, out var actual) || nueva <= actual)
                return No($"Ya tienes la última versión ({versionActual}). El servidor ofrece la {v}.");
            if (!VerificadorLicencia.Verificar(pem, TextoActualizacion(v, sha), info.Firma))
                return No("La versión del servidor no tiene una firma válida para este PC; no se instala.");

            Directory.CreateDirectory(carpeta);
            var destino = Path.Combine(carpeta, $"Instalar-Porteria-STAT-{nueva}.exe");
            if (!File.Exists(destino) || !HuellaCorrecta(destino, sha))
            {
                // Las versiones viejas descargadas ya no sirven.
                foreach (var viejo in Directory.GetFiles(carpeta, "Instalar-Porteria-STAT-*.exe"))
                    try { File.Delete(viejo); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                var temporal = destino + ".parcial";
                await servidor.DescargarActualizacionAsync(token, temporal, ct);
                if (!HuellaCorrecta(temporal, sha)) { File.Delete(temporal); return No("La descarga llegó incompleta o alterada; se intentará de nuevo."); }
                File.Move(temporal, destino, overwrite: true);
            }
            MotivoActualizacion = null;
            return (v, destino);
        }
        catch (NotSupportedException)
        {
            return No("El servidor todavía no ofrece actualizaciones (actualiza el servidor del NAS).");
        }
        catch (Exception e) when (e is RechazoServidorException or HttpRequestException or TaskCanceledException
                                      or IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException
                                      or System.Text.Json.JsonException)
        {
            return No("No se pudo revisar o descargar la actualización: " + e.Message);
        }
    }

    private static bool HuellaCorrecta(string archivo, string sha256)
    {
        using var f = File.OpenRead(archivo);
        return string.Equals(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(f)), sha256, StringComparison.OrdinalIgnoreCase);
    }

    // ---------- Edificio al que pertenecen los datos de este PC ----------

    /// <summary>Lo que responde el servidor cuando el código es de otro edificio que el de los datos del PC.</summary>
    public const string MensajeOtroEdificio =
        "Este código es de otro edificio y este PC tiene los datos de su edificio anterior. Para no mezclarlos, primero borra los datos de este PC (en Servidor y nube) y luego actívalo.";

    public static string OtroEdificio(string edificio) =>
        $"Este PC tiene los datos del edificio «{edificio}» y el código es de otro edificio. Para no mezclarlos, primero usa " +
        "«Borrar los datos de este PC» (se guarda una copia de seguridad) y luego actívalo.";

    /// <summary>
    /// Edificio al que pertenecen los datos de este PC (se guarda al activar y no se borra al desvincular). Así un PC
    /// nunca sube el directorio, los usuarios ni los registros de un edificio a otro.
    /// </summary>
    public (Guid Id, string Nombre)? EdificioDeLosDatos()
    {
        using var c = db.Abrir();
        var id = Sql.Scalar(c, null, "SELECT value FROM license_state WHERE key = 'edificio_datos'") as string;
        var nombre = Sql.Scalar(c, null, "SELECT value FROM license_state WHERE key = 'edificio_datos_nombre'") as string;
        return Guid.TryParse(id, out var g) ? (g, nombre ?? "") : null;
    }

    private static void MarcarEdificio(SqliteConnection c, SqliteTransaction tx, DatosLicencia datos)
    {
        Sql.Exec(c, tx, "INSERT OR REPLACE INTO license_state(key, value) VALUES ('edificio_datos', $v)", ("$v", datos.EdificioId.ToString()));
        Sql.Exec(c, tx, "INSERT OR REPLACE INTO license_state(key, value) VALUES ('edificio_datos_nombre', $v)", ("$v", datos.Edificio));
    }

    /// <summary>
    /// Borra todos los datos del edificio en este PC (directorio, usuarios, visitas, correspondencia, pases, no autorizados y fotos) para
    /// usarlo en otro edificio. Solo con el PC desvinculado; el programa vuelve a pedir el primer administrador.
    /// Antes se debe guardar una copia (<see cref="Respaldo.Respaldos.CopiaAntesDeBorrar"/>).
    /// </summary>
    public void BorrarDatosLocales(Usuario actor)
    {
        actor.ExigirAdministrador();
        if (Activado) throw new ValidationException("Primero desvincula este PC del servidor.");
        using (var c = db.Abrir())
        using (var tx = c.BeginTransaction())
        {
            foreach (var t in new[] { "blocked_hits", "blocked", "preauths", "parcel_notices", "parcels", "visits", "visitors", "contacts", "places", "audit_log", "users",
                         "rep_log", "sync_changes", "sync_applied", "sync_settings" })
                Sql.Exec(c, tx, $"DELETE FROM {t}");
            Sql.Exec(c, tx, "DELETE FROM license_state WHERE key IN ('edificio_datos', 'edificio_datos_nombre')");
            tx.Commit();
        }
        var fotos = Path.Combine(Path.GetDirectoryName(db.Path)!, "Fotos");
        try { if (Directory.Exists(fotos)) Directory.Delete(fotos, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    // ---------- Cambios que llegan del panel web ----------

    /// <summary>Tipos de comando que este PC sabe aplicar.</summary>
    public static readonly IReadOnlySet<string> TiposComando = new HashSet<string>
    {
        "destino.guardar", "destino.desactivar", "contacto.guardar", "contacto.desactivar", "destino.eliminar", "contacto.eliminar",
    };

    /// <summary>
    /// Aplica los comandos nuevos (una sola vez cada uno) y anota el resultado.
    /// Devuelve cuántos hay por informar y cuántos se aplicaron bien por primera vez.
    /// </summary>
    public (int PorInformar, int Aplicados) AplicarComandos(IReadOnlyList<ComandoRemoto> comandos)
    {
        var n = 0;
        var nuevos = 0;
        foreach (var cmd in comandos)
        {
            using (var c = db.Abrir())
            {
                // Ya aplicado: el servidor no recibió el resultado, se vuelve a informar.
                if (Sql.Exec(c, null, "UPDATE sync_applied SET reported = 0 WHERE cmd_id = $id", ("$id", cmd.Id)) > 0) { n++; continue; }
            }
            string? error = null;
            try { Aplicar(cmd); }
            catch (ValidationException e) { error = e.Message; }
            catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
            {
                error = "El cambio no tiene un formato válido.";
            }
            using (var c = db.Abrir())
                Sql.Exec(c, null, "INSERT OR REPLACE INTO sync_applied(cmd_id, error, reported, at) VALUES ($id, $e, 0, $t)",
                    ("$id", cmd.Id), ("$e", error), ("$t", BaseDeDatos.Ahora()));
            n++;
            if (error is null) nuevos++;
        }
        return (n, nuevos);
    }

    private void Aplicar(ComandoRemoto cmd)
    {
        var autor = AdministradorLocal(cmd.UsuarioLocal);
        var dir = new Directorio.DirectorioService(db, autor);
        var d = cmd.Datos;
        static long? Id(System.Text.Json.JsonElement d) =>
            d.TryGetProperty("id", out var v) && v.ValueKind == System.Text.Json.JsonValueKind.Number ? v.GetInt64() : null;
        static string Txt(System.Text.Json.JsonElement d, string k) =>
            d.TryGetProperty(k, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString()! : "";
        static bool Si(System.Text.Json.JsonElement d, string k) =>
            d.TryGetProperty(k, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.True;
        static int Num(System.Text.Json.JsonElement d, string k) =>
            d.TryGetProperty(k, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.Number ? v.GetInt32() : 0;

        switch (cmd.Tipo)
        {
            case "destino.guardar":
                dir.GuardarDestino(new Directorio.Place { Id = Id(d) ?? 0, Kind = (Directorio.PlaceKind)Num(d, "tipo"), Label = Txt(d, "nombre") });
                break;
            case "destino.desactivar":
                dir.DesactivarDestino(Id(d) ?? throw new ValidationException("Falta el destino."));
                break;
            case "contacto.guardar":
                dir.GuardarContacto(new Directorio.Contact
                {
                    Id = Id(d) ?? 0, PlaceId = d.GetProperty("destinoId").GetInt64(), Kind = (Directorio.ContactKind)Num(d, "tipo"),
                    FullName = Txt(d, "nombre"), Phone = Txt(d, "telefono"), Email = Txt(d, "correo") is { Length: > 0 } e ? e : null,
                    WhatsAppOptIn = Si(d, "whatsapp"), EmailOptIn = Si(d, "avisoCorreo"),
                });
                break;
            case "contacto.desactivar":
                dir.DesactivarContacto(Id(d) ?? throw new ValidationException("Falta el contacto."));
                break;
            case "destino.eliminar":
                dir.EliminarDestino(Id(d) ?? throw new ValidationException("Falta el destino."));
                break;
            case "contacto.eliminar":
                dir.EliminarContacto(Id(d) ?? throw new ValidationException("Falta el contacto."));
                break;
            default:
                throw new ValidationException("Esta versión del programa no reconoce el cambio. Actualiza el programa de portería.");
        }
    }

    /// <summary>El cambio se registra a nombre del administrador que lo hizo en la web, si sigue activo en este PC.</summary>
    private Usuario AdministradorLocal(long id)
    {
        using var c = db.Abrir();
        using var cmd = Sql.Command(c, null, "SELECT username, full_name FROM users WHERE id = $id AND active = 1 AND role = $r",
            ("$id", id), ("$r", (int)Rol.Administrador));
        using var r = cmd.ExecuteReader();
        if (!r.Read()) throw new ValidationException("Quien hizo el cambio ya no es administrador activo en la portería.");
        return new Usuario(id, r.GetString(0), r.GetString(1), Rol.Administrador);
    }

    private List<ResultadoComando> ResultadosPorInformar()
    {
        using var c = db.Abrir();
        using var cmd = Sql.Command(c, null, "SELECT cmd_id, error FROM sync_applied WHERE reported = 0 ORDER BY cmd_id LIMIT 200");
        using var r = cmd.ExecuteReader();
        var lista = new List<ResultadoComando>();
        while (r.Read()) lista.Add(new ResultadoComando(r.GetInt64(0), r.NullableString(1)));
        return lista;
    }

    private void MarcarInformados(IReadOnlyList<ResultadoComando> informados)
    {
        if (informados.Count == 0) return;
        using var c = db.Abrir();
        using var tx = c.BeginTransaction();
        foreach (var x in informados)
            Sql.Exec(c, tx, "UPDATE sync_applied SET reported = 1 WHERE cmd_id = $id", ("$id", x.Id));
        tx.Commit();
    }

    /// <summary>
    /// El dueño de la cuenta de cliente entra con el correo y la clave de la web: el servidor los confirma y su usuario
    /// administrador local se crea o se pone al día (después entra también sin internet).
    /// </summary>
    public async Task<Usuario> EntrarConCuentaAsync(IServidorRemoto servidor, string? correo, string? clave, CancellationToken ct = default)
    {
        var token = Ajuste("token") is { } t ? db.Cifrador.DescifrarTexto(t) : null;
        if (token is null) throw new ValidationException("Este PC aún no está activado en el servidor. Entra con el usuario del programa.");
        var co = TextKeys.Clean(correo).ToLowerInvariant();
        string nombre;
        try
        {
            nombre = await servidor.VerificarCuentaAsync(token, co, clave ?? "", ct);
        }
        catch (NotSupportedException)
        {
            throw new ValidationException("El servidor necesita actualizarse para entrar con el correo de la cuenta.");
        }
        catch (RechazoServidorException ex)
        {
            throw new ValidationException(ex.Message);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new ValidationException("No hay conexión con el servidor. La primera vez que entras con el correo de la cuenta se necesita internet.");
        }
        return new UsuariosService(db).AsegurarDuenoCuenta(co, nombre, clave);
    }

    /// <summary>
    /// Pide al servidor el enlace de visitas del residente para reenviárselo. Es el mismo enlace que ya tiene (no lo
    /// cambia), así que lo puede mandar el vigilante. Necesita internet.
    /// </summary>
    public async Task<EnlaceResidente> EnlaceResidenteAsync(IServidorRemoto servidor, long contactoId, CancellationToken ct = default)
    {
        var token = Ajuste("token") is { } t ? db.Cifrador.DescifrarTexto(t) : null;
        if (token is null) throw new ValidationException("Este PC aún no está conectado al servidor (Servidor y nube).");
        string? uid;
        using (var c = db.Abrir())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT uid FROM contacts WHERE id = $id AND active = 1";
            cmd.Parameters.AddWithValue("$id", contactoId);
            uid = cmd.ExecuteScalar() as string;
        }
        if (string.IsNullOrEmpty(uid)) throw new ValidationException("Esa persona aún no ha llegado al servidor. Espera unos segundos e intenta de nuevo.");
        try
        {
            return await servidor.EnlaceResidenteAsync(token, uid, ct);
        }
        catch (NotSupportedException)
        {
            throw new ValidationException("El servidor necesita actualizarse para enviar enlaces de visitas.");
        }
        catch (RechazoServidorException ex)
        {
            throw new ValidationException(ex.Message);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new ValidationException("No hay conexión con el servidor. Para enviar el enlace se necesita internet.");
        }
    }

    public IServidorRemoto? Servidor() => Ajuste("url") is { } url ? ServidorHttp.Para(url) : null;

    // ---------- Utilidades ----------

    public static string NormalizarUrl(string? url)
    {
        var t = (url ?? "").Trim().TrimEnd('/');
        if (t.Length == 0) throw new ValidationException("Escribe la dirección del servidor, por ejemplo http://192.168.1.50:8090");
        // Sin "http(s)://": las direcciones de la red local van por http y los dominios de internet por https.
        if (!t.Contains("://", StringComparison.Ordinal)) t = (EsLocal(t) ? "http://" : "https://") + t;
        if (!Uri.TryCreate(t, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")
            || string.IsNullOrEmpty(uri.Host) || !string.IsNullOrEmpty(uri.UserInfo) || uri.Query.Length > 0)
            throw new ValidationException("La dirección del servidor no es válida. Ejemplo: http://192.168.1.50:8090");
        return uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
    }

    private static bool EsLocal(string direccion)
    {
        var host = direccion.Split('/', 2)[0];
        var dosPuntos = host.LastIndexOf(':');
        if (dosPuntos > 0 && !host.EndsWith(']')) host = host[..dosPuntos];
        return System.Net.IPAddress.TryParse(host.Trim('[', ']'), out _) || !host.Contains('.')
            || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".lan", StringComparison.OrdinalIgnoreCase);
    }

    private DatosLicencia? LicenciaGuardada(Dictionary<string, string?> ajustes)
    {
        if (ajustes.GetValueOrDefault("clave_publica") is not { } pem
            || ajustes.GetValueOrDefault("licencia_datos") is not { } datos
            || ajustes.GetValueOrDefault("licencia_firma") is not { } firma) return null;
        return VerificadorLicencia.Leer(pem, new LicenciaFirmada(datos, firma));
    }

    private static Dictionary<string, string?> Ajustes(SqliteConnection c)
    {
        var d = new Dictionary<string, string?>();
        using var cmd = Sql.Command(c, null, "SELECT key, value FROM sync_settings");
        using var r = cmd.ExecuteReader();
        while (r.Read()) d[r.GetString(0)] = r.NullableString(1);
        return d;
    }

    private string? Ajuste(string clave)
    {
        using var c = db.Abrir();
        return Sql.Scalar(c, null, "SELECT value FROM sync_settings WHERE key = $k", ("$k", clave)) as string;
    }

    private void Guardar(string clave, string? valor)
    {
        using var c = db.Abrir();
        // Si se desvinculó mientras se enviaba, no revivir ajustes sueltos.
        if (clave != "token" && Sql.Scalar(c, null, "SELECT 1 FROM sync_settings WHERE key = 'token'") is null) return;
        Guardar(c, null, clave, valor);
    }

    private static void Guardar(SqliteConnection c, SqliteTransaction? tx, string clave, string? valor) =>
        Sql.Exec(c, tx, "INSERT INTO sync_settings(key, value) VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value",
            ("$k", clave), ("$v", valor));

    private static void Auditar(SqliteConnection c, SqliteTransaction tx, Usuario actor, string accion, string? detalle) =>
        // Si el usuario ya no existe (se borraron los datos para cambiar de edificio) queda sin usuario.
        Sql.Exec(c, tx, "INSERT INTO audit_log(user_id, action, detail, at) VALUES ((SELECT id FROM users WHERE id = $u), $a, $d, $t)",
            ("$u", actor.Id), ("$a", accion), ("$d", detalle), ("$t", BaseDeDatos.Ahora()));
}

/// <summary>El código es de otro edificio y este PC tiene datos del anterior: hay que empezar de cero para no mezclarlos.</summary>
public sealed class OtroEdificioException(string message) : ValidationException(message);
