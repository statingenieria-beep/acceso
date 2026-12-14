using System.Text.RegularExpressions;
using StatPorteria.Core.Common;
using StatPorteria.Core.Directorio;

namespace StatPorteria.Core.Visitas;

public static partial class ReglasVisita
{
    public const int MaxNames = 60;
    public const int MaxAuthorizer = 100;

    /// <summary>
    /// Normaliza la cédula a solo dígitos. Acepta lo que envía un lector USB (espacios, puntos o guiones).
    /// Devuelve null si está vacía.
    /// </summary>
    public static string? Documento(string? value)
    {
        var text = TextKeys.Clean(value);
        if (text.Length == 0) return null;
        if (!DocumentChars().IsMatch(text))
            throw new ValidationException("La lectura no contiene solo el número de cédula. Escribe el número manualmente.");
        var digits = Separators().Replace(text, "");
        if (digits.Length is < 3 or > 12 || digits.All(c => c == '0'))
            throw new ValidationException("La cédula debe tener entre 3 y 12 dígitos y no puede ser solo ceros.");
        return digits;
    }

    /// <summary>Muestra solo los últimos 4 dígitos.</summary>
    public static string Enmascarar(string? document) =>
        string.IsNullOrEmpty(document) ? "" :
        document.Length <= 4 ? new string('•', document.Length) :
        new string('•', document.Length - 4) + document[^4..];

    public static string Nombres(string? value, string field, bool required)
    {
        var text = TextKeys.Clean(value);
        if (text.Length == 0)
        {
            if (required) throw new ValidationException("Escribe al menos los nombres del visitante.");
            return text;
        }
        if (text.Length > MaxNames)
            throw new ValidationException($"Escribe {field}: máximo {MaxNames} caracteres.");
        if (!PersonName().IsMatch(text) || !Letter().IsMatch(text))
            throw new ValidationException($"Revisa {field}: escribe solo el nombre, sin números ni documentos.");
        return text;
    }

    /// <summary>Placa en mayúsculas sin espacios ni guiones (ABC123, ABC12D).</summary>
    public static string Placa(string? value)
    {
        var text = Separators().Replace(TextKeys.Clean(value), "").ToUpperInvariant();
        if (text.Length == 0) throw new ValidationException("Escribe la placa del vehículo.");
        if (!PlatePattern().IsMatch(text))
            throw new ValidationException("Escribe una placa válida: solo letras y números, de 4 a 8 caracteres.");
        return text;
    }

    public static string Autorizador(string? value)
    {
        var text = TextKeys.Clean(value);
        if (text.Length == 0)
            throw new ValidationException("Escribe quién autorizó el ingreso o marca \"Autorizó la persona visitada\".");
        if (text.Length > MaxAuthorizer)
            throw new ValidationException($"Escribe quién autorizó el ingreso: máximo {MaxAuthorizer} caracteres.");
        return text;
    }

    /// <summary>Enlace wa.me con el borrador para pedir autorización al residente. No envía nada.</summary>
    public static string EnlaceAutorizacionWhatsApp(Contact contact, string visitante)
    {
        if (!contact.WhatsAppOptIn)
            throw new ValidationException("El contacto no tiene permiso registrado para WhatsApp. Puedes usar la llamada.");
        var number = Reglas.WhatsAppNumber(contact.Phone);
        var text = $"Hola. {TextKeys.Clean(visitante)} está en portería. ¿Autorizas su ingreso? Por favor, responde por este chat.";
        return $"https://wa.me/{number}?text={Uri.EscapeDataString(text)}";
    }

    [GeneratedRegex(@"\A[0-9]+(?:[ .-][0-9]+)*\z")]
    private static partial Regex DocumentChars();

    [GeneratedRegex(@"[ .-]")]
    private static partial Regex Separators();

    [GeneratedRegex(@"\A[\p{L}\p{M} .'-]+\z")]
    private static partial Regex PersonName();

    [GeneratedRegex(@"\p{L}")]
    private static partial Regex Letter();

    [GeneratedRegex(@"\A[A-Z0-9]{4,8}\z")]
    private static partial Regex PlatePattern();
}
