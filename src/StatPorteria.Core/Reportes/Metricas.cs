using StatPorteria.Core.Common;
using StatPorteria.Core.Datos;

namespace StatPorteria.Core.Reportes;

/// <summary>Totales de un mes (sin registros de prueba).</summary>
public sealed record MetricaMes(int Anio, int Mes, int Ingresos, int IngresosConVehiculo, int PaquetesRecibidos, int PaquetesEntregados);

/// <summary>Métricas mensuales para el panel del administrador del edificio.</summary>
public static class Metricas
{
    /// <summary>Los últimos <paramref name="meses"/> meses (el actual incluido), del más reciente al más antiguo, en hora local.</summary>
    public static IReadOnlyList<MetricaMes> Mensuales(BaseDeDatos db, int meses, DateTime? hoyLocal = null)
    {
        meses = Math.Clamp(meses, 1, 36);
        var hoy = hoyLocal ?? DateTime.Now;
        var inicio = new DateTime(hoy.Year, hoy.Month, 1, 0, 0, 0, DateTimeKind.Local);
        using var c = db.Abrir();
        var lista = new List<MetricaMes>(meses);
        for (var i = 0; i < meses; i++)
        {
            var desdeL = inicio.AddMonths(-i);
            var desde = desdeL.ToUniversalTime().ToString("O");
            var hasta = desdeL.AddMonths(1).ToUniversalTime().ToString("O");
            int Contar(string sql) => Convert.ToInt32(Sql.Scalar(c, null, sql, ("$d", desde), ("$h", hasta)));
            lista.Add(new MetricaMes(desdeL.Year, desdeL.Month,
                Contar("SELECT count(*) FROM visits WHERE entered_at >= $d AND entered_at < $h AND is_test = 0"),
                Contar("SELECT count(*) FROM visits WHERE entered_at >= $d AND entered_at < $h AND is_test = 0 AND plate IS NOT NULL AND plate <> ''"),
                Contar("SELECT count(*) FROM parcels WHERE received_at >= $d AND received_at < $h AND is_test = 0"),
                Contar("SELECT count(*) FROM parcels WHERE delivered_at >= $d AND delivered_at < $h AND is_test = 0")));
        }
        return lista;
    }
}
