namespace StatPorteria.Core.Visitas;

/// <summary>
/// Aviso de privacidad (Ley 1581 de 2012 y Decreto 1377 de 2013) que la portería informa al visitante antes de
/// registrar sus datos. El responsable es la administración del edificio; STAT S.A.S. es el encargado del tratamiento.
/// </summary>
public static class AvisoPrivacidad
{
    public const string UrlPolitica = "https://porteria.mystatapp.com/privacidad/";

    public const string FaltaAutorizacion =
        "Confirma que el visitante conoce el aviso de privacidad y autoriza el uso de sus datos (Ley 1581 de 2012).";

    public const string Casilla = "El visitante conoce el aviso de privacidad y autoriza el uso de sus datos";

    /// <summary>Texto corto para leerle o mostrarle al visitante.</summary>
    public static string Texto(string? edificio = null)
    {
        var responsable = string.IsNullOrWhiteSpace(edificio) ? "la administración del edificio o conjunto" : $"la administración de {edificio.Trim()}";
        return
            $"AVISO DE PRIVACIDAD\n\n" +
            $"{char.ToUpperInvariant(responsable[0])}{responsable[1..]}, como responsable, y STAT S.A.S., como encargado, " +
            "tratarán sus datos personales (nombre, número de documento, destino, placa del vehículo, fotografía y hora de " +
            "ingreso y salida) con la única finalidad de controlar el acceso y la seguridad de la copropiedad.\n\n" +
            "La fotografía es un dato sensible: no está obligado a autorizarla.\n\n" +
            "Usted puede conocer, actualizar, rectificar y pedir que se supriman sus datos, y revocar esta autorización, " +
            "solicitándolo a la administración del edificio.\n\n" +
            $"Política de tratamiento de datos: {UrlPolitica}";
    }
}
