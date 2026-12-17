using System.Globalization;
using Microsoft.Data.Sqlite;
using StatPorteria.Core.Common;
using StatPorteria.Core.Datos;
using StatPorteria.Core.Sincronizacion;

namespace StatPorteria.Core.Licencias;

/// <summary>Qué pasa cuando se acaba la gracia de una licencia vencida, suspendida o sin renovar.</summary>
public enum PoliticaVencida
{
    /// <summary>Se puede ver, dar salidas, entregar paquetes y sacar copias, pero no registrar ingresos ni paquetes.</summary>
    ModoConsulta,
    /// <summary>Solo copias y reportes.</summary>
    Bloqueo,
    /// <summary>Solo avisos: el programa sigue completo.</summary>
    SoloAviso,
}

public enum NivelAviso { Ninguno, Informativo, Advertencia, Grave }

/// <param name="PermiteRegistrar">Registrar ingresos de visitantes y recibir correspondencia.</param>
/// <param name="PermiteOperar">Dar salidas, avisar y entregar paquetes.</param>
public sealed record SituacionLicencia(bool PermiteRegistrar, bool PermiteOperar, NivelAviso Nivel, string? Mensaje)
{
    public static readonly SituacionLicencia Normal = new(true, true, NivelAviso.Ninguno, null);
}

/// <summary>
/// Decide si el programa puede registrar según la licencia: prueba de 30 días sin activar, aviso antes de vencer,
/// 7 días de gracia y luego la política acordada. El reloj del PC no puede retroceder la cuenta: se usa el más alto visto.
/// La licencia viene firmada por el servidor (ECDSA), así que no se puede alargar editando la base.
/// </summary>
public sealed class ControlLicencia(BaseDeDatos db)
{
    public const int DiasPrueba = 30;
    public const int DiasGracia = 7;
    public const int DiasAvisoVencimiento = 15;
    public const int DiasAvisoSinConexion = 5;

    public static PoliticaVencida Politica { get; } = PoliticaVencida.ModoConsulta;

    public PoliticaVencida PoliticaActual { get; init; } = Politica;
    public TimeProvider Reloj { get; init; } = TimeProvider.System;

    private static readonly CultureInfo Es = CultureInfo.GetCultureInfo("es-CO");

    public void ExigirRegistro()
    {
        var s = Evaluar();
        if (!s.PermiteRegistrar) throw new ValidationException(s.Mensaje ?? "La licencia no permite registrar.");
    }

    public void ExigirOperacion()
    {
        var s = Evaluar();
        if (!s.PermiteOperar) throw new ValidationException(s.Mensaje ?? "La licencia no permite esta operación.");
    }

    public SituacionLicencia Evaluar()
    {
        var estado = new SincronizacionService(db).ObtenerEstado();
        using var c = db.Abrir();
        var guardado = Leer(c);
        var ahora = AhoraConfiable(c, guardado);
        var hoy = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(ahora, Reloj.LocalTimeZone));

        if (!estado.Activado)
        {
            Borrar(c, "suspendida_desde");
            var inicio = guardado.TryGetValue("prueba_inicio", out var p) ? Sql.Utc(p) : Escribir(c, "prueba_inicio", ahora);
            var quedan = DiasPrueba - (int)Math.Floor((ahora - inicio).TotalDays);
            if (quedan > 0)
                return new SituacionLicencia(true, true, NivelAviso.Informativo,
                    $"Versión de prueba: {Dias(quedan)}. Activa este PC en Servidor y nube con el código de tu licencia.");
            return Restringir($"Terminó la prueba de {DiasPrueba} días. Activa este PC en Servidor y nube con el código de tu licencia.", 0);
        }

        if (estado.Licencia is not { } l)
            return Problema(c, guardado, ahora, "invalida_desde", "No se pudo verificar la licencia de este PC. Comunícate con STAT.");
        Borrar(c, "invalida_desde");

        // Varios problemas a la vez: manda el que deja menos días.
        var problemas = new List<(int Quedan, string Mensaje)>();
        if (l.Estado != "activa")
        {
            var desde = guardado.TryGetValue("suspendida_desde", out var d) ? Sql.Utc(d) : Escribir(c, "suspendida_desde", ahora);
            problemas.Add((DiasGracia - (int)Math.Floor((ahora - desde).TotalDays), "La licencia está suspendida. Comunícate con STAT."));
        }
        else Borrar(c, "suspendida_desde");
        if (l.Vence < hoy)
            problemas.Add((l.Vence.AddDays(DiasGracia).DayNumber - hoy.DayNumber + 1,
                $"La licencia venció el {l.Vence.ToString("d 'de' MMMM", Es)}. Comunícate con STAT para renovarla."));
        if (ahora > l.ValidaSinConexionHasta)
            problemas.Add(((int)Math.Ceiling((l.ValidaSinConexionHasta.AddDays(DiasGracia) - ahora).TotalDays),
                "Este PC no se conecta con el servidor hace más de 15 días. Revisa la red o comunícate con STAT."));

        if (problemas.Count > 0)
        {
            var (quedan, mensaje) = problemas.MinBy(x => x.Quedan);
            return quedan > 0 ? Gracia(mensaje, quedan) : Restringir(mensaje, quedan);
        }

        if (l.Vence <= hoy.AddDays(DiasAvisoVencimiento))
        {
            var faltan = l.Vence.DayNumber - hoy.DayNumber;
            var cuando = faltan == 0 ? "hoy" : faltan == 1 ? "mañana" : $"el {l.Vence.ToString("d 'de' MMMM", Es)}";
            return new SituacionLicencia(true, true, NivelAviso.Advertencia, $"La licencia vence {cuando}. Comunícate con STAT para renovarla.");
        }
        var sinConexion = (l.ValidaSinConexionHasta - ahora).TotalDays;
        if (sinConexion < DiasAvisoSinConexion)
            return new SituacionLicencia(true, true, NivelAviso.Advertencia,
                $"Este PC no logra conectarse con el servidor. Si sigue así, en {Dias((int)Math.Ceiling(sinConexion) + DiasGracia).Replace("quedan ", "")} pasará a modo restringido.");
        return SituacionLicencia.Normal;
    }

    private SituacionLicencia Problema(SqliteConnection c, Dictionary<string, string> guardado, DateTime ahora, string clave, string mensaje)
    {
        var desde = guardado.TryGetValue(clave, out var d) ? Sql.Utc(d) : Escribir(c, clave, ahora);
        var quedan = DiasGracia - (int)Math.Floor((ahora - desde).TotalDays);
        return quedan > 0 ? Gracia(mensaje, quedan) : Restringir(mensaje, quedan);
    }

    private SituacionLicencia Gracia(string mensaje, int quedan)
    {
        var despues = PoliticaActual switch
        {
            PoliticaVencida.ModoConsulta => $"En {Dias(quedan).Replace("quedan ", "")} el programa pasará a modo consulta.",
            PoliticaVencida.Bloqueo => $"En {Dias(quedan).Replace("quedan ", "")} el programa dejará de registrar.",
            _ => null,
        };
        return new SituacionLicencia(true, true, NivelAviso.Grave, despues is null ? mensaje : $"{mensaje} {despues}");
    }

    private SituacionLicencia Restringir(string mensaje, int _) => PoliticaActual switch
    {
        PoliticaVencida.ModoConsulta => new SituacionLicencia(false, true, NivelAviso.Grave,
            $"{mensaje} Modo consulta: puedes ver, dar salidas, entregar paquetes y sacar copias, pero no registrar ingresos ni paquetes nuevos."),
        PoliticaVencida.Bloqueo => new SituacionLicencia(false, false, NivelAviso.Grave,
            $"{mensaje} Mientras tanto solo se pueden consultar datos, sacar copias y reportes."),
        _ => new SituacionLicencia(true, true, NivelAviso.Grave, mensaje),
    };

    private static string Dias(int n) => n == 1 ? "queda 1 día" : $"quedan {n} días";

    /// <summary>La hora del PC, pero nunca menor que la más alta ya vista (atrasar el reloj no da días extra).</summary>
    private DateTime AhoraConfiable(SqliteConnection c, Dictionary<string, string> guardado)
    {
        var ahora = Reloj.GetUtcNow().UtcDateTime;
        if (guardado.TryGetValue("reloj_maximo", out var m) && Sql.Utc(m) is var maximo)
        {
            if (maximo > ahora) return maximo;
            if (ahora - maximo < TimeSpan.FromMinutes(10)) return ahora;
        }
        Escribir(c, "reloj_maximo", ahora);
        return ahora;
    }

    private static Dictionary<string, string> Leer(SqliteConnection c)
    {
        var d = new Dictionary<string, string>();
        using var cmd = Sql.Command(c, null, "SELECT key, value FROM license_state");
        using var r = cmd.ExecuteReader();
        while (r.Read()) d[r.GetString(0)] = r.GetString(1);
        return d;
    }

    private static DateTime Escribir(SqliteConnection c, string clave, DateTime valor)
    {
        Sql.Exec(c, null, "INSERT OR REPLACE INTO license_state(key, value) VALUES ($k, $v)", ("$k", clave), ("$v", valor.ToString("O")));
        return valor;
    }

    private static void Borrar(SqliteConnection c, string clave) =>
        Sql.Exec(c, null, "DELETE FROM license_state WHERE key = $k", ("$k", clave));
}
